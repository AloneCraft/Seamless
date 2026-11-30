using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerSimulationInstallation(SqlServerTransactionalProcedure[] Modules){
    private const string Schema="DataLoadSimulation";
    private const string Name="Configuration_ApplyDataLoadSimulationProcedures";
    private const string Marker="seamless_simulation_module";
    private static readonly string[] Names=[
        "GetAreaCode","ActivateWebsiteLogons","AddCustomers","AddSpecialDeals","AddStockItems","ChangePasswords",
        "CreateCustomerOrders","InvoicePickedOrders","MakeTemporalChanges","PaySuppliers","PerformStocktake",
        "PickStockForCustomerOrders","PlaceSupplierOrders","ProcessCustomerPayments","ReceivePurchaseOrders",
        "RecordColdRoomTemperatures","RecordDeliveryVanTemperatures","RecordInvoiceDeliveries","UpdateCustomFields",
        "DailyProcessToCreateHistory"
    ];

    internal static SqlServerSimulationInstallation? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(routine is not {SchemaName:Schema,Name:Name,OwnerName:"dbo",Parameters.Count:0}
            ||procedure.StatementList.Statements is not [BeginEndBlockStatement{StatementList.Statements:var statements}]
            ||statements.Count!=Names.Length+5){return null;}
        var literals=new List<StringLiteral>();
        var modules=new List<SqlServerTransactionalProcedure>();
        try{
            for(var i=0;i<Names.Length;i++){
                if(statements[i+4] is not IfStatement{ElseStatement:null,ThenStatement:BeginEndBlockStatement{
                    StatementList.Statements:[SetVariableStatement{Variable.Name:"@SQL",Expression:StringLiteral{IsNational:true} literal},ExecuteStatement]
                }}||Parse(literal.Value) is not{} module||!IsExpectedModule(module,i)){return null;}
                var captured=SqlServerTransactionalProcedure.CaptureFragment(module);
                if(!SqlServerTemporalChangeProgram.SameDefinition(module,captured.RestoreFragment<TSqlStatement>(),null)){return null;}
                literals.Add(literal);
                modules.Add(captured);
            }
            var original=literals.Select(static literal=>literal.Value).ToArray();
            try{
                foreach(var literal in literals){literal.Value=Marker;}
                return Parse(Render(Enumerable.Repeat(Marker,Names.Length).ToArray())) is{} restored
                    &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,null)
                    ?new(modules.ToArray()):null;
            }finally{
                for(var i=0;i<original.Length;i++){literals[i].Value=original[i];}
            }
        }catch(NotSupportedException){return null;}
    }

    internal string ToSql(string schema,string name){
        if(schema!=Schema||name!=Name||this.Modules.Length!=Names.Length){
            throw new NotSupportedException("データ生成設定の手続き、または内部モジュールの数が一致しません。");
        }
        var formatter=new Sql170ScriptGenerator();
        var statements=new string[Names.Length];
        for(var i=0;i<statements.Length;i++){
            var module=this.Modules[i].RestoreFragment<TSqlStatement>();
            formatter.GenerateScript(module,out var sql);
            if(!IsExpectedModule(module,i)||Parse(sql) is not{} parsed
                ||!SqlServerTemporalChangeProgram.SameDefinition(module,parsed,null)){
                throw new NotSupportedException("データ生成で組み立てる定義が不正です。 "+Schema+"."+Names[i]);
            }
            statements[i]=sql;
        }
        return Render(statements);
    }

    private static bool IsExpectedModule(TSqlStatement statement,int index){
        var name=statement switch{
            CreateFunctionStatement function when index==0=>function.Name,
            CreateProcedureStatement procedure when index!=0=>procedure.ProcedureReference.Name,
            _=>null
        };
        return name?.Identifiers is [var schema,var member]&&schema.Value==Schema&&member.Value==Names[index];
    }

    private static TSqlStatement? Parse(string text){
        using var reader=new StringReader(text);
        return new TSql170Parser(true).Parse(reader,out var errors) is TSqlScript{Batches:[{Statements:[var statement]}]}
            &&errors.Count==0?statement:null;
    }

    private static string Render(string[] statements){
        var create=string.Join("\n",statements.Select((statement,i)=>{
            var predicate=i==0
                ?"SELECT 1 FROM sys.objects WHERE name = N'GetAreaCode' AND type = N'FN' AND SCHEMA_NAME(schema_id) = N'DataLoadSimulation'"
                :"SELECT 1 FROM sys.procedures WHERE SCHEMA_NAME(schema_id) = N'DataLoadSimulation' AND name = N'"
                    // 原本はこの1件だけ、存在確認と作成で別の名前を使用する。
                    +(i==1?"ActivateWebsiteLogins":Names[i])+"'";
            var literal=statement.Replace("'","''",StringComparison.Ordinal);
            return $"""
                IF NOT EXISTS ({predicate})
                BEGIN
                    SET @SQL = N'{literal}';
                    EXECUTE (@SQL);
                END;
                """;
        }));
        return $"""
            CREATE PROCEDURE DataLoadSimulation.Configuration_ApplyDataLoadSimulationProcedures
            WITH EXECUTE AS OWNER
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                EXEC DataLoadSimulation.DeactivateTemporalTablesBeforeDataLoad;
                DECLARE @SQL nvarchar(max);
            {create}
                EXEC DataLoadSimulation.ReactivateTemporalTablesAfterDataLoad;
            END;
            """;
    }
}
