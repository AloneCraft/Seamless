using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed partial record SqlServerTransactionalProcedure{
    private sealed record DiagramParameter(string Name,string SqlType,bool Optional);
    private static readonly DiagramParameter DiagramName=new("@diagramname","sysname",false);
    private static readonly DiagramParameter DiagramOwner=new("@owner_id","int",true);
    private static readonly DiagramParameter DiagramVersion=new("@version","int",false);
    private static readonly DiagramParameter DiagramDefinition=new("@definition","varbinary(max)",false);
    private static readonly IReadOnlyDictionary<string,DiagramParameter[]> DiagramSignatures=new Dictionary<string,DiagramParameter[]>(StringComparer.Ordinal){
        ["sp_alterdiagram"]=[DiagramName,DiagramOwner,DiagramVersion,DiagramDefinition],
        ["sp_creatediagram"]=[DiagramName,DiagramOwner,DiagramVersion,DiagramDefinition],
        ["sp_dropdiagram"]=[DiagramName,DiagramOwner],
        ["sp_helpdiagramdefinition"]=[DiagramName,DiagramOwner],
        ["sp_helpdiagrams"]=[DiagramName with{Optional=true},DiagramOwner],
        ["sp_renamediagram"]=[DiagramName,DiagramOwner,new("@new_diagramname","sysname",false)],
        ["sp_upgraddiagrams"]=[]
    };

    internal static bool IsDiagramProcedure(string schema,string name)=>schema=="dbo"&&DiagramSignatures.ContainsKey(name);

    internal static string[] DiagramSqlTypes(string name)=>DiagramSignatures[name].Select(static item=>item.SqlType).ToArray();

    internal static string?[]? DiagramDefaults(string name,ProcedureStatementBody procedure){
        if(!DiagramSignatures.TryGetValue(name,out var parameters)||procedure.Parameters.Count!=parameters.Length
            ||(name=="sp_upgraddiagrams"?procedure.Options.Count!=0:procedure.Options is not [
                ExecuteAsProcedureOption{ExecuteAs:{ExecuteAsOption:ExecuteAsOption.String,Literal:StringLiteral{Value:"dbo"}}}
            ])){
            return null;
        }
        var formatter=new Sql180ScriptGenerator();
        var defaults=new string?[parameters.Length];
        for(var index=0;index<parameters.Length;index++){
            var item=procedure.Parameters[index];
            var expected=parameters[index];
            if(item.VariableName.Value!=expected.Name||item.Modifier!=ParameterModifier.None||item.IsVarying||item.Nullable is not null
                ||(expected.Optional?item.Value is not NullLiteral:item.Value is not null)){return null;}
            formatter.GenerateScript(item.DataType,out var sqlType);
            if(!string.Equals(sqlType.Replace(" ","",StringComparison.Ordinal),expected.SqlType,StringComparison.OrdinalIgnoreCase)){return null;}
            defaults[index]=expected.Optional?"null":null;
        }
        return defaults;
    }

    internal static SqlServerTransactionalProcedure? ReadDiagram(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(!IsDiagramProcedure(routine.SchemaName,routine.Name)||DiagramDefaults(routine.Name,procedure) is null
            ||!MatchesDiagram(procedure.StatementList,routine.Name)){return null;}
        try{
            var program=Capture(procedure,out _);
            return SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,program.Restore(),null)?program:null;
        }catch(NotSupportedException){return null;}
    }

    private static SqlServerProcedureOptions DiagramProcedureOptions(string name)=>name is "sp_helpdiagrams" or "sp_upgraddiagrams"
        ?SqlServerProcedureOptions.None:SqlServerProcedureOptions.NoCount;

    private string ToDiagramSql(string name,IReadOnlyList<NativeParameter> parameters){
        var expected=DiagramSignatures[name];
        if(this.ExecuteAsOwner||this.LeadingLines is <0 or >10000||parameters.Count!=expected.Length
            ||!parameters.Zip(expected).All(static pair=>pair.First.SqlServerName==pair.Second.Name&&pair.First.SqlServerType==pair.Second.SqlType
                &&!pair.First.IsOutput&&(pair.Second.Optional?pair.First.DefaultValue is{Value:null}:pair.First.DefaultValue is null))){
            throw Invalid("ダイアグラム手続きの引数または実行主体を復元できません。");
        }
        var body=this.Restore();
        if(!MatchesDiagram(body,name)){throw Invalid("ダイアグラム手続きの構文が対応範囲外です。");}
        var sqlParameters=string.Join(", ",parameters.Select(static item=>item.SqlServerName+" "+item.SqlServerType+Default(item)));
        var execution=name=="sp_upgraddiagrams"?"":" WITH EXECUTE AS N'dbo'";
        var header=$"CREATE PROCEDURE [dbo].{SqlServerSchemaScript.Quote(name)} {sqlParameters}{execution} AS";
        return this.RenderProcedure(header,body,procedure=>DiagramDefaults(name,procedure) is not null);
    }

    private static bool MatchesDiagram(StatementList body,string name){
        if(body.Statements is not [BeginEndBlockStatement{StatementList.Statements:var statements}]){return false;}
        if(name=="sp_upgraddiagrams"){
            return statements is [IfStatement{ThenStatement:ReturnStatement{Expression:IntegerLiteral{Value:"0"}}},
                CreateTableStatement{SchemaObjectName.Identifiers:[{Value:"dbo"},{Value:"sysdiagrams"}]},
                IfStatement{ElseStatement:null},ReturnStatement{Expression:IntegerLiteral{Value:"1"}}];
        }
        if(name!="sp_helpdiagrams"&&(statements.Count<2||statements[0] is not PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true}
            ||statements[^1] is not ReturnStatement)){return false;}
        var contextSwitches=new DiagramContextSwitches();
        body.Accept(contextSwitches);
        return contextSwitches.Statements is [
            ExecuteAsStatement{WithNoRevert:false,Cookie:null,ExecuteContext:{Kind:ExecuteAsOption.Caller,Principal:null}},
            RevertStatement{Cookie:null}
        ];
    }

    private sealed class DiagramContextSwitches:TSqlFragmentVisitor{
        internal List<TSqlStatement> Statements{get;}=[];
        public override void ExplicitVisit(ExecuteAsStatement node)=>this.Statements.Add(node);
        public override void ExplicitVisit(RevertStatement node)=>this.Statements.Add(node);
    }
}
