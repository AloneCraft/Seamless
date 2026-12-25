using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Query;
using Seamless.Execution;
using System.Globalization;

namespace Seamless.Database.SqlServer;

public sealed partial record SqlServerTriggerProgram{
    internal static readonly object TriggerFailureLine=new();
    internal static readonly object TriggerFailureName=new();
    internal sealed class AfterPlan(
        TriggerActionType[] events,SqlParameter[] parameters,string? countVariable,
        Action<AfterExecution>[] steps,(Relation Print,Relation Log)? errorHandlers){
        internal void Run(TriggerActionType operation,int rowCount,IReadOnlySet<string>? setColumns,SqlQueryEngine engine,string database,ExecutionScope resources,
            Action<Mutation,IEnumerable<(object?[] Key,object?[] Values)>> apply,
            Action<Relation,Exception> callErrorProcedure,Action rollback,ExecutionOptions? options=null){
            if(!events.Contains(operation)||rowCount==0&&countVariable is not null){return;}
            var variables=parameters.ToDictionary(static parameter=>parameter.Name,static _=>(object?)null,StringComparer.OrdinalIgnoreCase);
            if(countVariable is not null){variables[countVariable]=rowCount;}
            var execution=new AfterExecution(operation,setColumns,engine,database,resources,parameters,variables,apply,rollback,options);
            try{
                foreach(var step in steps){step(execution);}
            }catch(Exception error) when(errorHandlers.HasValue&&error is not OperationCanceledException){
                if(!error.Data.Contains(TriggerFailureLine)){error.Data[TriggerFailureLine]=execution.SourceLine;}
                var handlers=errorHandlers.Value;
                try{callErrorProcedure(handlers.Print,error);}
                finally{rollback();}
                callErrorProcedure(handlers.Log,error);
                throw;
            }
        }
    }

    internal sealed record AfterExecution(TriggerActionType Operation,IReadOnlySet<string>? SetColumns,SqlQueryEngine Engine,string Database,
        ExecutionScope Resources,SqlParameter[] Parameters,Dictionary<string,object?> Variables,
        Action<Mutation,IEnumerable<(object?[] Key,object?[] Values)>> Apply,Action Rollback,ExecutionOptions? Options){
        internal int SourceLine{get;set;}
        internal SqlQueryPlan Prepare(string sql)=>this.Engine.Prepare(sql,this.Database,this.Parameters);
        internal object? Scalar(string sql,SqlType? type=null){
            var plan=this.Prepare(sql);
            var value=plan.Execute(this.Variables,this.Options).Rows.Single()[0];
            return type is null?value:SqlValues.ConvertTo(value,plan.Columns[0].Type,type);
        }
    }

    internal AfterPlan BindAfter(Func<Relation,IReadOnlyList<string>> keys){
        if(this.DatabaseLevelEvents){throw Unsupported();}
        string? countVariable=null;
        Statement[] body=this.Body;
        (Relation Print,Relation Log)? errorHandlers=null;
        if(this.Body is [
            {Kind:StatementKind.Declare,Variables:[{Name:var count,Type:SqlDataTypeOption.Int,Special:null}]},
            {Kind:StatementKind.SetVariable,Assignments:[{Name:var countTarget,Value.Kind:ExpressionKind.RowCount}]},
            {Kind:StatementKind.If,Predicate:{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.Equals,Operands:[
                {Kind:ExpressionKind.Variable,Name:var testedCount},{Kind:ExpressionKind.Integer,Integer:0}]},
                Then.Kind:StatementKind.Return,Else:null},
            {Kind:StatementKind.SetNoCount},.. var statements
        ]&&StringComparer.OrdinalIgnoreCase.Equals(count,countTarget)&&StringComparer.OrdinalIgnoreCase.Equals(count,testedCount)){
            countVariable=count;
            body=statements;
        }
        if(body is [
            {Kind:StatementKind.TryCatch,Steps:{} guarded,Else:{Kind:StatementKind.Block,Steps:[
                {Kind:StatementKind.Execute,Relations:[{Schema:not null,Alias:null} print]},
                {Kind:StatementKind.If,Predicate:{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.GreaterThan,Operands:[
                    {Kind:ExpressionKind.TransactionCount},{Kind:ExpressionKind.Integer,Integer:0}]},
                    Then:{Kind:StatementKind.Block,Steps:[{Kind:StatementKind.Rollback}]},Else:null},
                {Kind:StatementKind.Execute,Relations:[{Schema:not null,Alias:null} log]}]}}
        ]){
            errorHandlers=(print,log);
            body=guarded;
        }
        var parameters=new Dictionary<string,SqlParameter>(StringComparer.OrdinalIgnoreCase);
        if(countVariable is not null){parameters.Add(countVariable,new(countVariable,SqlType.Int));}
        foreach(var statement in body.SelectMany(Statements).Where(static statement=>statement.Kind==StatementKind.Declare)){
            foreach(var variable in statement.Variables??[]){
                var type=variable switch{
                    {Type:SqlDataTypeOption.Int,Special:null}=>SqlType.Int,
                    {Type:SqlDataTypeOption.SmallInt,Special:null}=>new("smallint",typeof(short)),
                    {Type:SqlDataTypeOption.TinyInt,Special:null}=>new("tinyint",typeof(byte)),
                    {Type:SqlDataTypeOption.DateTime,Special:null}=>new("datetime",typeof(DateTime)),
                    _=>throw Unsupported()
                };
                if(!parameters.TryAdd(variable.Name,new(variable.Name,type))){throw Unsupported();}
            }
        }
        return new(this.Events,parameters.Values.ToArray(),countVariable,body.Select(Bind).ToArray(),errorHandlers);

        Action<AfterExecution> Bind(Statement statement){
            var execute=BindStatement(statement);
            return execution=>{
                execution.SourceLine=statement.SourceLine??0;
                execute(execution);
            };
        }

        Action<AfterExecution> BindStatement(Statement statement){
            switch(statement){
                case{Kind:StatementKind.Declare}:
                    return static _=>{};
                case{Kind:StatementKind.SetNoCount}:
                    return static _=>{};
                case{Kind:StatementKind.Block,Steps:[
                    {Kind:StatementKind.RaiseError,SourceLine:var line,Arguments:[
                        {Kind:ExpressionKind.Text,Name:{} format},{Kind:ExpressionKind.Integer,Integer:16},
                        {Kind:ExpressionKind.Integer,Integer:var state and >=1 and <=127},.. var arguments]},
                    {Kind:StatementKind.Rollback}]} when errorHandlers is null:
                    var parts=format.Split("%d",StringSplitOptions.None);
                    if(parts.Length!=arguments.Length+1||parts.Any(static part=>part.Contains('%'))
                        ||arguments.Any(argument=>argument.Kind!=ExpressionKind.Variable||argument.Name is null
                            ||!parameters.TryGetValue(argument.Name,out var argumentParameter)
                            ||argumentParameter.Type.Name is not ("int" or "smallint" or "tinyint"))){
                        throw Unsupported();
                    }
                    return execution=>{
                        var message=parts[0];
                        for(var index=0;index<arguments.Length;index++){
                            var value=execution.Variables[arguments[index].Name!];
                            message+=(value is null?"(null)":Convert.ToString(value,CultureInfo.InvariantCulture))+parts[index+1];
                        }
                        execution.Rollback();
                        throw new SqlQueryException("The transaction ended in the trigger. The batch has been aborted.",3609,line??1){
                            TriggerReportedError=(message,(byte)state)
                        };
                    };
                case{Kind:StatementKind.Block,Steps:{} nested}:
                    var steps=nested.Select(Bind).ToArray();
                    return execution=>{foreach(var step in steps){step(execution);}};
                case{Kind:StatementKind.If,Predicate:{} predicate,Then:{} then}:
                    var yes=Bind(then);
                    Action<AfterExecution>? no=null;
                    if(statement.Else is{} otherwise){no=Bind(otherwise);}
                    return execution=>{
                        var condition=BindCondition(predicate,execution.Operation,execution.SetColumns);
                        if(execution.Scalar(condition) is 1){yes(execution);}else{no?.Invoke(execution);}
                    };
                case{Kind:StatementKind.SetVariable,Assignments:[var assignment]} when parameters.TryGetValue(assignment.Name,out var parameter):
                    var query="SELECT "+Sql(assignment.Value);
                    return execution=>execution.Variables[assignment.Name]=execution.Scalar(query,parameter.Type);
                case{Kind:StatementKind.SelectIntoVariables,Assignments:{Length:>0} assignments,Relations:{Length:>0} relations}:
                    var targets=assignments.Select(assignment=>parameters.TryGetValue(assignment.Name,out var destination)
                        ?destination:throw Unsupported()).ToArray();
                    var select="SELECT "+string.Join(",",assignments.Select(assignment=>Sql(assignment.Value)))+
                        " FROM "+string.Join(",",relations.Select(relation=>Qualified(relation.Schema,relation.Name)
                            +(relation.Alias is null?"":" AS "+Quote(relation.Alias))))+
                        (statement.Predicate is{} filter?" WHERE "+Sql(filter):"");
                    return execution=>{
                        // ORDER BY のない SELECT 代入は列挙順で上書きされる。
                        var plan=execution.Prepare(select);
                        foreach(var row in plan.Execute(execution.Variables,execution.Options).Rows){
                            for(var index=0;index<targets.Length;index++){
                                execution.Variables[targets[index].Name]=SqlValues.ConvertTo(row[index],plan.Columns[index].Type,targets[index].Type);
                            }
                        }
                    };
                case{Kind:StatementKind.InsertFromInserted or StatementKind.Update,Relations:[var target]}:
                    var keyColumns=Array.Empty<string>();
                    if(statement.Kind==StatementKind.Update){keyColumns=keys(target).ToArray();}
                    var mutation=BindMutation(statement,keyColumns);
                    return execution=>{
                        var plan=execution.Prepare(mutation.Query);
                        execution.Apply(mutation,mutation.Evaluate(execution.Resources,plan,execution.Variables,execution.Options));
                    };
                default:
                    throw Unsupported();
            }
        }
    }
}
