using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.SqlServer;

internal static class SqlServerImportedDeleteTriggers{
    private static readonly ConditionalWeakTable<Type,Dictionary<(string Schema,string Table),Rejection>> Bindings=new();

    internal sealed record Rejection(string Message,byte State,int Line){
        internal Action<SqlServerTriggerContext>? Body{get;init;}

        internal void Run(int affected,Action rollback){
            if(this.Body is{} body){
                var context=new SqlServerTriggerExecutionContext(affected,TriggerActionType.Delete,null,rollback);
                context.Invoke(body);
            }else if(affected!=0){
                rollback();
                throw new Query.SqlQueryException(this.Message,3609,this.Line){TriggerRollbackNotice=(this.Message,this.State)};
            }
        }
    }

    // 削除候補の COUNT は存在確認だけに使う。重大度10の通知は CATCH に制御を移さない。
    internal static Rejection? Bind(TriggerCatalog trigger){
        if(!trigger.IsDisabled&&trigger.IsInsteadOf&&trigger.Program is{
            Events:[TriggerActionType.Delete],DatabaseLevelEvents:false,
            Body:[
                {Kind:StatementKind.Declare,Variables:[{Type:SqlDataTypeOption.Int,Name:var affectedRows,Special:null}]},
                {Kind:StatementKind.SetVariable,Assignments:[{Name:var assignedRows,Value.Kind:ExpressionKind.RowCount}]},
                {Kind:StatementKind.If,Predicate:var noAffectedRows,Then.Kind:StatementKind.Return,Else:null},
                {Kind:StatementKind.SetNoCount},
                {Kind:StatementKind.Block,Steps:[
                    {Kind:StatementKind.RaiseError,SourceLine:var directLine,Arguments:[
                        {Kind:ExpressionKind.Text,Name:{} directMessage},{Kind:ExpressionKind.Integer,Integer:10},
                        {Kind:ExpressionKind.Integer,Integer:var directState and >=1 and <=127}]},
                    var directRollback]}
            ]
        }&&affectedRows==assignedRows&&CompareVariableToZero(noAffectedRows,affectedRows,BooleanComparisonType.Equals)
            &&!directMessage.Contains('%')&&RollsBackActiveTransaction(directRollback)){
            return new(directMessage,(byte)directState,directLine??0){Body=trigger.CompiledBody};
        }
        if(trigger.IsDisabled||!trigger.IsInsteadOf||trigger.Program is not{
            Events:[TriggerActionType.Delete],DatabaseLevelEvents:false,
            Body:[
                {Kind:StatementKind.Declare,Variables:[{Type:SqlDataTypeOption.Int,Name:var affected}]},
                {Kind:StatementKind.SetVariable,Assignments:[{Name:var assigned,Value.Kind:ExpressionKind.RowCount}]},
                {Kind:StatementKind.If,Predicate:var noRows,Then.Kind:StatementKind.Return,Else:null},
                {Kind:StatementKind.SetNoCount},
                {Kind:StatementKind.TryCatch,Steps:[
                    {Kind:StatementKind.Declare,Variables:[{Type:SqlDataTypeOption.Int,Name:var count}]},
                    {Kind:StatementKind.SelectIntoVariables,Assignments:[{Name:var counted,Value.Kind:ExpressionKind.CountAll}],
                        Relations:[{Schema:null,Name:"deleted",Alias:null}],Predicate:null},
                    {Kind:StatementKind.If,Predicate:var hasRows,Else:null,Then:{Kind:StatementKind.Block,Steps:[
                        {Kind:StatementKind.RaiseError,SourceLine:var line,Arguments:[
                            {Kind:ExpressionKind.Text,Name:{} message},{Kind:ExpressionKind.Integer,Integer:10},
                            {Kind:ExpressionKind.Integer,Integer:var state and >=1 and <=127}]},
                        var rollback]}}
                ],Else:{Kind:StatementKind.Block,Steps:[
                    {Kind:StatementKind.Execute},var catchRollback,{Kind:StatementKind.Execute}]}}
            ]
        }||affected!=assigned||count!=counted||affected==count||message.Contains('%')
            ||!CompareVariableToZero(noRows,affected,BooleanComparisonType.Equals)
            ||!CompareVariableToZero(hasRows,count,BooleanComparisonType.GreaterThan)
            ||!RollsBackActiveTransaction(rollback)||!RollsBackActiveTransaction(catchRollback)){
            return null;
        }
        return new(message,(byte)state,line??0){Body=trigger.CompiledBody};
    }

    private static bool CompareVariableToZero(Expression? expression,string variable,BooleanComparisonType comparison)=>
        expression is{Kind:ExpressionKind.Compare,Operands:[
            {Kind:ExpressionKind.Variable,Name:var name},{Kind:ExpressionKind.Integer,Integer:0}]}
        &&expression.Comparison==comparison&&name==variable;

    private static bool RollsBackActiveTransaction(Statement statement)=>statement is{
        Kind:StatementKind.If,Else:null,
        Predicate:{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.GreaterThan,Operands:[
            {Kind:ExpressionKind.TransactionCount},{Kind:ExpressionKind.Integer,Integer:0}]},
        Then:{Kind:StatementKind.Block,Steps:[{Kind:StatementKind.Rollback}]}
    };

    internal static class For<TRow>{
        private static readonly ImportedDatabaseObjectAttribute? Source=typeof(TRow).GetCustomAttribute<ImportedDatabaseObjectAttribute>();

        internal static Rejection? Resolve(Type database)=>Source is not null&&SqlServerImportedInsertTriggers.For<TRow>.HasTrigger
            &&DatabaseNames.SqlTableOf(database,typeof(TRow)) is{} table?Bindings.GetValue(database,Read).GetValueOrDefault(table):null;
    }

    private static Dictionary<(string Schema,string Table),Rejection> Read(Type database){
        var catalog=SeamlessCatalogReader.Read(database).Catalog;
        var result=new Dictionary<(string,string),Rejection>();
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                if(table.Triggers.Select(Bind).OfType<Rejection>().SingleOrDefault() is{} rejection){
                    result.Add((schema.Name,table.Name),rejection);
                }
            }
        }
        return result;
    }
}
