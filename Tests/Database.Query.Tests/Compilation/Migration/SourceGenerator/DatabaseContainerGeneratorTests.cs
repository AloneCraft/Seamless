using Microsoft.CodeAnalysis;

namespace Test.SourceGenerator;

[Collection(global::Seamless.Tests.SqlServerTestStorage.CollectionName)]
public sealed class DatabaseContainerGeneratorTests {

    [Theory,Trait("Category","Unit")]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public void DeclaredTriggersDispatchInTheTransactionAndKeepOneGroupedRegistration(bool explicitTransaction,bool disabled){
        const string source="""
            using Seamless.Database;
            namespace Sample;
            internal static partial class DatabaseGenerator;
            public readonly record struct Item(int Id,int Value);
            public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options){
                public Table<int,Item> Items=>this.Table<int,Item>(static row=>row.Id)
                    .After(TriggerEvent.Insert|TriggerEvent.Update,OrderTriggers.Audit)
                    .AfterUpdate(this.Updated);
                public Table<int,Item> Other=>this.Table<int,Item>(static row=>row.Id);
                public Table<int,int> Numbers=>this.Table<int,int>(static row=>row).AfterDelete(this.Deleted);
                public int GroupedCalls{get;set;}
                public int Sum{get;set;}
                private int UpdatedCalls;
                private int DeletedCalls;
                private void Updated(RowChanges<Item> changes){
                    if(changes.Deleted.Count!=2||changes.Inserted.Count!=2){throw new global::System.InvalidOperationException();}
                    this.CheckUpdateLifetime(changes);
                    this.UpdatedCalls++;
                }
                private global::System.Collections.Generic.IReadOnlyList<Item>? priorRows;
                private global::System.Collections.Generic.IEnumerator<Item>? priorIterator;
                internal void CheckUpdateLifetime(RowChanges<Item> changes){
                    if(this.priorRows is not null){this.CheckExpired();}
                    for(var pass=0;pass<2;pass++){
                        var count=0;
                        foreach(var row in changes.Inserted){count++;}
                        if(count!=2){throw new global::System.InvalidOperationException("Transition rows cannot be enumerated twice.");}
                    }
                    this.priorRows=changes.Inserted;
                    this.priorIterator=changes.Deleted.GetEnumerator();
                    if(!this.priorIterator.MoveNext()){throw new global::System.InvalidOperationException("Missing old row.");}
                }
                private void CheckExpired(){
                    Expired(()=>{_=this.priorRows!.Count;});
                    Expired(()=>{_=this.priorRows![0];});
                    Expired(()=>{_=this.priorIterator!.Current;});
                    Expired(()=>{this.priorIterator!.MoveNext();});
                    this.priorIterator!.Dispose();
                    static void Expired(global::System.Action read){
                        try{read();}
                        catch(global::System.ObjectDisposedException){return;}
                        throw new global::System.InvalidOperationException("An ended trigger can still read its transition rows.");
                    }
                }
                private void Deleted(RowChanges<int> changes){
                    if(changes.Inserted.Count!=0||changes.Deleted.Count!=0){throw new global::System.InvalidOperationException();}
                    this.DeletedCalls++;
                }
                public static bool Run(bool explicitTransaction,bool disabled){
                    using var db=new Catalog(DatabaseContainerOptions.InMemory with{
                        RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                        IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
                    });
                    void Write(){
                        _=db.Items;
                        _=db.Items;
                        db.Items.InsertRange([new(1,2),new(2,3)]);
                        db.Items.UpdateRange([1,2],static row=>row with{Value=row.Value+10});
                        db.CheckExpired();
                        db.Other.Insert(new(1,5));
                        db.Numbers.Delete(999);
                        if(disabled){return;}
                        try{
                            db.Items.Insert(new(3,-1));
                            throw new global::System.Exception("The trigger did not cancel the insert.");
                        }catch(global::System.InvalidOperationException error) when(error.Message=="reject"){}
                    }
                    if(explicitTransaction){using var transaction=((DatabaseContainer)db).BeginTransaction();Write();transaction.Commit();}
                    else{Write();}
                    return db.GroupedCalls==(disabled?0:2)&&db.Sum==(disabled?0:30)&&db.UpdatedCalls==1&&db.DeletedCalls==1&&!db.Items.ContainsKey(3);
                }
            }
            internal static class OrderTriggers{
                internal static void Audit(Catalog db,RowChanges<Item> changes){
                    foreach(var row in changes.Inserted){
                        if(row.Value<0){throw new global::System.InvalidOperationException("reject");}
                        if(!db.Items.Contains(row)){throw new global::System.Exception("The changed row is not visible.");}
                        db.Sum+=row.Value;
                    }
                    if(changes.Deleted.Count>0){db.CheckUpdateLifetime(changes);}
                    db.GroupedCalls++;
                }
            }
            """;
        var compilation=Compile(disabled?source.Replace("OrderTriggers.Audit)","OrderTriggers.Audit,enabled:false)",StringComparison.Ordinal):source);
        var key="Seamless.TableRule.Sample.Catalog";
        var descriptions=compilation.Assembly.GetAttributes()
            .Where(attribute=>attribute.ConstructorArguments is [{Value:string name},_]&&name==key)
            .Select(static attribute=>attribute.ConstructorArguments[1].Value as string).ToArray();
        Assert.Equal(3,descriptions.Length);
        Assert.Contains("Items.Audit (AFTER INSERT, UPDATE)",descriptions);
        using var dll=new MemoryStream();
        var emitted=compilation.Emit(dll);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        dll.Position=0;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext("declared-table-triggers",isCollectible:true);
        try{
            var catalog=context.LoadFromStream(dll).GetType("Sample.Catalog",throwOnError:true)!;
            Assert.True(Assert.IsType<bool>(catalog.GetMethod("Run")!.Invoke(null,[explicitTransaction,disabled])));
        }finally{context.Unload();}

        var outside=Run(source.Replace("_=db.Items;","_=db.Items.AfterUpdate(db.Updated);",StringComparison.Ordinal));
        Assert.Contains(outside.Diagnostics,static diagnostic=>diagnostic.Id=="SDB006");
        var invalidEvents=Run(source.Replace("TriggerEvent.Insert|TriggerEvent.Update","(TriggerEvent)8",StringComparison.Ordinal));
        Assert.Contains(invalidEvents.Diagnostics,static diagnostic=>diagnostic.Id=="SDB006");
        var invalidEnabled=Run(source.Replace("OrderTriggers.Audit)","OrderTriggers.Audit,enabled:this.Sum==0)",StringComparison.Ordinal));
        Assert.Contains(invalidEnabled.Diagnostics,static diagnostic=>diagnostic.Id=="SDB006");
    }

    private const string GroupedTriggerSource="""
            using Seamless.Database;
            namespace Sample;
            internal static partial class DatabaseGenerator;
            public readonly record struct Item(int Id,int Score);
            public readonly record struct Audit(int Id,int Score);
            public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options){
                public Table<int,Item> Items=>this.Table<int,Item>(static row=>row.Id)
                    .After(TriggerEvent.Insert|TriggerEvent.Update,OrderTriggers.WriteAudit);
                public Table<int,Audit> Audits=>this.Table<int,Audit>(static row=>row.Id);
            }
            internal static class OrderTriggers{
                internal static void WriteAudit(Catalog db,RowChanges<Item> changes){
                    foreach(var row in changes.Inserted){
                        db.Audits.Insert(new(row.Id,row.Score));
                    }
                }
            }
            """;

    private static string GroupedTriggerText(bool disabled)=>disabled
        ?GroupedTriggerSource.Replace("OrderTriggers.WriteAudit)","OrderTriggers.WriteAudit,enabled:false)",StringComparison.Ordinal)
        :GroupedTriggerSource;

    [Theory,Trait("Category","Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public void GroupedDeclaredTriggerProducesOneSqlServerTrigger(bool disabled){
        var text=GroupedTriggerText(disabled);
        var snapshot=global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create("fixture-v1",[new("Database.cs",text)]);
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,"Sample.Catalog");
        var errors=analysis.Diagnostics.Where(static issue=>issue.Severity==global::Seamless.Database.Rdbms.NativeDiagnosticSeverity.CompilationError).ToArray();
        Assert.True(errors.Length==0,string.Join(global::System.Environment.NewLine,errors.Select(static issue=>issue.Message)));
        var rule=Assert.Single(analysis.TableRules);
        Assert.Equal("WriteAudit",rule.Name);
        Assert.Equal(disabled,rule.IsDisabled);
        Assert.NotNull(rule.Trigger);
        var ddl=rule.Trigger.ToSql("dbo","Items","WriteAudit",false);
        var parsed=global::Seamless.Database.SqlServer.SqlServerTriggerProgram.Parse("dbo","Items","WriteAudit",false,ddl);
        Assert.NotNull(parsed);
        Assert.Equal(new[]{global::Microsoft.SqlServer.TransactSql.ScriptDom.TriggerActionType.Insert,global::Microsoft.SqlServer.TransactSql.ScriptDom.TriggerActionType.Update},
            parsed.Events.OrderBy(static action=>action.ToString(),StringComparer.Ordinal));
        Assert.Contains("INSERT INTO [dbo].[Audits]",ddl,StringComparison.OrdinalIgnoreCase);

        var published=new global::Seamless.Database.Compilation.PublishedSqlObjects([new("Database.cs",text)],[]);
        using var dll=new MemoryStream();
        var emitted=Compile(text).Emit(dll,manifestResources:[published.AsResource()]);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        dll.Position=0;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext("declared-trigger-export",isCollectible:true);
        try{
            var container=context.LoadFromStream(dll).GetType("Sample.Catalog",throwOnError:true)!;
            var catalog=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(container).Catalog;
            var bound=global::Seamless.Database.Compilation.PublishedSqlObjects.BindAuthoredTableRules(container,catalog,default);
            var statements=global::Seamless.Database.SqlServer.SqlServerSchemaScript.Create(bound).Triggers;
            Assert.Single(statements,statement=>statement.StartsWith("CREATE TRIGGER",StringComparison.OrdinalIgnoreCase));
            Assert.Equal(disabled,statements.Contains("DISABLE TRIGGER [dbo].[WriteAudit] ON [dbo].[Items];"));
        }finally{context.Unload();}
    }

    /// <summary>書き出しは、公開した C# を組み立て直して表の決まりを読む。利用者の問い合わせに差し替えのコードが付いていても読める。</summary>
    [Fact,Trait("Category","Unit")]
    public void TableRulesAreReadNextToInterceptedQueries(){
        var text="using System.Linq;\n"+GroupedTriggerSource+"""

            [Seamless.FLinq.LinqIntercept(true)]
            public sealed class Queries(Catalog database){
                public int High()=>database.Items.Where(item=>item.Score>1).Count();
            }
            """;
        var snapshot=global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create("fixture-v1",[new("Database.cs",text)]);
        var compiled=global::Seamless.Database.Compilation.NativeDatabaseCompiler.BuildCompilation(snapshot,default,out _);
        Assert.Contains(compiled.SyntaxTrees,static tree=>tree.ToString().Contains("namespace Intercept",StringComparison.Ordinal));
        var analysis=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Analyze(snapshot,"Sample.Catalog");
        Assert.DoesNotContain(analysis.Diagnostics,static issue=>issue.Severity==global::Seamless.Database.Rdbms.NativeDiagnosticSeverity.CompilationError);
        Assert.Single(analysis.TableRules);
    }

    [global::Database.Verification.Tests.SqlServerFact,Trait("Category","Integration")]
    public async Task GroupedDeclaredTriggerRoundTripsThroughSqlServer(){
        var settings=new global::Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog="master",Pooling=false
        };
        await using var master=new global::Microsoft.Data.SqlClient.SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        foreach(var disabled in new[]{false,true}){
            var name="Seamless_GroupedTrigger_"+Guid.NewGuid().ToString("N");
            var context=new global::System.Runtime.Loader.AssemblyLoadContext(name,isCollectible:true);
            try{
                var source=GroupedTriggerText(disabled);
                var published=new global::Seamless.Database.Compilation.PublishedSqlObjects([new("Database.cs",source)],[]);
                using var image=new MemoryStream();
                var emit=Compile(source).Emit(image,manifestResources:[published.AsResource()]);
                Assert.True(emit.Success,string.Join(Environment.NewLine,emit.Diagnostics));
                image.Position=0;
                var type=context.LoadFromStream(image).GetType("Sample.Catalog",throwOnError:true)!;
                using var database=(global::Seamless.Database.DatabaseContainer)Activator.CreateInstance(type,[
                    global::Seamless.Database.DatabaseContainerOptions.InMemory with{
                        RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
                        IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
                    }])!;
                var catalog=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(type);
                var exported=await global::Seamless.Database.SqlServer.SqlServerDatabaseExporter.ExportAsync(database,catalog,
                    new(settings.ConnectionString,name){DataDirectory=directory});
                Assert.Empty(exported.Issues);
                await global::Seamless.Tests.SqlServerTestStorage.VerifyFilesAsync(master,name,directory);
                var target=new global::Microsoft.Data.SqlClient.SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=name};
                await using(var sql=new global::Microsoft.Data.SqlClient.SqlConnection(target.ConnectionString)){
                    await sql.OpenAsync();
                    Assert.Equal(disabled?0:2,await AuditCount(sql,"INSERT dbo.Items VALUES(1,10),(2,20);"));
                    Assert.Equal(disabled?0:2,await AuditCount(sql,"DELETE dbo.Audits; UPDATE dbo.Items SET Score=Score+1;"));
                    await using var verify=new global::Microsoft.Data.SqlClient.SqlCommand("""
                        SELECT CONVERT(int,is_disabled) FROM sys.triggers
                        WHERE parent_id=OBJECT_ID(N'dbo.Items') AND name=N'WriteAudit'
                        """,sql);
                    Assert.Equal(disabled?1:0,await verify.ExecuteScalarAsync());
                }
                var imported=await new global::Seamless.Database.SqlServer.SqlServerCatalogReader(target.ConnectionString).ReadForTransferAsync();
                Verify(imported);
                var regenerated=global::Seamless.Database.Rdbms.CSharpDatabaseGenerator.Generate(imported,true,true,false,true);
                var compilation=GeneratorTestHelpers.CreateCompilation(regenerated.Files.Select(file=>(file.RelativePath,file.Content)).ToArray())
                    .WithAssemblyName(name+"_Import");
                GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
                Assert.DoesNotContain(diagnostics,static item=>item.Severity==DiagnosticSeverity.Error);
                using var recompiled=new MemoryStream();
                var importedSources=new global::Seamless.Database.Compilation.PublishedSqlObjects(
                    regenerated.Files.Select(file=>new global::Seamless.Database.Compilation.NativeSourceFile(file.RelativePath,file.Content)).ToArray(),[]);
                var result=output.Emit(recompiled,manifestResources:[importedSources.AsResource()]);
                Assert.True(result.Success,string.Join(Environment.NewLine,result.Diagnostics));
                recompiled.Position=0;
                var importedType=context.LoadFromStream(recompiled).GetType(regenerated.TypeFullName,throwOnError:true)!;
                Verify(global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(importedType).Catalog);
            }finally{
                context.Unload();
                await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,name,directory);
            }

            void Verify(global::Seamless.Database.Rdbms.DatabaseCatalog catalog){
                var table=catalog.Schemas.Single(schema=>schema.Name=="dbo").Tables.Single(table=>table.Name=="Items");
                var trigger=Assert.Single(table.Triggers);
                Assert.Equal("WriteAudit",trigger.Name);
                Assert.Equal(disabled,trigger.IsDisabled);
                Assert.NotNull(trigger.Program);
                var events=trigger.Program.Events.OrderBy(static item=>item.ToString(),StringComparer.Ordinal);
                Assert.Equal(new[]{global::Microsoft.SqlServer.TransactSql.ScriptDom.TriggerActionType.Insert,
                    global::Microsoft.SqlServer.TransactSql.ScriptDom.TriggerActionType.Update},events);
            }
        }

        static async Task<object?> AuditCount(global::Microsoft.Data.SqlClient.SqlConnection sql,string statement){
            await using var command=new global::Microsoft.Data.SqlClient.SqlCommand(statement+" SELECT COUNT(*) FROM dbo.Audits;",sql);
            return await command.ExecuteScalarAsync();
        }
    }

    [Fact,Trait("Category","Unit")]
    public void TableRulesDistinguishOmittedValuesAndDispatchEveryBatchTriggerOnce(){
        const string source="""
            #nullable enable
            namespace Sample {
                using Sample.TableRules;
                internal static partial class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                    private Catalog(global::Seamless.Database.DatabaseContainerOptions options):base(options){}
                    public global::Seamless.Database.Table<int,Rows.Employee> Employees=>this.Table<int,Rows.Employee>(static row=>row.Id);
                    public global::Seamless.Database.Table<int,Rows.Audit> Audits=>this.Table<int,Rows.Audit>(static row=>row.Id);
                    private global::System.Collections.Generic.IReadOnlyList<Rows.Employee>? previousInsert;
                    internal void ObserveAfterInsert(global::Seamless.Database.RowChanges<Rows.Employee> changes){
                        if(this.previousInsert is{} previous){
                            try{
                                _=previous.Count;
                                throw new global::System.InvalidOperationException("A previous table rule can still read the transition rows.");
                            }catch(global::System.ObjectDisposedException){}
                        }
                        this.previousInsert=changes.Inserted;
                    }
                    public int FirstCount{get;set;}
                    public int SecondCount{get;set;}
                    public int AuditCount{get;set;}
                    public int FirstBatchSize{get;set;}
                    public int SecondBatchSize{get;set;}
                    public static int ScoreDefaultCalls{get;private set;}
                    public static int ReadScoreDefault(){
                        ScoreDefaultCalls++;
                        return 5;
                    }
                    public static bool Run(){
                        using var db=new Catalog(global::Seamless.Database.DatabaseContainerOptions.InMemory with{
                            RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
                            IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
                        });
                        db.Employees.Insert(Id:1);
                        db.Employees.Insert(Id:2,Score:null,Level:0,Label:null);
                        if(ScoreDefaultCalls!=1){return false;}
                        foreach(var row in db.Employees){
                            if(row.Id==1&&(row.Score!=5||row.Level!=3||row.Label!="generated")){return false;}
                            if(row.Id==2&&(row.Score is not null||row.Level!=0||row.Label is not null)){return false;}
                        }
                        if(db.Employees.Count!=2||db.FirstCount!=2||db.SecondCount!=2){return false;}
                        try{db.Employees.Insert(new Rows.Employee(0,null,0));return false;}
                        catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="ValidId"){}
                        try{db.Employees.Insert(new Rows.Employee(3,null,-1));return false;}
                        catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="ValidLevel"){}
                        try{db.Employees.Update(2,row=>row with{Id=20,Level=-1});return false;}
                        catch(global::Seamless.Database.TableCheckException error)when(error.ConstraintName=="ValidLevel"){}
                        if(!db.Employees.ContainsKey(2)||db.Employees.ContainsKey(20)){return false;}
                        db.Employees.Update(2,row=>row with{Id=20});
                        if(db.Employees.ContainsKey(2)||!db.Employees.ContainsKey(20)){return false;}
                        db.Audits.Insert(new Rows.Audit(1));
                        db.Audits.Update(1,row=>row with{Id=2});
                        if(db.AuditCount!=1||db.Audits.ContainsKey(1)||!db.Audits.ContainsKey(2)){return false;}
                        if(db.FirstCount!=2||db.SecondCount!=2){return false;}
                        return db.Employees.InsertRange([new(3,null,0),new(4,null,5)])==2
                            &&db.FirstCount==3&&db.SecondCount==3&&db.FirstBatchSize==2&&db.SecondBatchSize==2;
                    }
                }
            }
            namespace Sample.Rows {
                public readonly record struct Audit(int Id);
                public readonly record struct Employee {
                    public Employee(int id,int? score,int level,string? label=null){
                        this.Id=id;this.Score=score;this.Level=level;this.Label=label;
                    }
                    public int Id{get;init;}
                    public int? Score{get;init;}
                    public int Level{get;init;}
                    public string? Label{get;init;}
                }
            }
            namespace Sample.TableRules {
                internal static partial class Audit {
                    private static class AfterInsert {
                        public static void Count(Catalog db,global::Seamless.Database.RowChanges<Rows.Audit> changes)=>db.AuditCount+=changes.Inserted.Count;
                    }
                }
                internal static partial class Employee {
                    private static class Default {
                        public static int Score=>Catalog.ReadScoreDefault();
                        public static int Level=>3;
                        public static string Label=>"generated";
                    }
                    private static class Check {
                        public static bool ValidId(Rows.Employee row)=>row.Id>0&&(row.Id!=1||row.Score==5);
                        public static bool ValidLevel(Rows.Employee row)=>row.Level>=0;
                    }
                    private static class AfterInsert {
                        public static void First(Catalog db,global::Seamless.Database.RowChanges<Rows.Employee> changes){
                            foreach(var row in changes.Inserted){
                                if(!db.Employees.Contains(row)){throw new global::System.InvalidOperationException("The inserted row is not visible to the trigger.");}
                                if(row.Id==1&&row.Score!=5){throw new global::System.InvalidOperationException("The trigger must receive the defaulted row.");}
                            }
                            db.ObserveAfterInsert(changes);
                            db.FirstCount++;
                            db.FirstBatchSize=changes.Inserted.Count;
                        }
                        public static void Second(Catalog db,global::Seamless.Database.RowChanges<Rows.Employee> changes){
                            db.ObserveAfterInsert(changes);
                            db.SecondCount++;
                            db.SecondBatchSize=changes.Inserted.Count;
                        }
                    }
                }
            }
            """;
        var generation=Run(source);
        Assert.All(new[]{"Score","Level","Label","ValidId","ValidLevel","First","Second"},name=>{
            var binding=Assert.Single(generation.Diagnostics,diagnostic=>diagnostic.Id=="SDB007"
                &&source.Substring(diagnostic.Location.SourceSpan.Start,diagnostic.Location.SourceSpan.Length)==name);
            Assert.Equal(DiagnosticSeverity.Hidden,binding.Severity);
            Assert.Equal("Employees",binding.Properties["Table"]);
            Assert.Equal("P:Sample.Catalog.Employees",binding.Properties["TableSymbolId"]);
            Assert.Equal("T:Sample.Rows.Employee",binding.Properties["RowSymbolId"]);
            var isDefault=binding.Properties["Group"]=="Default";
            Assert.Equal(isDefault?"P:Sample.Rows.Employee."+name:null,binding.Properties["ColumnSymbolId"]);
            Assert.Equal(isDefault?2:1,binding.AdditionalLocations.Count);
            Assert.StartsWith("接続済み · Catalog.Employees",binding.GetMessage(),StringComparison.Ordinal);
            var generated=Assert.Single(generation.GeneratedSources,document=>document.HintName==binding.Properties["GeneratedHintName"]);
            var start=int.Parse(binding.Properties["GeneratedCallStart"]!,global::System.Globalization.CultureInfo.InvariantCulture);
            var length=int.Parse(binding.Properties["GeneratedCallLength"]!,global::System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(binding.Properties["Group"]+"."+name,generated.SourceText.ToString(new(start,length)));
        });
        var broken=Run(source.Replace("int Score=>","int Scorre=>",StringComparison.Ordinal));
        Assert.Contains(broken.Diagnostics,static diagnostic=>diagnostic.Id=="SDB006"&&diagnostic.GetMessage().Contains("Scorre",StringComparison.Ordinal));
        Assert.DoesNotContain(broken.Diagnostics,static diagnostic=>diagnostic.Id=="SDB007"&&diagnostic.Properties["Column"]=="Score");
        var compilation=Compile(source);
        using var dll=new MemoryStream();
        var emitted=compilation.Emit(dll);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        dll.Position=0;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext("table-rules-default-values",isCollectible:true);
        try{
            var catalog=context.LoadFromStream(dll).GetType("Sample.Catalog",throwOnError:true)!;
            Assert.True(Assert.IsType<bool>(catalog.GetMethod("Run")!.Invoke(null,null)));
            var error=Assert.Throws<InvalidDataException>(()=>global::Seamless.Database.Compilation.PublishedSqlObjects.BindAuthoredTableRules(
                catalog,new("Catalog",[]),default));
            foreach(var rule in new[]{"Score (DEFAULT)","Level (DEFAULT)","Label (DEFAULT)","ValidId (CHECK)","ValidLevel (CHECK)","First (AFTER INSERT)","Second (AFTER INSERT)"}){
                Assert.Contains("Catalog.Employees."+rule,error.Message,StringComparison.Ordinal);
            }
        }finally{
            context.Unload();
        }
    }

    [Theory,Trait("Category","Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public void TableRuleDiagnosticsUseDeclaredRowAndReportAtTheRule(bool sharedRow){
        var secondTable=sharedRow?"public partial global::Seamless.Database.Table<int,Tables.Employee> Contractors{get;}":"";
        var source="""
            namespace Sample {
                internal static partial class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                    public partial global::Seamless.Database.Table<int,Tables.Employee> Employees{get;}
            """+secondTable+"""
                }
            }
            namespace Sample.Tables {
                public readonly record struct Employee(int Id,int JobLevel,string? Name);
            }
            namespace Sample.TableRules {
                internal static partial class Employee {
                    private static class Default {
                        public static int JobLevell=>10;
                        public static string Name=>"Default";
                    }
                    private static class Check {
                        private const int Minimum=1;
                        private static readonly int Invalid=0;
                        public static bool Valid(Tables.Employee row)=>row.JobLevel>=Minimum;
                    }
                    private static class AfterInsert {
                        public static void Audit(Catalog db,global::Seamless.Database.RowChanges<Tables.Employee> changes){}
                    }
                }
            }
            """;
        var diagnostics=Run(source).Diagnostics.Where(static diagnostic=>diagnostic.Id=="SDB006").ToArray();
        if(sharedRow){
            var diagnostic=Assert.Single(diagnostics);
            Assert.Contains("Catalog.Employees",diagnostic.GetMessage(),StringComparison.Ordinal);
            Assert.Contains("Catalog.Contractors",diagnostic.GetMessage(),StringComparison.Ordinal);
        }else{
            Assert.Equal(2,diagnostics.Length);
            Assert.Contains(diagnostics,diagnostic=>diagnostic.GetMessage().Contains("Employees に列 JobLevell がありません",StringComparison.Ordinal)
                &&source.Substring(diagnostic.Location.SourceSpan.Start,diagnostic.Location.SourceSpan.Length)=="JobLevell");
            Assert.Contains(diagnostics,static diagnostic=>diagnostic.GetMessage().Contains("Check.Invalid",StringComparison.Ordinal));
        }
    }

    [Fact,Trait("Category","Unit")]
    public void MarkerControlsGeneration() {
        {
            //マーカーと同じ名前空間にあるDatabaseContainerを生成対象にする
            const string source = """
                namespace Sample;
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                    public global::Seamless.Database.Table<int> Items=>this.Table<int>();
                }
                """;
            var result=Run(source);
            Assert.Contains(result.GeneratedSources,static generated=>generated.HintName.Contains("Sample.Catalog.Container.g.cs",StringComparison.Ordinal));
        }
        {
            //マーカーがない名前空間には何も生成しない
            const string source = """
                namespace Sample;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                    public global::Seamless.Database.Table<int> Items=>this.Table<int>();
                }
                """;
            var result=Run(source);
            Assert.Empty(result.GeneratedSources);
            Assert.Empty(result.Diagnostics);
        }
        {
            //マーカーの子名前空間にあるDatabaseContainerは生成対象にしない
            const string source = """
                namespace Sample {
                    internal static class DatabaseGenerator;
                }
                namespace Sample.Child {
                    public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                        public global::Seamless.Database.Table<int> Items=>this.Table<int>();
                    }
                }
                """;
            var result=Run(source);
            Assert.DoesNotContain(result.GeneratedSources,static generated=>generated.HintName.Contains("Catalog.Container.g.cs",StringComparison.Ordinal));
        }
    }

    [Fact,Trait("Category","Unit")]
    public void DatabaseObjectsGeneratedAsSystemTable() {
        // ビュー・関数は、生成される入口(Catalog.IReader)への拡張メンバーとして書く。ビューはプロパティ、関数はメソッド。
        const string source = """
            namespace Sample{
            internal static partial class DatabaseGenerator;
            public sealed partial class Catalog(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options) {
                public global::Seamless.Database.Table<int> Items=>this.Table<int>();
                public global::Seamless.Database.StoredProcedure<int> Rebuild()=>this.StoredProcedure(static()=>0);
                public int Count()=>0;
            }
            public static class CatalogQueries{
                extension(Catalog.IReader q){
                    public global::Seamless.Collections.ISet<Views.Names> Names=>throw new global::System.NotImplementedException();
                    public global::Seamless.Collections.ISet<int> Find(int minimum)=>global::Seamless.Linq.Set.Of(minimum);
                    public int Total()=>0;
                    public int Helper=>0;
                }
            }
            }
            namespace Sample.Views{
            public readonly record struct Names(string Name);
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        var driver=GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        var result=driver.GetRunResult().Results[0];
        var generated=Assert.Single(result.GeneratedSources,static generated=>generated.HintName.Contains("Catalog.Container.g.cs",StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("SystemTable",generated,StringComparison.Ordinal);
        Assert.Contains("DatabaseObjectKind.Table",generated,StringComparison.Ordinal);
        Assert.Contains("""new(new("Names"),global::Seamless.Database.System.DatabaseObjectKind.View,typeof(global::Sample.Views.Names))""",generated,StringComparison.Ordinal);
        Assert.Contains("""new(new("Find"),global::Seamless.Database.System.DatabaseObjectKind.TableFunction,typeof(int))""",generated,StringComparison.Ordinal);
        Assert.Contains("""new(new("Total"),global::Seamless.Database.System.DatabaseObjectKind.ScalarFunction,typeof(int))""",generated,StringComparison.Ordinal);
        Assert.Contains("DatabaseObjectKind.StoredProcedure",generated,StringComparison.Ordinal);
        Assert.Contains("DatabaseObjectKind.SystemTable",generated,StringComparison.Ordinal);
        // 読み取り入口の拡張プロパティは目録に載り、コンテナの普通のメソッドは載らない。
        Assert.DoesNotContain("""new(new("Count")""",generated,StringComparison.Ordinal);
        Assert.Contains("""new(new("Helper"),global::Seamless.Database.System.DatabaseObjectKind.Property,typeof(int))""",generated,StringComparison.Ordinal);
        Assert.DoesNotContain("SqlName",generated,StringComparison.Ordinal);
        // 名前で呼ぶ入口(Manager・Gateway 用)を、拡張の名前空間の補助クラスから作る。
        var queries=Assert.Single(result.GeneratedSources,static generated=>generated.HintName.Contains("Catalog.Queries.g.cs",StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("reader.Names",queries,StringComparison.Ordinal);
        Assert.Contains("public override global::System.Collections.Generic.IReadOnlyList<global::Seamless.Database.DatabaseQuery> Queries",queries,StringComparison.Ordinal);
        Assert.Empty(result.Diagnostics.Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error));

        using var dll=new MemoryStream();
        var emitted=output.Emit(dll);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        dll.Position=0;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext("generated-table-function",isCollectible:true);
        try{
            var type=context.LoadFromStream(dll).GetType("Sample.Catalog",throwOnError:true)!;
            using var catalog=Assert.IsAssignableFrom<global::Seamless.Database.DatabaseContainer>(
                Activator.CreateInstance(type,global::Seamless.Database.DatabaseContainerOptions.InMemory));
            var find=Assert.Single(catalog.Queries,static query=>query.Name=="Find");
            Assert.Equal(typeof(int),Assert.Single(find.Parameters).Type);
            using var records=find.Execute(catalog,7);
            Assert.Equal(7,Assert.Single(Assert.IsAssignableFrom<IEnumerable<int>>(records.Value)));
        }finally{context.Unload();}
    }

    // 分け方の表は Document/refactoring-designs/20261224-素直なCSharpへの変換.md の「ビューとプロパティの分け方」。
    // 名前は、その型を返すプロパティの名前。同じ型を返す引数付きのメソッドの名前は、後ろに Of を付ける。
    private static readonly (string Name,string Type,bool Rows)[] ReturnTypes=[
        ("SetRows","global::Seamless.Collections.ISet<Views.Row>",true),
        ("SetNumbers","global::Seamless.Collections.ISet<int>",true),
        ("Rows","IEnumerable<Views.Row>",true),
        ("ClassRows","IEnumerable<Views.ClassRow>",true),
        ("InheritedRows","IEnumerable<Views.InheritedRow>",true),
        ("FieldRows","IEnumerable<Views.FieldRow>",true),
        ("NestedRows","IEnumerable<Views.Owner.NestedRow>",true),
        ("Text","string",false),
        ("Bytes","byte[]",false),
        ("Number","int",false),
        ("One","Views.Row",false),
        ("Numbers","IEnumerable<int>",false),
        ("Texts","IEnumerable<string>",false),
        ("Dates","IEnumerable<global::System.DateTime>",false),
        ("Decimals","IEnumerable<decimal>",false),
        ("Amounts","IEnumerable<global::Seamless.Database.SqlServer.Types.Money>",false),
        ("Documents","IEnumerable<global::Seamless.Database.SqlXmlValue>",false),
        ("Objects","IEnumerable<object>",false),
        ("ListRows","List<Views.Row>",false),
        ("ReadOnlyRows","IReadOnlyList<Views.Row>",false),
        ("ArrayRows","Views.Row[]",false),
        ("ArraysOfRows","IEnumerable<Views.Row[]>",false),
        ("ListsOfRows","IEnumerable<List<Views.Row>>",false),
        ("OptionalRows","IEnumerable<Views.Row?>",false),
        ("Tuples","IEnumerable<(int Id,string Name)>",false),
        ("Pairs","IEnumerable<KeyValuePair<int,string>>",false),
        ("Contracts","IEnumerable<Views.IContract>",false),
        ("Colors","IEnumerable<Views.Color>",false),
        ("Callbacks","IEnumerable<Views.Callback>",false),
        ("Empties","IEnumerable<Views.NoColumns>",false),
        ("Untyped","global::System.Collections.IEnumerable",false)
    ];

    [Fact,Trait("Category","Unit")]
    public void RowCollectionsBecomeViewsAndTableFunctionsOnBothSidesOfTheBuild(){
        const string rows="""
            namespace Sample.Views{
                public readonly record struct Row(int Id,string Name);
                public sealed record ClassRow(int Id);
                public class BaseRow{public int Id{get;init;}}
                public sealed class InheritedRow:BaseRow;
                public struct FieldRow{public int Id;}
                public static class Owner{public readonly record struct NestedRow(int Id);}
                public interface IContract{int Id{get;}}
                public enum Color{Red}
                public delegate void Callback();
                public sealed class NoColumns{public static int Shared=>0;public int this[int index]=>index;public int Hidden{private get;set;}internal int Internal=>0;}
            }
            """;
        var members=string.Concat(ReturnTypes.Select(static item=>
            "public "+item.Type+" "+item.Name+"=>throw new global::System.NotImplementedException();"+
            "public "+item.Type+" "+item.Name+"Of(int value)=>throw new global::System.NotImplementedException();"));
        var source="""
            using System.Collections.Generic;
            namespace Sample{
                internal static partial class DatabaseGenerator;
                public sealed partial class Catalog(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options);
                public static class CatalogQueries{extension(Catalog.IReader q){
            """+members+"}}}"+rows;
        var output=Compile(source);
        using var dll=new MemoryStream();
        var emitted=output.Emit(dll);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        dll.Position=0;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(nameof(RowCollectionsBecomeViewsAndTableFunctionsOnBothSidesOfTheBuild),isCollectible:true);
        try{
            var assembly=context.LoadFromStream(dll);
            using var catalog=Assert.IsAssignableFrom<global::Seamless.Database.DatabaseContainer>(
                Activator.CreateInstance(assembly.GetType("Sample.Catalog",throwOnError:true)!,global::Seamless.Database.DatabaseContainerOptions.InMemory));
            var kinds=catalog.Queries.ToDictionary(static query=>query.Name,static query=>query.Kind.ToString(),StringComparer.Ordinal);
            var implementation=assembly.GetType("Sample.CatalogQueries",throwOnError:true)!;
            foreach(var (name,_,isRows) in ReturnTypes){
                var (property,function)=isRows?("View","TableFunction"):("Property","ScalarFunction");
                Assert.Equal((name,property),(name,kinds[name]));
                Assert.Equal((name,function),(name,kinds[name+"Of"]));
                // 実行時の型から読む側(Manager の目録など)も、ソースから読む DB 生成器と同じ答えになる。
                var read=global::Shared.Database.Generation.DatabaseRowCollections.Read(implementation.GetMethod(name+"Of")!.ReturnType);
                Assert.Equal((name,isRows),(name,read is not null));
            }
            // 重なる行がありうるものだけ、自動の入口も IEnumerable<行> になる。
            Assert.Equal(typeof(IEnumerable<>),catalog.GetType().GetProperty("Rows")!.PropertyType.GetGenericTypeDefinition());
            Assert.Equal(typeof(IEnumerable<>),catalog.GetType().GetMethod("RowsOf")!.ReturnType.GetGenericTypeDefinition());
            Assert.Equal(typeof(global::Seamless.Collections.ISet<>),catalog.GetType().GetProperty("SetRows")!.PropertyType.GetGenericTypeDefinition());
            Assert.Equal(typeof(global::Seamless.Collections.ISet<>),catalog.GetType().GetMethod("SetRowsOf")!.ReturnType.GetGenericTypeDefinition());
        }finally{context.Unload();}
    }

    [Fact,Trait("Category","Unit")]
    public async Task GeneratedEntriesOfEnumerableRowsStayUnordered(){
        const string source="""
            using System.Collections.Generic;
            using System.Linq;
            namespace Sample;
            internal static partial class DatabaseGenerator;
            public sealed partial class Catalog(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options);
            public static class Views{public readonly record struct Row(int Id);}
            public static class CatalogQueries{
                extension(Catalog.IReader q){
                    public IEnumerable<Views.Row> Rows=>throw new global::System.NotImplementedException();
                    public IEnumerable<Views.Row> RowsOf(int minimum)=>throw new global::System.NotImplementedException();
                    public global::Seamless.Collections.ISet<Views.Row> SetRows=>throw new global::System.NotImplementedException();
                    public global::Seamless.Collections.ISet<Views.Row> SetRowsOf(int minimum)=>throw new global::System.NotImplementedException();
                    public IEnumerable<int> NumbersOf(int minimum)=>throw new global::System.NotImplementedException();
                }
            }
            public static class Uses{
                static Views.Row View(Catalog db)=>Enumerable.First(db.Rows);
                static Views.Row Function(Catalog db)=>Enumerable.First(db.RowsOf(1));
                static Views.Row SetView(Catalog db)=>Enumerable.First(db.SetRows);
                static Views.Row SetFunction(Catalog db)=>Enumerable.First(db.SetRowsOf(1));
                static int Value(Catalog db)=>Enumerable.First(db.NumbersOf(1));
                static int Count(Catalog db)=>Enumerable.Count(db.Rows)+Enumerable.Count(db.RowsOf(1));
                static Views.Row Explicit(Catalog db)=>Enumerable.First(Enumerable.AsEnumerable(db.Rows));
            }
            """;
        var output=Compile(source);
        var generated=string.Join('\n',output.SyntaxTrees.Skip(1).Select(static tree=>tree.ToString()));
        const string rows="global::System.Collections.Generic.IEnumerable<global::Sample.Views.Row>";
        Assert.Contains("[global::Seamless.Linq.UnorderedEnumerable]public "+rows+" Rows=>",generated);
        Assert.Contains("[return:global::Seamless.Linq.UnorderedEnumerable]public "+rows+" RowsOf(int minimum)=>",generated);
        Assert.Equal(2,generated.Split("Seamless.Linq.UnorderedEnumerable]").Length-1);
        var diagnostics=await Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzerExtensions.WithAnalyzers(output,
            [new global::Seamless.Linq.Analyzers.UnorderedEnumerableAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        // 重なる行を残す入口も、ISet の入口と同じところで止まる。値の並び(NumbersOf)と、明示的に列挙へ切り替えたものは止まらない。
        Assert.Equal(["Enumerable.First(db.Rows)","Enumerable.First(db.RowsOf(1))","Enumerable.First(db.SetRows)","Enumerable.First(db.SetRowsOf(1))"],
            diagnostics.Where(static item=>item.Id=="SEAMLINQ001").Select(static item=>item.Location.SourceTree!.ToString().Substring(item.Location.SourceSpan.Start,item.Location.SourceSpan.Length)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(diagnostics,static item=>item.Id!="SEAMLINQ001");
    }

    [Fact,Trait("Category","Unit")]
    public void EnumerableViewKeepsDuplicateRowsThroughEveryGeneratedEntry(){
        const string source="""
            using System.Collections.Generic;
            using Seamless.Database;
            namespace Sample;
            internal static partial class DatabaseGenerator;
            public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options){
                public Table<Keys.Item,Tables.Item> Items=>this.Table<Keys.Item,Tables.Item>(static row=>new(row.Id));
                public static int[] Run(){
                    using var db=new Catalog(DatabaseContainerOptions.InMemory);
                    using(var transaction=db.BeginTransaction()){
                        transaction.Items.Insert(new Tables.Item(1,7));
                        transaction.Items.Insert(new Tables.Item(2,7));
                        transaction.Items.Insert(new Tables.Item(3,8));
                        transaction.Commit();
                    }
                    var view=db.Scores;
                    // 入口は列挙のたびに読み取りを開くので、2回数えても同じ。明示の読み取りは、入口を読み終えてから開く。
                    var counts=new[]{global::System.Linq.Enumerable.Count(view),global::System.Linq.Enumerable.Count(view),global::System.Linq.Enumerable.Count(db.ScoresFrom(7))};
                    using var read=db.BeginRead();
                    return [..counts,global::System.Linq.Enumerable.Count(read.Scores)];
                }
            }
            public static class Keys{public readonly record struct Item(int Id);}
            public static class Tables{public readonly record struct Item(int Id,int Score):global::Seamless.Collections.IRecord<Keys.Item>{public Keys.Item Key{get=>new(this.Id);init=>this.Id=value.Id;}}}
            public static class Views{public readonly record struct Score(int Value);}
            public static class CatalogQueries{
                extension(Catalog.IReader q){
                    public IEnumerable<Views.Score> Scores=>global::System.Linq.Enumerable.Select(q.Items,static row=>new Views.Score(row.Score));
                    public IEnumerable<Views.Score> ScoresFrom(int minimum)=>global::System.Linq.Enumerable.Select(
                        global::System.Linq.Enumerable.Where(q.Items,row=>row.Score>=minimum),static row=>new Views.Score(row.Score));
                }
            }
            """;
        var output=Compile(source);
        using var dll=new MemoryStream();
        var emitted=output.Emit(dll);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        dll.Position=0;
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(nameof(EnumerableViewKeepsDuplicateRowsThroughEveryGeneratedEntry),isCollectible:true);
        try{
            var type=context.LoadFromStream(dll).GetType("Sample.Catalog",throwOnError:true)!;
            Assert.Equal([3,3,3,3],Assert.IsType<int[]>(type.GetMethod("Run")!.Invoke(null,null)));
        }finally{context.Unload();}
    }

    [Theory,Trait("Category","Unit")]
    [InlineData("global::Seamless.Collections.ISet<Views.Row>")]
    [InlineData("global::System.Collections.Generic.IEnumerable<Views.Row>")]
    [InlineData("global::System.Collections.Generic.IEnumerable<int>")]
    public void RelationalSourceRejectsEveryHandWrittenView(string type){
        // 関係代数言語が読めるのは Relation と .rel の定義だけ。C# のビュー・プロパティは、返す型を問わず読めない。
        var source="""
            namespace Sample{
                internal static partial class DatabaseGenerator;
                public sealed partial class Catalog(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options);
                public static class CatalogQueries{extension(Catalog.IReader q){public
            """+" "+type+"""
             Written=>throw new global::System.NotImplementedException();}}
                namespace Views{public readonly record struct Row(int Id);}
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        AdditionalText relational=new global::Test.Seamless.Database.Relational.RelText("Queries.rel","database Catalog\n    Copied =\n        Written\n");
        var driver=GeneratorTestHelpers.CreateDatabaseDriver().AddAdditionalTexts([relational]).RunGenerators(compilation);
        Assert.Equal("REL0106",Assert.Single(driver.GetRunResult().Diagnostics).Id);
    }

    [Fact,Trait("Category","Unit")]
    public void NullableScalarFunctionWrapperCompiles(){
        const string source="""
            #nullable enable
            using Seamless.Database;
            namespace Sample;
            internal static partial class DatabaseGenerator;
            public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options){
                public Table<int,int> Items=>this.Table<int,int>(static value=>value);
            }
            public static class CatalogQueries{
                extension(Catalog.IReader reader){
                    public string? Label(int value)=>value>0?"yes":null;
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        var driver=GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(output.GetDiagnostics(),static diagnostic=>diagnostic.Id=="CS8603"||diagnostic.Severity==DiagnosticSeverity.Error);
        var generated=Assert.Single(driver.GetRunResult().Results.SelectMany(static result=>result.GeneratedSources),
            static generated=>generated.HintName.EndsWith("Catalog.Queries.g.cs",StringComparison.Ordinal));
        Assert.Contains("private static string? ReadQuery",generated.SourceText.ToString(),StringComparison.Ordinal);
    }

    [Fact,Trait("Category","Unit")]
    public void DuplicateObjectNameReportsSdb001() {
        const string source = """
            namespace Sample;
            internal static class DatabaseGenerator;
            public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            public static class CatalogQueries{
                extension(Catalog.IReader q){
                    public global::Seamless.Collections.ISet<int> Find(int minimum)=>throw new global::System.NotImplementedException();
                    public global::Seamless.Collections.ISet<int> Find(string minimum)=>throw new global::System.NotImplementedException();
                }
            }
            """;
        var result=Run(source);
        Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB001"&&diagnostic.Severity==DiagnosticSeverity.Error);
    }

    [Fact,Trait("Category","Unit")]
    public void ReservedDatabaseObjectsNameReportsSdb002() {
        const string source = """
            namespace Sample;
            internal static class DatabaseGenerator;
            public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                public new global::Seamless.Database.Table<int> DatabaseObjects=>this.Table<int>();
            }
            """;
        var result=Run(source);
        Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB002"&&diagnostic.Severity==DiagnosticSeverity.Error);
    }

    [Fact,Trait("Category","Unit")]
    public void ReadersReachTheRootThroughDatabase(){
        // 設計：Document/refactoring-designs/20261114-宣言と手続きと索引の統一.md の手順A。
        // すべての入口(ルート・スキーマ、読む側・書く側)が、ルートの入口を返す Database を持つ。スキーマのビューから他のスキーマの表を読める。
        const string source="""
            using System.Linq;using Seamless.Linq;
            namespace Sample{
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
                public static class CatalogQueries{
                    extension(Catalog.IReader q){
                        public global::Seamless.Collections.ISet<Views.Name> Names=>q.Database.Item.Select(static item=>new Views.Name(item.Id));
                    }
                    extension(Catalog.Readers.Person.IReader q){
                        public global::Seamless.Collections.ISet<Views.Person.Located> Located=>
                            q.Database.Person.Address.Join(q.Database.Employee.Job,static address=>address.JobId,static job=>job.Id,static(address,job)=>new Views.Person.Located(address.Id,job.Title));
                    }
                }
            }
            namespace Sample.Tables{public partial struct Item{[global::Seamless.Database.Key]public partial int Id{get;init;}}}
            namespace Sample.Tables.Person{public partial struct Address{[global::Seamless.Database.Key]public partial int Id{get;init;}public partial int JobId{get;init;}}}
            namespace Sample.Tables.Employee{public partial struct Job{[global::Seamless.Database.Key]public partial int Id{get;init;}public partial string Title{get;init;}}}
            namespace Sample.Views{public readonly record struct Name(int Id);}
            namespace Sample.Views.Person{public readonly record struct Located(int Id,string Title);}
            """;
        var output=Compile(source);
        var catalog=output.GetTypeByMetadataName("Sample.Catalog")!;
        INamedTypeSymbol Nested(string name)=>catalog.GetTypeMembers(name).Single();
        IPropertySymbol Property(INamedTypeSymbol type,string name)=>type.GetMembers(name).OfType<IPropertySymbol>().Single(static property=>property.ExplicitInterfaceImplementations.IsEmpty);
        var root=Nested("IReader");
        {
            //入口のインターフェースは、ルートでもスキーマでもルートの入口を返す
            Assert.Equal(root,Property(root,"Database").Type,SymbolEqualityComparer.Default);
            Assert.Equal(root,Property(Nested("Readers").GetTypeMembers("Person").Single().GetTypeMembers("IReader").Single(),"Database").Type,SymbolEqualityComparer.Default);
            Assert.Equal(root,Property(Nested("Readers").GetTypeMembers("Employee").Single().GetTypeMembers("IReader").Single(),"Database").Type,SymbolEqualityComparer.Default);
        }
        {
            //読む側の実体は、スキーマの中からでも具体的な Reader を返す(FLinq が表の具体的な型を認識できるように)
            var reader=Nested("Reader");
            Assert.Equal(reader,Property(reader,"Database").Type,SymbolEqualityComparer.Default);
            var person=(INamedTypeSymbol)Property(reader,"Person").Type;
            Assert.Equal(reader,Property(person,"Database").Type,SymbolEqualityComparer.Default);
        }
        {
            //書く側の実体は、スキーマの中からでも具体的な TypedTransaction を返す(書ける表に届く)
            var transaction=Nested("TypedTransaction");
            Assert.Equal(transaction,Property(transaction,"Database").Type,SymbolEqualityComparer.Default);
            var person=(INamedTypeSymbol)Property(transaction,"Person").Type;
            Assert.Equal(transaction,Property(person,"Database").Type,SymbolEqualityComparer.Default);
            Assert.Equal("Table",((INamedTypeSymbol)Property((INamedTypeSymbol)Property(transaction,"Employee").Type,"Job").Type).Name);
        }
    }

    [Fact,Trait("Category","Unit")]
    public void DatabaseNameIsReservedForTablesSchemasAndQueries(){
        static string Source(string body)=>"""
            namespace Sample{
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            """+body;
        {
            //ルートの表
            var result=Run(Source("namespace Sample.Tables{public partial struct Database{[global::Seamless.Database.Key]public partial int Id{get;init;}}}"));
            Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB002"&&diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("'Database'",StringComparison.Ordinal));
        }
        {
            //スキーマの表
            var result=Run(Source("namespace Sample.Tables.Sales{public partial struct Database{[global::Seamless.Database.Key]public partial int Id{get;init;}}}"));
            Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB002"&&diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("'Sales.Database'",StringComparison.Ordinal));
        }
        {
            //スキーマ
            var result=Run(Source("namespace Sample.Tables.Database{public partial struct Item{[global::Seamless.Database.Key]public partial int Id{get;init;}}}"));
            Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB002"&&diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("'Database.Item'",StringComparison.Ordinal));
        }
        {
            //ビュー
            var result=Run(Source("""
                namespace Sample{
                    public static class CatalogQueries{
                        extension(Catalog.IReader q){public global::Seamless.Collections.ISet<int> Database=>throw new global::System.NotImplementedException();}
                    }
                }
                """));
            Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB002"&&diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("'Database'",StringComparison.Ordinal));
        }
    }

    [Fact,Trait("Category","Unit")]
    public void SchemaGraphUsesQualifiedObjectNames() {
        const string source = """
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                    public Schemas.sales sales=>new(this);
                    public Schemas.inventory inventory=>new(this);
                }
            }
            namespace Sample.Schemas {
                public sealed class sales(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database) {
                    public global::Seamless.Database.Table<int> Product=>this.Table<int>();
                }
                public sealed class inventory(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database) {
                    public global::Seamless.Database.Table<int> Product=>this.Table<int>();
                }
            }
            """;

        var result=Run(source);
        var generated=Assert.Single(result.GeneratedSources,static generated=>generated.HintName.Contains("Catalog.Container.g.cs",StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("""new("sales.Product")""",generated,StringComparison.Ordinal);
        Assert.Contains("""new("inventory.Product")""",generated,StringComparison.Ordinal);
        Assert.Contains("ImportTableRow(this.sales.Product,row)",generated,StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB001");
    }

    // スキーマ名は型名から決まる。<root>.Schemas に書いたスキーマ型は、Container に同名のプロパティを自動で宣言する。
    [Fact,Trait("Category","Unit")]
    public void SchemaTypeInSchemasNamespaceIsDeclaredOnTheContainer() {
        const string source = """
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
                public static class Probe{
                    public static string Run(Catalog catalog)=>catalog.sales.Name;
                }
            }
            namespace Sample.Schemas {
                public sealed class sales(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database) {
                    public global::Seamless.Database.Table<int> Product=>this.Table<int>();
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        GeneratorDriver driver=GeneratorTestHelpers.CreateDatabaseDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var outputCompilation,out var diagnostics);
        var generated=driver.GetRunResult().Results.SelectMany(static result=>result.GeneratedSources)
            .Single(static generated=>generated.HintName.Contains("Catalog.Container.g.cs",StringComparison.Ordinal)).SourceText.ToString();

        Assert.Contains("""new("sales.Product")""",generated,StringComparison.Ordinal);
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(outputCompilation.GetDiagnostics(),static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
    }

    [Fact,Trait("Category","Unit")]
    public void SchemaPropertyNameMustMatchSchemaTypeName() {
        const string source = """
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                    public Schemas.sales Sales=>new(this);
                }
            }
            namespace Sample.Schemas {
                public sealed class sales(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database) {
                    public global::Seamless.Database.Table<int> Product=>this.Table<int>();
                }
            }
            """;

        var result=Run(source);
        Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB012"&&diagnostic.Severity==DiagnosticSeverity.Error);
    }

    // スキーマは1段だけ。スキーマの中のスキーマは誤りにする。
    [Fact,Trait("Category","Unit")]
    public void MissingPartialIsReportedWhenGeneratedMembersAreNeeded() {
        // 入口は partial のメンバーとして足す。Container と、ビューを持つスキーマ型に partial が無ければ誤りにする。
        const string container = """
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            """;
        Assert.Contains(Run(container).Diagnostics,static diagnostic=>diagnostic.Id=="SDB014"&&diagnostic.Severity==DiagnosticSeverity.Error);
        const string schema = """
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
                public readonly record struct Summary(int Id);
                public static class CatalogQueries{
                    extension(Catalog.Readers.sales.IReader q){public global::Seamless.Collections.ISet<Summary> Summary=>throw new global::System.NotImplementedException();}
                }
            }
            namespace Sample.Schemas {
                public sealed class sales(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database);
            }
            """;
        Assert.Contains(Run(schema).Diagnostics,static diagnostic=>diagnostic.Id=="SDB014"&&diagnostic.Severity==DiagnosticSeverity.Error);
    }

    [Fact,Trait("Category","Unit")]
    public void NestedSchemaIsRejected() {
        const string source = """
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer {
                    public Schemas.sales sales=>new(this);
                }
            }
            namespace Sample.Schemas {
                public sealed class sales(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database) {
                    public archive archive=>new(this.Database);
                }
                public sealed class archive(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database);
            }
            """;

        var result=Run(source);
        Assert.Contains(result.Diagnostics,static diagnostic=>diagnostic.Id=="SDB013"&&diagnostic.Severity==DiagnosticSeverity.Error);
    }

    // Tables.<スキーマ> にだけ定義があるときは、生成器が <root>.Schemas.<スキーマ> にスキーマ型を作る。
    [Fact,Trait("Category","Unit")]
    public void SchemaFromTablesNamespaceIsGeneratedInSchemasNamespace() {
        const string source = """
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
                public static class Probe{
                    public static global::Sample.Schemas.dbo Run(Catalog catalog)=>catalog.dbo;
                }
            }
            namespace Sample.Tables.dbo {
                public partial struct Item {
                    [global::Seamless.Database.Key] public partial int Id { get; }
                    public partial int Value { get; }
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        GeneratorDriver driver=GeneratorTestHelpers.CreateDatabaseDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var outputCompilation,out var diagnostics);

        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(outputCompilation.GetDiagnostics(),static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.NotNull(outputCompilation.GetTypeByMetadataName("Sample.Schemas.dbo"));
    }

    [Fact,Trait("Category","Unit")]
    public void SchemaRecordUsesArrayMemoryPackApis() {
        const string source = """
            namespace Sample {
                internal static class DatabaseGenerator;
            }
            namespace Sample.Tables {
                public partial struct ImageRow {
                    [global::Seamless.Database.Key] public partial int Id { get; }
                    public partial byte[]? Data { get; }
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        GeneratorDriver driver=GeneratorTestHelpers.CreateDatabaseDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var outputCompilation,out var diagnostics);
        var generated=driver.GetRunResult().Results.SelectMany(static result=>result.GeneratedSources)
            .Single(static source=>source.HintName=="Sample.Tables.ImageRow.Record.g.cs").SourceText.ToString();

        // 配列の列は MemoryPack の配列の読み書きを使う(宣言した列の順に1列ずつ)。
        Assert.Contains("writer.WriteArray(value.@Data)",generated,StringComparison.Ordinal);
        Assert.Contains("reader.ReadArray(ref read",generated,StringComparison.Ordinal);
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(outputCompilation.GetDiagnostics(),static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
    }

    [Fact,Trait("Category","Unit")]
    public void IncrementalSyntaxAddition_GeneratesContainerPropertiesWithoutDiskSave(){
        const string initialSource="""
            namespace Sample{
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",initialSource)]);
        GeneratorDriver driver=GeneratorTestHelpers.CreateDatabaseDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var initialOutput,out _);

        // 未ビルド・未保存の状態でエディタ入力された構文木をメモリ上で追加
        const string ordersSource="""
            namespace Sample.Tables{
                public partial struct Orders{
                    [global::Seamless.Database.Key]
                    public partial int Id{get;init;}
                    public partial decimal Amount{get;init;}
                }
            }
            """;
        var ordersTree=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(ordersSource,GeneratorTestHelpers.ParseOptions,path:"Orders.cs");
        var updatedCompilation=compilation.AddSyntaxTrees(ordersTree);

        driver.RunGeneratorsAndUpdateCompilation(updatedCompilation,out var finalOutput,out var diagnostics);
        Assert.DoesNotContain(diagnostics,static d=>d.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(finalOutput.GetDiagnostics(),static d=>d.Severity==DiagnosticSeverity.Error);

        var catalogType=finalOutput.GetTypeByMetadataName("Sample.Catalog")!;
        Assert.NotNull(catalogType);
        var ordersProperty=catalogType.GetMembers("Orders").OfType<IPropertySymbol>().FirstOrDefault();
        Assert.NotNull(ordersProperty);
        Assert.Equal("Orders",ordersProperty.Name);
        Assert.Contains("Table",ordersProperty.Type.ToDisplayString());
    }

    [Fact,Trait("Category","Unit")]
    public void TableAndViewModifications_IncrementallyUpdateSymbols(){
        const string baseSource="""
            namespace Sample{
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            namespace Sample.Tables{
                public partial struct Items{
                    [global::Seamless.Database.Key]
                    public partial int Id{get;init;}
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",baseSource)]);
        GeneratorDriver driver=GeneratorTestHelpers.CreateDatabaseDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var baseOutput,out _);

        var initialItemType=baseOutput.GetTypeByMetadataName("Sample.Tables.Items")!;
        Assert.Null(initialItemType.GetMembers("Price").FirstOrDefault());

        // 列を追加した構文木に差し替え
        const string modifiedSource="""
            namespace Sample{
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            namespace Sample.Tables{
                public partial struct Items{
                    [global::Seamless.Database.Key]
                    public partial int Id{get;init;}
                    public partial decimal Price{get;init;}
                }
            }
            """;
        var modifiedTree=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(modifiedSource,GeneratorTestHelpers.ParseOptions,path:"Database.cs");
        var updatedCompilation=compilation.ReplaceSyntaxTree(compilation.SyntaxTrees[0],modifiedTree);

        driver.RunGeneratorsAndUpdateCompilation(updatedCompilation,out var modifiedOutput,out var diagnostics);
        Assert.DoesNotContain(diagnostics,static d=>d.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(modifiedOutput.GetDiagnostics(),static d=>d.Severity==DiagnosticSeverity.Error);

        var updatedItemType=modifiedOutput.GetTypeByMetadataName("Sample.Tables.Items")!;
        var priceProp=updatedItemType.GetMembers("Price").OfType<IPropertySymbol>().FirstOrDefault();
        Assert.NotNull(priceProp);
        Assert.Equal("decimal",priceProp.Type.ToDisplayString());
    }

    [Fact,Trait("Category","Unit")]
    public void IncompleteSyntaxDuringTyping_MaintainsExistingSymbolsWithoutCrash(){
        const string validSource="""
            namespace Sample{
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            namespace Sample.Tables{
                public partial struct Items{
                    [global::Seamless.Database.Key]
                    public partial int Id{get;init;}
                }
            }
            """;
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",validSource)]);
        GeneratorDriver driver=GeneratorTestHelpers.CreateDatabaseDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out _,out _);

        // 入力途中の不完全な構文（波括弧が閉じられていない等の文法エラー構文木）を追加
        const string typingIncompleteSource="""
            namespace Sample.Tables{
                public partial struct DraftTyping{
                    [global::Seamless.Database.Key]
                    public int Incomplete
            """;
        var typingTree=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(typingIncompleteSource,GeneratorTestHelpers.ParseOptions,path:"DraftTyping.cs");
        var updatedCompilation=compilation.AddSyntaxTrees(typingTree);

        // 生成器自体が例外スロー（Crash）しないことを検証（不完全入力に対する診断があっても生成器は停止しない）
        var runResult=driver.RunGenerators(updatedCompilation).GetRunResult();
        Assert.DoesNotContain(runResult.Diagnostics,static d=>d.Id=="RS1024"||d.Descriptor.Category=="GeneratorCrash");

        driver.RunGeneratorsAndUpdateCompilation(updatedCompilation,out var typingOutput,out _);

        // 既存の正常なテーブルのシンボルが維持されていることを検証（IDE補完が継続動作する）
        var catalogType=typingOutput.GetTypeByMetadataName("Sample.Catalog")!;
        Assert.NotNull(catalogType);
        var itemsProperty=catalogType.GetMembers("Items").OfType<IPropertySymbol>().FirstOrDefault();
        Assert.NotNull(itemsProperty);
    }

    [Fact,Trait("Category","Unit")]
    public void NamespaceReaderRegistersViewWhenReferencedAssemblySharesTheNamespace(){
        const string source="""
            using Seamless.Linq;
            namespace Test.SourceGenerator{
                internal static class DatabaseGenerator;
                public sealed partial class NamespaceCatalog(global::Seamless.Database.DatabaseContainerOptions options)
                    :global::Seamless.Database.DatabaseContainer(options);
                public static class NamespaceQueries{
                    extension(global::Test.SourceGenerator.IReader q){
                        public global::Seamless.Collections.ISet<Views.Name> InMergedNamespace=>
                            q.Database.Item.Select(static item=>new Views.Name(item.Id));
                    }
                }
            }
            namespace Test.SourceGenerator.Tables{
                public partial struct Item{
                    [global::Seamless.Database.Key]public partial int Id{get;init;}
                }
            }
            namespace Test.SourceGenerator.Views{public readonly record struct Name(int Id);}
            """;
        var snapshot=global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create("merged-reader-namespace",
            [new global::Seamless.Database.Compilation.NativeSourceFile("Database.cs",source)],
            [typeof(DatabaseContainerGeneratorTests).Assembly.Location]);
        var artifact=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Emit(snapshot);
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(nameof(NamespaceReaderRegistersViewWhenReferencedAssemblySharesTheNamespace),isCollectible:true);
        try{
            using var stream=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var catalog=context.LoadFromStream(stream).GetType("Test.SourceGenerator.NamespaceCatalog",throwOnError:true)!;
            using var database=Assert.IsAssignableFrom<global::Seamless.Database.DatabaseContainer>(
                Activator.CreateInstance(catalog,[global::Seamless.Database.DatabaseContainerOptions.InMemory]));
            var entry=Assert.Single(database.Queries,item=>item.Name=="InMergedNamespace");
            using var result=entry.Execute(database);
            Assert.Empty(Assert.IsAssignableFrom<global::System.Collections.IEnumerable>(result.Value).Cast<object>());
        }finally{context.Unload();}
    }

    [Fact,Trait("Category","Unit")]
    public void StandaloneViewInliningKeepsGlobalAliasQualifiedTypes(){
        const string source="""
            using System.Linq;using Seamless.Linq;
            internal static class GlobalViewFilter{
                internal static bool Keep(int value)=>value>0;
            }
            internal static class GlobalViewFilter<T>{
                internal static bool Keep(T value)=>value is not null;
            }
            namespace Sample{
                internal static class DatabaseGenerator;
                public sealed partial class Catalog(global::Seamless.Database.DatabaseContainerOptions options)
                    :global::Seamless.Database.DatabaseContainer(options);
                public static class CatalogQueries{
                    extension(Catalog.IReader q){
                        public global::Seamless.Collections.ISet<Views.Name> Aliased=>
                            q.Database.Item.Where(static item=>global::GlobalViewFilter.Keep(item.Id)&&global::GlobalViewFilter<int>.Keep(item.Id))
                                .Select(static item=>new Views.Name(item.Id));
                        public global::Seamless.Collections.ISet<Views.Name> Plain=>
                            q.Database.Item.Where(static item=>item.Id>0).Select(static item=>new Views.Name(item.Id));
                    }
                }
            }
            namespace Sample.Tables{public partial struct Item{[global::Seamless.Database.Key]public partial int Id{get;init;}}}
            namespace Sample.Views{public readonly record struct Name(int Id);}
            """;
        var snapshot=global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create("alias-qualified-view",
            [new global::Seamless.Database.Compilation.NativeSourceFile("Database.cs",source)]);
        var artifact=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Emit(snapshot);
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join(Environment.NewLine,artifact.Diagnostics));
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(nameof(StandaloneViewInliningKeepsGlobalAliasQualifiedTypes),isCollectible:true);
        try{
            using var stream=new MemoryStream(artifact.AssemblyBytes.ToArray());
            var catalog=context.LoadFromStream(stream).GetType("Sample.Catalog",throwOnError:true)!;
            using var database=Assert.IsAssignableFrom<global::Seamless.Database.DatabaseContainer>(
                Activator.CreateInstance(catalog,[global::Seamless.Database.DatabaseContainerOptions.InMemory]));
            foreach(var query in new[]{"Aliased","Plain"}){
                var entry=Assert.Single(database.Queries,item=>item.Name==query||item.Name.EndsWith("."+query,StringComparison.Ordinal));
                Assert.False(string.IsNullOrWhiteSpace(entry.OptimizedCSharp),query);
                using var result=entry.Execute(database);
                Assert.Empty(Assert.IsAssignableFrom<global::System.Collections.IEnumerable>(result.Value).Cast<object>());
            }
        }finally{context.Unload();}
    }

    // 外部キーは子の行型の列に [ForeignKey<参照先>] で書く。順番を変えるときは指す列を nameof で書き、2組以上は Name= で分ける。
    [Fact,Trait("Category","Unit")]
    public void ForeignKeyColumnsMustMatchTheReferencedKey() {
        static string Source(string columns)=>$$$"""
            namespace Sample {
                internal static class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            namespace Sample.Tables {
                public partial struct Line{[global::Seamless.Database.Key] public partial int Order{get;}[global::Seamless.Database.Key] public partial int No{get;}}
                public partial struct Shipment{
                    [global::Seamless.Database.Key] public partial int Id{get;}
                    {{{columns}}}
                }
            }
            """;
        string[] Errors(string columns)=>Run(Source(columns)).Diagnostics.Where(static diagnostic=>diagnostic.Id=="SDB015")
            .Select(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error?diagnostic.GetMessage():"not an error").ToArray();
        Assert.Empty(Errors("""
            [global::Seamless.Database.ForeignKey<Line>]public partial int First{get;}
            [global::Seamless.Database.ForeignKey<Line>]public partial int Second{get;}
            """));
        Assert.Empty(Errors("""
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.Order))]public partial int First{get;}
            [global::Seamless.Database.ForeignKey<Line>]public partial int Second{get;}
            """));
        Assert.Single(Errors("""
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.No))]public partial int First{get;}
            [global::Seamless.Database.ForeignKey<Line>]public partial int Second{get;}
            """));
        Assert.Single(Errors("""
            [global::Seamless.Database.ForeignKey<Line>("Missing")]public partial int First{get;}
            [global::Seamless.Database.ForeignKey<Line>]public partial int Second{get;}
            """));
        // 同じ参照先を2組で指すのに、Name= で組を分けていない。
        Assert.Contains(Errors("""
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.Order))] public partial int Order{get;}
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.No))] public partial int No{get;}
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.Order))] public partial int ReturnOrder{get;}
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.No))] public partial int ReturnNo{get;}
            """),static message=>message.Contains("Name=",StringComparison.Ordinal));
        // 指す列を書き、両方に Name= を付ければ通る。列の並びは参照先のキーの順でなくてよい。
        Assert.Empty(Errors("""
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.No),Name="FK_Send")]public partial int No{get;}
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.Order),Name="FK_Send")]public partial int Order{get;}
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.Order),Name="FK_Return")]public partial int ReturnOrder{get;}
            [global::Seamless.Database.ForeignKey<Line>(nameof(Line.No),Name="FK_Return")]public partial int ReturnNo{get;}
            """));
    }

    // Relation の列は NULL を持たず、型は参照を含まない型か string だけ(Document/関係代数言語/RelationとManagerの設計.md の3・3b)。Table は今までどおり。
    [Fact,Trait("Category","Unit")]
    public void RelationColumnsRejectNullableAndReferenceTypes() {
        static string Source(string row,string collection)=>$$$"""
            namespace Sample {
                internal static partial class DatabaseGenerator;
                public struct Inner{public int Value;}
                public struct InnerNullable{public int? Value;}
                public struct InnerText{public string Text;}
                public readonly record struct Row({{{row}}});
                public sealed partial class Catalog(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options){
                    public partial global::Seamless.Database.{{{collection}}}<Row> Rows{get;{{{(collection=="Relation"?"set;":"")}}}}
                }
            }
            """;
        string[] Errors(string row,string collection="Relation")=>Run(Source(row,collection)).Diagnostics.Where(static diagnostic=>diagnostic.Id=="SDB016")
            .Select(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error?diagnostic.GetMessage():"not an error").ToArray();
        Assert.Empty(Errors("int Id,string Name,double Price,decimal Amount,global::System.DateTime At,global::System.Guid Key,Inner Part"));
        Assert.Contains(Errors("int Id,int? Count"),static message=>message.Contains("'Count'",StringComparison.Ordinal)&&message.Contains("NULL",StringComparison.Ordinal));
        Assert.Contains(Errors("int Id,string? Name"),static message=>message.Contains("'Name'",StringComparison.Ordinal)&&message.Contains("NULL",StringComparison.Ordinal));
        Assert.Contains(Errors("int Id,InnerNullable Part"),static message=>message.Contains("'Part'",StringComparison.Ordinal)&&message.Contains("int?",StringComparison.Ordinal));
        Assert.Contains(Errors("int Id,byte[] Data"),static message=>message.Contains("'Data'",StringComparison.Ordinal)&&message.Contains("blittable",StringComparison.Ordinal));
        Assert.Contains(Errors("int Id,InnerText Part"),static message=>message.Contains("'Part'",StringComparison.Ordinal)&&message.Contains("blittable",StringComparison.Ordinal));
        Assert.Contains(Errors("int Id,object Value"),static message=>message.Contains("'Value'",StringComparison.Ordinal));
        // NULL 注釈が無効な場所の string は、NULL でないと言い切れない。
        Assert.Contains(Errors("""
            int Id,
            #nullable disable
            string Name
            #nullable restore
            """),static message=>message.Contains("#nullable enable",StringComparison.Ordinal));
        // Table には制限が無い。
        Assert.Empty(Errors("int Id,int? Count,string? Name,byte[] Data","Table"));
        // Manager が作る形(Relations 名前空間の partial の列)も、宣言した列の型で見る。
        var generated=Run("""
            namespace Sample {
                internal static partial class DatabaseGenerator;
                public sealed partial class Catalog:global::Seamless.Database.DatabaseContainer;
            }
            namespace Sample.Relations {
                public partial struct Row{[global::Seamless.Database.Key] public partial int Id{get;}public partial string Name{get;}public partial string? Note{get;}}
            }
            """).Diagnostics.Where(static diagnostic=>diagnostic.Id=="SDB016").Select(static diagnostic=>diagnostic.GetMessage()).ToArray();
        Assert.Contains(generated,static message=>message.Contains("'Note'",StringComparison.Ordinal));
        Assert.DoesNotContain(generated,static message=>message.Contains("'Name'",StringComparison.Ordinal)||message.Contains("'Id'",StringComparison.Ordinal));
    }

    // 名前を文字列で持つ古い形の属性は、互換を持たずにコンパイルエラーにする。
    [Theory,Trait("Category","Unit")]
    [InlineData("""public struct Row{[global::Seamless.Database.ImportedDatabaseColumn("Id")] public int Id{get;init;}}""")]
    [InlineData("""[global::Seamless.Database.ImportedDatabaseObject("dbo","Items")] public struct Row;""")]
    [InlineData("""public static class Views{[global::Seamless.Database.ImportedDatabaseView("dbo","Items")] public static int Items=>0;}""")]
    [InlineData("""public static class Routines{[global::Seamless.Database.ImportedDatabaseRoutine("dbo","Run")] public static int Run()=>0;}""")]
    [InlineData("""public struct Row{[global::Seamless.Database.ForeignKey("FK","Parents",new[]{"ParentId"},new[]{"Id"})] public int ParentId{get;init;}}""")]
    [InlineData("""public struct Row{[global::Seamless.Database.Index("IX_Row_Id","Id")] public int Id{get;init;}}""")]
    public void OldNameArgumentFormsDoNotCompile(string declaration) {
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs","namespace Sample{"+declaration+"}")]);
        Assert.Contains(compilation.GetDiagnostics(),static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
    }

    private static Compilation Compile(string source){
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        var errors=output.GetDiagnostics().Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length==0,string.Join(Environment.NewLine,errors.Select(static diagnostic=>diagnostic.ToString())));
        return output;
    }

    private static GeneratorRunResult Run(string source) {
        var compilation=GeneratorTestHelpers.CreateCompilation([("Database.cs",source)]);
        var driver=GeneratorTestHelpers.CreateDatabaseDriver().RunGenerators(compilation);
        var results=driver.GetRunResult().Results;
        Assert.Equal(2,results.Length);
        return results[0];
    }
}
