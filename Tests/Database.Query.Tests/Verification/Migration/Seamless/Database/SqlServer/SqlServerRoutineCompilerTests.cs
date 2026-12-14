using RdbmsApi=global::Seamless.Database.Rdbms;
using Compiler=global::Seamless.Database.SqlServer.SqlServerRoutineCompiler;

namespace Test.Seamless.Database.SqlServer;

[Collection(global::Seamless.Tests.SqlServerTestStorage.CollectionName)]
public sealed class SqlServerRoutineCompilerTests{
    [Fact,Trait("Category","Unit")]
    public void TryCompile_PrefersVarForTypedLocalInitializers(){
        const string sql="""
            CREATE FUNCTION dbo.ReadLocal() RETURNS int AS
            BEGIN
                DECLARE @value int=1,@uninitialized int;
                SET @uninitialized=@value;
                RETURN @uninitialized;
            END;
            """;
        var result=new RdbmsApi.DatabaseType(RdbmsApi.DatabaseTypeKind.Int32,true,SqlTypeName:"int");
        var routine=new RdbmsApi.RoutineCatalog("dbo","ReadLocal",RdbmsApi.RoutineKind.ScalarFunction,result,[],[],sql,false,0,1);
        Assert.True(Compiler.TryCompile(routine,out var implementation,out var reason),reason);
        Assert.NotNull(implementation);
        Assert.Contains("var __seamlessLocal1=(int?)(",implementation.CSharpBody,StringComparison.Ordinal);
        Assert.Contains("int? __seamlessLocal2=null;",implementation.CSharpBody,StringComparison.Ordinal);
    }

    [Fact,Trait("Category","Unit")]
    public void TryCompile_OnlyAcceptsValidatedCaseSubset(){
        const string sql="""
            CREATE FUNCTION [dbo].[StatusText](@Status [tinyint])
            RETURNS [nvarchar](16)
            AS
            BEGIN
                DECLARE @ret [nvarchar](16);
                SET @ret = CASE @Status WHEN 1 THEN N'Approved' WHEN 2 THEN 'It''s ok' ELSE N'Invalid' END;
                RETURN @ret;
            END;
            """;
        var number=new RdbmsApi.DatabaseType(RdbmsApi.DatabaseTypeKind.Byte,true,SqlTypeName:"tinyint");
        var result=new RdbmsApi.DatabaseType(RdbmsApi.DatabaseTypeKind.String,true,16,SqlTypeName:"nvarchar");
        var routine=new RdbmsApi.RoutineCatalog("dbo","StatusText",RdbmsApi.RoutineKind.ScalarFunction,result,[new(1,"@Status",number,false)],[],sql,false,0,1);
        var ownerRoutine=routine with{Definition="CREATE FUNCTION dbo.StatusText(@Status tinyint) RETURNS nvarchar(16) WITH EXECUTE AS OWNER AS BEGIN RETURN N'Owner'; END;"};
        Assert.False(Compiler.TryCompile(ownerRoutine,out var ownerImplementation,out var ownerDiagnostic));
        Assert.Null(ownerImplementation);
        Assert.Contains("EXECUTE AS OWNER",ownerDiagnostic,StringComparison.Ordinal);
        Assert.True(Compiler.TryCompile(routine,out var implementation,out var reason),reason);
        Assert.NotNull(implementation);
        Assert.Equal(Compiler.CompilerProfile,implementation.CompilerProfile);
        Assert.Contains("return @Status switch",implementation.CSharpBody,StringComparison.Ordinal);
        var catalog=new RdbmsApi.DatabaseCatalog("Demo",[new RdbmsApi.SchemaCatalog("dbo",[],routines:[routine with{Implementation=implementation}])]);
        var generated=RdbmsApi.CSharpDatabaseGenerator.Generate(catalog);
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub);
        Assert.Contains(implementation.CSharpBody,binding.CSharpSource,StringComparison.Ordinal);
        var stale=routine with{Definition=sql+" ",Implementation=implementation};
        Assert.True(Assert.Single(RdbmsApi.CSharpDatabaseGenerator.Generate(new("Demo",[new("dbo",[],routines:[stale])])).Routines).IsStub);
        foreach(var invalid in new[]{
            sql.Replace("RETURN @ret;","RETURN @ret; SELECT 1;",StringComparison.Ordinal),
            sql.Replace("WHEN 2","WHEN 1",StringComparison.Ordinal),
            sql.Replace("nvarchar](16)","nvarchar](2)",StringComparison.Ordinal),
            sql.Replace("ELSE N'Invalid'", "ELSE @Status",StringComparison.Ordinal),
            sql.Replace("@Status [tinyint]","@Other [tinyint]",StringComparison.Ordinal),
            sql+" /* unterminated"
        }){
            Assert.False(Compiler.TryCompile(routine with{Definition=invalid},out var rejected,out var failure));
            Assert.Null(rejected);Assert.False(string.IsNullOrWhiteSpace(failure));
        }
    }

    [global::Database.Verification.Tests.SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportedFunctionKeepsMultiColumnAssignmentsAndNestedBranches(){
        const string sql="""
            CREATE FUNCTION dbo.ReadJobLevel(@Id smallint) RETURNS decimal(18,2) AS
            BEGIN
                DECLARE @minimum int=-10,@maximum decimal(18,2);
                SET @maximum=99.995;
                SELECT @minimum=min_lvl,@maximum=max_lvl+0.125 FROM dbo.jobs WHERE job_id=@Id;
                IF @minimum>=10
                BEGIN
                    SET @maximum=(SELECT MAX(j.max_lvl+1.125) FROM dbo.jobs AS j WHERE j.job_id=@Id
                        AND EXISTS (SELECT 1 FROM dbo.jobs AS other WHERE other.job_id=j.job_id));
                    IF @maximum>150 SET @maximum=@maximum-2;
                END;
                IF @Id=-2 SET @maximum=(SELECT MIN(j.max_lvl+0.125) FROM dbo.jobs AS j WHERE j.job_id<0);
                IF @Id=-3 SET @maximum=(SELECT MIN(CAST(NULL AS decimal(18,2))) FROM dbo.jobs AS j WHERE j.job_id>0);
                RETURN @maximum;
            END;
            """;
        var connectionString=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!){
            InitialCatalog="pubs",ApplicationIntent=Microsoft.Data.SqlClient.ApplicationIntent.ReadOnly,Pooling=false,
        }.ConnectionString;
        var original=await new global::Seamless.Database.SqlServer.SqlServerCatalogReader(connectionString).ReadForTransferAsync();
        var dbo=Assert.Single(original.Schemas,static schema=>schema.Name=="dbo");
        var jobs=Assert.Single(dbo.Tables,static table=>table.Name=="jobs");
        var result=new RdbmsApi.DatabaseType(RdbmsApi.DatabaseTypeKind.Decimal,true,Precision:18,Scale:2,SqlTypeName:"decimal");
        var idType=new RdbmsApi.DatabaseType(RdbmsApi.DatabaseTypeKind.Int16,true,SqlTypeName:"smallint");
        var routine=new RdbmsApi.RoutineCatalog("dbo","ReadJobLevel",RdbmsApi.RoutineKind.ScalarFunction,
            result,[new(1,"@Id",idType,false)],[],sql,false,0,0);
        var catalog=new RdbmsApi.DatabaseCatalog("AssignmentRoundTrip",[
            new("dbo",[new RdbmsApi.TableCatalog(jobs.Name,jobs.Columns,jobs.PrimaryKey)],routines:[routine])
        ],original.DefaultCollation);
        var generated=RdbmsApi.CSharpDatabaseGenerator.CombineImportedSource(RdbmsApi.CSharpDatabaseGenerator.Generate(catalog,
            new RdbmsApi.ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub,binding.CompilationDiagnostic);
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(nameof(ImportedFunctionKeepsMultiColumnAssignmentsAndNestedBranches),isCollectible:true);
        var directory=Path.Combine(Path.GetTempPath(),"routine-assignment-"+Guid.NewGuid().ToString("N"));
        try{
            var assembly=global::Database.Verification.Tests.TranslatedViewImport.Compile(context,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var options=global::Seamless.Database.Transfer.GeneratedDatabaseLoader.Options(directory,generated.Tables,
                new Dictionary<string,global::Seamless.Database.DatabaseTableStorageOptions>(StringComparer.Ordinal));
            using var database=(global::Seamless.Database.DatabaseContainer)Activator.CreateInstance(type,[options])!;
            using(var rows=new global::Seamless.Database.SqlServer.SqlServerImportSource(connectionString,generated.Tables)){
                _=global::Seamless.Database.Transfer.GeneratedDatabaseLoader.Load(database,generated.Tables,rows);
            }
            var method=assembly.GetType(binding.DeclaringTypeName,true)!.GetMethod(binding.MethodName)!;
            await using var connection=new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            await connection.OpenAsync();
            const string comparison="""
                DECLARE @minimum int=-10,@maximum decimal(18,2);
                SET @maximum=99.995;
                SELECT @minimum=min_lvl,@maximum=max_lvl+0.125 FROM dbo.jobs WHERE job_id=@Id;
                IF @minimum>=10 BEGIN
                    SET @maximum=(SELECT MAX(j.max_lvl+1.125) FROM dbo.jobs AS j WHERE j.job_id=@Id
                        AND EXISTS (SELECT 1 FROM dbo.jobs AS other WHERE other.job_id=j.job_id));
                    IF @maximum>150 SET @maximum=@maximum-2;
                END;
                IF @Id=-2 SET @maximum=(SELECT MIN(j.max_lvl+0.125) FROM dbo.jobs AS j WHERE j.job_id<0);
                IF @Id=-3 SET @maximum=(SELECT MIN(CAST(NULL AS decimal(18,2))) FROM dbo.jobs AS j WHERE j.job_id>0);
                SELECT @maximum;
                """;
            await using var command=new Microsoft.Data.SqlClient.SqlCommand(comparison,connection);
            var parameter=command.Parameters.Add("@Id",System.Data.SqlDbType.SmallInt);
            var results=new List<(short? Id,object? Value)>();
            using(var reader=(IDisposable)CompiledFixtureCall.Invoke(type.GetMethod("BeginRead")!,database,[CancellationToken.None])!){
                var schemaReader=reader.GetType().GetProperty("dbo")!.GetValue(reader);
                foreach(short? id in new short?[]{null,-3,-2,-1,1,2,3,4,5,6,7,8,9,10,11,12,13,14}){
                    parameter.Value=(object?)id??DBNull.Value;
                    var expected=await command.ExecuteScalarAsync();
                    Assert.Equal(expected is DBNull?null:expected,method.Invoke(null,[schemaReader,id]));
                    results.Add((id,expected));
                }
            }
            var settings=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!){InitialCatalog="master",Pooling=false};
            await using var master=new Microsoft.Data.SqlClient.SqlConnection(settings.ConnectionString);
            await master.OpenAsync();
            var targetDirectory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
            var target="Seamless_DecimalAssignment_"+Guid.NewGuid().ToString("N");
            var file=Path.Combine(directory,"restore.sql");
            try{
                await global::Seamless.Database.SqlServer.SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,
                    global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(type),file);
                Assert.Contains(" decimal(18,2) = ",await File.ReadAllTextAsync(file),StringComparison.Ordinal);
                await global::Seamless.Tests.SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,targetDirectory,file,original.DefaultCollation);
                settings.InitialCatalog=target;
                await using var restored=new Microsoft.Data.SqlClient.SqlConnection(settings.ConnectionString);
                await restored.OpenAsync();
                await using var read=new Microsoft.Data.SqlClient.SqlCommand("SELECT dbo.ReadJobLevel(@Id);",restored);
                var argument=read.Parameters.Add("@Id",System.Data.SqlDbType.SmallInt);
                foreach(var (id,expected) in results){
                    argument.Value=(object?)id??DBNull.Value;
                    Assert.Equal(expected,await read.ExecuteScalarAsync());
                }
            }finally{
                await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,target,targetDirectory);
            }
        }finally{context.Unload();}
    }

    [global::Database.Verification.Tests.SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportedLeadingZerosMatchesSqlServer(){
        var connectionString=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!){InitialCatalog="AdventureWorks2016"}.ConnectionString;
        var catalog=await new global::Seamless.Database.SqlServer.SqlServerCatalogReader(connectionString).ReadForTransferAsync();
        var source=Assert.Single(catalog.Schemas.SelectMany(static schema=>schema.Routines),
            static routine=>routine.SchemaName=="dbo"&&routine.Name=="ufnLeadingZeros");
        Assert.NotNull(source.Implementation);
        var generated=RdbmsApi.CSharpDatabaseGenerator.Generate(catalog,
            new RdbmsApi.ViewImportOptions(new global::Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var binding=Assert.Single(generated.Routines,static routine=>routine.SourceSchemaName=="dbo"&&routine.SourceName=="ufnLeadingZeros");
        Assert.False(binding.IsStub);
        Assert.DoesNotContain(generated.Compatibility,static issue=>issue.Schema=="dbo"&&issue.Name=="ufnLeadingZeros"&&issue.Code=="ROUTINE_BODY");
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(nameof(ImportedLeadingZerosMatchesSqlServer),isCollectible:true);
        try{
            var assembly=global::Database.Verification.Tests.TranslatedViewImport.Compile(context,generated);
            var method=assembly.GetType(binding.DeclaringTypeName,true)!.GetMethod(binding.MethodName)!;
            await using var connection=new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command=new Microsoft.Data.SqlClient.SqlCommand("SELECT dbo.ufnLeadingZeros(@value);",connection);
            var parameter=command.Parameters.Add("@value",System.Data.SqlDbType.Int);
            foreach(int? value in new int?[]{null,0,7,-17,99_999_999,100_000_000,int.MinValue,int.MaxValue}){
                parameter.Value=(object?)value??DBNull.Value;
                var expected=await command.ExecuteScalarAsync();
                var actual=method.Invoke(null,[null,value]);
                Assert.Equal(expected is DBNull?null:expected,actual);
            }
        }finally{context.Unload();}
    }
}
