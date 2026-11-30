using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerWarehouseInMemoryConfiguration(SqlServerTransactionalProcedure Procedure,SqlServerTransactionalProcedure[] Commands){
    private const string Name="Configuration_EnableInMemory";
    private const string FolderMarker="seamless_filegroup_folder";
    private const string FolderVariable="@MemoryOptimizedFilegroupFolder";
    private static readonly string[][] StatementKinds=[
        [nameof(AlterDatabaseAddFileGroupStatement)],[nameof(AlterDatabaseAddFileStatement)],[nameof(AlterDatabaseSetStatement)],
        [nameof(AlterTableSetStatement),nameof(AlterTableDropTableElementStatement),nameof(AlterTableDropTableElementStatement)],
        [nameof(ExecuteStatement)],[nameof(CreateTableStatement)],[nameof(SetIdentityInsertStatement),nameof(InsertStatement),nameof(SetIdentityInsertStatement)],
        [nameof(DropTableStatement)],[nameof(AlterTableAddTableElementStatement)],[nameof(AlterTableSetStatement)],
        [nameof(AlterTableDropTableElementStatement)],[nameof(ExecuteStatement)],[nameof(CreateTableStatement)],
        [nameof(SetIdentityInsertStatement),nameof(InsertStatement),nameof(SetIdentityInsertStatement)],[nameof(DropTableStatement)],
        [nameof(DropProcedureStatement)],[nameof(DropProcedureStatement)],[nameof(DropProcedureStatement)],
        [nameof(DropTypeStatement)],[nameof(DropTypeStatement)],[nameof(DropTypeStatement)],[nameof(DropTypeStatement)],
        [nameof(CreateTypeTableStatement)],[nameof(CreateTypeTableStatement)],[nameof(CreateTypeTableStatement)],[nameof(CreateTypeTableStatement)],
        [nameof(CreateProcedureStatement)],[nameof(CreateProcedureStatement)],[nameof(CreateProcedureStatement)]
    ];

    internal static SqlServerWarehouseInMemoryConfiguration? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(routine is not{SchemaName:"Application",Name:Name,Parameters.Count:0}||procedure.Options.Count!=0){return null;}
        var collector=new DynamicCommands();
        procedure.Accept(collector);
        if(collector.Assignments.Count!=StatementKinds.Length||collector.DynamicExecutions!=StatementKinds.Length||collector.UnexpectedExecution){return null;}
        var commands=new List<SqlServerTransactionalProcedure>();
        var original=new List<ScalarExpression>();
        try{
            for(var i=0;i<collector.Assignments.Count;i++){
                var assignment=collector.Assignments[i];
                var text=i==1
                    ?assignment.Expression is BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add,SecondExpression:StringLiteral{IsNational:true} tail,
                        FirstExpression:BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add,FirstExpression:StringLiteral{IsNational:true} head,
                            SecondExpression:VariableReference{Name:FolderVariable}}}?head.Value+FolderMarker+tail.Value:null
                    :assignment.Expression is StringLiteral{IsNational:true} literal?literal.Value:null;
                if(text is null||ParseBatch(text) is not{} batch||!Matches(batch,i)){return null;}
                var program=SqlServerTransactionalProcedure.CaptureFragment(batch);
                if(!SqlServerTemporalChangeProgram.SameDefinition(batch,program.RestoreFragment<StatementList>(),null)){return null;}
                commands.Add(program);
                original.Add(assignment.Expression);
                assignment.Expression=Placeholder(i);
            }
            var outer=SqlServerTransactionalProcedure.CaptureFragment(procedure);
            return SqlServerTemporalChangeProgram.SameDefinition(procedure,outer.RestoreFragment<CreateProcedureStatement>(),null)
                ?new(outer,commands.ToArray()):null;
        }catch(NotSupportedException){return null;}
        finally{
            for(var i=0;i<original.Count;i++){collector.Assignments[i].Expression=original[i];}
        }
    }

    internal string ToSql(string schema,string name){
        if(schema!="Application"||name!=Name||this.Commands.Length!=StatementKinds.Length){
            throw new NotSupportedException("倉庫のメモリ最適化設定の手続きが一致しません。");
        }
        var procedure=this.Procedure.RestoreFragment<CreateProcedureStatement>();
        if(procedure.ProcedureReference.Name.Identifiers is not [{Value:"Application"},{Value:Name}]||procedure.Parameters.Count!=0||procedure.Options.Count!=0){
            throw new NotSupportedException("倉庫のメモリ最適化設定の宣言が一致しません。");
        }
        var collector=new DynamicCommands();
        procedure.Accept(collector);
        if(collector.Assignments.Count!=this.Commands.Length||collector.DynamicExecutions!=this.Commands.Length||collector.UnexpectedExecution){
            throw new NotSupportedException("倉庫のメモリ最適化設定の動的コマンドの数が一致しません。");
        }
        var formatter=new Sql170ScriptGenerator();
        for(var i=0;i<this.Commands.Length;i++){
            var assignment=collector.Assignments[i];
            var command=this.Commands[i].RestoreFragment<StatementList>();
            if(assignment.Expression is not StringLiteral{IsNational:true} marker||marker.Value!=Placeholder(i).Value||!Matches(command,i)){
                throw new NotSupportedException("倉庫のメモリ最適化設定に対応しない SQL コマンドがあります。 "+i);
            }
            formatter.GenerateScript(command,out var sql);
            if(ParseBatch(sql) is not{} parsed||!SqlServerTemporalChangeProgram.SameDefinition(command,parsed,null)){
                throw new NotSupportedException("倉庫のメモリ最適化設定の SQL コマンドを復元できません。 "+i);
            }
            if(i==1){
                var split=sql.IndexOf(FolderMarker,StringComparison.Ordinal);
                if(split<0||sql.IndexOf(FolderMarker,split+FolderMarker.Length,StringComparison.Ordinal)>=0){
                    throw new NotSupportedException("メモリ最適化ファイルの出力先が一意に決まりません。");
                }
                assignment.Expression=new BinaryExpression{
                    BinaryExpressionType=BinaryExpressionType.Add,
                    FirstExpression=new BinaryExpression{
                        BinaryExpressionType=BinaryExpressionType.Add,
                        FirstExpression=new StringLiteral{Value=sql[..split],IsNational=true},
                        SecondExpression=new VariableReference{Name=FolderVariable}
                    },
                    SecondExpression=new StringLiteral{Value=sql[(split+FolderMarker.Length)..],IsNational=true}
                };
            }else{assignment.Expression=new StringLiteral{Value=sql,IsNational=true};}
        }
        formatter.GenerateScript(procedure,out var result);
        return result;
    }

    private static StringLiteral Placeholder(int index)=>new(){
        IsNational=true,Value="seamless_command_"+index.ToString(global::System.Globalization.CultureInfo.InvariantCulture)
    };

    private static bool Matches(StatementList batch,int index){
        if(!batch.Statements.Select(static statement=>statement.GetType().Name).SequenceEqual(StatementKinds[index])){return false;}
        var commands=new DynamicCommands();
        batch.Accept(commands);
        return commands.DynamicExecutions==0;
    }

    private static StatementList? ParseBatch(string text){
        using var reader=new StringReader(text);
        if(new TSql170Parser(true).Parse(reader,out var errors) is not TSqlScript{Batches:[var batch]}||errors.Count!=0){return null;}
        var result=new StatementList();
        foreach(var statement in batch.Statements){result.Statements.Add(statement);}
        return result;
    }

    private sealed class DynamicCommands:TSqlFragmentVisitor{
        internal List<SetVariableStatement> Assignments{get;}=[];
        internal int DynamicExecutions{get;private set;}
        internal bool UnexpectedExecution{get;private set;}
        public override void ExplicitVisit(SetVariableStatement node){
            if(node.Variable.Name=="@SQL"){this.Assignments.Add(node);}
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(ExecutableStringList node){
            this.DynamicExecutions++;
            this.UnexpectedExecution|=node.Strings is not [VariableReference{Name:"@SQL"}];
            base.ExplicitVisit(node);
        }
    }
}
