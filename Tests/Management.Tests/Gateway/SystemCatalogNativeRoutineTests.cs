using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Bit=Seamless.Database.SqlServer.Types.Bit;

namespace Seamless.Database.Gateway.Tests{
    public sealed class SystemCatalogNativeRoutineTests{
        [Theory,Trait("Category","Unit")]
        [InlineData("20030701","",0)]
        [InlineData("20040701","-2",997)]
        public void DateRoutineUsesSqlServerTemporalFunctions(string date,string milliseconds,int expectedMillisecond){
            var conversion=$"CONVERT(datetime,'{date}',112)";
            var expression=conversion;
            if(milliseconds.Length!=0){expression=$"DATEADD(millisecond,{milliseconds},{conversion})";}
            var sql=$"CREATE FUNCTION [dbo].[AccountingDate]() RETURNS [datetime] AS BEGIN RETURN {expression}; END;";
            var type=new DatabaseType(DatabaseTypeKind.DateTime,true,SqlTypeName:"datetime");
            var routine=new RoutineCatalog("dbo","AccountingDate",RoutineKind.ScalarFunction,type,[],[],sql,false,0,1);
            var result=Compile(routine);
            var body=result.CSharpBody;
            Assert.Contains("SqlTemporal.ToDateTime",body,StringComparison.Ordinal);
            var method=CompileMethod("global::System.DateTime?",string.Empty,body);
            var actual=Assert.IsType<DateTime>(method.Invoke(null,null));
            Assert.Equal(expectedMillisecond,actual.Millisecond);
            if(milliseconds.Length==0){Assert.Equal(new DateTime(2003,7,1),actual);}
            else{Assert.Equal(new DateTime(2004,6,30,23,59,59,997),actual);}
        }

        [Fact,Trait("Category","Unit")]
        public void ScalarRoutineBindsMixedParametersAndPropagatesSqlNull(){
            const string sql="CREATE FUNCTION dbo.Combine(@name nvarchar(20),@number int,@multiplier smallint) RETURNS nvarchar(30) AS BEGIN RETURN @name + CONVERT(nvarchar(10),@number * @multiplier); END;";
            var text=new DatabaseType(DatabaseTypeKind.String,true,20,SqlTypeName:"nvarchar");
            var routine=new RoutineCatalog("dbo","Combine",RoutineKind.ScalarFunction,text with{MaximumLength=30},
                [new(1,"@name",text,false),new(2,"@number",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false),new(3,"@multiplier",new(DatabaseTypeKind.Int16,true,SqlTypeName:"smallint"),false)],[],sql,false,0,1);
            var implementation=Compile(routine);
            var method=CompileMethod("string?","string? name,int? number,short? multiplier",implementation.CSharpBody);
            Assert.Equal("項目12",method.Invoke(null,["項目",4,(short)3]));
            Assert.Null(method.Invoke(null,["項目",null,(short)3]));
            var unsupported=routine with{Definition=sql.Replace("@number * @multiplier","@other",StringComparison.Ordinal)};
            Assert.False(SqlServerRoutineCompiler.TryCompile(unsupported,out _,out var reason));
            Assert.Contains("@other",reason,StringComparison.Ordinal);
        }

        private static GeneratedRoutineImplementation Compile(RoutineCatalog routine){
            Assert.True(SqlServerRoutineCompiler.TryCompile(routine,out var implementation,out var reason),reason);
            Assert.NotNull(implementation);
            var catalog=new DatabaseCatalog("Demo",[new("dbo",[],routines:[routine with{Implementation=implementation}])]);
            Assert.False(Assert.Single(CSharpDatabaseGenerator.Generate(catalog).Routines).IsStub);
            return implementation;
        }

        private static global::System.Reflection.MethodInfo CompileMethod(string returnType,string parameters,string body){
            var paths=(string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
            var references=paths.Split(Path.PathSeparator).Select(path=>Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));
            var syntax=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText($"#nullable enable\npublic static class NativeFixture{{public static {returnType} Evaluate({parameters}){{{body}}}}}");
            var compilation=Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("NativeRoutineTest_"+Guid.NewGuid().ToString("N"),[syntax],references,
                new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using var library=new MemoryStream();
            var emit=compilation.Emit(library);
            Assert.True(emit.Success,string.Join(Environment.NewLine,emit.Diagnostics));
            return global::System.Reflection.Assembly.Load(library.ToArray()).GetType("NativeFixture")!.GetMethod("Evaluate")!;
        }

        [Fact,Trait("Category","Unit")]
        public void ScalarParameterNamesCanMatchReceiverOrCSharpKeyword(){
            const string sql="CREATE FUNCTION dbo.Combine(@q int,@class int) RETURNS int AS BEGIN RETURN @q+@class; END;";
            var number=new DatabaseType(DatabaseTypeKind.Int32,true,SqlTypeName:"int");
            var routine=new RoutineCatalog("dbo","Combine",RoutineKind.ScalarFunction,number,
                [new(1,"@q",number,false),new(2,"@class",number,false)],[],sql,false,0,1);
            var implementation=Compile(routine);
            var names=CSharpDatabaseGenerator.RoutineParameterNames(routine);
            Assert.NotEqual("q",names["@q"]);
            var signature=$"int? {names["@q"]},int? {names["@class"]}";
            Assert.Equal(6,CompileMethod("int?",signature,implementation.CSharpBody).Invoke(null,[2,4]));
        }

        [Fact,Trait("Category","Unit")]
        public void ScalarRoutineCanReturnNullBeforeEvaluatingTheExpression(){
            const string sql="CREATE FUNCTION dbo.NullAware(@value int) RETURNS int WITH RETURNS NULL ON NULL INPUT AS BEGIN RETURN ISNULL(@value,10); END;";
            var number=new DatabaseType(DatabaseTypeKind.Int32,true,SqlTypeName:"int");
            var routine=new RoutineCatalog("dbo","NullAware",RoutineKind.ScalarFunction,number,[new(1,"@value",number,false)],[],sql,false,0,1);
            var implementation=Compile(routine);
            var method=CompileMethod("int?","int? value",implementation.CSharpBody);
            Assert.Equal(5,method.Invoke(null,[5]));
            Assert.Null(method.Invoke(null,[null]));
        }

        [Fact,Trait("Category","Unit")]
        public void ScalarIfUsesElseForFalseAndUnknown(){
            const string sql="""
                CREATE FUNCTION dbo.Classify(@value int) RETURNS smallint AS BEGIN
                    DECLARE @result smallint;
                    IF @value > 10
                        SET @result = 1;
                    ELSE
                    BEGIN
                        SET @result = 2;
                    END;
                    RETURN @result;
                END;
                """;
            var input=new DatabaseType(DatabaseTypeKind.Int32,true,SqlTypeName:"int");
            var output=new DatabaseType(DatabaseTypeKind.Int16,true,SqlTypeName:"smallint");
            var routine=new RoutineCatalog("dbo","Classify",RoutineKind.ScalarFunction,output,[new(1,"@value",input,false)],[],sql,false,0,1);
            var method=CompileMethod("short?","int? value",Compile(routine).CSharpBody);
            Assert.Equal((short)1,method.Invoke(null,[11]));
            Assert.Equal((short)2,method.Invoke(null,[10]));
            Assert.Equal((short)2,method.Invoke(null,[null]));
        }

        [Fact,Trait("Category","Unit")]
        public void NativeBitCrossesTheSqlWireTypeBoundary(){
            const string sql="CREATE FUNCTION dbo.InvertFlag(@value bit) RETURNS bit AS BEGIN RETURN (1-CONVERT(int,@value)); END;";
            var bit=SqlServerTypeMapper.Map("bit",true,1,1,0);
            var routine=new RoutineCatalog("dbo","InvertFlag",RoutineKind.ScalarFunction,bit,[new(1,"@value",bit,false)],[],sql,false,0,1);
            var implementation=Compile(routine);
            var method=CompileMethod("global::Seamless.Database.SqlServer.Types.Bit?","global::Seamless.Database.SqlServer.Types.Bit? value",implementation.CSharpBody);
            Assert.Equal(Bit.Zero,method.Invoke(null,[Bit.One]));
            Assert.Null(method.Invoke(null,[null]));
            var binding=new GeneratedRoutineBinding("fixture","dbo","InvertFlag",RoutineKind.ScalarFunction,"BridgeFixture.Functions.Dbo","InvertFlag","fixture.cs",implementation.CSharpBody,false);
            var item=new ComparisonDatabase("fixture","BridgeFixture","fixture",true,new("fixture",[new("dbo",[],[],[routine with{Implementation=implementation}])]),[]){Routines=[binding]};
            using var database=new BridgeFixture.Database();
            var routines=ComparisonHost.ResolveRoutines(item,typeof(BridgeFixture.Database).Assembly,bindNativeScalar:true);
            var registry=new DatabaseRegistry();registry.Register("fixture",new EmptyAdapter(),routines:routines);
            var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(1,"fixture");
            var output=Assert.Single(engine.Execute("SELECT dbo.InvertFlag(1),dbo.InvertFlag(0),dbo.InvertFlag(NULL)",session).Rows);
            Assert.Equal(new object?[]{false,true,null},output);
        }

        [Fact,Trait("Category","Unit")]
        public void FullTextDiagnosticNamesTheSqlServerBuiltIns(){
            const string sql="CREATE PROCEDURE dbo.Search @query nvarchar(200) AS BEGIN SELECT * FROM FREETEXTTABLE(dbo.Documents,*,@query); SELECT * FROM CONTAINSTABLE(dbo.Documents,*,@query); END;";
            var routine=new RoutineCatalog("dbo","Search",RoutineKind.StoredProcedure,null,
                [new(1,"@query",new(DatabaseTypeKind.String,true,200,SqlTypeName:"nvarchar"),false)],[],sql,false,2,0);
            Assert.False(SqlServerRoutineCompiler.TryCompile(routine,out _,out var diagnostic));
            Assert.Contains("CONTAINSTABLE",diagnostic,StringComparison.Ordinal);
            Assert.Contains("FREETEXTTABLE",diagnostic,StringComparison.Ordinal);
        }

        [global::Seamless.Database.Gateway.Tests.SqlServerPrintFact,Trait("Category","SqlServer")]
        public async Task AdventureWorksDateRoutinesGenerateFromTheImportedCatalogAndMatchSqlServer(){
            var source=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(global::Seamless.Database.Gateway.Tests.SqlServerPrintFactAttribute.SourceConnection().ConnectionString){InitialCatalog="AdventureWorks2016"};
            var catalog=await new SqlServerCatalogReader(source.ConnectionString).ReadForTransferAsync();
            var schema=catalog.Schemas.Single(static schema=>schema.Name=="dbo");
            var start=schema.Routines.Single(static routine=>routine.Name=="ufnGetAccountingStartDate");
            var end=schema.Routines.Single(static routine=>routine.Name=="ufnGetAccountingEndDate");
            var generated=CSharpDatabaseGenerator.Generate(new("fixture",[new("dbo",[],routines:[start,end])],catalog.DefaultCollation));
            Assert.All(generated.Routines,static routine=>Assert.False(routine.IsStub));
            var startMethod=CompileMethod("global::System.DateTime?","",start.Implementation!.CSharpBody);
            var endMethod=CompileMethod("global::System.DateTime?","",end.Implementation!.CSharpBody);
            await using var connection=new Microsoft.Data.SqlClient.SqlConnection(source.ConnectionString);
            await connection.OpenAsync();
            await using var query=new Microsoft.Data.SqlClient.SqlCommand("SELECT [dbo].[ufnGetAccountingStartDate](),[dbo].[ufnGetAccountingEndDate]();",connection);
            await using var reader=await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(reader.GetDateTime(0),startMethod.Invoke(null,null));
            Assert.Equal(reader.GetDateTime(1),endMethod.Invoke(null,null));
        }

        [Fact,Trait("Category","Unit")]
        public void NativeScalarExecutesCompiledMethodAndPreservesNull(){
            var input=new DatabaseType(DatabaseTypeKind.Byte,true,SqlTypeName:"tinyint");
            var output=new DatabaseType(DatabaseTypeKind.String,true,10,SqlTypeName:"nvarchar");
            var routine=new RoutineCatalog("dbo","Lookup",RoutineKind.ScalarFunction,output,[new(1,"@code",input,false)],[],"not valid SQL",false,0,1){Implementation=new("body","hash","SqlServerScalarTinyintCaseNvarcharV1")};
            var binding=new GeneratedRoutineBinding("fixture","dbo","Lookup",RoutineKind.ScalarFunction,"BridgeFixture.Functions.Dbo","Lookup","fixture.cs","compiled source",false);
            var item=new ComparisonDatabase("fixture","BridgeFixture","fixture",true,new("fixture",[new("dbo",[],[],[routine])]),[]){Routines=[binding]};
            using var database=new BridgeFixture.Database();BridgeFixture.Functions.Dbo.Calls=0;
            var routines=ComparisonHost.ResolveRoutines(item,typeof(BridgeFixture.Database).Assembly,bindNativeScalar:true);
            var registry=new DatabaseRegistry();registry.Register("fixture",new EmptyAdapter(),routines:routines);
            var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(1,"fixture");
            var values=Assert.Single(engine.Execute("SELECT dbo.Lookup(1),dbo.Lookup(NULL)",session).Rows);
            Assert.Equal("one",values[0]);Assert.Equal("other",values[1]);Assert.Equal(2,BridgeFixture.Functions.Dbo.Calls);
            var failure=Assert.Throws<SqlQueryException>(()=>engine.Execute("SELECT dbo.Lookup(256)",session).Rows.ToArray());Assert.Equal(8115,failure.Number);Assert.Equal(2,BridgeFixture.Functions.Dbo.Calls);
            using var cancel=new CancellationTokenSource();cancel.Cancel();session.CancellationToken=cancel.Token;
            Assert.ThrowsAny<OperationCanceledException>(()=>engine.Execute("SELECT dbo.Lookup(1)",session).Rows.ToArray());Assert.Equal(2,BridgeFixture.Functions.Dbo.Calls);
            var unbound=ComparisonHost.ResolveRoutines(item,typeof(BridgeFixture.Database).Assembly);
            var another=new DatabaseRegistry();another.Register("fixture",new EmptyAdapter(),routines:unbound);
            Assert.Throws<SqlQueryException>(()=>another.FindRoutine(new("fixture","dbo","Lookup")));
        }
        private sealed class EmptyAdapter:IDatabaseAdapter{
            public string DatabaseName=>"fixture";public IReadOnlyList<TableMetadata>GetTables()=>[];public TableMetadata? FindTable(string name)=>null;
            public QueryResult ExecuteSelect(string tableName,IReadOnlyList<string>? columns,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
            public int ExecuteInsert(string tableName,IReadOnlyDictionary<string,object?>values,SessionContext session)=>throw new NotSupportedException();
            public int ExecuteUpdate(string tableName,IReadOnlyDictionary<string,object?>values,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
            public int ExecuteDelete(string tableName,Func<object,bool>? predicate,SessionContext session)=>throw new NotSupportedException();
            public void BeginTransaction(SessionContext session)=>throw new NotSupportedException();public void CommitTransaction(SessionContext session)=>throw new NotSupportedException();public void RollbackTransaction(SessionContext session)=>throw new NotSupportedException();
        }
    }
}
namespace BridgeFixture{
    public sealed class Database:DatabaseContainer;
}
// 生成されるスキーマの IReader の代わり。
namespace BridgeFixture.Dbo{public interface IReader;}
namespace BridgeFixture.Functions{
    public static class Dbo{
        public static int Calls;
        extension(BridgeFixture.Dbo.IReader q){
            public string Lookup(byte? code){Calls++;return code switch{1=>"one",_=>"other"};}
            public Bit? InvertFlag(Bit? value){if(value is not{} bit){return null;}return ~bit;}
        }
    }
}
