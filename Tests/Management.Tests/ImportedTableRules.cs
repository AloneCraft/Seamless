using System.Globalization;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>取り込みが作る既定値と検査の C# を、Manager で組み立てて SQL の INSERT で動かす。</summary>
public sealed class ImportedTableRules{
    private const string TextOrder="SQL_Latin1_General_CP1_CI_AS";

    [Fact]
    public void ImportedTableRulesCompileInManager(){
        // 検査・既定値の C# は、Manager が許す型だけで書く。
        DatabaseType Text(string collation)=>new(DatabaseTypeKind.String,true,40,SqlTypeName:"nvarchar",Collation:collation);
        var table=new TableCatalog("Items",[
            new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"Made",new(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime"),false,"(getdate())"),
            new(2,"Changed",new(DatabaseTypeKind.DateTime,true,Scale:7,SqlTypeName:"datetime2"),false,"(sysdatetime())"),
            new(3,"Born",new(DatabaseTypeKind.Date,true,SqlTypeName:"date"),false),
            new(4,"T",Text("SQL_Latin1_General_CP1_CI_AS"),false),
            new(5,"B",Text("Latin1_General_100_BIN2"),false),
            new(6,"Price",SqlServerTypeMapper.Map("smallmoney",true,4,10,4),false,"(0)")],
            new("PK_Items",[new("Id",false)]),checkConstraints:[
                new("CK_Made","([Made]<=getdate())",false),new("CK_Next","([Changed]<dateadd(day,(1),getdate()))",false),
                new("CK_Born","([Born]<=dateadd(year,(-18),getdate()))",false),new("CK_Today","([Born]<getdate())",false),
                new("CK_T","(upper([T])='IN' OR [T] IS NULL)",false),new("CK_B","(upper([B])='I' OR [B]='x')",false),
                new("CK_Like","([T] LIKE '[A-Z]')",false),new("CK_Price","([Price]>=(0.00))",false)]);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(new("ManagedRules",[new("dbo",[table])],"SQL_Latin1_General_CP1_CI_AS"),new ViewImportOptions(new SqlServerViewTranslator()));
        var file=Assert.Single(generated.Files);
        foreach(var check in table.CheckConstraints){Assert.Contains($" bool {check.Name}(",file.Content,StringComparison.Ordinal);}
        using var build=new RuntimeCompiler().Compile(new("managed-rules",[new(file.RelativePath,file.Content)],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(static item=>item.Message)));
        Assert.DoesNotContain(build.Result.Diagnostics,static item=>item.Code=="ManagementCodePolicy");
    }

    [Fact]
    public void ClocksOfOneSqlStatementShareItsTime(){
        ColumnCatalog Id()=>new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        ColumnCatalog Clock(int ordinal,string name,string type,string value)=>new(ordinal,name,new(DatabaseTypeKind.DateTime,false,Scale:type=="datetime2"?7:null,SqlTypeName:type),false,value);
        TableCatalog Table(string name,ColumnCatalog[] columns,params CheckConstraintCatalog[] checks)=>new(name,[Id(),..columns],new("PK_"+name,[new("Id",false)]),checkConstraints:checks);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(new("SharedClocks",[new("dbo",[
            // 2つの既定値の順序を確かめる検査。
            Table("Strict",[Clock(1,"Updated","datetime2","(sysdatetime())"),Clock(2,"Created","datetime2","(sysdatetime())")],new CheckConstraintCatalog("CK_Order","([Updated]>=[Created])",false)),
            Table("Plain",[Clock(1,"Updated","datetime2","(sysdatetime())"),Clock(2,"Created","datetime2","(sysdatetime())")]),
            // 片方の既定値は C# の規則にならず、元の定義のまま文の時刻で計算する。もう片方も文の時刻にそろえる。
            Table("Mixed",[Clock(1,"Updated","datetime2","(getdate())"),Clock(2,"Created","datetime","(getdate())")]),
            Table("Due",[Clock(1,"Due","datetime","(getdate())")],new CheckConstraintCatalog("CK_Due","([Due]>=getdate())",false)),
            // C# の名前にできない検査は、式から実行時に組み立てる。
            Table("Past",[Clock(1,"Made","datetime","(getdate())")],new CheckConstraintCatalog("CK_Past","([Made]<=getdate())",false),new CheckConstraintCatalog("CK Past","([Made]<=getdate())",false)),
            Table("DueNamed",[Clock(1,"Due","datetime","(getdate())")],new CheckConstraintCatalog("CK Due","([Due]>=getdate())",false)),
            // 書いた時刻と、もう1つの列の既定値を比べる検査。
            Table("Range",[new(1,"Finish",new(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime"),false),Clock(2,"Start","datetime","(getdate())")],new CheckConstraintCatalog("CK_Range","([Finish]>=[Start])",false)),
            Table("Single",[Clock(1,"ModifiedDate","datetime","(getdate())")])])],TextOrder),new ViewImportOptions(new SqlServerViewTranslator()));
        // 時計を読む所が1つだけなら、普通の C# のまま。
        Assert.Contains("ModifiedDate=>global::System.DateTime.Now;",Assert.Single(generated.Files).Content,StringComparison.Ordinal);
        Assert.Contains("Created=>global::Seamless.Database.SqlServer.Functions.DateAndTimeFunctions.GetDate(global::Seamless.Database.SqlServer.Functions.SqlSession.ForCurrentStatement());",
            generated.Files[0].Content,StringComparison.Ordinal);
        using var build=new RuntimeCompiler().Compile(new("shared-clocks",[..generated.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content))],[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Select(static item=>item.Message)));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            using var database=(DatabaseContainer)Activator.CreateInstance(assembly.GetType(generated.TypeFullName,true)!,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            var engine=new SqlExecutionEngine(new InProcessDatabaseAdapter(database));
            using var session=new SessionContext(1,"SharedClocks");
            var failures=new Dictionary<string,int>(StringComparer.Ordinal);
            void Run(string sql){
                try{engine.Execute(sql,session);}
                catch(Seamless.Database.Query.SqlQueryException error)when(error.Number==547){
                    var name=sql[..sql.IndexOf(" VALUES",StringComparison.Ordinal)];
                    failures[name]=failures.GetValueOrDefault(name)+1;
                }
            }
            for(var id=0;id<400;id++){
                Run($"INSERT dbo.Strict(Id) VALUES({id})");
                Run($"INSERT dbo.Due(Id) VALUES({id})");
                Run($"INSERT dbo.Due(Id,Due) VALUES({id+1000},getdate())");
                Run($"INSERT dbo.DueNamed(Id) VALUES({id})");
                Run($"INSERT dbo.DueNamed(Id,Due) VALUES({id+1000},getdate())");
                Run($"INSERT dbo.Past(Id) VALUES({id})");
                Run($"INSERT dbo.Past(Id,Made) VALUES({id+1000},getdate())");
                Run($"INSERT dbo.Range(Id,Finish) VALUES({id},getdate())");
            }
            Assert.True(failures.Count==0,string.Join("\n",failures.Select(static pair=>pair.Key+": "+pair.Value)));
            for(var id=0;id<6;id+=2){
                Run($"INSERT dbo.Plain(Id) VALUES({id}),({id+1})");
            }
            object? Scalar(string sql)=>engine.Execute(sql,session).Rows.Single()[0];
            Assert.Equal(6,Convert.ToInt32(Scalar("SELECT COUNT(*) FROM dbo.Plain WHERE Updated=Created"),CultureInfo.InvariantCulture));
            // 1つの INSERT で入れた2行も、同じ時刻になる。
            Assert.Equal(3,Convert.ToInt32(Scalar("SELECT COUNT(DISTINCT Updated) FROM dbo.Plain"),CultureInfo.InvariantCulture));
            var restored=PublishedSqlObjects.BindAuthoredTableRules(database.GetType(),SeamlessCatalogReader.Read(database.GetType()).Catalog,CancellationToken.None).Schemas.Single().Tables.ToDictionary(static table=>table.Name,StringComparer.Ordinal);
            foreach(var table in new[]{"Strict","Plain"}){Assert.All(restored[table].Columns.Skip(1),static column=>Assert.Equal("sysdatetime()",column.DefaultDefinition));}
            // Manager の取り込みは datetime の列を datetime2 として持つ。DateTime.Now は、その細かさの関数へ戻る。
            Assert.Equal("datetime2",restored["Single"].Columns[1].Type.SqlTypeName);
            Assert.Equal("sysdatetime()",restored["Single"].Columns[1].DefaultDefinition);
            Assert.Equal("getdate()",restored["Due"].Columns[1].DefaultDefinition);
            Assert.Contains("[Due]>=getdate()",Assert.Single(restored["Due"].CheckConstraints).Definition,StringComparison.Ordinal);
        }finally{context.Unload();}
    }
}
