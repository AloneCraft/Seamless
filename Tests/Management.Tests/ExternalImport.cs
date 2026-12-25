using Microsoft.Data.SqlClient;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Gateway.Tests;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Security;

namespace Management.Tests;

/// <summary>
/// Manager の外部DBの取り込み(SQL Server)。本物の SQL Server(SEAMLESS_SQLSERVER_TEST_CONNECTION、Windows 認証)の Northwind を、
/// 下見 → 保存先なしで取り込み → プロジェクトを保存 → 行の読み取り → バックアップ付きの置き換えまで通す。
/// </summary>
public sealed class ExternalImport{
    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task AdventureWorksReopeningUsesMeasuredStageTime(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"adventure-reopening-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false){UseSdkBuilds=true};
        using var projects=new SourceProjectService();
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var observed=new System.Collections.Concurrent.ConcurrentQueue<ExternalTransferStatus>();
        var transfer=new ExternalTransferService(service,projects,new MemoryCredentials(),observed.Enqueue);
        long? measured=null;
        for(int i=0;i<2;i++){
            var request=new ExternalImportPreviewRequest(new("SqlServer",Connection!),"AdventureWorks2016","MeasuredAdventure"+i);
            var preview=await transfer.PreviewAsync(user,request,CancellationToken.None);
            var result=await RunAsync(transfer,new(request,preview.Token,null,false,Guid.NewGuid()){AllowPartialImport=true});
            Assert.True(result.State=="Succeeded",result.Error);
            Assert.Equal(71,result.Report!.Tables.Length);
            Assert.Equal(760838,result.Report.Tables.Sum(table=>table.Rows));
            var timeline=Assert.IsType<OperationProgress>(result.Timeline);
            var reopen=Assert.Single(timeline.Steps,step=>step.Name=="Reopening");
            var duration=reopen.FinishedAt!.Value-reopen.StartedAt!.Value;
            Console.WriteLine($"AdventureReopen {i} {duration.TotalSeconds:F3} total {(timeline.At-timeline.StartedAt).TotalSeconds:F3}");
            Assert.True(duration>TimeSpan.Zero);
            var reopening=Assert.Single(observed,status=>status.OperationId==result.OperationId&&status.Phase=="Reopening");
            Assert.Equal(measured,reopening.MeasuredReopeningMilliseconds);
            measured=(long)Math.Ceiling(duration.TotalMilliseconds);
        }
    }

    [Fact]
    public void FullImportWorkIncludesDefinitionChecksAndPerTablePhases(){
        const int definitions=71+20+21+17;
        Assert.Equal(132,ExternalTransferService.PlannedImportWork(definitions,71,true,false,false));
        Assert.Equal(345,ExternalTransferService.PlannedImportWork(definitions,71,false,false,false));
        Assert.Equal(416,ExternalTransferService.PlannedImportWork(definitions,71,false,true,false));
        Assert.Equal(417,ExternalTransferService.PlannedImportWork(definitions,71,false,true,true));
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public Task AdventureWorksManagerImportBuildsUnderSdkPolicies()=>ManagerImportBuildsUnderSdkPolicies("AdventureWorks2016");

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportDraftKeepsItsOriginOutsideTheCSharpSource(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"import-origin-"+Guid.NewGuid().ToString("N"));
        var sourceDatabase=Environment.GetEnvironmentVariable("SEAMLESS_DIAGRAM_IMPORT_SOURCE")??"AdventureWorks2019";
        var owner=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        string definitionId;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false))
        using(var projects=new SourceProjectService()){
            var transfer=new ExternalTransferService(service,projects,new MemoryCredentials());
            var request=new ExternalImportPreviewRequest(new("SqlServer",Connection!),sourceDatabase,"ManagedSourceCheck");
            var preview=await transfer.PreviewAsync(owner,request,CancellationToken.None);
            Assert.Contains(preview.Issues,issue=>issue.Name=="sp_creatediagram"&&issue.Code=="ROUTINE_SQL_SERVER_RESTORE");
            var status=await RunAsync(transfer,new(request,preview.Token,null,false,Guid.NewGuid()){SchemaOnly=true,DraftOnly=true});
            Assert.True(status.State=="Succeeded",status.Error);
            definitionId=Assert.IsType<ExternalImportReport>(status.Report).DefinitionId;
        }
        using var reopenedStore=new ManagementStore(root);
        using var reopenedService=new Seamless.Management.Server.ManagementService(reopenedStore,null,startAuditWorker:false);
        var definition=reopenedService.GetDraft(owner,definitionId).Definition;
        Assert.True(ExternalTransferService.IsImportedDefinition(definition));
        Assert.False(ManagementStore.IsPlainDatabase(definition));
        var source=Assert.Single(definition.Source.Files).Text;
        Assert.DoesNotContain("GeneratedSchemaFingerprint",source);
        Assert.DoesNotContain("SqlDefaultCollation",source);
        Assert.DoesNotContain("RestoreTransactionalProcedure",source);
        Assert.Single(global::System.Text.RegularExpressions.Regex.Matches(source,@"partial class DatabaseContainer\b"));
        if(sourceDatabase=="db"){
            Assert.DoesNotContain("ColumnRules",source);
            Assert.DoesNotContain("PrimaryKeyRule",source);
            Assert.DoesNotContain("RoutineRules",source);
            Assert.DoesNotContain("IdentityColumns",source);
            Assert.DoesNotContain("UniqueKeyRules",source);
            Assert.DoesNotMatch(@"\bsp_creatediagram\s*\(",source);
            Assert.Contains("Collation(\"Japanese_CI_AS\")",source);
            Assert.DoesNotContain("using global::System.Linq;",source);
            Assert.DoesNotContain("using global::Seamless.Linq;",source);
            Assert.Contains("global::Seamless.Linq.Set.Of(new global::db.Functions.dbo.GetEmployees(1,2))",source);
            Assert.DoesNotContain("Name=\"FK_Table_2_Table_1\"",source);
            var compiler=new RuntimeCompiler();
            var schema=Assert.Single(Seamless.Management.DatabaseDesigner.ReadStructureClassParts(definition,"dbo",compiler.CompileSchemaForCodeAssistance));
            Assert.Contains("internal static partial class DatabaseGenerator",schema.Text);
            Assert.Contains("public DatabaseContainer(",schema.Text);
            Assert.Contains("struct Table_1",schema.Text);
            Assert.Contains("struct sysdiagrams",schema.Text);
            Assert.Contains("struct TextBuffer128",schema.Text);
            Assert.Contains("fn_diagramobjects()",schema.Text);
            Assert.Contains("record struct GetEmployees",schema.Text);
            Assert.True(schema.Text.IndexOf("namespace Tables",StringComparison.Ordinal)<schema.Text.IndexOf("namespace Extensions",StringComparison.Ordinal));
            using var scopeBuild=compiler.Compile(definition.Source with{Files=[new(schema.Path,schema.Text)]});
            Assert.True(scopeBuild.AssemblyBytes.Length>0,string.Join("\n",scopeBuild.Result.Diagnostics.Select(item=>item.Message)));
            var objects=Seamless.Management.DatabaseDesigner.Objects(definition).Where(item=>item.Schema=="dbo").ToArray();
            var tables=objects.Where(item=>item.Kind=="Table").ToArray();
            var functions=objects.Where(item=>item.Kind is "TableFunction" or "ScalarFunction").ToArray();
            foreach(var (targets,expected) in new[]{(tables,"struct Table_1"),(functions,"fn_diagramobjects()")}){
                var group=Seamless.Management.DatabaseDesigner.ReadObjectGroupSourceParts(definition,targets,compiler.CompileSchemaForCodeAssistance);
                Assert.Empty(group.Missing);
                var code=Assert.Single(group.Parts);
                Assert.Contains("public DatabaseContainer(",code.Text);
                Assert.Contains(expected,code.Text);
                Assert.DoesNotContain("partial class @DatabaseContainer",code.Text);
                using var groupBuild=compiler.Compile(definition.Source with{Files=[new(code.Path,code.Text)]});
                Assert.True(groupBuild.AssemblyBytes.Length>0,string.Join("\n",groupBuild.Result.Diagnostics.Select(item=>item.Message)));
            }
        }
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task AdventureWorksImportSavesSchemaAsUnpublishedDraft(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,
            "adventureworks-preview-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        using var projects=new SourceProjectService();
        var transfer=new ExternalTransferService(service,projects,new MemoryCredentials());
        var owner=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var request=new ExternalImportPreviewRequest(new("SqlServer",Connection!),"AdventureWorks2016","AdventureWorksPreviewOnly");
        var preview=await transfer.PreviewAsync(owner,request,CancellationToken.None);
        Assert.Contains(preview.Issues,issue=>issue.Code=="SQL_DATABASE_TRIGGER"&&issue.Difference.Contains("取り込み対象外",StringComparison.Ordinal));
        Assert.Contains(preview.Issues,issue=>issue.Code=="SQL_FULLTEXT_CATALOG"&&issue.Name=="AW2016FullTextCatalog");
        var fullTextTargets=preview.Issues.Where(issue=>issue.Code=="SQL_FULLTEXT_INDEX").Select(issue=>(issue.Schema,issue.Name)).Order();
        Assert.Equal(new[]{("HumanResources","JobCandidate"),("Production","Document"),("Production","ProductReview")},fullTextTargets);
        Assert.Contains(preview.Tables,table=>table.Schema=="Production"&&table.Name=="WorkOrder");
        Assert.DoesNotContain(preview.Issues,issue=>issue.Schema=="Production"&&issue.Name=="WorkOrder"&&issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED");
        Assert.DoesNotContain(preview.Issues,issue=>issue.Schema=="Sales"&&issue.Name=="Customer"&&issue.Column=="AccountNumber"
            &&issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED");
        Assert.DoesNotContain(preview.Issues,issue=>issue.Schema=="Sales"&&issue.Name=="SalesOrderHeader"&&issue.Column=="SalesOrderNumber"
            &&issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED");
        var status=await RunAsync(transfer,new(request,preview.Token,null,false,Guid.NewGuid()){SchemaOnly=true,DraftOnly=true});
        Assert.True(status.State=="Succeeded",status.Error);
        var report=Assert.IsType<ExternalImportReport>(status.Report);
        Assert.Equal(0,report.Version);
        Assert.Null(service.FindDatabaseDefinition(owner,request.TargetDatabase));
        var draft=service.GetDraft(owner,report.DefinitionId);
        Assert.Equal(draft.Revision,report.DraftRevision);
        Assert.Single(service.UnpublishedDatabases(owner).Items,item=>item.Definition.Id==report.DefinitionId);
        var file=Assert.Single(draft.Definition.Source.Files);
        var text=file.Text;
        Assert.True(draft.Definition.IsSqlImport);
        Assert.DoesNotContain("GeneratedSchemaFingerprint",text);
        Assert.DoesNotContain("SqlDatabaseTriggers=",text);
        Assert.DoesNotContain("SqlDatabaseSecurity SqlDatabaseSecurity=",text);
        Assert.DoesNotContain("SqlFullTextCatalog SqlFullText=",text);
        Assert.DoesNotContain("SqlAliasCatalog SqlAliases=",text);
        Assert.DoesNotContain("Kind=\"CheckExpression\"",text);
        Assert.Contains("bool CK_ProductInventory_Shelf(",text);
        Assert.DoesNotContain("AuthoredBody",text);
        Assert.DoesNotContain("__SqlTableRules",text);
        Assert.DoesNotContain("__TranslatedSqlView",text);
        Assert.DoesNotContain("new(nameof(StateProvinceCode))",text);
        Assert.DoesNotContain("new(nameof(CultureID))",text);
        Assert.DoesNotContain("new(nameof(SetupHours))",text);
        Assert.Contains("FixedDecimal<global::AdventureWorks2016.DecimalFormats.P8S2> PerAssemblyQty{get;}",text);
        Assert.Contains("FixedDecimal<global::AdventureWorks2016.DecimalFormats.P9S4>? ActualResourceHrs{get;}",text);
        Assert.DoesNotContain("new(nameof(PerAssemblyQty)){",text);
        Assert.DoesNotContain("new(nameof(ActualResourceHrs)){",text);
        Assert.Contains("TableIndexRule[] IndexRules",text);
        Assert.Contains("new(global::AdventureWorks2016.TableRules.Production.SqlServer.WorkOrder.iWorkOrder,[global::Seamless.Database.TableTriggerEvent.Insert])",text);
        Assert.DoesNotContain("#error SQL の計算式を変換できません (Customer.AccountNumber)",text);
        Assert.Contains("__ImportedScalar_ufnLeadingZeros(this.CustomerID)",text);
        Assert.DoesNotContain("__ImportedScalar_ufnGetAccountingStartDate",text);
        Assert.DoesNotContain("__ImportedScalar_ufnGetAccountingEndDate",text);
        Assert.DoesNotContain("#error SQL の計算式を変換できません (SalesOrderHeader.SalesOrderNumber)",text);
        Assert.Contains("IntegerToUnicodeString(this.SalesOrderID,23)",text);
        Assert.Contains("\nnamespace AdventureWorks2016{\n",text);
        var syntax=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit(text);
        var rootNamespace=Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(Assert.Single(syntax.Members));
        Assert.Single(rootNamespace.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>(),
            type=>type.Identifier.ValueText=="DatabaseContainer");
        var tables=rootNamespace.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>().Single(item=>item.Name.ToString()=="Tables");
        var sales=tables.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>().Single(item=>item.Name.ToString()=="Sales");
        var lines=Microsoft.CodeAnalysis.Text.SourceText.From(text).Lines;
        Assert.Equal(4,lines.GetLinePosition(tables.SpanStart).Character);
        Assert.Equal(8,lines.GetLinePosition(sales.SpanStart).Character);
        var schema=Assert.Single(Seamless.Management.DatabaseDesigner.ReadStructureClassParts(draft.Definition,"HumanResources"));
        Assert.Contains("global::AdventureWorks2016.Schemas.HumanResources HumanResources{get;}",schema.Text);
        Assert.Contains("namespace Schemas{",schema.Text);
        Assert.Contains("class HumanResources(",schema.Text);
        const string departmentEntrance="public partial global::Seamless.Database.Table<global::AdventureWorks2016.Keys.HumanResources.Department,global::AdventureWorks2016.Tables.HumanResources.Department> Department{get;}";
        Assert.Contains(departmentEntrance,schema.Text);
        Assert.DoesNotContain("namespace Tables{",schema.Text);
        var schemaNames=new[]{"HumanResources","Person","Production","Purchasing","Sales","dbo"};
        var group=Seamless.Management.DatabaseDesigner.ReadSchemaGroupSourceParts(draft.Definition,schemaNames);
        Assert.Empty(group.Missing);
        var groupSource=Assert.Single(group.Parts).Text;
        foreach(var name in schemaNames){
            Assert.Contains($"global::AdventureWorks2016.Schemas.{name} {name}{{get;}}",groupSource);
            Assert.Contains($"class {name}(",groupSource);
        }
        Assert.Contains(departmentEntrance,groupSource);
        Assert.StartsWith("#nullable enable\n#pragma warning disable CS8981",groupSource);
        Assert.DoesNotContain("namespace Tables{",groupSource);
        Assert.DoesNotContain("GeneratedSchemaFingerprint",groupSource);
        var relationships=Assert.Single(Seamless.Management.DatabaseDesigner.ReadRelationshipSourceParts(draft.Definition,null));
        Assert.Contains("struct Employee",relationships.Text);
        Assert.Contains("struct PurchaseOrderHeader",relationships.Text);
        var employeeRelationship=Assert.Single(Seamless.Management.DatabaseDesigner.ReadRelationshipSourceParts(draft.Definition,"HumanResources.Employee"));
        Assert.Contains("struct Employee",employeeRelationship.Text);
        Assert.Contains("ForeignKey<",employeeRelationship.Text);
        Assert.DoesNotContain("struct PurchaseOrderHeader",employeeRelationship.Text);
        Assert.All(syntax.GetDiagnostics(),diagnostic=>Assert.Equal("CS1029",diagnostic.Id));
        Assert.Same(draft.Definition,ExternalTransferService.PrepareImportedDefinition(draft.Definition));
        var irregular=text.Replace("\n    namespace Tables{", "\nnamespace Tables{",StringComparison.Ordinal);
        Assert.NotEqual(text,irregular);
        var pastDraft=draft.Definition with{Source=draft.Definition.Source with{Files=[file with{Text=irregular}]}};
        Assert.Equal(text,Assert.Single(ExternalTransferService.PrepareImportedDefinition(pastDraft).Source.Files).Text);
        Assert.Contains("InlineArray(",text);
        var position=text.IndexOf(" OrganizationLevel=>",StringComparison.Ordinal);
        Assert.True(position>=0);
        var editorCompiler=new Seamless.Management.Server.RuntimeCompiler();
        Assert.NotNull(new CSharpCodeCompletion().Hover(draft.Definition.Source,file.Path,position+1,editorCompiler.CompileSchemaForCodeAssistance));
        var duplicate=await RunAsync(transfer,new(request,preview.Token,null,false,Guid.NewGuid()){SchemaOnly=true,DraftOnly=true});
        Assert.Equal("Failed",duplicate.State);
        Assert.Equal(draft.Revision,service.GetDraft(owner,report.DefinitionId).Revision);
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public Task NorthwindManagerImportBuildsUnderSdkPolicies()=>ManagerImportBuildsUnderSdkPolicies("Northwind");

    // 見本の DB を取り込んだ C# は、使用制限の付いた Manager の組み立てを通る。
    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SampleDatabasesCompileInManager(){
        var errors=await Task.WhenAll(new[]{"AdventureWorks2016","AdventureWorks2016_EXT","Northwind","pubs","TPC_C","WideWorldImporters","WideWorldImportersDW"}.Select(async database=>{
            var connection=new SqlConnectionStringBuilder(Connection){InitialCatalog=database}.ConnectionString;
            var catalog=await new Seamless.Database.SqlServer.SqlServerCatalogReader(connection).ReadForTransferAsync();
            var output=CSharpDatabaseGenerator.GenerateManagedImport(catalog,
                new ViewImportOptions(new Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true});
            using var build=new RuntimeCompiler().Compile(new("sample-"+database.ToLowerInvariant(),[..output.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content))],[]));
            return build.AssemblyBytes.Length>0?[]:build.Result.Diagnostics.Where(static item=>item.Severity=="Error").Select(item=>$"{database}: {item.Code} {item.Message} | {(item.Path is{} path?Near(output.Files.Single(file=>file.RelativePath==path).Content,item.Start):"")}").DefaultIfEmpty(database).ToArray();
        }));
        Assert.True(errors.All(static items=>items.Length==0),string.Join("\n",errors.SelectMany(static items=>items.Take(40))));

        static string Near(string source,int start)=>source[Math.Max(0,start-80)..Math.Min(source.Length,start+120)].ReplaceLineEndings(" ");
    }

    private static async Task ManagerImportBuildsUnderSdkPolicies(string database){
        var connection=new SqlConnectionStringBuilder(Connection){InitialCatalog=database}.ConnectionString;
        var catalog=await new Seamless.Database.SqlServer.SqlServerCatalogReader(connection).ReadForTransferAsync();
        var output=CSharpDatabaseGenerator.GenerateManagedImport(catalog,
            new ViewImportOptions(new Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var generatedText=Assert.Single(output.Files).Content;
        Assert.DoesNotContain("SqlDatabaseSecurity SqlDatabaseSecurity=",generatedText);
        Assert.DoesNotContain("SqlDatabaseTriggers=",generatedText);
        Assert.DoesNotContain("SqlFullTextCatalog SqlFullText=",generatedText);
        if(catalog.ImportedSqlDatabaseSecurity is not null){
            Assert.Contains(output.Compatibility,issue=>issue.Code=="SQL_DATABASE_SECURITY"&&issue.Difference.Contains("取り込み対象外",StringComparison.Ordinal));
        }
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"import-policy-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        var source=new SourceSnapshot("import-policy",output.Files.Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]);
        var definition=new Definition("import-policy",database,DefinitionKind.Database,output.TypeFullName,"",source);
        using var build=new DraftSdkBuilder(store.SdkBuildWorkRoot,store.SourceBuilds,store.UsesDefaultBuildWorkRoot).Build(definition);
        var errors=build.Result.Diagnostics.Where(item=>item.Severity=="Error").Select(item=>{
            var text=source.Files.FirstOrDefault(file=>file.Path==item.Path)?.Text;
            if(text is null||item.Start<0||item.Start>=text.Length){return $"{item.Code} {item.Path}: {item.Message}";}
            var first=Math.Max(text.LastIndexOf('\n',item.Start)+1,item.Start-90);
            var end=Math.Min(text.Length,item.Start+140);
            var excerpt=text[first..item.Start]+"⟦"+text[item.Start..end].Split('\n',2)[0];
            return $"{item.Code} {item.Path} ({item.Start}): {item.Message}\n{excerpt}";
        }).ToArray();
        Assert.True(build.AssemblyBytes.Length>0&&errors.Length==0,string.Join("\n",errors));
        if(database=="AdventureWorks2016"){
            Assert.DoesNotContain("ColumnRules=",generatedText);
            Assert.DoesNotContain("RoutineRules=",generatedText);
            Assert.DoesNotContain("__SqlXmlCollections",generatedText);
            var context=new ManagedLoadContext(imported:build.ImportedBuild);
            try{
                using var image=new MemoryStream(build.AssemblyBytes,false);
                var type=context.LoadFromStream(image).GetType(output.TypeFullName,throwOnError:true)!;
                var published=Seamless.Database.Transfer.SeamlessCatalogReader.Read(type).Catalog;
                Assert.Equal(catalog.XmlSchemaCollections.OrderBy(item=>(item.Schema,item.Name)),
                    published.XmlSchemaCollections.OrderBy(item=>(item.Schema,item.Name)));
                var sourceXml=catalog.Schemas.SelectMany(schema=>schema.Tables.SelectMany(table=>table.Columns
                    .Where(column=>column.Type.XmlSchemaCollectionName is not null)
                    .Select(column=>(schema.Name,table.Name,column.Name,Sql:SqlServerSchemaScript.TypeText(column.Type))))).ToArray();
                Assert.Equal(6,sourceXml.Length);
                foreach(var (schema,table,column,sql) in sourceXml){
                    var typeOfColumn=published.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==table)
                        .Columns.Single(item=>item.Name==column).Type;
                    Assert.Equal(sql,SqlServerSchemaScript.TypeText(typeOfColumn));
                    Assert.NotNull(SchemaXml.Binding(typeOfColumn.RuntimeType!));
                }
                var inferredRoutines=new Dictionary<string,string>{
                    ["ufnGetAccountingStartDate"]="datetime2(7)",["ufnGetAccountingEndDate"]="datetime2(7)",
                    ["ufnGetProductDealerPrice"]="money",["ufnGetProductListPrice"]="money",["ufnGetProductStandardCost"]="money",
                    ["ufnGetDocumentStatusText"]="nvarchar(max)",["ufnGetPurchaseOrderStatusText"]="nvarchar(max)",["ufnGetSalesOrderStatusText"]="nvarchar(max)"
                };
                foreach(var name in inferredRoutines.Keys){
                    Assert.Null(SqlRoutineSignatures.Find(type,"dbo",name));
                }
                string[] noCountProcedures=["uspGetBillOfMaterials","uspGetWhereUsedProductID","uspGetEmployeeManagers","uspGetManagerEmployees"];
                foreach(var name in noCountProcedures){
                    Assert.Null(SqlRoutineSignatures.Find(type,"dbo",name));
                }
                Assert.Null(SqlRoutineSignatures.Find(type,"dbo","uspPrintError"));
                Assert.Null(SqlRoutineSignatures.Find(type,"dbo","uspLogError"));
                Assert.Null(SqlRoutineSignatures.Find(type,"dbo","ufnLeadingZeros"));
                const string contactFunction="ufnGetContactInformation";
                Assert.Null(SqlRoutineSignatures.Find(type,"dbo",contactFunction));
                var emissionErrors=new List<string>();
                var emitted=Seamless.Database.Compilation.PublishedSqlObjects.ReadObjects(type,published,[],
                    inferredRoutines.Keys.Concat(noCountProcedures).Append(contactFunction).Select(name=>("dbo",name)).ToArray(),CancellationToken.None,
                    previewErrors:emissionErrors);
                var contacts=Assert.Single(emitted,item=>item.Definition.Name==contactFunction);
                Assert.Contains("[FirstName] nvarchar(50)",contacts.Definition.Definition,StringComparison.OrdinalIgnoreCase);
                foreach(var (name,returnType) in inferredRoutines){
                    Assert.DoesNotContain(emissionErrors,error=>error.Contains("dbo."+name+" ",StringComparison.Ordinal)
                        ||error.Contains("dbo."+name+" —",StringComparison.Ordinal));
                    var function=Assert.Single(emitted,item=>item.Definition.Name==name);
                    Assert.Contains("RETURNS "+returnType,function.Definition.Definition,StringComparison.OrdinalIgnoreCase);
                }
                foreach(var name in noCountProcedures){
                    var procedure=Assert.Single(emitted,item=>item.Definition.Name==name);
                    Assert.Contains("SET NOCOUNT ON;",procedure.Definition.Definition,StringComparison.Ordinal);
                }
                var originalTriggers=catalog.ImportedSqlDatabaseTriggers??[];
                Assert.Contains(originalTriggers,trigger=>trigger.Program is not null);
                Assert.Null(published.ImportedSqlDatabaseTriggers);
                Assert.Null(published.ImportedSqlDatabaseSecurity);
                Assert.Null(published.ImportedSqlFullText);
                Assert.Null(published.ImportedSqlAliases);
                var exportCatalog=Seamless.Database.Compilation.PublishedSqlObjects.BindAuthoredTableRules(type,published,CancellationToken.None);
                var inventory=exportCatalog.Schemas.Single(schema=>schema.Name=="Production").Tables.Single(table=>table.Name=="ProductInventory");
                var workOrder=exportCatalog.Schemas.Single(schema=>schema.Name=="Production").Tables.Single(table=>table.Name=="WorkOrder");
                var updateWorkOrder=Assert.Single(workOrder.Triggers,trigger=>trigger.Name=="uWorkOrder");
                Assert.True(updateWorkOrder.UsesAuthoredTriggerBody);
                Assert.NotNull(updateWorkOrder.CompiledBody);
                Assert.Equal(Microsoft.SqlServer.TransactSql.ScriptDom.TriggerActionType.Update,Assert.Single(updateWorkOrder.Program!.Events));
                var employee=exportCatalog.Schemas.Single(schema=>schema.Name=="HumanResources").Tables.Single(table=>table.Name=="Employee");
                var deleteEmployee=Assert.Single(employee.Triggers,trigger=>trigger.Name=="dEmployee");
                Assert.True(deleteEmployee.IsInsteadOf);
                Assert.True(deleteEmployee.Program!.NotForReplication);
                var shelf=Assert.Single(inventory.CheckConstraints,rule=>rule.Name=="CK_ProductInventory_Shelf");
                Assert.Equal(SqlConstraintOperation.Or,shelf.Expression?.Operation);
                Assert.Equal(SqlConstraintOperation.Like,shelf.Expression?.Left?.Operation);
                var department=exportCatalog.Schemas.Single(schema=>schema.Name=="HumanResources").Tables.Single(table=>table.Name=="Department");
                Assert.Equal("PK_Department",department.PrimaryKey!.Name);
                Assert.Equal(new[]{new KeyColumnCatalog("DepartmentID",false)},department.PrimaryKey.Columns);
                var modified=department.Columns.Single(column=>column.Name=="ModifiedDate");
                Assert.Equal("datetime2(7)",SqlServerSchemaScript.TypeText(modified.Type));
                // datetime2 の列へ入れる DateTime.Now は、SYSDATETIME() へ戻る。
                Assert.Equal(SqlConstraintOperation.SysDateTime,modified.DefaultExpression?.Operation);
                var departmentDdl=Assert.Single(SqlServerSchemaScript.Create(new("DepartmentExport",[new("HumanResources",[department])])).Tables);
                Assert.Contains("[ModifiedDate] datetime2(7)",departmentDdl);
                Assert.Contains("SYSDATETIME()",departmentDdl,StringComparison.OrdinalIgnoreCase);
                Assert.Contains("CONSTRAINT [PK_Department] PRIMARY KEY CLUSTERED ([DepartmentID] ASC)",departmentDdl);
                var purchases=exportCatalog.Schemas.Single(schema=>schema.Name=="Purchasing").Tables.Single(table=>table.Name=="PurchaseOrderHeader");
                var total=purchases.Columns.Single(column=>column.Name=="TotalDue");
                Assert.NotNull(total.ComputedExpression);
                Assert.False(total.IsComputedPersisted);
                Assert.Contains(purchases.Triggers,trigger=>trigger.Name=="uPurchaseOrderHeader"&&trigger.Program is not null);
                Assert.Equal(originalTriggers.Select(trigger=>trigger.Name).Order(),
                    output.Compatibility.Where(issue=>issue.Code=="SQL_DATABASE_TRIGGER").Select(issue=>issue.Name).Order());
                var sales=published.Schemas.Single(schema=>schema.Name=="Sales");
                var commission=sales.Tables.Single(table=>table.Name=="SalesPerson").Columns.Single(column=>column.Name=="CommissionPct");
                Assert.Equal(typeof(Seamless.Database.SqlServer.Types.SmallMoney),commission.Type.RuntimeType);
                Assert.Equal("smallmoney",SqlServerSchemaScript.TypeText(commission.Type));
                var customers=sales.Tables.Single(table=>table.Name=="Customer");
                var orders=sales.Tables.Single(table=>table.Name=="SalesOrderHeader");
                Assert.Equal("ISNULL(('AW'+[dbo].[ufnLeadingZeros]([CustomerID])),'')",customers.Columns.Single(column=>column.Name=="AccountNumber").ComputedDefinition);
                Assert.Equal("ISNULL((N'SO'+CONVERT(nvarchar(23),[SalesOrderID])),N'*** ERROR ***')",orders.Columns.Single(column=>column.Name=="SalesOrderNumber").ComputedDefinition);

            }finally{context.Unload();}
        }
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task AdventureWorksCapturePreservesTypedXml(){
        var connection=new SqlConnectionStringBuilder(Connection){InitialCatalog="AdventureWorks2016",Pooling=false}.ConnectionString;
        var catalog=await new Seamless.Database.SqlServer.SqlServerCatalogReader(connection,analyzeRoutines:false).ReadAsync();
        var table=CSharpDatabaseGenerator.Generate(catalog).Tables.Single(item=>item.SourceSchema=="HumanResources"&&item.SourceTable=="JobCandidate");
        var id=table.Columns.Single(column=>column.SourceName=="JobCandidateID");
        var resume=table.Columns.Single(column=>column.SourceName=="Resume");
        Assert.Equal("HRResumeSchemaCollection",resume.Type.XmlSchemaCollectionName);
        table=table with{Columns=[id,resume]};
        using var source=new Seamless.Database.SqlServer.SqlServerImportSource(connection,[table],consistentRead:true);
        var expected=source.ReadVerificationRows(table).Select(row=>new StagedResume((int)row[0]!,(string?)row[1])).OrderBy(row=>row.Id).ToArray();
        Assert.Contains(expected,row=>!string.IsNullOrEmpty(row.Resume));
        source.StageForImport(catalog,()=>false,(_,_)=>{},CancellationToken.None);
        var actual=source.ReadTable<StagedResume>(new(table.ObjectName)).OrderBy(row=>row.Id).ToArray();
        Assert.Equal(expected.Select(row=>row.Id),actual.Select(row=>row.Id));
        for(var index=0;index<expected.Length;index++){
            Assert.True(string.Equals(expected[index].Resume,actual[index].Resume,StringComparison.Ordinal),$"XML differs for JobCandidateID {expected[index].Id}.");
        }
    }

    private sealed record StagedResume(int Id,string? Resume);

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public Task ImportedSecurityPredicatesMatchSqlServerResults()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"security-predicates-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,
            GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=256L<<20},[]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var server=Guid.NewGuid();
        var owner=new SecuritySubjectId(issuer.Id,"predicate-owner");
        var manager=new SecuritySubjectId(issuer.Id,"predicate-manager");
        var salesperson=new SecuritySubjectId(issuer.Id,"predicate-salesperson");
        var website=new SecuritySubjectId(issuer.Id,"predicate-website");
        var resources=new List<SecurityResource>{new(server,null,SecurityResourceKind.Server,"host")};
        var databaseIds=new Dictionary<string,Guid>(StringComparer.OrdinalIgnoreCase);
        var objectIds=new Dictionary<(string Database,string Schema,string Name),Guid>();
        var readerGrants=new List<PermissionRule>();
        var adventure=await ReadDefinition("AdventureWorks2016_EXT","Security","customerAccessPredicate","Sales","CustomerPII","TerritoryID",[
            ("HumanResources","Employee",["BusinessEntityID","LoginID"]),("Sales","SalesPerson",["BusinessEntityID","TerritoryID"])
        ]);
        var wideWorld=await ReadDefinition("WideWorldImporters","Application","DetermineCustomerAccess","Sales","Customers","DeliveryCityID",[
            ("Application","Cities",["CityID","StateProvinceID"]),("Application","StateProvinces",["StateProvinceID","SalesTerritory"])
        ]);
        var creator=new SecurityRole(Guid.NewGuid(),"creator",[new(server,SecurityPermission.CreateDatabase),..readerGrants]);
        var predicateReader=new SecurityRole(Guid.NewGuid(),"predicate fixture reader",readerGrants);
        using var policy=new AuthorizationManager(new(1,resources,[creator,predicateReader],[
            new(owner,SecurityPrincipalKind.User,creator.Id),new(manager,SecurityPrincipalKind.User,predicateReader.Id),
            new(salesperson,SecurityPrincipalKind.User,predicateReader.Id),new(website,SecurityPrincipalKind.User,predicateReader.Id)
        ]));
        var now=DateTimeOffset.UtcNow;
        await using var wideSql=new SqlConnection(Source(wideWorld.Name));
        await wideSql.OpenAsync();
        using var sourceIdentity=new SqlCommand("SELECT ORIGINAL_LOGIN()",wideSql);
        var ownerLogin=Assert.IsType<string>(await sourceIdentity.ExecuteScalarAsync());
        using(var ownerSession=policy.CreateSession(new AuthenticatedIdentity(owner,owner.Value,[],now.AddHours(1),now)))
        using(var operation=ownerSession.BeginOperation()){
            await Import(adventure);
            await Import(wideWorld);

            async Task Import(DatabaseCatalog definition){
                await gateway.Transactions.CreateDatabaseAsync(definition,operation,server,
                    (_,generated)=>new Seamless.Database.SqlServer.SqlServerImportSource(Source(definition.Name),generated.Tables,consistentRead:true),
                    verifyInitialData:(_,source,_)=>((Seamless.Database.SqlServer.SqlServerImportSource)source).Complete());
            }
        }
        var authorization=new HttpGatewayAuthorization(verifier,(identity,_)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation());
        },name=>databaseIds.TryGetValue(name,out var id)?id:null,TableResource,
            (adapter,_,schema,name)=>ObjectResource(adapter,schema,name)){
            OwnerRegistry=gateway.Databases,
            SqlLogins=new Dictionary<SecuritySubjectId,string>{
                {owner,ownerLogin},{manager,"ManagerProbe"},{salesperson,"SalesProbe"},{website,"Website"}
            }
        };
        using var tds=TdsServer.CreateAuthenticated(0,new(gateway.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        await using var adventureSql=new SqlConnection(Source(adventure.Name));
        await adventureSql.OpenAsync();
        await using var adventureOwner=await Connect(owner,adventure.Name);
        const string adventureCount="SELECT COUNT(*) FROM Security.customerAccessPredicate(@input)";
        foreach(var territory in new int?[]{null,-1,1,4}){
            Assert.Equal(await Count(adventureSql,adventureCount,territory),await Count(adventureOwner,adventureCount,territory));
        }
        await Execute(adventureOwner,"CREATE USER amy0 FOR LOGIN ManagerProbe");
        await Execute(adventureOwner,"CREATE USER michael9 FOR LOGIN SalesProbe");
        await Execute(adventureOwner,"CREATE ROLE SalesManagers");
        await Execute(adventureOwner,"CREATE ROLE SalesPersons");
        await Execute(adventureOwner,"ALTER ROLE SalesManagers ADD MEMBER amy0");
        await Execute(adventureOwner,"ALTER ROLE SalesPersons ADD MEMBER michael9");
        foreach(var (subject,user) in new[]{(manager,"amy0"),(salesperson,"michael9")}){
            await using var target=await Connect(subject,adventure.Name);
            var visible=await VisibleTerritories(adventureSql,user);
            using var command=new SqlCommand("SELECT DISTINCT TerritoryID FROM Sales.CustomerPII",adventureSql);
            await using var rows=await command.ExecuteReaderAsync();
            var inputs=new List<int?>();
            while(await rows.ReadAsync()){inputs.Add(rows.IsDBNull(0)?null:rows.GetInt32(0));}
            Assert.NotEmpty(inputs);
            Assert.NotEmpty(visible);
            foreach(var territory in inputs){
                Assert.Equal(visible.Contains(territory),await HasRows(target,"Security.customerAccessPredicate",territory));
            }
        }
        await using var wideOwner=await Connect(owner,wideWorld.Name);
        const string cityCount="SELECT COUNT(*) FROM Application.DetermineCustomerAccess(@input)";
        foreach(var city in new int?[]{null,-1,1,2}){
            Assert.Equal(await Count(wideSql,cityCount,city),await Count(wideOwner,cityCount,city));
        }
        await Execute(wideOwner,"CREATE USER WebsiteReader FOR LOGIN Website");
        await using var wideWebsite=await Connect(website,wideWorld.Name);
        using var cityCommand=new SqlCommand("""
            SELECT TOP(1) c.CityID,sp.SalesTerritory FROM Application.Cities c JOIN Application.StateProvinces sp
            ON c.StateProvinceID=sp.StateProvinceID WHERE sp.SalesTerritory IS NOT NULL ORDER BY c.CityID
            """,wideSql);
        int cityId;string salesTerritory;
        await using(var rows=await cityCommand.ExecuteReaderAsync()){
            Assert.True(await rows.ReadAsync());
            cityId=rows.GetInt32(0);salesTerritory=rows.GetString(1);
        }
        Assert.False(await HasRows(wideWebsite,"Application.DetermineCustomerAccess",cityId));
        using var set=new SqlCommand("EXEC sys.sp_set_session_context N'SalesTerritory',@territory",wideWebsite);
        set.Parameters.Add("@territory",global::System.Data.SqlDbType.NVarChar,50).Value=salesTerritory.ToLowerInvariant();
        await set.ExecuteNonQueryAsync();
        Assert.True(await HasRows(wideWebsite,"Application.DetermineCustomerAccess",cityId));
        Assert.False(await HasRows(wideWebsite,"Application.DetermineCustomerAccess",-1));

        async Task<DatabaseCatalog> ReadDefinition(string database,string routineSchema,string routineName,string targetSchema,string targetTable,string argument,
            (string Schema,string Table,string[] Columns)[] selected){
            var original=await new Seamless.Database.SqlServer.SqlServerCatalogReader(Source(database)).ReadForTransferAsync();
            var policies=original.ImportedSqlSecurityPolicies!.Where(policy=>policy.IsEnabled)
                .SelectMany(policy=>policy.Predicates).Where(predicate=>predicate.Schema==targetSchema&&predicate.Table==targetTable).ToArray();
            Assert.Contains(policies,predicate=>predicate.BlocksWrite);
            Assert.Contains(policies,predicate=>!predicate.BlocksWrite);
            foreach(var predicate in policies){
                Assert.True(Seamless.Database.SqlServer.SqlServerSecurityPredicateBinding.TryBind(original,predicate,out var binding,out var reason),reason);
                Assert.Equal(routineSchema,binding!.Routine.SchemaName);
                Assert.Equal(routineName,binding.Routine.Name);
                Assert.Equal(argument,Assert.Single(binding.Arguments).Name);
            }
            var schemas=new List<SchemaCatalog>();
            var db=Guid.NewGuid();databaseIds.Add(database,db);
            resources.Add(new(db,server,SecurityResourceKind.Database,database));
            readerGrants.Add(new(db,SecurityPermission.Discover));
            foreach(var schema in original.Schemas.Where(schema=>schema.Name==routineSchema||selected.Any(item=>item.Schema==schema.Name))){
                var schemaId=Guid.NewGuid();
                resources.Add(new(schemaId,db,SecurityResourceKind.Schema,schema.Name));
                var tables=new List<TableCatalog>();
                foreach(var item in selected.Where(item=>item.Schema==schema.Name)){
                    var table=schema.Tables.Single(table=>table.Name==item.Table);
                    var columns=table.Columns.Where(column=>item.Columns.Contains(column.Name)).Select((column,index)=>column with{Ordinal=index}).ToArray();
                    Assert.Equal(item.Columns.Length,columns.Length);
                    tables.Add(new(table.Name,columns,table.PrimaryKey));
                    Grant(schemaId,schema.Name,table.Name,SecurityResourceKind.Table);
                }
                var routines=schema.Name==routineSchema?new[]{schema.Routines.Single(routine=>routine.Name==routineName)}:[];
                if(routines.Length>0){Grant(schemaId,schema.Name,routineName,SecurityResourceKind.TableFunction);}
                schemas.Add(new(schema.Name,tables,routines:routines));
            }
            return new(database,schemas,original.DefaultCollation);

            void Grant(Guid schemaId,string schema,string name,SecurityResourceKind kind){
                var target=Guid.NewGuid();objectIds.Add((database,schema,name),target);
                resources.Add(new(target,schemaId,kind,name));
                readerGrants.Add(new(target,SecurityPermission.Discover|SecurityPermission.Read));
            }
        }
        string Source(string database)=>new SqlConnectionStringBuilder(Connection){InitialCatalog=database}.ConnectionString;
        Guid? ObjectResource(IDatabaseAdapter adapter,string schema,string name)
            =>adapter is InProcessDatabaseAdapter{SourceCatalog:{} source}&&objectIds.TryGetValue((source.Name,schema,name),out var id)?id:null;
        Guid? TableResource(IDatabaseAdapter adapter,int id){
            var table=adapter.GetTables().SingleOrDefault(table=>table.StableObjectId==id);
            return table is null?null:ObjectResource(adapter,table.SchemaName,table.TableName);
        }
        async Task<SqlConnection> Connect(SecuritySubjectId subject,string database){
            var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=database,
                Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=30};
            settings["Server Certificate"]=pin;
            var connection=new SqlConnection(settings.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")};
            try{await connection.OpenAsync();return connection;}catch{await connection.DisposeAsync();throw;}
        }
        static async Task<int> Count(SqlConnection connection,string sql,int? input){
            using var command=new SqlCommand(sql,connection);
            command.Parameters.Add("@input",global::System.Data.SqlDbType.Int).Value=(object?)input??DBNull.Value;
            return Assert.IsType<int>(await command.ExecuteScalarAsync());
        }
        static async Task<bool> HasRows(SqlConnection connection,string function,int? input){
            using var command=new SqlCommand($"SELECT CASE WHEN EXISTS(SELECT 1 FROM {function}(@input)) THEN 1 ELSE 0 END",connection);
            command.Parameters.Add("@input",global::System.Data.SqlDbType.Int).Value=(object?)input??DBNull.Value;
            return Convert.ToInt32(await command.ExecuteScalarAsync(),global::System.Globalization.CultureInfo.InvariantCulture)==1;
        }
        static async Task Execute(SqlConnection connection,string sql){
            using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
        static async Task<HashSet<int?>> VisibleTerritories(SqlConnection source,string user){
            await Execute(source,"EXECUTE AS USER=N'"+user.Replace("'","''")+"'");
            try{
                using var command=new SqlCommand("SELECT DISTINCT TerritoryID FROM Sales.CustomerPII",source);
                await using var rows=await command.ExecuteReaderAsync();
                var result=new HashSet<int?>();
                while(await rows.ReadAsync()){result.Add(rows.IsDBNull(0)?null:rows.GetInt32(0));}
                return result;
            }finally{await Execute(source,"REVERT");}
        }
    });

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task InterruptedGatewayImportExposesDisabledConstraintsInSql(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"partial-gateway-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=256L<<20,TemporaryStorageLimitBytes=32L<<20,PageSize=64<<10,SegmentSize=1<<20,MemorySize=1<<20};
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[]);
        var server=Guid.NewGuid();
        var subject=new SecuritySubjectId(Guid.NewGuid(),"importer");
        var role=new SecurityRole(Guid.NewGuid(),"creator",[new(server,SecurityPermission.CreateDatabase)]);
        using var manager=new AuthorizationManager(new(1,[new(server,null,SecurityResourceKind.Server,"server")],[role],[new(subject,SecurityPrincipalKind.User,role.Id)]));
        using var session=manager.CreateSession(new(subject,"importer",[],DateTimeOffset.UtcNow.AddHours(1),DateTimeOffset.UtcNow));
        ExternalTransferService transfer=null!;
        transfer=new(null,null,new MemoryCredentials(),status=>{
            if(status is{Phase:"LoadingInterruptible",Rows:>0}&&status.Table!.Contains("Order",StringComparison.Ordinal)){
                transfer.DecideGateway(subject,new(status.OperationId,ImportDecision.Pause));
            }else if(status.Phase=="Paused"){transfer.DecideGateway(subject,new(status.OperationId,ImportDecision.KeepRows));}
            else if(status.Phase=="ForeignKeyViolations"){transfer.DecideGateway(subject,new(status.OperationId,ImportDecision.DisableViolations));}
        });
        var request=new ExternalImportPreviewRequest(new("SqlServer",Connection!),"Northwind","PartialGateway");
        using var previewLease=session.BeginOperation();
        var preview=await transfer.PreviewGatewayAsync(gateway.Transactions,previewLease,request,CancellationToken.None);
        var started=transfer.StartGateway(gateway.Transactions,session.BeginTransaction(),new(request,preview.Token,null,false,Guid.NewGuid()){AllowPartialImport=true});
        await transfer.WaitForGatewayImportsAsync().WaitAsync(TimeSpan.FromMinutes(8));
        var status=transfer.GatewayStatus(started.OperationId,subject);
        Assert.True(status.State=="Succeeded",status.Error);
        var disabled=status.Report!.DisabledForeignKeys;
        Assert.NotEmpty(disabled);
        var engine=new SqlExecutionEngine(gateway.Databases);
        using var sql=new SessionContext(1201,request.TargetDatabase);
        var rows=engine.Execute("SELECT name,is_disabled,is_not_trusted FROM sys.foreign_keys",sql).Rows.ToArray();
        Assert.Equal(disabled.Select(key=>key.Name).Order().ToArray(),rows.Where(row=>(bool)row[1]!).Select(row=>(string)row[0]!).Order().ToArray());
        Assert.All(rows.Where(row=>(bool)row[1]!),row=>Assert.Equal(true,row[2]));
        Assert.Contains(rows,row=>Equals(row[1],false));
    }
    [Fact]
    public void PartialImportKeepsUniqueKeysAndScopesDisabledForeignKeysBySchemaAndTable(){
        var foreign=new ForeignKeyCatalog("FK_Parent","dbo","Parent",[("ParentId","Id")],"NO_ACTION","NO_ACTION");
        var other=foreign with{Name="FK_Second"};
        var child=new TableCatalog("Child",[],new("PK_Child",[new("Id",false)]),[new("UQ_Code",[new("Code",false)])],[foreign,other]);
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[child]),new("audit",[child])]);
        var updated=ExternalTransferService.DisableViolations(catalog,[new("dbo","Child","FK_Parent",3)]);
        var changed=updated.Schemas[0].Tables[0];
        Assert.Equal(foreign with{IsDisabled=true,IsNotTrusted=true},changed.ForeignKeys[0]);
        Assert.Same(other,changed.ForeignKeys[1]);
        Assert.Same(foreign,updated.Schemas[1].Tables[0].ForeignKeys[0]);
        Assert.Same(child.PrimaryKey,changed.PrimaryKey);
        Assert.Same(child.UniqueKeys,changed.UniqueKeys);
        Assert.False(foreign.IsDisabled);
    }
    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportPreviewAndRecheckReportObservedStages(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"preview-progress-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        await using var operations=new ConcurrentManagementOperations(service);
        var request=new ExternalImportPreviewRequest(new("SqlServer",Connection!),"Northwind","PreviewProgress");
        var observed=new List<OperationProgress>();
        async Task<ExternalImportPreview> ObserveAsync(Guid id){
            var preview=operations.PreviewExternalImportAsync(request with{ProgressId=id});
            while(!preview.IsCompleted){
                try{
                    var status=await operations.ExternalTransferStatusAsync(id);
                    Assert.Equal(id,status.OperationId);
                    if(status.Timeline is{} timeline){observed.Add(timeline);}
                }catch(ManagementException error)when(error.Code=="NotFound"){}
                await Task.WhenAny(preview,Task.Delay(15));
            }
            var result=await preview;
            var completed=Assert.IsType<OperationProgress>(result.Timeline);
            Assert.Equal(id,completed.OperationId);
            Assert.Equal(8,completed.DoneSteps);
            Assert.Equal("表定義を確認",completed.Steps[0].Name);
            Assert.Equal("取り込み内容をまとめる",completed.Steps[^1].Name);
            var removed=await Assert.ThrowsAsync<ManagementException>(async ()=>await operations.ExternalTransferStatusAsync(id));
            Assert.Equal("NotFound",removed.Code);
            return result;
        }
        var first=await ObserveAsync(Guid.NewGuid());
        var second=await ObserveAsync(Guid.NewGuid());
        Assert.Equal(first.Token,second.Token);
        Assert.Equal(first.Tables.Length,second.Tables.Length);
        Assert.Contains(observed,snapshot=>snapshot.DoneSteps>0&&snapshot.DoneSteps<snapshot.Steps.Length);
        Assert.All(observed,snapshot=>Assert.Equal(8,snapshot.Steps.Length));
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportCaptureReportsCompletedTablesBeforeBuilding(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"capture-count-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        using var projects=new SourceProjectService();
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var previewRequest=new ExternalImportPreviewRequest(new("SqlServer",Connection!),"Northwind","CaptureCount");
        var counts=new List<OperationProgressStep>();
        ExternalTransferService transfer=null!;
        transfer=new(service,projects,new MemoryCredentials(),status=>{
            if(status is not{State:"Running",Phase:"Capturing",Timeline.Current:{} step}){return;}
            counts.Add(step);
            if(step.DoneUnits==1){transfer.Cancel(user,status.OperationId);}
        });
        var preview=await transfer.PreviewAsync(user,previewRequest,CancellationToken.None);
        var result=await RunAsync(transfer,new(previewRequest,preview.Token,null,false,Guid.NewGuid()){AllowPartialImport=true});
        Assert.Equal("Cancelled",result.State);
        Assert.Contains(counts,step=>step.DoneUnits==0);
        Assert.Contains(counts,step=>step.DoneUnits==1);
        Assert.All(counts,step=>{
            Assert.Equal("tables",step.UnitName);
            Assert.True(step.TotalIsKnown);
            Assert.Equal(preview.Tables.Length,step.TotalUnits);
            Assert.InRange(step.DoneUnits,0,step.TotalUnits);
        });
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task InterruptedImportPublishesOnlyChosenRowsAndKeepsOriginalOnDiscard(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"partial-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        using var projects=new SourceProjectService();
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var previewRequest=new ExternalImportPreviewRequest(new("SqlServer",Connection!), "Northwind","Interrupted");
        var choice=ImportDecision.DisableViolations;
        var discard=false;
        var cancelDuringBuild=false;
        var interruptDuringNativeLoad=false;
        var interruptAt="Order";
        var progress=new List<ExternalTransferStatus>();
        var tracePath=Path.Combine(root,"import-phase-trace.txt");
        (Guid Id,string State,string Phase)? lastPhase=null;
        ImportForeignKeyViolation[] violations=[];
        ExternalTransferService transfer=null!;
        transfer=new(service,projects,new MemoryCredentials(),status=>{
            var phase=(status.OperationId,status.State,status.Phase);
            if(lastPhase!=phase){
                File.AppendAllText(tracePath,$"{DateTimeOffset.UtcNow:O} {status.OperationId:N} {status.State} {status.Phase}{Environment.NewLine}");
                lastPhase=phase;
            }
            if(status.State!="Running"){return;}
            if(cancelDuringBuild&&status.Phase=="Building"){transfer.Cancel(user,status.OperationId);return;}
            if(status.Phase is "Capturing" or "LoadingInterruptible"){progress.Add(status);}
            var interruptPhase=interruptDuringNativeLoad?"LoadingInterruptible":"Capturing";
            if(status.Phase==interruptPhase&&status.Rows>0&&status.Table!.Contains(interruptAt,StringComparison.Ordinal)){
                transfer.Decide(user,new(status.OperationId,ImportDecision.Pause));
            }else if(status.Phase=="Paused"){
                if(discard){transfer.Cancel(user,status.OperationId);}
                else{transfer.Decide(user,new(status.OperationId,ImportDecision.KeepRows));}
            }else if(status.Phase=="ForeignKeyViolations"){
                violations=status.Violations;
                transfer.Decide(user,new(status.OperationId,choice));
            }
        });
        var preview=await transfer.PreviewAsync(user,previewRequest,CancellationToken.None);
        cancelDuringBuild=true;
        var cancelledBuild=await RunAsync(transfer,new(previewRequest,preview.Token,null,false,Guid.NewGuid()){SchemaOnly=true});
        Assert.Equal("Cancelled",cancelledBuild.State);
        Assert.Null(service.FindDatabaseDefinition(user,"Interrupted"));
        cancelDuringBuild=false;
        Task<ExternalTransferStatus> Run(bool replace)=>RunAsync(transfer,new(previewRequest,preview.Token,null,replace,Guid.NewGuid()){AllowPartialImport=true});
        discard=true;
        var cancelledNew=await Run(false);
        Assert.True(cancelledNew.State=="Cancelled",cancelledNew.Error);
        Assert.Null(service.FindDatabaseDefinition(user,"Interrupted"));
        discard=false;
        var first=await Run(false);
        Assert.True(first.State=="Succeeded",first.Error);
        Assert.NotEmpty(violations);
        Assert.All(violations,key=>Assert.True(key.Rows>0));
        Assert.Contains(first.Report!.Tables,table=>table.Rows>0);
        Assert.Contains(first.Report.Tables,table=>table.Rows==0);
        var original=service.GetDefinition(user,first.Report.DefinitionId);
        var partialConstraints=ReadConstraints(original);
        Assert.Equal(violations.Select(key=>key.Name).Order().ToArray(),partialConstraints.Where(item=>item.Value=="disabled").Select(item=>item.Key).Order().ToArray());
        var sampleTable=first.Report.Tables.First(table=>table.Rows>0);
        var databaseId=service.Databases(user).Items.Single(database=>database.Name=="Interrupted").Id;
        var tableId=service.Objects(user,new CatalogRequest(databaseId,NameFilter:sampleTable.Name)).Items.Single(item=>item.Kind=="Table"&&item.Name==sampleTable.Name).Id;
        async Task<string> ReadSample(){
            var page=await service.ReadRowsAsync(user,new TableRowsRequest("Interrupted",tableId,Limit:10));
            Assert.NotEmpty(page.Rows);
            return global::System.Text.Json.JsonSerializer.Serialize(page.Rows);
        }
        var beforeRows=await ReadSample();
        discard=true;
        interruptDuringNativeLoad=true;
        var cancelledReplacement=await Run(true);
        Assert.True(cancelledReplacement.State=="Cancelled",cancelledReplacement.Error);
        var counts=progress.Where(status=>status.OperationId==cancelledReplacement.OperationId&&status.Phase=="LoadingInterruptible").ToArray();
        Assert.Contains(counts,status=>status.ProcessedRows>status.Rows);
        Assert.All(counts,status=>Assert.InRange(Assert.IsType<long>(status.ProcessedRows),status.Rows,status.TotalRows));
        var after=service.GetDefinition(user,first.Report.DefinitionId);
        Assert.Equal((original.Version,original.StoragePath,original.ArtifactHash),(after.Version,after.StoragePath,after.ArtifactHash));
        Assert.Equal(beforeRows,await ReadSample());
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"generations","Interrupted"),".pending-*"));
        discard=false;
        choice=ImportDecision.SchemaOnly;
        var empty=await Run(true);
        Assert.True(empty.State=="Succeeded",empty.Error);
        Assert.All(empty.Report!.Tables,table=>Assert.Equal(0,table.Rows));
        var restored=ReadConstraints(service.GetDefinition(user,empty.Report.DefinitionId));
        Assert.Equal(partialConstraints.Keys.Order().ToArray(),restored.Keys.Order().ToArray());
        foreach(var (key,kind) in partialConstraints){Assert.Equal(kind=="disabled"?"ForeignKey":kind,restored[key]);}
        interruptDuringNativeLoad=false;
        interruptAt="Categories";
        var consistent=await Run(true);
        Assert.True(consistent.State=="Succeeded",consistent.Error);
        Assert.Empty(consistent.Report!.DisabledForeignKeys);
        Assert.True(Assert.Single(consistent.Report.Tables,table=>table.Name=="Categories").Rows>0);
        Assert.Equal(0,Assert.Single(consistent.Report.Tables,table=>table.Name=="Orders").Rows);

        Dictionary<string,string> ReadConstraints(DefinitionVersion version){
            var context=new global::System.Runtime.Loader.AssemblyLoadContext("partial-import-verification",isCollectible:true);
            try{
                using var stream=File.OpenRead(Path.Combine(root,version.StoragePath,"module.dll"));
                var type=context.LoadFromStream(stream).GetType(version.Definition.EntryType,throwOnError:true)!;
                var catalog=Seamless.Database.Transfer.SeamlessCatalogReader.Read(type).Catalog;
                var constraints=new Dictionary<string,string>();
                foreach(var schema in catalog.Schemas){
                    foreach(var table in schema.Tables){
                        if(table.PrimaryKey is{} primary){constraints.Add(primary.Name,"PrimaryKey");}
                        foreach(var unique in table.UniqueKeys){constraints.Add(unique.Name,"UniqueKey");}
                        foreach(var foreign in table.ForeignKeys){constraints.Add(foreign.Name,foreign.IsDisabled?"disabled":"ForeignKey");}
                    }
                }
                return constraints;
            }finally{context.Unload();}
        }
    }
    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task InterruptedNorthwindChecksOnlyCapturedRows(){
        var connection=new SqlConnectionStringBuilder(Connection){InitialCatalog="Northwind",Pooling=false}.ConnectionString;
        var catalog=await new Seamless.Database.SqlServer.SqlServerCatalogReader(connection,analyzeRoutines:false).ReadAsync();
        var tables=CSharpDatabaseGenerator.Generate(catalog).Tables;
        var orders=tables.Single(table=>table.SourceTable=="Orders"&&table.SourceSchema=="dbo");
        var customers=tables.Single(table=>table.SourceTable=="Customers"&&table.SourceSchema=="dbo");
        var key=catalog.Schemas.Single(schema=>schema.Name=="dbo").Tables.Single(table=>table.Name=="Orders").ForeignKeys.Single(key=>key.ReferencedTable=="Customers");
        using var source=new Seamless.Database.SqlServer.SqlServerImportSource(connection,[orders,customers],consistentRead:true);
        long read=0;
        source.StageForImport(catalog,()=>read>0,(table,count)=>{Assert.Equal(orders.ObjectName,table);read=count;},CancellationToken.None);
        Assert.True(read>0);
        Assert.True(source.MissingReferences("dbo","Orders",key,CancellationToken.None)>0);
        using var complete=new Seamless.Database.SqlServer.SqlServerImportSource(connection,[orders,customers],consistentRead:true);
        complete.StageForImport(catalog,()=>false,(_,_)=>{},CancellationToken.None);
        Assert.Equal(0,complete.MissingReferences("dbo","Orders",key,CancellationToken.None));
    }
    [Fact]
    public void ImportStorageBudgetCountsTablesInsideSchemasWithoutOpeningStores(){
        Assert.Equal(4,DatabaseInstance.StorageCount(typeof(NestedImportDatabase)));
    }

    [Fact]
    public void OrderedProcedureRowsUseSqlNullsCollationAndSecondaryKey(){
        var result=ResultSet.Of([
            ResultColumn.FromSql<string>("Name",true,"nvarchar",20,null,null,"Latin1_General_100_CI_AS"),
            ResultColumn.FromSql<int>("Id",false,"int",null,null,null,null)
        ],new (string?,int)[]{("b",1),("a",3),(null,2),("A",9)}).WithSqlOrder((0,false),(1,true));

        Assert.Equal(new[]{2,9,3,1},result.Rows.Select(static row=>row.Item2).ToArray());
        Assert.Equal(new[]{2,9},result.WithSqlRowCount(2).Rows.Select(static row=>row.Item2).ToArray());
        Assert.Equal(new[]{null,"A","a","b"},result.WithSqlOrder(static row=>row.Item1,(0,false),(1,true)).Rows.ToArray());
    }

    private sealed class NestedImportDatabase:DatabaseContainer{
        public ImportSchema HumanResources=>throw new NotSupportedException();
        public ImportSchema Sales=>throw new NotSupportedException();
    }
    private sealed class ImportSchema(DatabaseContainer database):DatabaseSchema(database){
        public Table<int,int> Items=>throw new NotSupportedException();
        public global::Seamless.Database.Set<int> Staged=>throw new NotSupportedException();
    }

    private sealed class MemoryCredentials:IExternalCredentialStore{
        public Dictionary<string,string> Saved{get;}=new(StringComparer.Ordinal);
        public string? Read(string target)=>this.Saved.GetValueOrDefault(target);
        public void Write(string target,string userName,string password)=>this.Saved[target]=password;
    }

    private static string? Connection=>Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION");

    [Fact]
    public void ManagedImportDerivesViewResultTypesFromCSharp(){
        const string databaseName="ManagedViewResultTypes";
        const string collation="Latin1_General_100_CI_AS";
        var columns=new ColumnCatalog[]{
            new(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(2,"Title",new(DatabaseTypeKind.String,false,12,SqlTypeName:"nvarchar",Collation:collation),false),
            new(3,"Modified",new(DatabaseTypeKind.DateTime,true,8,Scale:3,SqlTypeName:"datetime"),false),
            new(4,"Amount",new(DatabaseTypeKind.Decimal,false,4,10,4,SqlTypeName:"smallmoney"),false),
            new(5,"Body",new DatabaseType(DatabaseTypeKind.Xml,true,SqlTypeName:"xml"){
                XmlSchemaCollectionSchema="dbo",XmlSchemaCollectionName="BodySchema",IsXmlDocument=true
            },false),
            new(6,"Code",new(DatabaseTypeKind.String,true,3,SqlTypeName:"nchar",Collation:collation),false)
        };
        var defaultIndexOptions=new SqlIndexOptions(0,false,false,true,true);
        var table=new TableCatalog("Items",columns,new("PK_Items",[new("Id",false)])){
            AdditionalIndexes=[
                new("IX_Items_Amount",null,new(SqlAdditionalIndexKind.Nonclustered,false,[new("Amount",false)],[],defaultIndexOptions)),
                new("UX_Items_Amount_Modified",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Amount",true),new("Modified",false)],[],defaultIndexOptions)),
                new("IX_Items_Modified_Covering",null,new(SqlAdditionalIndexKind.Nonclustered,false,[new("Modified",false)],["Title"],defaultIndexOptions))
            ]
        };
        var total=new ColumnCatalog(7,"Total",new(DatabaseTypeKind.Decimal,true,8,19,4,SqlTypeName:"money"),false);
        var hours=new ColumnCatalog(8,"Hours",new(DatabaseTypeKind.Decimal,true,5,9,4,SqlTypeName:"decimal"),false);
        var view=new ViewCatalog("Listed",[..columns.Skip(1),total,hours],null,
            "CREATE VIEW dbo.Listed AS SELECT Title,Modified,Amount,Body,Code,CAST(922337203685477.5807 AS money) AS Total,Body.value('(/body/@hours)[1]','decimal(9,4)') AS Hours FROM dbo.Items;");
        var forwardedColumns=view.Columns.Where(column=>column.Name!=hours.Name).Append(new ColumnCatalog(8,"Rounded",columns[3].Type with{IsNullable=true},false)).ToArray();
        var forwarded=new ViewCatalog("Forwarded",forwardedColumns,null,
            "CREATE VIEW dbo.Forwarded AS SELECT Title,Modified,Amount,Body,Code,Total,CAST(12.34565 AS smallmoney) AS Rounded FROM dbo.Listed;",["dbo.Listed"]);
        const string bodySchema="""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="body">
                <xs:complexType><xs:attribute name="hours" type="xs:decimal" use="required"/></xs:complexType>
              </xs:element>
            </xs:schema>
            """;
        var catalog=new DatabaseCatalog(databaseName,[new("dbo",[table],[view,forwarded])],collation){
            XmlSchemaCollections=[new("dbo","BodySchema",bodySchema)]
        };
        var options=new ViewImportOptions(new SqlServerViewTranslator());
        var managed=Assert.Single(CSharpDatabaseGenerator.GenerateManagedImport(catalog,options).Files);
        var direct=CSharpDatabaseGenerator.Generate(catalog,options).Files.Single(file=>file.RelativePath=="Queries/Views.cs").Content;
        Assert.Contains("new(nameof(Title))",direct);
        Assert.Contains("new(nameof(Modified))",direct);
        Assert.Contains("new(nameof(Body))",direct);
        Assert.Contains("new(nameof(Code))",direct);
        Assert.Contains("new(nameof(Hours))",direct);
        Assert.DoesNotContain("new(nameof(Title))",managed.Content);
        Assert.DoesNotContain("new(nameof(Modified))",managed.Content);
        Assert.DoesNotContain("new(nameof(Body))",managed.Content);
        Assert.DoesNotContain("new(nameof(Code))",managed.Content);
        Assert.DoesNotContain("new(nameof(Hours))",managed.Content);
        Assert.Contains("string? Code",managed.Content);
        Assert.Contains("decimal? Hours",managed.Content);
        Assert.Contains("global::Seamless.Database.SqlXmlValue? Body",managed.Content);
        Assert.Contains("SqlXmlDocument<global::ManagedViewResultTypes.XmlSchemas.dbo.BodySchema>? Body{get;}",managed.Content);
        Assert.Contains("new(nameof(Amount))",direct);
        Assert.DoesNotContain("new(nameof(Amount))",managed.Content);
        Assert.Contains("global::Seamless.Database.SqlServer.Types.SmallMoney Amount{get;}",managed.Content);
        Assert.Contains("global::Seamless.Database.SqlServer.Types.SmallMoney? Amount",managed.Content);
        Assert.Contains("new(nameof(Total))",direct);
        Assert.DoesNotContain("new(nameof(Total))",managed.Content);
        Assert.Contains("global::Seamless.Database.SqlServer.Types.Money? Total",managed.Content);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),
            "managed-view-result-types-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        var definitionSource=new SourceSnapshot("managed-view-result-types",[new(managed.RelativePath,managed.Content)],[]);
        var databaseDefinition=new Definition("managed-view-result-types",databaseName,DefinitionKind.Database,databaseName+".DatabaseContainer","",definitionSource);
        using var compiled=new DraftSdkBuilder(store.SdkBuildWorkRoot,store.SourceBuilds,store.UsesDefaultBuildWorkRoot).Build(databaseDefinition);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(item=>item.Message)));
        var context=new ManagedLoadContext(imported:compiled.ImportedBuild);
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(databaseName+".DatabaseContainer",throwOnError:true)!;
            var published=Seamless.Database.Transfer.SeamlessCatalogReader.Read(type).Catalog;
            var rowType=type.Assembly.GetType(databaseName+".Tables.dbo.Items",throwOnError:true)!;
            Assert.Null(SqlColumnDeclarations.Read(rowType.GetProperty("Amount")!));
            var covering=Assert.Single(SqlTableDeclarations.Indexes(rowType));
            Assert.Equal("IX_Items_Modified_Covering",covering.Name);
            Assert.Equal(["Title"],covering.IncludedColumns);
            var indexDdl=SqlServerSchemaScript.Create(published).Constraints;
            Assert.Single(indexDdl,statement=>statement.Contains("INDEX [IX_Items_Amount]",StringComparison.Ordinal)
                &&statement.Contains("([Amount] ASC)",StringComparison.Ordinal));
            Assert.Single(indexDdl,statement=>statement.Contains("UNIQUE NONCLUSTERED INDEX [UX_Items_Amount_Modified]",StringComparison.Ordinal)
                &&statement.Contains("[Amount] DESC",StringComparison.Ordinal)&&statement.Contains("[Modified] ASC",StringComparison.Ordinal));
            Assert.Single(indexDdl,statement=>statement.Contains("INDEX [IX_Items_Modified_Covering]",StringComparison.Ordinal)
                &&statement.Contains("INCLUDE ([Title])",StringComparison.Ordinal));
            var definitions=Seamless.Database.Compilation.PublishedSqlObjects.ReadObjects(type,published,[("dbo","Listed"),("dbo","Forwarded")],[],CancellationToken.None);
            var listed=Assert.Single(definitions,item=>item.Definition.Name=="Listed").Definition;
            Assert.Contains(".value(",listed.Definition,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("'decimal(9,4)'",listed.Definition,StringComparison.OrdinalIgnoreCase);
            var definition=Assert.Single(definitions,item=>item.Definition.Name=="Forwarded").Definition;
            Assert.Contains("[Title]",definition.Definition);
            Assert.Contains("[Modified]",definition.Definition);
            Assert.Contains("[Amount]",definition.Definition);
            Assert.Contains("[Body]",definition.Definition);
            Assert.Contains("smallmoney",definition.Definition,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CONVERT(money,",definition.Definition,StringComparison.OrdinalIgnoreCase);
            var databaseOptions=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[databaseOptions])!;
            var adapter=new InProcessDatabaseAdapter(database);
            using var session=new SessionContext(1,databaseName);
            var engine=new SqlExecutionEngine(adapter);
            Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>engine.Execute(
                "INSERT dbo.Items (Id,Title,Amount,Body) VALUES (3,N'誤り',0,N'<body hours=\"bad\"/>')",session));
            engine.Execute("INSERT INTO dbo.Items (Id,Title,Modified,Amount,Body,Code) VALUES (1,N'庭',NULL,12.5,N'<body hours=\"12.3456\"/>',N'北'),(2,N'空',NULL,0,NULL,NULL)",session);
            var sqlView=Assert.Single(adapter.GetViews(),item=>item.Name=="Forwarded");
            var amountColumn=Assert.Single(sqlView.Columns,column=>column.Name=="Amount");
            Assert.Equal("smallmoney",amountColumn.Type.Name);
            Assert.Equal((byte)10,amountColumn.Type.Precision);
            Assert.Equal((byte)4,amountColumn.Type.Scale);
            var totalColumn=Assert.Single(sqlView.Columns,column=>column.Name=="Total");
            Assert.Equal("money",totalColumn.Type.Name);
            Assert.Equal((byte)19,totalColumn.Type.Precision);
            Assert.Equal((byte)4,totalColumn.Type.Scale);
            var codeColumn=Assert.Single(sqlView.Columns,column=>column.Name=="Code");
            Assert.Equal("nvarchar",codeColumn.Type.Name);
            Assert.Equal(collation,codeColumn.Type.Collation);
            var hoursRows=engine.Execute("SELECT Code,Hours FROM dbo.Listed WHERE Amount>0",session).Rows;
            var hoursRow=Assert.Single(hoursRows);
            Assert.Equal("北",Assert.IsType<string>(hoursRow[0]));
            Assert.Equal(12.3456m,Assert.IsType<decimal>(hoursRow[1]));
            var missingHours=Assert.Single(engine.Execute("SELECT Code,Hours FROM dbo.Listed WHERE Amount=0",session).Rows);
            Assert.All(missingHours,Assert.Null);
            var sqlRow=Assert.Single(engine.Execute("SELECT Amount,Rounded,Total FROM dbo.Forwarded WHERE Amount>0",session).Rows);
            Assert.Equal(12.5m,Assert.IsType<decimal>(sqlRow[0]));
            Assert.Equal(12.3457m,Assert.IsType<decimal>(sqlRow[1]));
            Assert.Equal(922337203685477.5807m,Assert.IsType<decimal>(sqlRow[2]));
            using var result=database.Queries.Single(query=>query.Name=="dbo.Forwarded").Execute(database);
            var row=Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Value).Cast<object>(),
                item=>Equals(item.GetType().GetProperty("Title")!.GetValue(item),"庭"));
            Assert.Equal("庭",row.GetType().GetProperty("Title")!.GetValue(row));
            Assert.Null(row.GetType().GetProperty("Modified")!.GetValue(row));
            Assert.Equal(12.5m,(decimal)Assert.IsType<Seamless.Database.SqlServer.Types.SmallMoney>(row.GetType().GetProperty("Amount")!.GetValue(row)));
            Assert.Equal(12.3457m,(decimal)Assert.IsType<Seamless.Database.SqlServer.Types.SmallMoney>(row.GetType().GetProperty("Rounded")!.GetValue(row)));
            Assert.Equal(922337203685477.5807m,(decimal)Assert.IsType<Seamless.Database.SqlServer.Types.Money>(row.GetType().GetProperty("Total")!.GetValue(row)));
            var xml=Assert.IsType<SqlXmlValue>(row.GetType().GetProperty("Body")!.GetValue(row));
            Assert.True(System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XElement.Parse("<body hours=\"12.3456\"/>"),System.Xml.Linq.XElement.Parse(xml.Value)));
        }finally{context.Unload();}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportedViewGroupsAndProjectsScalarFunctionsWithoutCapturingTheDatabase(bool managedImport){
        const string databaseName="ScalarFunctionView";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var optionalInteger=integer with{IsNullable=true};
        var date=new DatabaseType(DatabaseTypeKind.DateTime,true,SqlTypeName:"datetime");
        var table=new TableCatalog("Input",[new(0,"Id",integer,false),new(1,"Days",optionalInteger,false)],new("PK_Input",[new("Id",false)]));
        var offset=new RoutineCatalog("dbo","DayOffset",RoutineKind.ScalarFunction,optionalInteger,[new(1,"@Days",optionalInteger,false)],[],
            "CREATE FUNCTION dbo.DayOffset(@Days int) RETURNS int AS BEGIN RETURN @Days; END;",false,0,1);
        Assert.True(Seamless.Database.SqlServer.SqlServerRoutineCompiler.TryCompile(offset,out var implementation,out var reason),reason);
        offset=offset with{Implementation=implementation};
        var buildDate=new RoutineCatalog("dbo","BuildDate",RoutineKind.ScalarFunction,date,[new(1,"@Days",optionalInteger,false)],[],
            "CREATE FUNCTION dbo.BuildDate(@Days int) RETURNS datetime AS BEGIN RETURN DATEADD(day,dbo.DayOffset(@Days),CONVERT(datetime,'20250101',112)); END;",false,0,1);
        var readDays=new RoutineCatalog("dbo","ReadDays",RoutineKind.ScalarFunction,optionalInteger,[new(1,"@Id",integer,false)],[],
            "CREATE FUNCTION dbo.ReadDays(@Id int) RETURNS int AS BEGIN DECLARE @Days int; SELECT @Days=Days FROM dbo.Input WHERE Id=@Id; RETURN @Days; END;",false,0,1);
        var view=new ViewCatalog("Grouped",[new(0,"Due",date,false),new(1,"Total",integer,false)],null,
            "CREATE VIEW dbo.Grouped AS SELECT dbo.BuildDate(Days) AS Due,COUNT(*) AS Total FROM dbo.Input GROUP BY dbo.BuildDate(Days);");
        var catalog=new DatabaseCatalog(databaseName,[new("dbo",[table],[view],[offset,buildDate,readDays])],"SQL_Latin1_General_CP1_CI_AS");
        var translated=new ViewImportOptions(new Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true};
        var generated=managedImport?CSharpDatabaseGenerator.GenerateManagedImport(catalog,translated)
            :CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog,translated));
        Assert.Equal("Grouped",Assert.Single(generated.Views).SourceName);
        var tableReader=Assert.Single(generated.Routines,routine=>routine.SourceName=="ReadDays");
        Assert.False(tableReader.IsStub);
        Assert.Contains("q.Database.dbo.Input",tableReader.CSharpSource);
        var file=Assert.Single(generated.Files);
        Assert.Contains("__ImportedScalar_DayOffset(",file.Content);
        Assert.Contains("__ImportedScalar_BuildDate(",file.Content);
        using var compiled=new RuntimeCompiler().Compile(new("scalar-group-view",[new(file.RelativePath,file.Content)],[]));
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(diagnostic=>$"{diagnostic.Code}: {diagnostic.Message}")));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(databaseName+".DatabaseContainer",throwOnError:true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var adapter=new InProcessDatabaseAdapter(database);
            var engine=new SqlExecutionEngine(adapter);
            using var session=new SessionContext(1,databaseName);
            engine.Execute("INSERT INTO dbo.Input (Id,Days) VALUES (1,2),(2,2),(3,NULL)",session);
            using(var result=database.Queries.Single(query=>query.Name=="dbo.Grouped").Execute(database)){
                var rows=Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Value).Cast<object>().Select(row=>
                    ((DateTime?)row.GetType().GetProperty("Due")!.GetValue(row),(int)row.GetType().GetProperty("Total")!.GetValue(row)!)).ToArray();
                Assert.Equal(new (DateTime?,int)[]{(null,1),(new DateTime(2025,1,3),2)},rows.OrderBy(row=>row.Item1));
            }
            using var read=database.Queries.Single(query=>query.Name=="dbo.ReadDays").Execute(database,1);
            Assert.Equal(2,read.Value);
        }finally{context.Unload();}
    }

    [Fact]
    public void ImportedProcedureCanReadATranslatedViewInAnotherSchema(){
        const string database="ProcedureViews";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var columns=new ColumnCatalog[]{new(0,"Value",integer,false)};
        var table=new TableCatalog("Input",columns,new("PK_Input",[new("Value",false)]));
        var view=new ViewCatalog("Listed",columns,null,"CREATE VIEW dbo.Listed AS SELECT Value FROM dbo.Input;");
        var procedure=new RoutineCatalog("reporting","ReadListed",RoutineKind.StoredProcedure,null,[],columns,
            "CREATE PROCEDURE reporting.ReadListed AS SELECT Value FROM dbo.Listed;",false,1,0);
        var catalog=new DatabaseCatalog(database,[new("dbo",[table],[view]),new("reporting",[],routines:[procedure])],"Japanese_CI_AS");
        var translated=new ViewImportOptions(new Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog,translated));
        var binding=Assert.Single(generated.Routines);
        Assert.False(binding.IsStub);
        Assert.Contains("q.Database.dbo.Listed",binding.CSharpSource);
        Assert.Equal(database+".Extensions.dbo",Assert.Single(generated.Views).DeclaringTypeName);
        var source=Assert.Single(generated.Files);
        using var compiled=new RuntimeCompiler().Compile(new SourceSnapshot("procedure-views",[new(source.RelativePath,source.Content)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
    }

    [Fact]
    public async Task ImportedViewsAndTableFunctionsShareExtensionsWithoutLosingSqlDuplicates(){
        const string database="SharedExtensions";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var label=new DatabaseType(DatabaseTypeKind.String,true,MaximumLength:5,Collation:"Japanese_CI_AS",SqlTypeName:"nvarchar");
        var input=new TableCatalog("Input",[new(0,"Id",integer,false),new(1,"Value",integer,false),new(2,"Label",label,false)],new("PK_Input",[new("Id",false)]));
        var view=new ViewCatalog("Listed",[new(0,"Value",integer,false)],null,"CREATE VIEW dbo.Listed AS SELECT Value FROM dbo.Input;");
        var inline=new RoutineCatalog("dbo","InlineRows",RoutineKind.TableFunction,null,[],[new(0,"Value",integer,false)],
            "CREATE FUNCTION dbo.InlineRows() RETURNS TABLE AS RETURN SELECT Value FROM dbo.Input;",false,0,1){SourceObjectType="IF"};
        var multi=new RoutineCatalog("dbo","MultiRows",RoutineKind.TableFunction,null,[],[new(0,"Value",integer,false),new(1,"Label",label,false)],
            "CREATE FUNCTION dbo.MultiRows() RETURNS @Result TABLE(Value int NOT NULL,Label nvarchar(5) NULL) AS BEGIN INSERT INTO @Result SELECT Value,Label FROM dbo.Input; RETURN; END;",false,0,1){SourceObjectType="TF"};
        var catalog=new DatabaseCatalog(database,[new("dbo",[input],[view],[inline,multi])],"Japanese_CI_AS");
        var definition=ExternalTransferService.GatewayCatalog(catalog,database);
        var translated=new ViewImportOptions(new Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true};
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(definition,translated));
        var source=Assert.Single(generated.Files).Content;
        var parsed=Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit(source);
        var outer=Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(Assert.Single(parsed.Members));
        Assert.Equal(generated.TypeNamespace,outer.Name.ToString());
        var extensions=Assert.Single(outer.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax>(),block=>block.Name.ToString()=="Extensions");
        Assert.Single(extensions.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>());
        Assert.Contains("global::"+generated.TypeNamespace+".dbo.IReader",extensions.ToString());
        Assert.All(generated.Routines,binding=>Assert.Equal(generated.TypeNamespace+".Extensions.dbo",binding.DeclaringTypeName));
        Assert.Equal(generated.TypeNamespace+".Extensions.dbo",Assert.Single(generated.Views).DeclaringTypeName);
        using var compiled=new RuntimeCompiler().Compile(new SourceSnapshot("extensions",generated.Files
            .Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"extensions-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128L<<20};
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[definition]);
        var adapter=Assert.IsType<InProcessDatabaseAdapter>(gateway.Databases.Resolve(database).Adapter);
        var loadedType=adapter.Database.GetType();
        Assert.Equal("DatabaseContainer",loadedType.Name);
        Assert.Equal(database,adapter.DatabaseName);
        var declaringType=loadedType.Assembly.GetType(loadedType.Namespace+".Extensions.dbo",throwOnError:true)!;
        var engine=new SqlExecutionEngine(gateway.Databases);
        using var session=new SessionContext(1,database);
        engine.Execute("INSERT INTO dbo.Input (Id,Value,Label) VALUES (1,7,N'seven'),(2,7,N'seven')",session);
        foreach(var name in new[]{"InlineRows","MultiRows"}){
            var method=declaringType.GetMethod(name)!;
            Assert.Equal(typeof(IEnumerable<>),method.ReturnType.GetGenericTypeDefinition());
            Assert.Equal(loadedType.Namespace+".Functions.dbo+"+name,method.ReturnType.GenericTypeArguments.Single().FullName);
            using(var read=gateway.Transactions.AcquireRead(session,adapter)){
                var count=gateway.Transactions.ExecuteNativeOperation(session,()=>{
                    using var receiver=new RoutineReceiverLease(adapter,method.GetParameters()[0].ParameterType,session.SnapshotTransaction?.Scope,(_,write)=>Assert.False(write));
                    var result=Assert.IsAssignableFrom<global::System.Collections.IEnumerable>(method.Invoke(null,[receiver.Value]));
                    return result.Cast<object>().Count();
                });
                // 重なりうる行は、C# でも減らさない。
                Assert.Equal(2,count);
            }
            Assert.Equal(2,engine.Execute($"SELECT Value FROM dbo.{name}()",session).Rows.Count());
        }
        engine.Execute("INSERT INTO dbo.Input (Id,Value,Label) VALUES (3,8,NULL)",session);
        var labels=engine.Execute("SELECT Label FROM dbo.MultiRows() ORDER BY Value",session).Rows.Select(row=>row[0]).ToArray();
        Assert.Equal(new object?[]{"seven","seven",null},labels);
    }

    [Fact]
    public void ImportedPolicyBindsOnlyDirectColumnsOfItsTargetTable(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,false,32,SqlTypeName:"nvarchar");
        var target=new TableCatalog("Items",[new(0,"Id",integer,false),new(1,"Name",text,false)],new("PK_Items",[new("Id",false)]));
        var routine=new RoutineCatalog("dbo","CanRead",RoutineKind.TableFunction,null,[new(1,"@id",integer,false)],
            [new(0,"Allowed",integer,false)],"CREATE FUNCTION dbo.CanRead(@id int) RETURNS TABLE AS RETURN SELECT 1 AS Allowed;",false,0,1){
            SourceObjectType="IF"
        };
        var catalog=new DatabaseCatalog("Fixture",[new("dbo",[target],routines:[routine])],"Japanese_CI_AS");
        var predicate=new SqlSecurityPredicate("dbo","Items",Seamless.Database.SqlServer.SqlServerSecurityPredicateBinding.ParseCall("([dbo].[CanRead]([Id]))"),false,null);
        Assert.True(Seamless.Database.SqlServer.SqlServerSecurityPredicateBinding.TryBind(catalog,predicate,out var binding,out var reason),reason);
        Assert.Equal("Id",Assert.Single(binding!.Arguments).Name);
        Assert.Same(routine,binding.Routine);
        var preview=CSharpDatabaseGenerator.Generate(catalog with{
            ImportedSqlSecurityPolicies=[new("dbo","Active",true,true,false,[
                predicate,predicate with{BlocksWrite=true,Operation="AFTER UPDATE",Call=Seamless.Database.SqlServer.SqlServerSecurityPredicateBinding.ParseCall("dbo.CanRead(Id + 1)")}
            ])]
        },preserveSqlRows:true,executableViews:true,runtimeSql:false,collectible:true);
        var warning=Assert.Single(preview.Compatibility,issue=>issue.Code=="SQL_ROW_LEVEL_SECURITY");
        Assert.Contains("FILTER dbo.Items → dbo.CanRead(Id)",warning.Difference);
        Assert.Contains("AFTER UPDATE dbo.Items の判定式を結び付けられません",warning.Difference);
        Assert.Contains("SeamlessDB では適用されません",warning.Difference);
        foreach(var unsupported in new[]{
            "Elsewhere.dbo.CanRead(Id)","dbo.CanRead(Id + 1)","dbo.CanRead(UnknownColumn)",
            "dbo.CanRead(Name)","dbo.CanRead()","dbo.CanRead(Id); SELECT 1"
        }){
            Assert.False(Seamless.Database.SqlServer.SqlServerSecurityPredicateBinding.TryBind(catalog,
                predicate with{Call=Seamless.Database.SqlServer.SqlServerSecurityPredicateBinding.ParseCall(unsupported)},out _,out var failure),unsupported);
            Assert.NotEmpty(failure);
        }
    }

    /// <summary>手続きの本体だけを変えた DB を、画面からの取り込みと同じ C# にする。</summary>
    internal static GeneratedDatabase ImportProcedures(string database,params (string Name,string Body)[] procedures){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var table=new TableCatalog("Items",[new(1,"Id",integer,false),new(2,"Value",integer,false)],new("PK_Items",[new("Id",false)]));
        var routines=procedures.Select(item=>new RoutineCatalog("dbo",item.Name,RoutineKind.StoredProcedure,null,[new(1,"@id",integer,false)],[],
            $"CREATE PROCEDURE dbo.{item.Name} @id int {(item.Body.StartsWith("WITH ",StringComparison.Ordinal)?"":"AS ")}{item.Body}",true,0,1){SourceObjectType="P"}).ToArray();
        return CSharpDatabaseGenerator.GenerateManagedImport(new(database,[new("dbo",[table],routines:routines)],"Latin1_General_100_CI_AS"),
            new(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
    }

    private const string FirstUpdate="UPDATE dbo.Items SET Value=1 WHERE Id=@id;";
    private const string SecondUpdate="UPDATE dbo.Items SET Value=2 WHERE Id=@id;";
    private const string StopsOnError="元の手続きは、エラーの後も次の文へ進みます。変換後は、エラーが起きた所で止まります。";

    [Theory]
    [InlineData(FirstUpdate+SecondUpdate,true)]
    [InlineData(FirstUpdate+"PRINT 'done';",true)]
    [InlineData("SET NOCOUNT ON;"+FirstUpdate,false)]
    [InlineData(FirstUpdate+"RETURN;",false)]
    [InlineData(FirstUpdate+"DECLARE @later int;SET XACT_ABORT ON;",false)]
    [InlineData("SET XACT_ABORT ON;"+FirstUpdate+SecondUpdate,false)]
    [InlineData(FirstUpdate+"SET XACT_ABORT ON;"+SecondUpdate,true)]
    [InlineData("BEGIN TRY "+FirstUpdate+SecondUpdate+"END TRY BEGIN CATCH THROW; END CATCH;",false)]
    [InlineData("BEGIN TRY "+FirstUpdate+"END TRY BEGIN CATCH "+SecondUpdate+"THROW; END CATCH;",true)]
    // 2つの枝の片方しか実行されないので、次の文は無い。
    [InlineData("IF @id=1 BEGIN "+FirstUpdate+"END ELSE BEGIN "+SecondUpdate+"END;",false)]
    [InlineData("IF @id=1 BEGIN "+FirstUpdate+"RETURN; END;"+SecondUpdate,false)]
    [InlineData("IF @id=1 "+FirstUpdate+SecondUpdate,true)]
    // IF の条件が失敗すると、中の文は実行されず、ELSE か次の文へ進む。WHILE の条件が失敗すると、繰り返しの次へ進む。
    [InlineData("IF EXISTS(SELECT Id FROM dbo.Items WHERE Id=@id) "+FirstUpdate,false)]
    [InlineData("IF EXISTS(SELECT Id FROM dbo.Items WHERE Id=@id) "+FirstUpdate+"ELSE "+SecondUpdate,true)]
    [InlineData("IF EXISTS(SELECT Id FROM dbo.Items WHERE Id=@id) "+FirstUpdate+"PRINT 'done';",true)]
    [InlineData("WHILE EXISTS(SELECT Id FROM dbo.Items WHERE Id=@id) BEGIN SET @id=0; END;",false)]
    [InlineData("WHILE EXISTS(SELECT Id FROM dbo.Items WHERE Id=@id) BEGIN SET @id=0; END;PRINT 'done';",true)]
    // 片方の枝だけで変えた設定は、後ろの文に効くとは限らない。
    [InlineData("IF @id=1 SET XACT_ABORT ON;"+FirstUpdate+SecondUpdate,true)]
    [InlineData("IF @id=1 SET XACT_ABORT ON; ELSE SET XACT_ABORT ON;"+FirstUpdate+SecondUpdate,false)]
    [InlineData("SET XACT_ABORT ON;IF @id=1 SET XACT_ABORT OFF;"+FirstUpdate+SecondUpdate,true)]
    // += は足し算なので、桁があふれうる。文字の連結は失敗しない。
    [InlineData("DECLARE @next int=1;SET @next+=1;PRINT 'next';",true)]
    [InlineData("DECLARE @next int=1;SELECT @next+=1;PRINT 'next';",true)]
    [InlineData("DECLARE @text nvarchar(9)=N'a';SET @text+=N'b';PRINT @text;",false)]
    // 取引が無いときの SAVE TRANSACTION は、次の文へ進まない。
    [InlineData("BEGIN TRANSACTION;SAVE TRANSACTION before;PRINT 'saved';COMMIT;",false)]
    // 繰り返しの中では、先頭の文が次の文になる。
    [InlineData("WHILE @id<3 BEGIN SET @id+=1; "+FirstUpdate+"END;",true)]
    // RAISERROR は XACT_ABORT が ON でも次へ進む。重さが 10 以下なら通知だけ。
    [InlineData("SET XACT_ABORT ON;RAISERROR('bad',16,1);"+FirstUpdate,true)]
    [InlineData("RAISERROR('note',10,1);"+FirstUpdate,false)]
    // 失敗しない文だけが後に続くか、失敗しない文だけが前にあるときは知らせない。
    [InlineData("DECLARE @text nvarchar(40)=N'id ';SET @text=@text+CONVERT(nvarchar(11),@id);PRINT @text;",false)]
    [InlineData("DECLARE @text nvarchar(40)=N'id ';SET @text=@text+CONVERT(nvarchar(2),@id);PRINT @text;",true)]
    [InlineData("DECLARE @next int;SET @next=@id+1;PRINT 'next';",true)]
    [InlineData("BEGIN TRANSACTION;BEGIN TRY "+FirstUpdate+"END TRY BEGIN CATCH IF @@TRANCOUNT>0 ROLLBACK;PRINT 'failed'; END CATCH;IF @@TRANCOUNT>0 COMMIT;",false)]
    [InlineData("BEGIN TRANSACTION;BEGIN TRY "+FirstUpdate+"END TRY BEGIN CATCH ROLLBACK;PRINT 'failed'; END CATCH;",true)]
    public void ImportWarnsWhenAProcedureWouldContinueAfterAnError(string body,bool warned){
        var generated=ImportProcedures("ContinuingProcedures",("Changed",body));
        Assert.DoesNotContain(generated.Compatibility,issue=>issue.Code=="ROUTINE_SQL_SERVER_RESTORE");
        var warnings=generated.Compatibility.Where(issue=>issue.Code=="PROCEDURE_STOPS_ON_ERROR").ToArray();
        Assert.Equal(warned?[("dbo","Changed",StopsOnError)]:[],warnings.Select(issue=>(issue.Schema,issue.Name,issue.Difference)));
    }

    [Fact]
    public void ImportWarnsOncePerProcedureForEachBehaviorChange(){
        var generated=ImportProcedures("ProcedureNotices",
            ("Plain",FirstUpdate),
            ("Quiet","SET ANSI_WARNINGS OFF;"+FirstUpdate),
            ("Locked","UPDATE dbo.Items WITH(ROWLOCK) SET Value=1 WHERE Id=@id;"),
            ("Owned","WITH EXECUTE AS OWNER AS "+FirstUpdate),
            ("Everything","SET ANSI_WARNINGS OFF;UPDATE dbo.Items WITH(ROWLOCK) SET Value=1 WHERE Id=@id;UPDATE dbo.Items WITH(ROWLOCK) SET Value=2 WHERE Id=@id;"));
        Assert.Equal(new[]{
            ("Everything","PROCEDURE_DROPPED_LOCK_HINTS","ロックの指定は、結果に影響しないため外しました。"),
            ("Everything","PROCEDURE_FAILS_ON_COMPUTATION_ERROR","元の手続きは、失敗した計算を NULL にして続けます。変換後は、エラーになります。"),
            ("Everything","PROCEDURE_STOPS_ON_ERROR",StopsOnError),
            ("Locked","PROCEDURE_DROPPED_LOCK_HINTS","ロックの指定は、結果に影響しないため外しました。"),
            ("Owned","ROUTINE_EXECUTE_AS_OWNER","変換できます。所有者の権限の機能が無いため、まだ実行できません。"),
            ("Quiet","PROCEDURE_FAILS_ON_COMPUTATION_ERROR","元の手続きは、失敗した計算を NULL にして続けます。変換後は、エラーになります。")
        },generated.Compatibility.Where(issue=>issue.Kind==CompatibilityObjectKind.StoredProcedure).Select(issue=>(issue.Name,issue.Code,issue.Difference))
            .OrderBy(static issue=>issue.Name,StringComparer.Ordinal).ThenBy(static issue=>issue.Code,StringComparer.Ordinal));
        // 知らせが出ても、取り込みは止めない。
        Assert.Equal(5,generated.Routines.Count(static routine=>!routine.IsStub&&!routine.SqlServerRestoreOnly));
    }

    [Fact]
    public void ImportWarningsDescribeDisabledAndEmptySecurityPolicies(){
        var source=new DatabaseCatalog("fixture",[new("dbo",[])],"Japanese_CI_AS"){
            ImportedSqlSecurityPolicies=[
                new("dbo","Disabled",false,true,false,[new("dbo","Customers",new("dbo","CanRead",["Id"]),false,null)]),
                new("dbo","Empty",true,true,false,[])
            ]
        };
        var gateway=CSharpDatabaseGenerator.Generate(source,preserveSqlRows:true,executableViews:true,runtimeSql:false,collectible:true);
        var warnings=gateway.Compatibility.Where(issue=>issue.Code=="SQL_ROW_LEVEL_SECURITY").ToArray();
        Assert.Equal(2,warnings.Length);
        var disabled=Assert.Single(warnings,issue=>issue.Name=="Disabled");
        Assert.Contains("無効",disabled.Difference);
        Assert.Contains("dbo.Customers",disabled.Difference);
        var empty=Assert.Single(warnings,issue=>issue.Name=="Empty");
        Assert.DoesNotContain("対象表は",empty.Difference);
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public Task ImportsNorthwindIntoTheGatewayPublication()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"gateway-external-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        var fullAdventureWorks=Environment.GetEnvironmentVariable("SEAMLESS_EXTERNAL_GATEWAY_ADVENTUREWORKS")=="1";
        // Northwind の画像行のページ幅と、Northwind・AdventureWorks の2 DBの試験用テーブルを確保する。
        var options=GatewayVersionedTransactions.Options() with{
            ManagedMemoryLimitBytes=fullAdventureWorks?2L<<30:384L<<20,
            TemporaryStorageLimitBytes=fullAdventureWorks?2L<<30:32L<<20,
            PageSize=64<<10,SegmentSize=1<<20,MemorySize=1<<20
        };
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var tokens=new OidcTokenVerifier(issuer.Settings);
        using var store=ManagementStore.Initialize(Path.Combine(root,"management"),"admin","TestPassword-123");
        var server=store.InstanceId;
        var subject=new SecuritySubjectId(issuer.Id,"importer");
        var viewer=new SecuritySubjectId(issuer.Id,"viewer");
        const string functionDatabase="ImportedAdventureFunctions";
        var functionResource=Guid.NewGuid();
        var functionSchema=Guid.NewGuid();
        var priceResource=Guid.NewGuid();
        var role=new SecurityRole(Guid.NewGuid(),"importer",[new(server,SecurityPermission.ManageServer|SecurityPermission.CreateDatabase),
            new(functionResource,SecurityPermission.Discover)]);
        var viewerRole=new SecurityRole(Guid.NewGuid(),"viewer",[new(functionResource,SecurityPermission.Discover),new(priceResource,SecurityPermission.Execute)]);
        var now=DateTimeOffset.UtcNow;
        using var policy=StoredAuthorization.Initialize(store,new(1,[new(server,null,SecurityResourceKind.Server,"host"),
            new(functionResource,server,SecurityResourceKind.Database,functionDatabase),new(functionSchema,functionResource,SecurityResourceKind.Schema,"dbo"),
            new(priceResource,functionSchema,SecurityResourceKind.ScalarFunction,"ufnGetProductListPrice")],[role,viewerRole],[
            new(subject,SecurityPrincipalKind.User,role.Id),new(viewer,SecurityPrincipalKind.User,viewerRole.Id)]),new(subject,"importer",[],now.AddHours(1),now),issuer.Settings);
        var authorization=new HttpGatewayAuthorization(tokens,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },database=>database==functionDatabase?functionResource:null,null,(adapter,kind,schema,name)=>
            kind==SecurityResourceKind.ScalarFunction&&schema=="dbo"&&name=="ufnGetProductListPrice"?new HttpSqlObjectBinding(priceResource,[]):null){
            OwnerRegistry=gateway.Databases
        };
        await using var manager=Seamless.Management.Server.ManagementServer.ForAuthorization(policy,tokens,certificate,new(IPAddress.Loopback,0),
            catalog:new(gateway.Transactions,authorization),ownerPipeResources:()=>new(new(){
                ParentBudget=store.ResourceBudget,MemoryLimitBytes=store.ResourceBudget.MemoryLimitBytes,TemporaryStorageLimitBytes=0,
                TemporaryDirectory=Path.Combine(root,"ipc")
            }));
        manager.Start();
        var token=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database");
        using var remote=ManagementClient.ForAccessToken("localhost",manager.Port,token,certificate);
        // IPCの名前は起動ごとに変わる。所有者接続はTCPで受け取ったサーバー情報から名前を得る。
        var ownerPipe=(await remote.InfoAsync()).OwnerPipeName;Assert.Equal(manager.PipeName,ownerPipe);
        using var pipe=ManagementClient.ForGatewayOwnerPipe(ownerPipe!,token);
        using var reader=ManagementClient.ForGatewayOwnerPipe(ownerPipe!,issuer.CreateToken(OidcDevelopmentIssuer.Audience,viewer.Value,scope:"seamless.database"));
        Assert.Contains("OwnerExternalTransferV1",(await pipe.InfoAsync()).Capabilities);
        Assert.DoesNotContain("OwnerExternalTransferV1",(await remote.InfoAsync()).Capabilities);
        Assert.DoesNotContain("OwnerExternalTransferV1",(await reader.InfoAsync()).Capabilities);
        var request=new ExternalImportPreviewRequest(new("SqlServer",Connection!),"Northwind","NorthwindImported");
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>remote.ConnectExternalAsync(request.Connection))).Code);
        Assert.Contains("Northwind",(await pipe.ConnectExternalAsync(request.Connection)).Databases,StringComparer.OrdinalIgnoreCase);
        foreach(var (database,schema,function) in new[]{
            ("WideWorldImporters","Application","DetermineCustomerAccess"),
            ("AdventureWorks2016_EXT","Security","customerAccessPredicate")
        }){
            var policyRequest=request with{SourceDatabase=database,TargetDatabase="PolicyPreview"};
            var policySource=new SqlConnectionStringBuilder(Connection){InitialCatalog=database}.ConnectionString;
            var policyCatalog=await new Seamless.Database.SqlServer.SqlServerCatalogReader(policySource).ReadForTransferAsync();
            var activePolicies=policyCatalog.ImportedSqlSecurityPolicies!.Where(policy=>policy.IsEnabled).ToArray();
            Assert.NotEmpty(activePolicies);
            var policyPreview=await pipe.PreviewExternalImportAsync(policyRequest);
            foreach(var item in activePolicies){
                var issue=Assert.Single(policyPreview.Issues,issue=>
                    issue.Code=="SQL_ROW_LEVEL_SECURITY"&&issue.Schema==item.Schema&&issue.Name==item.Name);
                Assert.Contains("SeamlessDB では適用されません",issue.Difference);
                Assert.All(item.Predicates,predicate=>Assert.Contains(predicate.Schema+"."+predicate.Table,issue.Difference));
            }
            // 手続きの動きの違いは、取り込めないものの後ろに、同じ文どうしで並ぶ。
            var notices=policyPreview.Issues.Select(static issue=>issue.Code).SkipWhile(static code=>!code.StartsWith("PROCEDURE_",StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(notices);
            Assert.Equal(notices.Where(static code=>code.StartsWith("PROCEDURE_",StringComparison.Ordinal)).Order(StringComparer.Ordinal),notices);
            var translated=Assert.Single(policyPreview.Routines,routine=>routine.Schema==schema&&routine.Name==function);
            Assert.True(translated.HasExecutableCSharp,string.Join(Environment.NewLine,policyPreview.Issues
                .Where(issue=>issue.Schema==schema&&issue.Name==function).Select(issue=>issue.Difference)));
        }
        Assert.Empty(gateway.Databases.Databases);
        var preview=await pipe.PreviewExternalImportAsync(request);
        Assert.False(preview.TargetExists);
        Assert.Contains(preview.Routines,routine=>routine is{Schema:"dbo",Name:"CustOrderHist",HasExecutableCSharp:true});
        Assert.Contains(preview.Routines,routine=>routine is{Schema:"dbo",Name:"CustOrdersOrders",HasExecutableCSharp:true});
        Assert.Contains(preview.Routines,routine=>routine is{Schema:"dbo",Name:"Ten Most Expensive Products",HasExecutableCSharp:true});
        Assert.Contains(preview.Routines,routine=>routine is{Schema:"dbo",Name:"SalesByCategory",HasExecutableCSharp:true});
        var invalid=await pipe.StartExternalImportAsync(new(request,"invalid",null,false,Guid.NewGuid()));
        Assert.Equal("Failed",(await Complete(invalid)).State);
        Assert.Empty(gateway.Databases.Databases);
        var started=await pipe.StartExternalImportAsync(new(request,preview.Token,null,false,Guid.NewGuid()));
        Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(()=>reader.ExternalTransferStatusAsync(started.OperationId))).Code);
        var finished=await Complete(started);
        Assert.True(finished.State=="Succeeded",finished.Error);
        var report=finished.Report!;
        Assert.Equal(13,report.Tables.Length);
        Assert.Equal(3308,report.Tables.Sum(static table=>table.Rows));
        var published=Assert.Single(gateway.Transactions.PublishedCatalog());
        Assert.Equal(published.Epoch,report.Version);
        Assert.All(published.Schema.Tables,table=>Assert.NotNull(table.StorageSizing));
        Assert.Equal(13,published.Adapter.Database.Options.TableStorage.Count);
        var orderId=published.Schema.Definition.Schemas.Single(schema=>schema.Name=="dbo").Tables
            .Single(table=>table.Name=="Orders").Columns.Single(column=>column.Name=="OrderID");
        Assert.Equal(11077m,orderId.InitialIdentityValue);
        Assert.Contains((await remote.DatabasesAsync()).Items,database=>database.Name==report.Database&&database.Version==report.Version);
        Assert.Contains(gateway.Databases.Resolve(report.Database).Routines,routine=>routine is{Schema:"dbo",Name:"CustOrderHist",Author:not null});
        Assert.Contains(gateway.Databases.Resolve(report.Database).Routines,routine=>routine is{Schema:"dbo",Name:"CustOrdersDetail",Author:not null});
        Assert.Contains(gateway.Databases.Resolve(report.Database).Routines,routine=>routine is{Schema:"dbo",Name:"CustOrdersOrders",Author:not null});
        Assert.Contains(gateway.Databases.Resolve(report.Database).Routines,routine=>routine is{Schema:"dbo",Name:"Ten Most Expensive Products",Author:not null});
        Assert.Contains(gateway.Databases.Resolve(report.Database).Routines,routine=>routine is{Schema:"dbo",Name:"SalesByCategory",Author:not null});
        var engine=new SqlExecutionEngine(gateway.Databases);
        using var session=new SessionContext(10,report.Database);
        Assert.Equal(3,Assert.Single(engine.Execute("SELECT COUNT(*) FROM dbo.Shippers",session).Rows)[0]);
        using var tds=TdsServer.CreateAuthenticated(0,new(gateway.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=report.Database,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=30};
        settings["Server Certificate"]=pin;
        await using var sql=new SqlConnection(settings.ConnectionString){AccessToken=token};
        await sql.OpenAsync();
        await using(var query=new SqlCommand("SELECT COUNT(*) FROM [dbo].[Shippers]",sql)){
            Assert.Equal(3,await query.ExecuteScalarAsync());
        }
        await using var source=new SqlConnection(new SqlConnectionStringBuilder(Connection){InitialCatalog="Northwind"}.ConnectionString);
        await source.OpenAsync();
        foreach(var call in new[]{"EXEC [dbo].[CustOrderHist] N'ALFKI'","EXEC [dbo].[CustOrderHist] N'XXXXX'","EXEC [dbo].[CustOrdersDetail] 10248"}){
            var expected=await ReadProcedure(source,call);
            var actual=await ReadProcedure(sql,call);
            Assert.Equal(expected.Columns,actual.Columns);
            Assert.Equal(expected.Rows.Order(StringComparer.Ordinal),actual.Rows.Order(StringComparer.Ordinal));
        }
        const string ordered="EXEC [dbo].[CustOrdersOrders] N'ALFKI'";
        var expectedOrders=await ReadProcedure(source,ordered);
        var actualOrders=await ReadProcedure(sql,ordered);
        Assert.True(expectedOrders.Rows.Length>1);
        Assert.Equal(expectedOrders.Columns,actualOrders.Columns);
        Assert.Equal(expectedOrders.Rows,actualOrders.Rows);
        const string topTen="EXEC [dbo].[Ten Most Expensive Products]";
        var expectedProducts=await ReadProcedure(source,topTen);
        var actualProducts=await ReadProcedure(sql,topTen);
        Assert.Equal(10,expectedProducts.Rows.Length);
        Assert.Equal(expectedProducts.Columns,actualProducts.Columns);
        Assert.Equal(expectedProducts.Rows,actualProducts.Rows);
        const string category="EXEC [dbo].[SalesByCategory] @CategoryName=N'Beverages'";
        var defaultYear=await ReadProcedure(source,category);
        Assert.NotEmpty(defaultYear.Rows);
        foreach(var suffix in new[]{"",", @OrdYear=N'1997'",", @OrdYear=N'bad'",", @OrdYear=NULL"}){
            var expected=await ReadProcedure(source,category+suffix);
            var actual=await ReadProcedure(sql,category+suffix);
            Assert.Equal(expected.Columns,actual.Columns);
            Assert.Equal(expected.Rows,actual.Rows);
        }

        var adventureSource=new SqlConnectionStringBuilder(Connection){InitialCatalog="AdventureWorks2016"}.ConnectionString;
        var adventure=await new Seamless.Database.SqlServer.SqlServerCatalogReader(adventureSource).ReadForTransferAsync();
        var names=new[]{"ufnLeadingZeros","ufnGetAccountingStartDate","ufnGetAccountingEndDate",
            "ufnGetProductDealerPrice","ufnGetProductListPrice","ufnGetProductStandardCost","ufnGetStock"};
        var functions=adventure.Schemas.Single(schema=>schema.Name=="dbo").Routines.Where(routine=>names.Contains(routine.Name)).ToArray();
        Assert.Equal(names.Length,functions.Length);
        var printError=adventure.Schemas.Single(schema=>schema.Name=="dbo").Routines.Single(routine=>routine.Name=="uspPrintError");
        var recursiveRoutines=adventure.Schemas.Single(schema=>schema.Name=="dbo").Routines
            .Where(routine=>routine.Name is "uspGetManagerEmployees" or "uspGetWhereUsedProductID").ToArray();
        Assert.Equal(2,recursiveRoutines.Length);
        var contactRoutine=adventure.Schemas.Single(schema=>schema.Name=="dbo").Routines
            .Single(routine=>routine.Name=="ufnGetContactInformation");
        var warehouseSource=new SqlConnectionStringBuilder(Connection){InitialCatalog="WideWorldImportersDW"}.ConnectionString;
        var warehouse=await new Seamless.Database.SqlServer.SqlServerCatalogReader(warehouseSource).ReadForTransferAsync();
        var dateRoutine=warehouse.Schemas.Single(schema=>schema.Name=="Integration").Routines
            .Single(routine=>routine.Name=="GenerateDateDimensionColumns");
        const string outputRoutineName="SeamlessImportedOutputExample";
        const string outputBody="""
            @mode int, @value int=10 OUTPUT AS
            BEGIN
                SET NOCOUNT ON;
                IF @mode>0
                BEGIN
                    SET @value=@value+@mode;
                    IF @value=13 RETURN 7;
                    RETURN -3;
                END
                ELSE
                    SET @value=ERROR_NUMBER();
                RETURN;
            END
            """;
        var integer=new Seamless.Database.Rdbms.DatabaseType(Seamless.Database.Rdbms.DatabaseTypeKind.Int32,true,SqlTypeName:"int");
        const string recursiveLimitSql="""
            WITH StepRows(N) AS (
                SELECT 0 FROM HumanResources.Employee WHERE BusinessEntityID=1
                UNION ALL
                SELECT s.N+1 FROM StepRows s
                JOIN HumanResources.Employee e ON e.BusinessEntityID IN (1,2)
                WHERE s.N<@depth
            )
            SELECT N FROM StepRows ORDER BY N OPTION (MAXRECURSION 2);
            """;
        var limitRoutine=printError with{Name="SeamlessRecursiveLimit",
            Definition="CREATE PROCEDURE dbo.SeamlessRecursiveLimit @depth int AS BEGIN SET NOCOUNT ON; "+recursiveLimitSql+" END",
            Parameters=[new(1,"@depth",integer,false)],
            ResultColumns=[new(0,"N",integer,false)]};
        var outputRoutine=printError with{Name=outputRoutineName,Definition="CREATE PROCEDURE dbo."+outputRoutineName+" "+outputBody,
            Parameters=[new(1,"@mode",integer,false),new(2,"@value",integer,true)]};
        var production=adventure.Schemas.Single(schema=>schema.Name=="Production");
        var tables=production.Tables.Where(table=>table.Name is "Product" or "ProductListPriceHistory" or "ProductCostHistory" or "ProductInventory" or "BillOfMaterials").Select(table=>{
            var columns=table.Columns.Where(column=>column.Name is "ProductID" or "StartDate" or "EndDate" or "ListPrice" or "StandardCost" or "LocationID" or "Quantity"
                or "Name" or "BillOfMaterialsID" or "ProductAssemblyID" or "ComponentID" or "PerAssemblyQty" or "BOMLevel")
                .Select((column,index)=>column with{Ordinal=index}).ToArray();
            return new Seamless.Database.Rdbms.TableCatalog(table.Name,columns,table.PrimaryKey);
        }).ToArray();
        Assert.Equal(5,tables.Length);
        var sourcePerson=adventure.Schemas.Single(schema=>schema.Name=="Person").Tables.Single(table=>table.Name=="Person");
        var person=new Seamless.Database.Rdbms.TableCatalog(sourcePerson.Name,sourcePerson.Columns
            .Where(column=>column.Name is "BusinessEntityID" or "FirstName" or "LastName").Select((column,index)=>column with{Ordinal=index}).ToArray(),sourcePerson.PrimaryKey);
        Seamless.Database.Rdbms.TableCatalog ContactTable(string schema,string name,params string[] names){
            var table=adventure.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            return new(name,table.Columns.Where(column=>names.Contains(column.Name)).Select((column,index)=>column with{Ordinal=index}).ToArray(),table.PrimaryKey);
        }
        var businessContact=ContactTable("Person","BusinessEntityContact","BusinessEntityID","PersonID","ContactTypeID");
        var contactType=ContactTable("Person","ContactType","ContactTypeID","Name");
        var vendor=ContactTable("Purchasing","Vendor","BusinessEntityID");
        var shop=ContactTable("Sales","Store","BusinessEntityID");
        var sourceEmployee=adventure.Schemas.Single(schema=>schema.Name=="HumanResources").Tables.Single(table=>table.Name=="Employee");
        var employeeColumns=sourceEmployee.Columns.Where(column=>column.Name is "BusinessEntityID" or "OrganizationNode" or "OrganizationLevel" or "JobTitle")
            .Select((column,index)=>column with{Ordinal=index}).ToArray();
        var employee=new Seamless.Database.Rdbms.TableCatalog(sourceEmployee.Name,employeeColumns,sourceEmployee.PrimaryKey);
        var sourceCustomer=adventure.Schemas.Single(schema=>schema.Name=="Sales").Tables.Single(table=>table.Name=="Customer");
        var customerColumns=sourceCustomer.Columns.Where(column=>column.Name is "CustomerID" or "AccountNumber" or "PersonID" or "StoreID")
            .Select((column,index)=>column with{Ordinal=index}).ToArray();
        var customer=new Seamless.Database.Rdbms.TableCatalog(sourceCustomer.Name,customerColumns,sourceCustomer.PrimaryKey,
            [new("AK_Customer_AccountNumber",[new("AccountNumber",false)])]);
        using(var owner=policy.CreateSession(new AuthenticatedIdentity(subject,"importer",[],now.AddHours(1),now)))
        using(var operation=owner.BeginOperation()){
            var definition=new Seamless.Database.Rdbms.DatabaseCatalog(functionDatabase,
                [new("dbo",[],routines:[..functions,printError,outputRoutine,..recursiveRoutines,limitRoutine,contactRoutine]),new("Production",tables),
                    new("HumanResources",[employee]),new("Person",[person,businessContact,contactType]),new("Sales",[customer,shop]),new("Purchasing",[vendor]),
                    new("Integration",[],routines:[dateRoutine])],adventure.DefaultCollation);
            await gateway.Transactions.CreateDatabaseAsync(definition,operation,server,
                (_,generated)=>new Seamless.Database.SqlServer.SqlServerImportSource(adventureSource,generated.Tables,consistentRead:true),
                verifyInitialData:(_,sourceData,_)=>((Seamless.Database.SqlServer.SqlServerImportSource)sourceData).Complete());
        }
        var functionRoutines=gateway.Databases.Resolve(functionDatabase).Routines;
        Assert.Equal(names.Length+7,functionRoutines.Count);
        Assert.Contains(functionRoutines,routine=>routine is{Name:"uspGetManagerEmployees",Author:not null});
        Assert.Contains(functionRoutines,routine=>routine is{Name:"uspGetWhereUsedProductID",Author:not null});
        Assert.Contains(functionRoutines,routine=>routine is{Name:"uspPrintError",Author:not null});
        Assert.Contains(functionRoutines,routine=>routine.Name==outputRoutineName&&routine.Author is not null);
        Assert.Equal(3,functionRoutines.Count(routine=>routine.Native is not null));
        Assert.Equal(4,functionRoutines.Count(routine=>routine.ScalarReader is not null));
        settings.InitialCatalog=functionDatabase;
        await using var adventureSql=new SqlConnection(settings.ConnectionString){AccessToken=token};
        await adventureSql.OpenAsync();
        await using(var warehouseSql=new SqlConnection(warehouseSource)){
            await warehouseSql.OpenAsync();
            await using(var language=new SqlCommand("SET LANGUAGE us_english; SET DATEFIRST 7; SET DATEFORMAT mdy;",warehouseSql)){
                await language.ExecuteNonQueryAsync();
            }
            foreach(var input in new[]{"NULL","'2020-12-31'","'2021-01-01'","'2024-02-29'","'2024-10-31'","'2024-11-01'"}){
                var query=$"SELECT * FROM Integration.GenerateDateDimensionColumns({input})";
                var expected=await ReadProcedure(warehouseSql,query);
                var actual=await ReadProcedure(adventureSql,query);
                Assert.Single(expected.Rows);
                Assert.Equal(expected.Columns,actual.Columns);
                Assert.Equal(expected.Rows,actual.Rows);
            }
        }
        await using var originalSql=new SqlConnection(adventureSource);
        await originalSql.OpenAsync();
        await using(var language=new SqlCommand("SET LANGUAGE us_english",originalSql)){await language.ExecuteNonQueryAsync();}
        var contactAdapter=Assert.IsType<InProcessDatabaseAdapter>(gateway.Databases.Resolve(functionDatabase).Adapter);
        var databaseType=contactAdapter.Database.GetType();
        var contactMethod=databaseType.Assembly.GetType($"{databaseType.Namespace}.Extensions.dbo",throwOnError:true)!
            .GetMethod("ufnGetContactInformation",global::System.Reflection.BindingFlags.Public|global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.DeclaredOnly);
        Assert.NotNull(contactMethod);
        Assert.Equal(typeof(IEnumerable<>),contactMethod.ReturnType.GetGenericTypeDefinition());
        await using var contactIds=new SqlCommand("""
            SELECT MIN(PersonID) FROM Person.BusinessEntityContact WHERE BusinessEntityID IN (SELECT BusinessEntityID FROM Purchasing.Vendor)
            UNION ALL SELECT MIN(PersonID) FROM Person.BusinessEntityContact WHERE BusinessEntityID IN (SELECT BusinessEntityID FROM Sales.Store)
            UNION ALL SELECT MIN(PersonID) FROM Sales.Customer WHERE StoreID IS NULL;
            """,originalSql);
        var inputs=new List<int?>{null,-1,3};
        await using(var contactReader=await contactIds.ExecuteReaderAsync()){
            while(await contactReader.ReadAsync()){inputs.Add(contactReader.GetInt32(0));}
        }
        var seenRoles=new HashSet<string>(StringComparer.Ordinal);
        using var contactSession=new SessionContext(11,functionDatabase);
        foreach(var input in inputs){
            var arg=input?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??"NULL";
            var sqlText=$"SELECT * FROM dbo.ufnGetContactInformation({arg})";
            var expected=await ReadProcedure(originalSql,sqlText);
            var throughTds=await ReadProcedure(adventureSql,sqlText);
            Assert.Equal(expected.Columns,throughTds.Columns);
            Assert.Equal(expected.Rows.Order(StringComparer.Ordinal),throughTds.Rows.Order(StringComparer.Ordinal));
            using var read=gateway.Transactions.AcquireRead(contactSession,contactAdapter);
            var actual=gateway.Transactions.ExecuteNativeOperation(contactSession,()=>{
                using var receiver=new RoutineReceiverLease(contactAdapter,contactMethod.GetParameters()[0].ParameterType,contactSession.SnapshotTransaction?.Scope,(_,write)=>Assert.False(write));
                var rows=(global::System.Collections.IEnumerable)contactMethod.Invoke(null,[receiver.Value,input])!;
                return rows.Cast<object>().Select(row=>{
                    var values=contactRoutine.ResultColumns.Select(column=>row.GetType().GetProperty(column.Name)!.GetValue(row))
                        .Select(value=>value is global::Seamless.Collections.IFixedText text?text.ToString():value).ToArray();
                    seenRoles.Add((string)values[^1]!);
                    return global::System.Text.Json.JsonSerializer.Serialize(values);
                }).Order(StringComparer.Ordinal).ToArray();
            });
            Assert.Equal(expected.Rows.Distinct().Order(StringComparer.Ordinal),actual);
        }
        Assert.Equal(new[]{"Consumer","Employee","Store Contact","Vendor Contact"},seenRoles.Order(StringComparer.Ordinal));
        foreach(var apply in new[]{"CROSS APPLY dbo.ufnGetContactInformation(e.BusinessEntityID)","OUTER APPLY dbo.ufnGetContactInformation(-e.BusinessEntityID)"}){
            var applySql="SELECT e.BusinessEntityID, f.PersonID, f.BusinessEntityType "
                +"FROM (SELECT BusinessEntityID FROM HumanResources.Employee WHERE BusinessEntityID IN (1,3)) e "+apply+" f";
            var expected=await ReadProcedure(originalSql,applySql);
            var actual=await ReadProcedure(adventureSql,applySql);
            Assert.NotEmpty(expected.Rows);
            Assert.Equal(expected.Columns,actual.Columns);
            Assert.Equal(expected.Rows.Order(StringComparer.Ordinal),actual.Rows.Order(StringComparer.Ordinal));
        }
        foreach(var (call,rows) in new[]{
            ("EXEC dbo.uspGetManagerEmployees @BusinessEntityID=3",13),
            ("EXEC dbo.uspGetWhereUsedProductID @StartProductID=1,@CheckDate='20120101'",100)
        }){
            var expected=await ReadProcedure(originalSql,call);
            var actual=await ReadProcedure(adventureSql,call);
            Assert.Equal(rows,expected.Rows.Length);
            Assert.Equal(expected.Columns,actual.Columns);
            Assert.Equal(expected.Rows,actual.Rows);
        }
        var expectedLimit=await ReadProcedure(originalSql,"DECLARE @depth int=2; "+recursiveLimitSql);
        var actualLimit=await ReadProcedure(adventureSql,"EXEC dbo.SeamlessRecursiveLimit @depth=2");
        Assert.Equal(new[]{"[0]","[1]","[1]","[2]","[2]","[2]","[2]"},expectedLimit.Rows);
        Assert.Equal(expectedLimit.Columns,actualLimit.Columns);
        Assert.Equal(expectedLimit.Rows,actualLimit.Rows);
        Assert.Equal(530,(await Assert.ThrowsAsync<SqlException>(()=>ReadProcedure(originalSql,"DECLARE @depth int=3; "+recursiveLimitSql))).Number);
        Assert.Equal(530,(await Assert.ThrowsAsync<SqlException>(()=>ReadProcedure(adventureSql,"EXEC dbo.SeamlessRecursiveLimit @depth=3"))).Number);
        const string temporaryOutputRoutine="#SeamlessImportedOutputExample";
        await using(var create=new SqlCommand("CREATE PROCEDURE "+temporaryOutputRoutine+" "+outputBody,originalSql)){
            await create.ExecuteNonQueryAsync();
        }
        try{
            foreach(var (mode,input) in new (object Mode,object? Input)[]{(3,12),(3,DBNull.Value),(0,12),(DBNull.Value,12),(3,null)}){
                var expected=await CallOutput(originalSql,temporaryOutputRoutine,mode,input);
                var actual=await CallOutput(adventureSql,"dbo."+outputRoutineName,mode,input);
                Assert.Equal(expected,actual);
            }
            Assert.Equal(7,(await CallOutput(adventureSql,"dbo."+outputRoutineName,3,null)).Status);
            const string invoke="DECLARE @status int,@value int=12; EXEC @status={0} @mode=3,@value=@value OUTPUT; SELECT @status AS Status,@value AS Value";
            var expectedExec=await ReadProcedure(originalSql,invoke.Replace("{0}",temporaryOutputRoutine,StringComparison.Ordinal));
            var actualExec=await ReadProcedure(adventureSql,invoke.Replace("{0}","dbo."+outputRoutineName,StringComparison.Ordinal));
            Assert.Equal(expectedExec.Columns,actualExec.Columns);
            Assert.Equal(expectedExec.Rows,actualExec.Rows);
            Assert.Equal("[-3,15]",Assert.Single(actualExec.Rows));
        }finally{
            await using var drop=new SqlCommand("DROP PROCEDURE "+temporaryOutputRoutine,originalSql);
            await drop.ExecuteNonQueryAsync();
        }
        foreach(var print in new[]{"EXEC dbo.uspPrintError","BEGIN TRY SELECT 1/0; END TRY BEGIN CATCH EXEC dbo.uspPrintError; END CATCH"}){
            var expectedPrint=await ReadMessages(originalSql,print);
            var actualPrint=await ReadMessages(adventureSql,print);
            Assert.Equal(2,expectedPrint.Length);
            Assert.Equal(expectedPrint,actualPrint);
        }
        var directPrint=await ReadMessages(adventureSql,"EXEC dbo.uspPrintError");
        Assert.Equal([" "," "],directPrint.Select(message=>message.Text).ToArray());
        const string errorQuery="SELECT ERROR_NUMBER() AS Number,ERROR_SEVERITY() AS Severity,ERROR_STATE() AS State,ERROR_LINE() AS Line,ERROR_PROCEDURE() AS ProcedureName,ERROR_MESSAGE() AS [Message]";
        var clearedError=await ReadProcedure(originalSql,errorQuery);
        Assert.Equal("[null,null,null,null,null,null]",Assert.Single(clearedError.Rows));
        Assert.Equal(clearedError.Rows,(await ReadProcedure(adventureSql,errorQuery)).Rows);
        var expectedError=await ReadProcedure(originalSql,"BEGIN TRY DECLARE @zero int=0; SET @zero=1/@zero; END TRY BEGIN CATCH "+errorQuery+"; END CATCH");
        var actualError=await ReadProcedure(adventureSql,"BEGIN TRY SELECT 1/0; END TRY BEGIN CATCH "+errorQuery+"; END CATCH");
        Assert.Equal(expectedError.Columns,actualError.Columns);
        Assert.Equal(expectedError.Rows,actualError.Rows);
        Assert.Contains("8134",Assert.Single(actualError.Rows),StringComparison.Ordinal);
        Assert.Equal(clearedError.Rows,(await ReadProcedure(adventureSql,errorQuery)).Rows);
        await using(var collision=new SqlCommand("SELECT @__seamless_error_number AS Supplied, ERROR_NUMBER() AS Caught, N'ERROR_NUMBER()' AS Literal",adventureSql)){
            collision.Parameters.AddWithValue("@__seamless_error_number",123);
            await using var results=await collision.ExecuteReaderAsync();
            Assert.True(await results.ReadAsync());
            Assert.Equal(123,results.GetInt32(0));
            Assert.True(results.IsDBNull(1));
            Assert.Equal("ERROR_NUMBER()",results.GetString(2));
        }
        const string hierarchyQuery="SELECT BusinessEntityID,OrganizationLevel, e.OrganizationNode.GetLevel() AS DirectLevel FROM HumanResources.Employee AS e ORDER BY BusinessEntityID";
        var expectedHierarchy=await ReadProcedure(originalSql,hierarchyQuery);
        var actualHierarchy=await ReadProcedure(adventureSql,hierarchyQuery);
        Assert.Equal(290,expectedHierarchy.Rows.Length);
        Assert.Equal(expectedHierarchy.Columns,actualHierarchy.Columns);
        Assert.Equal(expectedHierarchy.Rows,actualHierarchy.Rows);
        const string accountQuery="SELECT TOP(20) CustomerID,AccountNumber FROM Sales.Customer ORDER BY CustomerID";
        var expectedAccounts=await ReadProcedure(originalSql,accountQuery);
        var actualAccounts=await ReadProcedure(adventureSql,accountQuery);
        Assert.Equal(20,expectedAccounts.Rows.Length);
        Assert.Equal(expectedAccounts.Columns,actualAccounts.Columns);
        Assert.Equal(expectedAccounts.Rows,actualAccounts.Rows);
        const string scalarQuery="SELECT dbo.ufnLeadingZeros(7) AS Code,dbo.ufnLeadingZeros(NULL) AS NullCode,dbo.ufnGetAccountingStartDate() AS StartDate,dbo.ufnGetAccountingEndDate() AS EndDate";
        var expectedFunctions=await ReadProcedure(originalSql,scalarQuery);
        var actualFunctions=await ReadProcedure(adventureSql,scalarQuery);
        Assert.Equal(expectedFunctions.Columns,actualFunctions.Columns);
        Assert.Equal(expectedFunctions.Rows,actualFunctions.Rows);
        const string date="CONVERT(datetime,'20110531',112)";
        var priceQuery=$"SELECT dbo.ufnGetProductListPrice(707,{date}) AS ListPrice,dbo.ufnGetProductDealerPrice(707,{date}) AS DealerPrice,dbo.ufnGetProductStandardCost(707,{date}) AS StandardCost,dbo.ufnGetProductListPrice(-1,{date}) AS Missing";
        var expectedPrices=await ReadProcedure(originalSql,priceQuery);
        Assert.Contains("33.6442",Assert.Single(expectedPrices.Rows),StringComparison.Ordinal);
        var actualPrices=await ReadProcedure(adventureSql,priceQuery);
        Assert.Equal(expectedPrices.Columns,actualPrices.Columns);
        Assert.Equal(expectedPrices.Rows,actualPrices.Rows);
        await using(var transaction=(SqlTransaction)await adventureSql.BeginTransactionAsync()){
            await using var update=new SqlCommand($"UPDATE Production.ProductListPriceHistory SET ListPrice=123.4500 WHERE ProductID=707 AND StartDate={date}",adventureSql,transaction);
            Assert.Equal(1,await update.ExecuteNonQueryAsync());
            await using var inTransaction=new SqlCommand($"SELECT dbo.ufnGetProductListPrice(707,{date})",adventureSql,transaction);
            Assert.Equal(123.4500m,await inTransaction.ExecuteScalarAsync());
            await transaction.RollbackAsync();
        }
        Assert.Equal(expectedPrices.Rows,(await ReadProcedure(adventureSql,priceQuery)).Rows);
        var stockProduct=await StockProduct(originalSql);
        var stockQuery=$"SELECT dbo.ufnGetStock({stockProduct}) AS Available,dbo.ufnGetStock(-1) AS Missing,dbo.ufnGetStock(NULL) AS NullInput";
        var expectedStock=await ReadProcedure(originalSql,stockQuery);
        var actualStock=await ReadProcedure(adventureSql,stockQuery);
        Assert.Equal(expectedStock.Columns,actualStock.Columns);
        Assert.Equal(expectedStock.Rows,actualStock.Rows);
        var stockValues=System.Text.Json.JsonSerializer.Deserialize<int[]>(Assert.Single(actualStock.Rows))!;
        Assert.True(stockValues[0]>0);
        Assert.Equal(new[]{0,0},stockValues[1..]);
        await using var unauthorized=new SqlConnection(settings.ConnectionString){
            AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,viewer.Value,scope:"seamless.database")
        };
        await unauthorized.OpenAsync();
        await using var forbidden=new SqlCommand(scalarQuery,unauthorized);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>forbidden.ExecuteReaderAsync())).Number);
        await using var forbiddenContacts=new SqlCommand("SELECT * FROM dbo.ufnGetContactInformation(3)",unauthorized);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>forbiddenContacts.ExecuteReaderAsync())).Number);
        // C# の本体で公開した読み取り専用の関数は、DB を閲覧できる全員が実行できる(20261114Argon.md)。表の直接の読み取りは拒む。
        var listPrice=$"SELECT dbo.ufnGetProductListPrice(707,{date}) AS ListPrice";
        Assert.Equal((await ReadProcedure(adventureSql,listPrice)).Rows,(await ReadProcedure(unauthorized,listPrice)).Rows);
        await using var forbiddenTable=new SqlCommand("SELECT TOP(1) ListPrice FROM Production.ProductListPriceHistory",unauthorized);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>forbiddenTable.ExecuteScalarAsync())).Number);
        await using var forbiddenPrint=new SqlCommand("BEGIN TRY SELECT 1/0; END TRY BEGIN CATCH EXEC dbo.uspPrintError; END CATCH",unauthorized);
        Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>forbiddenPrint.ExecuteNonQueryAsync())).Number);

        if(fullAdventureWorks){
            const string fullName="AdventureWorks2016Imported";
            var fullRequest=new ExternalImportPreviewRequest(request.Connection,"AdventureWorks2016",fullName);
            var fullPreview=await pipe.PreviewExternalImportAsync(fullRequest);
            Assert.Equal(71,fullPreview.Tables.Length);
            var full=await Complete(await pipe.StartExternalImportAsync(new(fullRequest,fullPreview.Token,null,false,Guid.NewGuid())),TimeSpan.FromMinutes(10));
            Assert.True(full.State=="Succeeded",full.Error);
            var fullReport=full.Report!;
            Assert.Equal(71,fullReport.Tables.Length);
            Assert.Equal(760838,fullReport.Tables.Sum(static table=>table.Rows));
            Assert.Equal(21,fullReport.Routines.Count(static routine=>routine.HasSqlDefinition));
            var fullPublication=Assert.Single(gateway.Transactions.PublishedCatalog(),item=>item.Name==fullName);
            Assert.All(fullPublication.Schema.Tables,table=>Assert.NotNull(table.StorageSizing));
            Assert.Equal(71,fullPublication.Adapter.Database.Options.TableStorage.Count);
            Assert.Contains((await remote.DatabasesAsync()).Items,database=>database.Name==fullName&&database.Version==fullReport.Version);
            settings.InitialCatalog=fullName;
            await using var fullSql=new SqlConnection(settings.ConnectionString){AccessToken=token};
            await fullSql.OpenAsync();
            Assert.Equal(expectedHierarchy.Rows,(await ReadProcedure(fullSql,hierarchyQuery)).Rows);
            const string documentQuery="SELECT Title,DocumentLevel,d.DocumentNode.GetLevel() AS DirectLevel FROM Production.Document AS d ORDER BY d.DocumentNode";
            var expectedDocuments=await ReadProcedure(originalSql,documentQuery);
            var actualDocuments=await ReadProcedure(fullSql,documentQuery);
            Assert.NotEmpty(expectedDocuments.Rows);
            Assert.Equal(expectedDocuments.Columns,actualDocuments.Columns);
            Assert.Equal(expectedDocuments.Rows,actualDocuments.Rows);
            Assert.Equal(expectedPrices.Rows,(await ReadProcedure(fullSql,priceQuery)).Rows);
            Assert.Equal(expectedStock.Rows,(await ReadProcedure(fullSql,stockQuery)).Rows);
        }

        static async Task<(string Text,int Number,byte Severity,byte State)[]> ReadMessages(SqlConnection connection,string sql){
            var messages=new List<(string,int,byte,byte)>();
            SqlInfoMessageEventHandler receive=(_,args)=>{
                foreach(SqlError error in args.Errors){messages.Add((error.Message,error.Number,error.Class,error.State));}
            };
            connection.InfoMessage+=receive;
            try{
                await using var command=new SqlCommand(sql,connection);
                await command.ExecuteNonQueryAsync();
                return messages.ToArray();
            }finally{connection.InfoMessage-=receive;}
        }

        async Task<ExternalTransferStatus> Complete(ExternalTransferStatus status,TimeSpan? maximumWait=null){
            using var timeout=new CancellationTokenSource(maximumWait??TimeSpan.FromMinutes(3));
            while(status.State=="Running"){
                await Task.Delay(150,timeout.Token);
                status=await pipe.ExternalTransferStatusAsync(status.OperationId,timeout.Token);
            }
            return status;
        }
    });

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public Task ImportedProcedureInsertUsesSqlIdentityAndTransaction()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"gateway-insert-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        var options=GatewayVersionedTransactions.Options() with{
            ManagedMemoryLimitBytes=256L<<20,PageSize=64<<10,SegmentSize=1<<20,MemorySize=1<<20
        };
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var tokens=new OidcTokenVerifier(issuer.Settings);
        using var store=ManagementStore.Initialize(Path.Combine(root,"management"),"admin","TestPassword-123");
        var server=store.InstanceId;
        var subject=new SecuritySubjectId(issuer.Id,"importer");
        var viewer=new SecuritySubjectId(issuer.Id,"viewer");
        const string insertDatabase="ImportedProcedureInsert";
        const string insertRoutine="WriteEvent";
        var insertResource=Guid.NewGuid();
        var insertSchema=Guid.NewGuid();
        var insertProcedure=Guid.NewGuid();
        var ownerRole=new SecurityRole(Guid.NewGuid(),"importer",[new(server,SecurityPermission.ManageServer|SecurityPermission.CreateDatabase),
            new(insertResource,SecurityPermission.Discover)]);
        var viewerRole=new SecurityRole(Guid.NewGuid(),"viewer",[new(insertResource,SecurityPermission.Discover),new(insertProcedure,SecurityPermission.Execute)]);
        var now=DateTimeOffset.UtcNow;
        using var policy=StoredAuthorization.Initialize(store,new(1,[new(server,null,SecurityResourceKind.Server,"host"),
            new(insertResource,server,SecurityResourceKind.Database,insertDatabase),new(insertSchema,insertResource,SecurityResourceKind.Schema,"dbo"),
            new(insertProcedure,insertSchema,SecurityResourceKind.Procedure,insertRoutine)],[ownerRole,viewerRole],[
            new(subject,SecurityPrincipalKind.User,ownerRole.Id),new(viewer,SecurityPrincipalKind.User,viewerRole.Id)]),new(subject,"importer",[],now.AddHours(1),now),issuer.Settings);
        var authorization=new HttpGatewayAuthorization(tokens,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },database=>database==insertDatabase?insertResource:null,null,(_,kind,schema,name)=>
            kind==SecurityResourceKind.Procedure&&schema=="dbo"&&name==insertRoutine?new HttpSqlObjectBinding(insertProcedure,[]):null){
            OwnerRegistry=gateway.Databases
        };
        using var tds=TdsServer.CreateAuthenticated(0,new(gateway.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var writerSettings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=insertDatabase,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=15};
        writerSettings["Server Certificate"]=pin;
        var token=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database");
        await using var originalSql=new SqlConnection(new SqlConnectionStringBuilder(Connection){Pooling=false}.ConnectionString);
        await originalSql.OpenAsync();
        var integer=new DatabaseType(DatabaseTypeKind.Int32,true,SqlTypeName:"int");
        const string insertBody="""
            @mode int,@value int OUTPUT AS
            BEGIN
                SET NOCOUNT ON;
                IF @mode=-1 OR @mode=-2
                BEGIN
                    IF @mode=-2 EXEC dbo.WriteEventNotice;
                    SET @value=XACT_STATE();
                    RETURN 0;
                END
                BEGIN TRY
                    INSERT INTO dbo.ProcedureEvents (EventValue) VALUES (@mode);
                    SET @value=@@IDENTITY;
                    RETURN 0;
                END TRY
                BEGIN CATCH
                    SET @value=ERROR_NUMBER()*1000+ERROR_LINE();
                    PRINT 'caught';
                    EXEC dbo.WriteEventNotice;
                    RETURN -3;
                END CATCH
            END
            """;
        var insertDefinition=new RoutineCatalog("dbo",insertRoutine,RoutineKind.StoredProcedure,null,[new(1,"@mode",integer,false),new(2,"@value",integer,true)],[],"CREATE PROCEDURE dbo."+insertRoutine+" "+insertBody,true,0,1);
        const string noticeBody=" AS BEGIN SET NOCOUNT ON; PRINT CONVERT(varchar(20),ERROR_NUMBER()); END";
        var notice=new RoutineCatalog("dbo","WriteEventNotice",RoutineKind.StoredProcedure,null,[],[],
            "CREATE PROCEDURE dbo.WriteEventNotice"+noticeBody,false,0,0);
        var eventTable=new TableCatalog("ProcedureEvents",
            [new ColumnCatalog(0,"EventId",integer with{IsNullable=false},true){IdentitySeed=20,IdentityIncrement=5},
             new(1,"EventValue",integer with{IsNullable=false},false)],
            new("PK_ProcedureEvents",[new("EventId",false)]));
        using(var owner=policy.CreateSession(new AuthenticatedIdentity(subject,"importer",[],now.AddHours(1),now)))
        using(var operation=owner.BeginOperation()){
            await gateway.Transactions.CreateDatabaseAsync(new(insertDatabase,[new("dbo",[eventTable],routines:[insertDefinition,notice])],"Japanese_CI_AS"),operation,server);
        }
        var publishedRoutines=gateway.Databases.Resolve(insertDatabase).Routines;
        Assert.Equal(2,publishedRoutines.Count);
        Assert.All(publishedRoutines,routine=>Assert.NotNull(routine.Author));
        await using var insertSql=new SqlConnection(writerSettings.ConnectionString){AccessToken=token};
        await insertSql.OpenAsync();
        await using(var createTable=new SqlCommand("CREATE TABLE #ProcedureEvents (EventId int IDENTITY(20,5) PRIMARY KEY,EventValue int NOT NULL)",originalSql)){
            await createTable.ExecuteNonQueryAsync();
        }
        await using(var createNotice=new SqlCommand("CREATE PROCEDURE #WriteEventNotice"+noticeBody,originalSql)){
            await createNotice.ExecuteNonQueryAsync();
        }
        var originalBody=insertBody.Replace("dbo.ProcedureEvents","#ProcedureEvents",StringComparison.Ordinal)
            .Replace("dbo.WriteEventNotice","#WriteEventNotice",StringComparison.Ordinal);
        await using(var createRoutine=new SqlCommand("CREATE PROCEDURE #WriteEvent "+originalBody,originalSql)){
            await createRoutine.ExecuteNonQueryAsync();
        }
        try{
            const string readEvents="SELECT EventId,EventValue FROM dbo.ProcedureEvents ORDER BY EventId";
            var committed=await CallOutput(insertSql,"dbo.WriteEvent",42,DBNull.Value);
            Assert.Equal(((object)0,(object?)20),committed);
            Assert.Equal(await CallOutput(originalSql,"#WriteEvent",42,DBNull.Value),committed);
            var idle=await CallOutput(insertSql,"dbo.WriteEvent",-1,DBNull.Value);
            Assert.Equal(((object)0,(object?)0),idle);
            Assert.Equal(await CallOutput(originalSql,"#WriteEvent",-1,DBNull.Value),idle);
            await using(var transaction=(SqlTransaction)await insertSql.BeginTransactionAsync()){
                await using var sourceTransaction=(SqlTransaction)await originalSql.BeginTransactionAsync();
                var active=await CallOutput(insertSql,"dbo.WriteEvent",-1,DBNull.Value,transaction);
                Assert.Equal(((object)0,(object?)1),active);
                Assert.Equal(await CallOutput(originalSql,"#WriteEvent",-1,DBNull.Value,sourceTransaction),active);
                await sourceTransaction.RollbackAsync();
                var uncommitted=await CallOutput(insertSql,"dbo.WriteEvent",55,DBNull.Value,transaction);
                Assert.Equal(((object)0,(object?)25),uncommitted);
                await transaction.RollbackAsync();
            }
            var actual=await ReadProcedure(insertSql,readEvents);
            var expected=await ReadProcedure(originalSql,readEvents.Replace("dbo.ProcedureEvents","#ProcedureEvents",StringComparison.Ordinal));
            Assert.Equal(expected.Columns,actual.Columns);
            Assert.Equal(expected.Rows,actual.Rows);
            var (invalid,messages)=await CallAndReadMessages(insertSql,"dbo.WriteEvent");
            Assert.Equal((-3,515011),(Assert.IsType<int>(invalid.Status),Assert.IsType<int>(invalid.Output)));
            var (originalInvalid,originalMessages)=await CallAndReadMessages(originalSql,"#WriteEvent");
            Assert.Equal(originalInvalid,invalid);
            Assert.Equal(new[]{"caught","515"},messages);
            Assert.Equal(originalMessages,messages);
            Assert.Equal("[null]",Assert.Single((await ReadProcedure(insertSql,"SELECT ERROR_NUMBER()")).Rows));
            const string originalDoomed="""
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @value int,@status int;
                EXEC #WriteEvent NULL,@value OUTPUT;
                EXEC @status=#WriteEvent -1,@value OUTPUT;
                SELECT @status AS Status,@value AS Value;
                ROLLBACK TRANSACTION;
                SET XACT_ABORT OFF;
                """;
            await using(var abort=new SqlCommand("SET XACT_ABORT ON",insertSql)){await abort.ExecuteNonQueryAsync();}
            await using(var transaction=(SqlTransaction)await insertSql.BeginTransactionAsync()){
                Assert.Equal(invalid,await CallOutput(insertSql,"dbo.WriteEvent",DBNull.Value,DBNull.Value,transaction));
                var doomed=await CallOutput(insertSql,"dbo.WriteEvent",-1,DBNull.Value,transaction);
                Assert.Equal(((object)0,(object?)-1),doomed);
                Assert.Equal("[0,-1]",Assert.Single((await ReadProcedure(originalSql,originalDoomed)).Rows));
                await transaction.RollbackAsync();
            }
            await using var denied=new SqlConnection(writerSettings.ConnectionString){
                AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,viewer.Value,scope:"seamless.database")
            };
            await denied.OpenAsync();
            var deniedInsert=await Assert.ThrowsAsync<SqlException>(()=>CallOutput(denied,"dbo.WriteEvent",88,DBNull.Value));
            Assert.Equal(229,deniedInsert.Number);
            var deniedCall=await Assert.ThrowsAsync<SqlException>(()=>CallOutput(denied,"dbo.WriteEvent",-2,DBNull.Value));
            Assert.Equal(229,deniedCall.Number);
            Assert.Equal(expected.Rows,(await ReadProcedure(insertSql,readEvents)).Rows);
        }finally{
            await using var drop=new SqlCommand("DROP PROCEDURE #WriteEvent; DROP PROCEDURE #WriteEventNotice; DROP TABLE #ProcedureEvents;",originalSql);
            await drop.ExecuteNonQueryAsync();
        }

        const string logDatabase="ImportedAdventureLog";
        var adventureConnection=new SqlConnectionStringBuilder(Connection){InitialCatalog="AdventureWorks2016",Pooling=false}.ConnectionString;
        var originalCatalog=await new Seamless.Database.SqlServer.SqlServerCatalogReader(adventureConnection).ReadForTransferAsync();
        var dbo=originalCatalog.Schemas.Single(schema=>schema.Name=="dbo");
        var originalLog=Assert.Single(dbo.Routines,routine=>routine.Name=="uspLogError");
        var originalPrint=Assert.Single(dbo.Routines,routine=>routine.Name=="uspPrintError");
        var errorTable=Assert.Single(dbo.Tables,table=>table.Name=="ErrorLog");
        using(var owner=policy.CreateSession(new AuthenticatedIdentity(subject,"importer",[],now.AddHours(1),now)))
        using(var operation=owner.BeginOperation()){
            var definition=new DatabaseCatalog(logDatabase,[new("dbo",[errorTable],routines:[originalLog,originalPrint])],originalCatalog.DefaultCollation);
            await gateway.Transactions.CreateDatabaseAsync(definition,operation,server);
        }
        var logRegistration=gateway.Databases.Resolve(logDatabase);
        var logRoutines=logRegistration.Routines;
        Assert.Equal(2,logRoutines.Count);
        Assert.All(logRoutines,routine=>Assert.NotNull(routine.Author));
        var logType=Assert.IsType<InProcessDatabaseAdapter>(logRegistration.Adapter).Database.GetType();
        var changedDefault=originalLog with{Definition="CREATE PROCEDURE dbo.uspLogError @ErrorLogID int=37 OUTPUT AS RETURN 0;"};
        var logBinding=new GeneratedRoutineBinding(logDatabase,"dbo",originalLog.Name,RoutineKind.StoredProcedure,
            logType.Namespace+".Procedures.dbo",originalLog.Name,"","",false);
        var boundWithChangedCatalog=AuthorProcedure.BindImported(logType,logBinding,changedDefault,Seamless.Database.Query.SqlDialect.SqlServer);
        Assert.Equal(0,Assert.Single(boundWithChangedCatalog.Parameters(changedDefault)).DefaultValue);
        var logSettings=new SqlConnectionStringBuilder(writerSettings.ConnectionString){InitialCatalog=logDatabase};
        await using var logSql=new SqlConnection(logSettings.ConnectionString){AccessToken=token};
        await logSql.OpenAsync();
        foreach(var input in new object[]{99,DBNull.Value}){
            await using var noError=new SqlCommand("dbo.uspLogError",logSql){CommandType=System.Data.CommandType.StoredProcedure};
            var id=noError.Parameters.Add("@ErrorLogID",System.Data.SqlDbType.Int);
            id.Value=input;
            id.Direction=System.Data.ParameterDirection.InputOutput;
            await noError.ExecuteNonQueryAsync();
            Assert.Equal(0,id.Value);
        }
        const string projection="SELECT ErrorLogID,ErrorNumber,ErrorSeverity,ErrorState,ErrorProcedure,ErrorLine,ErrorMessage FROM ";
        Assert.Empty((await ReadProcedure(logSql,projection+"dbo.ErrorLog")).Rows);
        await using var sourceLogSql=new SqlConnection(adventureConnection);
        await sourceLogSql.OpenAsync();
        const string sourceTable="""
            SET LANGUAGE us_english;
            CREATE TABLE #ErrorLog (
                ErrorLogID int IDENTITY(1,1) PRIMARY KEY,
                UserName sysname NOT NULL, ErrorNumber int NOT NULL, ErrorSeverity int NULL,
                ErrorState int NULL, ErrorProcedure nvarchar(126) NULL, ErrorLine int NULL, ErrorMessage nvarchar(4000) NOT NULL
            );
            """;
        await using(var createLog=new SqlCommand(sourceTable,sourceLogSql)){await createLog.ExecuteNonQueryAsync();}
        var sourcePrintDefinition=originalPrint.Definition!.Replace("[dbo].[uspPrintError]","#uspPrintError",StringComparison.OrdinalIgnoreCase);
        var sourceLogDefinition=originalLog.Definition!.Replace("[dbo].[uspLogError]","#uspLogError",StringComparison.OrdinalIgnoreCase)
            .Replace("[dbo].[uspPrintError]","#uspPrintError",StringComparison.OrdinalIgnoreCase)
            .Replace("[dbo].[ErrorLog]","#ErrorLog",StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE PROCEDURE #uspPrintError",sourcePrintDefinition,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE PROCEDURE #uspLogError",sourceLogDefinition,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("INSERT #ErrorLog",sourceLogDefinition,StringComparison.OrdinalIgnoreCase);
        await using(var createPrint=new SqlCommand(sourcePrintDefinition,sourceLogSql)){await createPrint.ExecuteNonQueryAsync();}
        await using(var createProcedure=new SqlCommand(sourceLogDefinition,sourceLogSql)){await createProcedure.ExecuteNonQueryAsync();}
        try{
            const string captureError="BEGIN TRY SELECT 1/0; END TRY BEGIN CATCH EXEC ";
            await using(var insertLog=new SqlCommand(captureError+"dbo.uspLogError; END CATCH",logSql)){await insertLog.ExecuteNonQueryAsync();}
            await using(var insertSourceLog=new SqlCommand(captureError+"#uspLogError; END CATCH",sourceLogSql)){await insertSourceLog.ExecuteNonQueryAsync();}
            var expectedLog=await ReadProcedure(sourceLogSql,projection+"#ErrorLog");
            var actualLog=await ReadProcedure(logSql,projection+"dbo.ErrorLog");
            Assert.Equal(expectedLog.Columns,actualLog.Columns);
            Assert.Equal(expectedLog.Rows,actualLog.Rows);
            Assert.Contains("8134",Assert.Single(actualLog.Rows),StringComparison.Ordinal);
            await using var user=new SqlCommand("SELECT UserName FROM dbo.ErrorLog",logSql);
            Assert.Equal("dbo",await user.ExecuteScalarAsync());
        }finally{
            await using var drop=new SqlCommand("DROP PROCEDURE #uspLogError; DROP PROCEDURE #uspPrintError; DROP TABLE #ErrorLog;",sourceLogSql);
            await drop.ExecuteNonQueryAsync();
        }

        static async Task<((object Status,object? Output) Result,string[] Messages)> CallAndReadMessages(SqlConnection connection,string procedure){
            var messages=new List<string>();
            void Receive(object _,SqlInfoMessageEventArgs args)=>messages.AddRange(args.Errors.Cast<SqlError>().Select(error=>error.Message));
            connection.InfoMessage+=Receive;
            try{return(await CallOutput(connection,procedure,DBNull.Value,DBNull.Value),messages.ToArray());}
            finally{connection.InfoMessage-=Receive;}
        }
    });

    [Fact,Trait("Category","Integration")]
    public Task ImportedEmployeeHireUpdatesAndLogsDuplicate()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"gateway-hire-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        var options=GatewayVersionedTransactions.Options() with{
            ManagedMemoryLimitBytes=256L<<20,PageSize=64<<10,SegmentSize=1<<20,MemorySize=1<<20
        };
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var tokens=new OidcTokenVerifier(issuer.Settings);
        using var store=ManagementStore.Initialize(Path.Combine(root,"management"),"admin","TestPassword-123");
        var server=store.InstanceId;
        var subject=new SecuritySubjectId(issuer.Id,"importer");
        var now=DateTimeOffset.UtcNow;
        var ownerRole=new SecurityRole(Guid.NewGuid(),"importer",[new(server,SecurityPermission.ManageServer|SecurityPermission.CreateDatabase)]);
        using var policy=StoredAuthorization.Initialize(store,new(1,[new(server,null,SecurityResourceKind.Server,"host")],[ownerRole],[
            new(subject,SecurityPrincipalKind.User,ownerRole.Id)]),new(subject,"importer",[],now.AddHours(1),now),issuer.Settings);
        var authorization=new HttpGatewayAuthorization(tokens,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },static _=>null){OwnerRegistry=gateway.Databases};
        using var tds=TdsServer.CreateAuthenticated(0,new(gateway.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var writerSettings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog="master",
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=15};
        writerSettings["Server Certificate"]=pin;
        var token=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database");
        const string hireDatabase="ImportedAdventureHire";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var title=new DatabaseType(DatabaseTypeKind.String,false,MaximumLength:50,SqlTypeName:"nvarchar");
        var date=new DatabaseType(DatabaseTypeKind.DateTime,false,SqlTypeName:"datetime");
        var rate=new DatabaseType(DatabaseTypeKind.Decimal,false,Precision:19,Scale:4,SqlTypeName:"money");
        var frequency=new DatabaseType(DatabaseTypeKind.Byte,false,SqlTypeName:"tinyint");
        var flag=new DatabaseType(DatabaseTypeKind.Boolean,false,SqlTypeName:"bit");
        var errorLog=new TableCatalog("ErrorLog",[new(0,"ErrorLogID",integer,true),new(1,"ErrorNumber",integer,false)],
            new("PK_ErrorLog",[new("ErrorLogID",false)]));
        var employee=new TableCatalog("Employee",[new(0,"BusinessEntityID",integer,false),new(1,"JobTitle",title,false),
            new(2,"HireDate",date,false),new(3,"CurrentFlag",flag,false)],new("PK_Employee",[new("BusinessEntityID",false)]));
        var history=new TableCatalog("EmployeePayHistory",[new(0,"BusinessEntityID",integer,false),new(1,"RateChangeDate",date,false),
            new(2,"Rate",rate,false),new(3,"PayFrequency",frequency,false)],
            new("PK_EmployeePayHistory",[new("BusinessEntityID",false),new("RateChangeDate",false)]));
        const string hireSqlText="""
            CREATE PROCEDURE [HumanResources].[uspUpdateEmployeeHireInfo]
                @BusinessEntityID [int], @JobTitle [nvarchar](50), @HireDate [datetime],
                @RateChangeDate [datetime], @Rate [money], @PayFrequency [tinyint], @CurrentFlag [dbo].[Flag]
            WITH EXECUTE AS CALLER
            AS
            BEGIN
                SET NOCOUNT ON;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    UPDATE [HumanResources].[Employee]
                    SET [JobTitle]=@JobTitle,[HireDate]=@HireDate,[CurrentFlag]=@CurrentFlag
                    WHERE [BusinessEntityID]=@BusinessEntityID;
                    INSERT INTO [HumanResources].[EmployeePayHistory]
                        ([BusinessEntityID],[RateChangeDate],[Rate],[PayFrequency])
                    VALUES (@BusinessEntityID,@RateChangeDate,@Rate,@PayFrequency);
                    COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                    END
                    EXECUTE [dbo].[uspLogError];
                END CATCH;
            END;
            """;
        const string errorSqlText="""
            CREATE PROCEDURE [dbo].[uspLogError] @ErrorLogID int=0 OUTPUT AS
            BEGIN
                SET NOCOUNT ON;
                SET @ErrorLogID=0;
                INSERT INTO [dbo].[ErrorLog] ([ErrorNumber]) VALUES (ERROR_NUMBER());
                RETURN 0;
            END;
            """;
        var hire=new RoutineCatalog("HumanResources","uspUpdateEmployeeHireInfo",RoutineKind.StoredProcedure,null,[
            new(1,"@BusinessEntityID",integer,false),new(2,"@JobTitle",title,false),new(3,"@HireDate",date,false),
            new(4,"@RateChangeDate",date,false),new(5,"@Rate",rate,false),new(6,"@PayFrequency",frequency,false),
            new(7,"@CurrentFlag",flag,false)],[],hireSqlText,true,0,0);
        var log=new RoutineCatalog("dbo","uspLogError",RoutineKind.StoredProcedure,null,[new(1,"@ErrorLogID",integer,true)],[],errorSqlText,true,0,0);
        var hireCatalog=new DatabaseCatalog(hireDatabase,[
            new("dbo",[errorLog],routines:[log]),
            new("HumanResources",[employee,history],routines:[hire])],"SQL_Latin1_General_CP1_CI_AS"){
            ImportedSqlAliases=new([new("dbo","Flag",flag)],[new("HumanResources","Employee","CurrentFlag","dbo","Flag")])
        };
        using(var owner=policy.CreateSession(new AuthenticatedIdentity(subject,"importer",[],now.AddHours(1),now)))
        using(var operation=owner.BeginOperation()){
            await gateway.Transactions.CreateDatabaseAsync(hireCatalog,operation,server);
        }
        var hireSettings=new SqlConnectionStringBuilder(writerSettings.ConnectionString){InitialCatalog=hireDatabase};
        await using var hireSql=new SqlConnection(hireSettings.ConnectionString){AccessToken=token};
        await hireSql.OpenAsync();
        await using(var seed=new SqlCommand("INSERT HumanResources.Employee (BusinessEntityID,JobTitle,HireDate,CurrentFlag) VALUES (42,N'Initial','20140101',1);",hireSql)){
            await seed.ExecuteNonQueryAsync();
        }
        await using(var success=new SqlCommand("EXEC HumanResources.uspUpdateEmployeeHireInfo 42,N'Hired','20140601','20140701',22.5,2,1;",hireSql)){
            await success.ExecuteNonQueryAsync();
        }
        Assert.Equal("Hired",await Scalar("SELECT JobTitle FROM HumanResources.Employee WHERE BusinessEntityID=42"));
        Assert.Equal(22.5m,await Scalar("SELECT Rate FROM HumanResources.EmployeePayHistory WHERE BusinessEntityID=42"));
        Assert.Equal(0,await Scalar("SELECT COUNT(*) FROM dbo.ErrorLog"));
        await using(var duplicate=new SqlCommand("EXEC HumanResources.uspUpdateEmployeeHireInfo 42,N'Rolled back','20140901','20140701',30,1,0;",hireSql)){
            await duplicate.ExecuteNonQueryAsync();
        }
        Assert.Equal("Hired",await Scalar("SELECT JobTitle FROM HumanResources.Employee WHERE BusinessEntityID=42"));
        Assert.Equal(22.5m,await Scalar("SELECT Rate FROM HumanResources.EmployeePayHistory WHERE BusinessEntityID=42"));
        Assert.Equal(new DateTime(2014,6,1),await Scalar("SELECT HireDate FROM HumanResources.Employee WHERE BusinessEntityID=42"));
        Assert.Equal(1,await Scalar("SELECT COUNT(*) FROM HumanResources.EmployeePayHistory"));
        Assert.Equal(1,await Scalar("SELECT COUNT(*) FROM dbo.ErrorLog"));
        Assert.Equal(2627,await Scalar("SELECT ErrorNumber FROM dbo.ErrorLog"));
        Assert.Equal(0,await Scalar("SELECT @@TRANCOUNT"));

        // 名前なし ROLLBACK は呼び出し元が開いた取引も終了し、ログだけを独立して残す。
        await Run("DELETE FROM dbo.ErrorLog WHERE ErrorNumber=2627;");
        await Run("BEGIN TRANSACTION;");
        await Run("UPDATE HumanResources.Employee SET JobTitle=N'Outer change' WHERE BusinessEntityID=42;");
        // SQL Server と同じく、呼び出しの前後で取引の数が違うことをエラー266で知らせる。
        var mismatch=await Assert.ThrowsAsync<SqlException>(()=>Run("EXEC HumanResources.uspUpdateEmployeeHireInfo 42,N'Nested rollback','20140901','20140701',30,1,0;"));
        Assert.Equal(266,mismatch.Number);
        Assert.Equal("Hired",await Scalar("SELECT JobTitle FROM HumanResources.Employee WHERE BusinessEntityID=42"));
        Assert.Equal(1,await Scalar("SELECT COUNT(*) FROM dbo.ErrorLog WHERE ErrorNumber=2627"));
        Assert.Equal(1,await Scalar("SELECT COUNT(*) FROM dbo.ErrorLog"));
        Assert.Equal(0,await Scalar("SELECT @@TRANCOUNT"));

        async Task Run(string sql){
            await using var command=new SqlCommand(sql,hireSql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<object?> Scalar(string sql){
            await using var command=new SqlCommand(sql,hireSql);
            return await command.ExecuteScalarAsync();
        }
    });

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportsInlineTableFunctionsOverMemoryOptimizedTables(){
        const string database="AdventureWorks2016_EXT";
        var connectionString=new SqlConnectionStringBuilder(Connection){InitialCatalog=database}.ConnectionString;
        var catalog=await new Seamless.Database.SqlServer.SqlServerCatalogReader(connectionString).ReadForTransferAsync();
        var sales=catalog.Schemas.Single(schema=>schema.Name=="Sales");
        var cases=new[]{
            (Table:"SalesOrderDetail_inmem",Function:"vSalesOrderDetail_extended_inmem",Key:"SalesOrderDetailID"),
            (Table:"SalesOrderHeader_inmem",Function:"vSalesOrderHeader_extended_inmem",Key:"SalesOrderID")
        };
        var tables=cases.Select(item=>{
            var table=sales.Tables.Single(table=>table.Name==item.Table);
            return new TableCatalog(table.Name,table.Columns,table.PrimaryKey);
        }).ToArray();
        var routines=cases.Select(item=>sales.Routines.Single(routine=>routine.Name==item.Function)).ToArray();
        var sourceSubset=new DatabaseCatalog(database,[new("Sales",tables,routines:routines)],catalog.DefaultCollation);
        var definition=ExternalTransferService.GatewayCatalog(sourceSubset,database);
        var generated=CSharpDatabaseGenerator.Generate(definition,preserveSqlRows:true,executableViews:true,runtimeSql:false,collectible:true);
        Assert.All(generated.Routines,routine=>Assert.True(routine.RequiresReader&&!routine.IsStub,routine.CompilationDiagnostic));
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"inline-native-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128L<<20};
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[definition],
            initialDataSource:(_,model)=>new InlineRoutineSample(new(connectionString,model.Tables)));
        var engine=new SqlExecutionEngine(gateway.Databases);
        using var session=new SessionContext(1,database);
        await using var source=new SqlConnection(connectionString);
        await source.OpenAsync();
        foreach(var item in cases){
            var keys=engine.Execute($"SELECT [{item.Key}] FROM [Sales].[{item.Table}]",session).Rows
                .Select(row=>row[0] is int key?key:Assert.IsType<long>(row[0])).ToArray();
            Assert.Equal(8,keys.Length);
            var query=$"SELECT * FROM [Sales].[{item.Function}]() WHERE [{item.Key}] IN ({string.Join(",",keys)}) ORDER BY [{item.Key}]";
            var expected=await ReadProcedure(source,query);
            var actual=engine.Execute(query,session);
            Assert.Equal(expected.Columns.Select(column=>column.Name),actual.Columns.Select(column=>column.Name));
            Assert.Equal(8,expected.Rows.Length);
            var rows=actual.Rows.ToArray();
            Assert.Equal(expected.Rows.Length,rows.Length);
            for(var index=0;index<rows.Length;index++){
                using var original=System.Text.Json.JsonDocument.Parse(expected.Rows[index]);
                // SQL の datetime と datetime2 はタイムゾーンを持たない。時刻の値をそのまま比較する。
                var row=System.Text.Json.JsonSerializer.SerializeToElement(rows[index].Select(value=>
                    value is DateTime time?DateTime.SpecifyKind(time,DateTimeKind.Unspecified):value));
                Assert.True(System.Text.Json.JsonElement.DeepEquals(original.RootElement,row),
                    $"{item.Function}, row {index}: expected {original.RootElement}, actual {row}");
            }
        }
    }

    private sealed class InlineRoutineSample(Seamless.Database.SqlServer.SqlServerImportSource source):IDatabaseImportSource,IDisposable{
        public IEnumerable<T> ReadTable<T>(Seamless.Database.System.Keys.DatabaseObject key)=>source.ReadTable<T>(key).Take(8);
        public void Dispose()=>source.Dispose();
    }

    private static async Task<((string Name,string Type)[] Columns,string[] Rows)> ReadProcedure(SqlConnection connection,string text){
        await using var command=new SqlCommand(text,connection);
        await using var rows=await command.ExecuteReaderAsync();
        var columns=Enumerable.Range(0,rows.FieldCount).Select(index=>(rows.GetName(index),rows.GetDataTypeName(index))).ToArray();
        var result=new List<string>();
        while(await rows.ReadAsync()){
            var values=new object[rows.FieldCount];
            _=rows.GetValues(values);
            result.Add(System.Text.Json.JsonSerializer.Serialize(values.Select(value=>value is DBNull?null:value).ToArray()));
        }
        Assert.False(await rows.NextResultAsync());
        return(columns,result.ToArray());
    }

    private static async Task<(object Status,object? Output)> CallOutput(SqlConnection connection,string name,object mode,object? input,SqlTransaction? transaction=null){
        await using var command=new SqlCommand(name,connection,transaction){CommandType=System.Data.CommandType.StoredProcedure};
        command.Parameters.Add("@mode",System.Data.SqlDbType.Int).Value=mode;
        var status=command.Parameters.Add("@return",System.Data.SqlDbType.Int);
        status.Direction=System.Data.ParameterDirection.ReturnValue;
        SqlParameter? output=null;
        if(input is not null){
            output=command.Parameters.Add("@value",System.Data.SqlDbType.Int);
            output.Direction=System.Data.ParameterDirection.InputOutput;
            output.Value=input;
        }
        await command.ExecuteNonQueryAsync();
        return(status.Value!,output?.Value);
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]public async Task ImportsNorthwindAndReplacesItWithBackup(){
        Assert.False(string.IsNullOrWhiteSpace(Connection),"SEAMLESS_SQLSERVER_TEST_CONNECTION が必要です。");
        var source=Environment.GetEnvironmentVariable("SEAMLESS_EXTERNAL_IMPORT_DATABASE")??"Northwind";
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"external-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false){UseSdkBuilds=true};
        using var projects=new SourceProjectService();
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var progress=new System.Collections.Concurrent.ConcurrentQueue<ExternalTransferStatus>();
        var transfer=new ExternalTransferService(service,projects,new MemoryCredentials(),progress.Enqueue);
        // 接続文字列にパスワードを入れると断る(履歴に残さないため)。
        await Assert.ThrowsAsync<ManagementException>(()=>transfer.ConnectAsync(new("SqlServer","Server=localhost;User ID=sa;Password=x"),CancellationToken.None));
        var connection=new ExternalConnectionRequest("SqlServer",Connection);
        var info=await transfer.ConnectAsync(connection,CancellationToken.None);
        Assert.Contains(source,info.Databases,StringComparer.OrdinalIgnoreCase);
        var preview=await transfer.PreviewAsync(user,new(connection,source,"Imported"),CancellationToken.None);
        Assert.False(preview.TargetExists);
        Assert.NotEmpty(preview.Tables);
        var first=await RunAsync(transfer,new(new(connection,source,"Imported"),preview.Token,null,false,Guid.NewGuid()));
        Assert.True(first.State=="Succeeded",first.Error);
        var report=first.Report!;
        var updates=progress.Where(status=>status.OperationId==first.OperationId).ToArray();
        var timeline=Assert.IsType<OperationProgress>(first.Timeline);
        Assert.Equal(first.OperationId,timeline.OperationId);
        Assert.Contains(timeline.Steps,step=>step.Name=="PreparingBuild");
        Assert.Contains(timeline.Steps,step=>step.Name=="Building"&&step.UnitName=="inputs"&&step.TotalUnits>0);
        Assert.Contains(timeline.Steps,step=>step.Name=="Loading");
        var rowUpdates=updates.Where(status=>status.Phase=="Loading").ToArray();
        Assert.Contains(rowUpdates,status=>status.ProcessedRows>status.Rows);
        Assert.Equal(report.Tables.Sum(table=>table.Rows),rowUpdates[^1].ProcessedRows);
        Assert.All(timeline.Steps,step=>Assert.True(step.FinishedAt>=step.StartedAt));
        Assert.Equal(report.Tables.Length,updates.Count(status=>status.Phase=="Sizing"&&status.Table is not null));
        var definitions=preview.Tables.Length+preview.Views.Length+preview.Routines.Length+preview.Issues.Length;
        Assert.Contains(updates,status=>status.Phase=="Building"&&status.WorkCompleted==1+definitions+report.Tables.Length);
        Assert.Contains(updates,status=>status.Phase=="Verifying"&&status.WorkCompleted==2+definitions+2*report.Tables.Length);
        Assert.Contains(updates,status=>status.Phase=="Publishing"&&status.WorkCompleted==2+definitions+3*report.Tables.Length);
        Assert.All(updates.Where(status=>status.State=="Running"&&status.WorkTotal.HasValue),status=>Assert.True(status.WorkCompleted<status.WorkTotal));
        Assert.Null(report.ProjectPath);
        Assert.Null(report.Backup);
        Assert.Equal(3+definitions+3*report.Tables.Length,first.WorkTotal);
        Assert.Equal(first.WorkTotal,first.WorkCompleted);
        Assert.Equal(preview.Routines,report.Routines);
        var published=service.GetDefinition(user,report.DefinitionId);
        Assert.NotEmpty(published.Definition.Source.Files);
        if(string.Equals(source,"Northwind",StringComparison.OrdinalIgnoreCase)){
            Assert.Contains(report.Routines,item=>item is{Schema:"dbo",Name:"SalesByCategory",Kind:"StoredProcedure",HasSqlDefinition:true});
            Assert.Contains(published.Definition.Source.Files,file=>file.Text.Contains("SalesByCategory",StringComparison.Ordinal));
        }
        if(string.Equals(source,"AdventureWorks2016",StringComparison.OrdinalIgnoreCase)){
            await CompareAdventureWorksPrices(service,user,report);
            await CompareAdventureWorksStock(service,user,report);
        }
        var project=await projects.CreateSourceProjectAsync(new(Path.Combine(root,"project1"),report.Database,new DefinitionExport(published.Definition,published.Version,0)));
        Assert.True(File.Exists(project.ProjectPath),project.ProjectPath);
        Assert.Equal(report.DefinitionId,project.Database?.DefinitionId);
        // 表ごとの件数が SQL Server と同じ。
        await using(var sql=new SqlConnection(new SqlConnectionStringBuilder(Connection){InitialCatalog=source}.ConnectionString)){
            await sql.OpenAsync();
            foreach(var table in report.Tables){
                await using var command=new SqlCommand($"SELECT COUNT_BIG(*) FROM [{table.Schema}].[{table.Name}]",sql);
                Assert.Equal((long)(await command.ExecuteScalarAsync())!,table.Rows);
            }
        }
        // 取り込んだ DB の表の行を Manager の行の読み取りで読める。
        var largest=report.Tables.OrderByDescending(static table=>table.Rows).First();
        var databaseId=service.Databases(user).Items.Single(static item=>item.Name=="Imported").Id;
        var objects=service.Objects(user,new CatalogRequest(databaseId,NameFilter:largest.Name));
        var tableId=objects.Items.First(item=>item.Kind=="Table"&&item.Name==largest.Name).Id;
        var rows=await service.ReadRowsAsync(user,new TableRowsRequest("Imported",tableId,Limit:10));
        Assert.Equal(Math.Min(10,largest.Rows),rows.Rows.Length);
        // 同じ名前で取り込むと、置き換えを選ばない限り止まる。選べば丸ごと作り直し、古い世代をバックアップに残す。
        var again=await transfer.PreviewAsync(user,new(connection,source,"Imported"),CancellationToken.None);
        Assert.True(again.TargetExists);
        var refused=await RunAsync(transfer,new(new(connection,source,"Imported"),again.Token,Path.Combine(root,"project2"),false,Guid.NewGuid()));
        Assert.Equal("Failed",refused.State);
        var replaced=await RunAsync(transfer,new(new(connection,source,"Imported"),again.Token,Path.Combine(root,"project3"),true,Guid.NewGuid()));
        Assert.True(replaced.State=="Succeeded",replaced.Error);
        Assert.Equal(4+definitions+3*report.Tables.Length,replaced.WorkTotal);
        Assert.Equal(replaced.WorkTotal,replaced.WorkCompleted);
        Assert.Equal(report.DefinitionId,replaced.Report!.DefinitionId);
        Assert.Equal(report.Version+1,replaced.Report.Version);
        Assert.True(Directory.Exists(replaced.Report.Backup),replaced.Report.Backup);
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ImportsAdventureWorksDw2025SchemaAndData(){
        const string source="AdventureWorksDW2025";
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"dw2025-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false){UseSdkBuilds=true};
        using var projects=new SourceProjectService();
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var transfer=new ExternalTransferService(service,projects,new MemoryCredentials());
        var connection=new ExternalConnectionRequest("SqlServer",Connection!);

        async Task<ExternalImportReport> Import(string target,bool schemaOnly){
            var request=new ExternalImportPreviewRequest(connection,source,target);
            var preview=await transfer.PreviewAsync(user,request,CancellationToken.None);
            var status=await RunAsync(transfer,new(request,preview.Token,null,false,Guid.NewGuid()){SchemaOnly=schemaOnly});
            Assert.True(status.State=="Succeeded",status.Error);
            var report=Assert.IsType<ExternalImportReport>(status.Report);
            Assert.Equal(31,report.Tables.Length);
            Assert.Equal(5,report.Views.Length);
            Assert.All(report.Views,view=>Assert.Equal("Translated",view.State));
            Assert.Equal(3,report.Routines.Length);
            Assert.All(report.Routines,routine=>Assert.True(routine.HasExecutableCSharp,routine.Name));
            var databaseId=service.Databases(user).Items.Single(item=>item.Name==target).Id;
            Assert.Equal(31,service.Objects(user,new(databaseId,Kind:"Table",IncludeSystemObjects:false)).Items.Length);
            Assert.Equal(5,service.Objects(user,new(databaseId,Kind:"View",IncludeSystemObjects:false)).Items.Length);
            Assert.Equal(3,service.Functions(user,new(databaseId,IncludeSystemObjects:false)).Items.Length);
            return report;
        }

        var empty=await Import("Dw2025Schema",true);
        Assert.All(empty.Tables,table=>Assert.Equal(0,table.Rows));
        var full=await Import("Dw2025Data",false);
        await using var serverConnection=new SqlConnection(new SqlConnectionStringBuilder(Connection){InitialCatalog=source}.ConnectionString);
        await serverConnection.OpenAsync();
        foreach(var table in full.Tables){
            await using var count=new SqlCommand($"SELECT COUNT_BIG(*) FROM [{table.Schema.Replace("]","]]")}].[{table.Name.Replace("]","]]")}]",serverConnection);
            Assert.Equal(Assert.IsType<long>(await count.ExecuteScalarAsync()),table.Rows);
        }

        var id=service.Databases(user).Items.Single(item=>item.Name==full.Database).Id;
        var view=Assert.Single(service.Objects(user,new(id,Schema:"dbo",Kind:"View",NameFilter:"vTimeSeries")).Items);
        var actual=await service.ExecuteObjectAsync(user,new(full.Database,view.Id,[],Limit:1000,ExpectedVersion:full.Version));
        Assert.False(actual.HasMore);
        await using var command=new SqlCommand("SELECT * FROM dbo.vTimeSeries;",serverConnection);
        await using var reader=await command.ExecuteReaderAsync();
        var columns=Enumerable.Range(0,reader.FieldCount).Select(index=>(Name:reader.GetName(index),Type:reader.GetFieldType(index))).ToArray();
        Assert.Equal(columns.Select(column=>column.Name),actual.Columns.Select(column=>column.Name),StringComparer.OrdinalIgnoreCase);
        var expected=new List<string>();
        while(await reader.ReadAsync()){
            expected.Add(Row(Enumerable.Range(0,reader.FieldCount).Select(index=>reader.IsDBNull(index)?null:reader.GetValue(index))));
        }
        var rows=actual.Rows.Select(row=>{
            var cells=row.EnumerateObject().ToDictionary(cell=>cell.Name,cell=>cell.Value,StringComparer.OrdinalIgnoreCase);
            return Row(columns.Select(column=>cells[column.Name].ValueKind==System.Text.Json.JsonValueKind.Null?null:
                System.Text.Json.JsonSerializer.Deserialize(cells[column.Name],column.Type)));
        });
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Order(StringComparer.Ordinal),rows.Order(StringComparer.Ordinal));

        static string Row(IEnumerable<object?> cells)=>System.Text.Json.JsonSerializer.Serialize(cells.Select(cell=>cell is decimal number
            ?number.ToString("G29",System.Globalization.CultureInfo.InvariantCulture):cell));
    }

    private static async Task CompareAdventureWorksPrices(Seamless.Management.Server.ManagementService service,UserAccount user,ExternalImportReport report){
        var db=service.Databases(user).Items.Single(item=>item.Name==report.Database);
        await using var sql=new SqlConnection(new SqlConnectionStringBuilder(Connection){InitialCatalog="AdventureWorks2016"}.ConnectionString);
        await sql.OpenAsync();
        foreach(var (name,table) in new[]{
            ("ufnGetProductDealerPrice","ProductListPriceHistory"),("ufnGetProductListPrice","ProductListPriceHistory"),
            ("ufnGetProductStandardCost","ProductCostHistory")
        }){
            Assert.Contains(report.Routines,routine=>routine.Schema=="dbo"&&routine.Name==name&&routine.HasSqlDefinition&&routine.HasExecutableCSharp);
            var function=Assert.Single(service.Functions(user,new CatalogRequest(db.Id,NameFilter:name)).Items,item=>item.Name==name);
            int product;
            DateTime date;
            await using(var command=new SqlCommand($"SELECT TOP (1) ProductID,StartDate FROM [Production].[{table}] ORDER BY StartDate,ProductID",sql))
            await using(var rows=await command.ExecuteReaderAsync()){
                Assert.True(await rows.ReadAsync());
                product=rows.GetInt32(0);
                date=rows.GetDateTime(1);
            }
            foreach(int? input in new int?[]{product,-1,null}){
                await using var command=new SqlCommand($"SELECT dbo.[{name}](@product,@date)",sql);
                command.Parameters.Add("@product",System.Data.SqlDbType.Int).Value=(object?)input??DBNull.Value;
                command.Parameters.Add("@date",System.Data.SqlDbType.DateTime).Value=date;
                var expected=await command.ExecuteScalarAsync();
                var actual=await service.ExecuteFunctionAsync(user,new(function.Target,[
                    System.Text.Json.JsonSerializer.SerializeToElement(input),System.Text.Json.JsonSerializer.SerializeToElement(date)]));
                if(input==product){
                    Assert.Equal(Assert.IsType<decimal>(expected),actual.Value!.Value.GetDecimal());
                }else{
                    Assert.Equal(DBNull.Value,expected);
                    Assert.True(actual.Value is null||actual.Value.Value.ValueKind==System.Text.Json.JsonValueKind.Null);
                }
            }
        }
    }

    private static async Task CompareAdventureWorksStock(Seamless.Management.Server.ManagementService service,UserAccount user,ExternalImportReport report){
        const string name="ufnGetStock";
        Assert.Contains(report.Routines,routine=>routine.Schema=="dbo"&&routine.Name==name&&routine.HasSqlDefinition&&routine.HasExecutableCSharp);
        var db=service.Databases(user).Items.Single(item=>item.Name==report.Database);
        var function=Assert.Single(service.Functions(user,new CatalogRequest(db.Id,NameFilter:name)).Items,item=>item.Name==name);
        await using var sql=new SqlConnection(new SqlConnectionStringBuilder(Connection){InitialCatalog="AdventureWorks2016"}.ConnectionString);
        await sql.OpenAsync();
        var stockProduct=await StockProduct(sql);
        foreach(int? input in new int?[]{stockProduct,-1,null}){
            await using var command=new SqlCommand("SELECT dbo.ufnGetStock(@product)",sql);
            command.Parameters.Add("@product",System.Data.SqlDbType.Int).Value=(object?)input??DBNull.Value;
            var expected=Assert.IsType<int>(await command.ExecuteScalarAsync());
            var result=await service.ExecuteFunctionAsync(user,new(function.Target,[System.Text.Json.JsonSerializer.SerializeToElement(input)]));
            Assert.Equal(expected,result.Value!.Value.GetInt32());
        }
    }

    private static async Task<int> StockProduct(SqlConnection connection){
        await using var command=new SqlCommand("SELECT TOP (1) ProductID FROM Production.ProductInventory WHERE LocationID=6 AND Quantity>0 ORDER BY ProductID",connection);
        return Assert.IsType<int>(await command.ExecuteScalarAsync());
    }

    private static async Task<ExternalTransferStatus> RunAsync(ExternalTransferService transfer,ExternalImportRequest request){
        var status=transfer.Start(new UserAccount("admin","",[new("*",ManagementPermission.All)]),request);
        var deadline=DateTime.UtcNow.AddMinutes(20);
        while(status.State=="Running"){
            if(DateTime.UtcNow>deadline){throw new TimeoutException("取り込みが終わりません: "+status.Phase);}
            await Task.Delay(200);status=transfer.Status(request.OperationId);
        }
        return status;
    }
}

internal sealed class ExternalSqlServerTheoryAttribute:TheoryAttribute{
    public ExternalSqlServerTheoryAttribute()=>this.Skip=new ExternalSqlServerFactAttribute().Skip;
}
internal sealed class ExternalSqlServerFactAttribute:FactAttribute{
    public ExternalSqlServerFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"))
            &&Environment.GetEnvironmentVariable("SEAMLESS_REQUIRE_SQLSERVER_TESTS")!="1"){
            this.Skip="実SQL Serverへの接続が未設定のため、取り込み・置換は未検証です。";
        }
    }
}
