using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerAuditMaintenance(string Audit,string ServerSpecification,string DatabaseSpecification,
    SqlServerAuditMaintenance.Configuration? Apply){
    internal sealed record Configuration(int QueueDelay,AuditActionGroup[] ServerGroups,AuditActionGroup[] DatabaseGroups,ReadAction[] Reads);
    internal sealed record ReadAction(string Schema,string Table,string Principal);

    internal static bool IsAuditMaintenance(string schema,string name)=>schema=="Application"
        &&name is "Configuration_ApplyAuditing" or "Configuration_RemoveAuditing";

    internal static SqlServerAuditMaintenance? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(!IsAuditMaintenance(routine.SchemaName,routine.Name)||procedure.Parameters.Count!=0||procedure.Options.Count!=0
            ||ReadDynamicSql(procedure) is not [{Value:var first},{Value:var second},{Value:var third}] source){
            return null;
        }
        SqlServerAuditMaintenance plan;
        if(routine.Name=="Configuration_ApplyAuditing"){
            if(Parse(first) is not [UseStatement{DatabaseName.Value:"master"},CreateServerAuditStatement{
                AuditName.Value:var audit,AuditTarget:{TargetKind:AuditTargetKind.ApplicationLog,TargetOptions.Count:0},
                Options:[QueueDelayAuditOption{Delay:IntegerLiteral{Value:var delay}},OnFailureAuditOption{OnFailureAction:AuditFailureActionType.Continue}],
                PredicateExpression:null}]
                ||!int.TryParse(delay,out var queueDelay)||queueDelay is >0 and <1000 or <0
                ||Parse(second) is not [UseStatement{DatabaseName.Value:"master"},CreateServerAuditSpecificationStatement server]
                ||Parse(third) is not [CreateDatabaseAuditSpecificationStatement database]
                ||server.AuditName.Value!=audit||database.AuditName.Value!=audit
                ||Groups(server.Parts) is not{} serverGroups){
                return null;
            }
            var databaseGroups=new List<AuditActionGroup>();
            var reads=new List<ReadAction>();
            foreach(var part in database.Parts){
                if(part.IsDrop){return null;}
                if(part.Details is AuditActionGroupReference group&&reads.Count==0){databaseGroups.Add(group.Group);}
                else if(part.Details is AuditActionSpecification{
                    Actions:[{ActionKind:DatabaseAuditActionKind.Select}],Principals:[{Identifier.Value:var principal}],
                    TargetObject:{ObjectKind:SecurityObjectKind.Object,Columns.Count:0,ObjectName.MultiPartIdentifier.Identifiers:[var tableSchema,var table]}
                }){reads.Add(new(tableSchema.Value,table.Value,principal));}
                else{return null;}
            }
            plan=new(audit,server.SpecificationName.Value,database.SpecificationName.Value,
                new(queueDelay,serverGroups,databaseGroups.ToArray(),reads.ToArray()));
        }else{
            if(Parse(first) is not [DropDatabaseAuditSpecificationStatement{Name.Value:var database,IsIfExists:false}]
                ||Parse(second) is not [UseStatement{DatabaseName.Value:"master"},DropServerAuditSpecificationStatement{Name.Value:var server,IsIfExists:false}]
                ||Parse(third) is not [UseStatement{DatabaseName.Value:"master"},DropServerAuditStatement{Name.Value:var audit,IsIfExists:false}]){
                return null;
            }
            plan=new(audit,server,database,null);
        }
        var rebuilt=Parse(plan.ToSql(routine.SchemaName,routine.Name));
        if(rebuilt is not [ProcedureStatementBody rebuiltProcedure]||ReadDynamicSql(rebuiltProcedure) is not [_,_,_] expected){return null;}
        var sourceTexts=new[]{first,second,third};
        for(var index=0;index<source.Length;index++){
            var original=Parse(sourceTexts[index]);
            var generated=Parse(expected[index].Value);
            if(original is null||generated is null||original.Length!=generated.Length||
                original.Zip(generated).Any(static pair=>!SqlServerTemporalChangeProgram.SameDefinition(pair.First,pair.Second,null))){
                return null;
            }
        }
        try{
            for(var index=0;index<source.Length;index++){source[index].Value=expected[index].Value;}
            return SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,rebuiltProcedure.StatementList,null)?plan:null;
        }finally{
            for(var index=0;index<source.Length;index++){source[index].Value=sourceTexts[index];}
        }
    }

    private static AuditActionGroup[]? Groups(IList<AuditSpecificationPart> parts)=>parts.Count>0
        &&parts.All(static part=>!part.IsDrop&&part.Details is AuditActionGroupReference)
        ?parts.Select(static part=>((AuditActionGroupReference)part.Details).Group).ToArray():null;

    private static StringLiteral[]? ReadDynamicSql(ProcedureStatementBody procedure){
        if(procedure.StatementList.Statements is not [BeginEndBlockStatement{StatementList.Statements:[
            PredicateSetStatement,PredicateSetStatement,DeclareVariableStatement,DeclareVariableStatement,IfStatement,TryCatchStatement attempt
        ]}]){return null;}
        var finder=new DynamicSql();
        attempt.Accept(finder);
        return finder.Literals.ToArray();
    }

    private sealed class DynamicSql:TSqlFragmentVisitor{
        internal List<StringLiteral> Literals{get;}=[];
        public override void ExplicitVisit(SetVariableStatement node){
            if(node is{Variable.Name:"@SQL",Expression:StringLiteral{IsNational:true} sql}){this.Literals.Add(sql);}
        }
    }

    private static TSqlStatement[]? Parse(string sql){
        using var reader=new StringReader(sql);
        var parsed=new TSql180Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[var batch]}?batch.Statements.ToArray():null;
    }

    internal string ToSql(string schema,string name){
        if(!IsAuditMaintenance(schema,name)||(this.Apply is not null)!=(name=="Configuration_ApplyAuditing")){
            throw new NotSupportedException("監査手続きの名前と操作が一致しません。");
        }
        static string Q(string value)=>value is{Length:>0 and <=128}?SqlServerSchemaScript.Quote(value)
            :throw new NotSupportedException("監査の識別子が正しくありません。");
        static string N(string value)=>"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
        static string Execute(string sql)=>"SET @SQL = "+N(sql)+";\nEXECUTE (@SQL);";
        string Exists(string scope,string catalog,string value,bool negate)=>"IF "+(negate?"NOT ":"")
            +$"EXISTS (SELECT 1 FROM {scope}.{catalog} WHERE name = {N(value)})";
        var audit=Q(this.Audit);
        var server=Q(this.ServerSpecification);
        var database=Q(this.DatabaseSpecification);
        string work;
        string error;
        if(this.Apply is{} options){
            if(options.QueueDelay is >0 and <1000 or <0||options.ServerGroups is not {Length:>0}
                ||options.DatabaseGroups is null||options.Reads is null||options.Reads.Any(static read=>read is null)){
                throw new NotSupportedException("監査の設定が不正です。");
            }
            var formatter=new Sql180ScriptGenerator();
            string Group(AuditActionGroup group){
                if(!Enum.IsDefined(group)){throw new NotSupportedException("監査イベントのグループが不正です。");}
                formatter.GenerateScript(new AuditActionGroupReference{Group=group},out var sql);
                return "ADD ("+sql+")";
            }
            var serverParts=string.Join(",\n",options.ServerGroups.Select(Group));
            var databaseParts=options.DatabaseGroups.Select(Group)
                .Concat(options.Reads.Select(read=>$"ADD (SELECT ON OBJECT::{Q(read.Schema)}.{Q(read.Table)} BY {Q(read.Principal)})")).ToArray();
            if(databaseParts.Length==0){throw new NotSupportedException("データベース監査のイベントがありません。");}
            var queueDelay=options.QueueDelay.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
            work=$"""
                {Exists("sys","server_audits",this.Audit,true)}
                BEGIN
                    {Execute($"USE master; CREATE SERVER AUDIT {audit} TO APPLICATION_LOG WITH (QUEUE_DELAY = {queueDelay}, ON_FAILURE = CONTINUE);")}
                    PRINT {N($"Server audit {this.Audit} created with Application Log as a target.")};
                    PRINT N'For stronger security, redirect the audit to the security log or a text file in a secure folder.';
                    PRINT N'Additional configuration is required when using the security log.';
                    PRINT N'For more information see: https://technet.microsoft.com/en-us/library/cc645889.aspx.';
                END;
                {Exists("sys","server_audit_specifications",this.ServerSpecification,true)}
                BEGIN
                    {Execute($"USE master; CREATE SERVER AUDIT SPECIFICATION {server} FOR SERVER AUDIT {audit} {serverParts};")}
                END;
                IF @AreDatabaseAuditSpecificationsSupported <> 0
                BEGIN
                    {Exists("sys","database_audit_specifications",this.DatabaseSpecification,true)}
                    BEGIN
                        {Execute($"CREATE DATABASE AUDIT SPECIFICATION {database} FOR SERVER AUDIT {audit} {string.Join(",\n",databaseParts)};")}
                    END;
                END;
                """;
            error="Unable to apply audit";
        }else{
            work=$"""
                IF @AreDatabaseAuditSpecificationsSupported <> 0
                BEGIN
                    {Exists("sys","database_audit_specifications",this.DatabaseSpecification,false)}
                    BEGIN
                        {Execute($"DROP DATABASE AUDIT SPECIFICATION {database};")}
                    END;
                END;
                {Exists("sys","server_audit_specifications",this.ServerSpecification,false)}
                BEGIN
                    {Execute($"USE master; DROP SERVER AUDIT SPECIFICATION {server};")}
                END;
                {Exists("sys","server_audits",this.Audit,false)}
                BEGIN
                    {Execute($"USE master; DROP SERVER AUDIT {audit};")}
                END;
                """;
            error="Unable to remove audit";
        }
        return $"""
            CREATE PROCEDURE {Q(schema)}.{Q(name)} AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @AreDatabaseAuditSpecificationsSupported bit = 0;
                DECLARE @SQL nvarchar(max);
                IF SERVERPROPERTY(N'IsXTPSupported') <> 0 SET @AreDatabaseAuditSpecificationsSupported = 1;
                BEGIN TRY;
                    {work}
                END TRY
                BEGIN CATCH
                    PRINT {N(error)};
                    THROW;
                END CATCH;
            END;
            """;
    }
}
