using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.Rdbms;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class RelationalConversionTests(Xunit.Abstractions.ITestOutputHelper output){
    private static Definition CompletionSample(){
        static SourceFile Read(string path){
            using var stream=typeof(RelationalSampleDatabase).Assembly.GetManifestResourceStream("Seamless.Management.RelationalSample."+path)!;
            using var reader=new StreamReader(stream);
            return new(path,reader.ReadToEnd());
        }
        return new("sample","RELサンプル",DefinitionKind.Database,"RELサンプル.Database","",
            new("1",[Read("RELサンプル.cs"),Read("見本.rel")],[]));
    }
    [Theory]
    [InlineData("注文 as o |> where o","o.","注文.")]
    [InlineData("注文 as o |> where o.","顧客ID","名前")]
    [InlineData("注文 as o |> rename 顧客ID -> ID |> where o.","ID","顧客ID")]
    [InlineData("注文 as o |> project 注文ID |> where o.","注文ID","顧客ID")]
    [InlineData("注文 as o |> remove 注文ID |> where o.","顧客ID","注文ID")]
    [InlineData("注文 as o |> extend 金額 = 注文ID |> where o.","注文ID","金額")]
    [InlineData("注文 as o |> join 顧客 as c |> where c.","顧客ID","注文ID")]
    [InlineData("注文 as o |> join 顧客 as c |> where o.","顧客ID","名前")]
    [InlineData("注文 as o |> join (顧客 as c |> rename 顧客ID -> ID) on o.顧客ID == c.","ID","顧客ID")]
    [InlineData("注文 as o |> matching 顧客 as c |> where o.","顧客ID","名前")]
    [InlineData("注文 as o |> where 注文.","","顧客ID")]
    [InlineData("注文 as o |> not matching 顧客 as c |> where c.","","顧客ID")]
    [InlineData("注文 as o |> matching 顧客 as c |> where c.","","顧客ID")]
    [InlineData("在庫切れ","在庫切れ商品","在庫金額一覧")]
    [InlineData("商品\nwhere 在","在庫数","名前")]
    [InlineData("商品\nproject 商品ID, 名前\nwhere ","名前","単価")]
    [InlineData("商品\nextend 在庫金額 = 単価 * 在庫数\nremove 単価\nproject ","在庫金額","単価")]
    [InlineData("商品\nrename 名前 -> 商品名\nproject ","商品名","名前")]
    [InlineData("商品 |> wh","where","project")]
    [InlineData("商品 |> union ","商品","顧客")]
    public void RelationalCompletionUsesTheCurrentScope(string text,string expected,string excluded){
        var definition=CompletionSample();
        const string path="Query.rel";
        var source=definition.Source with{Files=[..definition.Source.Files,new(path,text)]};
        var result=NativeRuntime.CompleteRelational(definition,source,path,text.Length,true,CancellationToken.None);
        if(expected==""){Assert.Empty(result.Items);}
        else{Assert.Contains(result.Items,item=>item.InsertText==expected);}
        Assert.DoesNotContain(result.Items,item=>item.InsertText==excluded);
    }
    [Fact]
    public void RelationalFunctionCompletionShowsTheDeclaredParameterOrder(){
        var definition=CompletionSample();
        const string path="Query.rel";
        const string text="顧客の注";
        var source=definition.Source with{Files=[..definition.Source.Files,new(path,text)]};
        var items=NativeRuntime.CompleteRelational(definition,source,path,text.Length,true,CancellationToken.None).Items;
        Assert.Contains(items,item=>item.InsertText=="顧客の注文"&&item.DisplayText.Contains("int 顧客ID"));
    }
    [Fact]
    public void RelationalDraftCompletesParameterAndQualifiedColumnSeparately(){
        var definition=CompletionSample();
        const string path="見本.rel";
        CodeCompletionItem[] Complete(string suffix){
            var text="絞込(long 顧客ID)\n    注文 as o\n    "+suffix;
            var source=definition.Source with{Files=[definition.Source.Files[0],new(path,text)]};
            return NativeRuntime.CompleteRelational(definition,source,path,text.Length,false,CancellationToken.None).Items;
        }
        var items=Complete("where 顧");
        Assert.Contains(items,item=>item.InsertText=="顧客ID"&&item.Kind=="Parameter"&&item.DisplayText.Contains("long"));
        Assert.Contains(items,item=>item.InsertText=="o.顧客ID"&&item.Kind=="Column"&&item.DisplayText.Contains("int"));
        Assert.DoesNotContain(items,item=>item.InsertText=="注文.顧客ID");
        Assert.Equal("@顧客ID",Assert.Single(Complete("where @顧")).InsertText);
        Assert.Contains(Complete("join (顧客 as c |> rename 顧客ID -> 番号) on o.顧客ID == c."),item=>item.InsertText=="番号");
        Assert.Contains(Complete("join 顧客 as c\n    where 顧"),item=>item.InsertText=="c.顧客ID");
        Assert.Equal("顧客ID",Assert.Single(Complete("where o.顧")).InsertText);
        Assert.Equal("Column",Assert.Single(Complete("project 顧")).Kind);
        Assert.Equal("Parameter",Assert.Single(Complete("project ID = 顧"),item=>item.InsertText=="顧客ID").Kind);
    }
    [Fact]
    public void RelationalDraftWithAnIncompleteStageUsesItsOwnProjection(){
        var definition=CompletionSample();
        const string path="見本.rel";
        const string text="下書き =\n    商品\n    project 商品ID, 名前\n    where ";
        var source=definition.Source with{Files=[definition.Source.Files[0],new(path,text)]};
        var result=NativeRuntime.CompleteRelational(definition,source,path,text.Length,false,CancellationToken.None);
        Assert.Contains(result.Items,item=>item.InsertText=="名前");
        Assert.DoesNotContain(result.Items,item=>item.InsertText=="単価");
    }
    [Theory]
    [InlineData("rec 到達 = 部品構成 |> union 到",true)]
    [InlineData("rec 到達 = 部品構成 |> except 到",false)]
    public void RelationalDraftCompletesTheRecursiveNameOnlyInItsRecursiveTerm(string text,bool expected){
        var definition=CompletionSample();
        const string path="見本.rel";
        var source=definition.Source with{Files=[definition.Source.Files[0],new(path,text)]};
        var result=NativeRuntime.CompleteRelational(definition,source,path,text.Length,false,CancellationToken.None);
        Assert.Equal(expected,result.Items.Any(item=>item.InsertText=="到達"));
    }
    [Fact]
    public void AdHocCSharpCompletionQualifiesTheRelationAndUsesItsProjectedColumns(){
        var definition=CompletionSample();
        const string path="Query.cs";
        const string header="using System.Linq; using RELサンプル; class Query { object Run(RELサンプル.Database.IReader q)=>";
        var compiler=new RuntimeCompiler();
        CodeCompletionResult Complete(string expression){
            var source=definition.Source with{Files=[..definition.Source.Files,new(path,header+expression+"; }")]};
            return new CSharpCodeCompletion().Complete(source,path,header.Length+expression.Length,
                compiler.CompileSchemaForCodeAssistance,CancellationToken.None);
        }
        Assert.Contains(Complete("from a in 在庫切れ").Items,item=>item.InsertText=="q.在庫切れ商品");
        Assert.Contains(Complete("from a in q.在庫切れ商品 wh").Items,item=>item.InsertText=="where");
        var columns=Complete("from a in q.在庫切れ商品 select a.").Items;
        Assert.Equal(new[]{"商品ID","名前","在庫数"},columns.Take(3).Select(item=>item.InsertText));
        Assert.DoesNotContain(columns,item=>item.InsertText=="単価");
    }
    [Fact]
    public void SampleInstallChecksPendingQueriesBeforePublishingAnyOfThem(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rel-pending-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var sample=CompletionSample();
        var definition=sample with{Id=RelationalSampleDatabase.Id,Source=sample.Source with{Revision="v1"}};
        var db=service.SaveDraft(owner,new(definition,0,0,0){DatabaseChange=new(null)});
        var preview=service.Preview(owner,new(definition.Id,db.Revision));
        Assert.True(preview.CanApply);
        var result=service.Apply(owner,new(definition.Id,db.Revision,preview.Token,Guid.NewGuid()){BundleHash=preview.BundleHash});
        Assert.True(result.State==OperationState.Succeeded,result.Error);
        const string id="rel-sample-02-引数付き関数";
        var edited=new Definition(id,sample.Database,DefinitionKind.Query,"RELサンプル.SampleQuery","顧客の注文のクエリ",
            new("v1",[new("Query.cs","// 利用者が編集中")],[]));
        var draft=service.SaveDraft(owner,new(edited,0,0));
        var error=Assert.Throws<ManagementException>(()=>RelationalSampleDatabase.Install(store,service,owner));
        Assert.Equal("Conflict",error.Code);
        Assert.Contains(id,error.Message);
        Assert.Equal(draft.Revision,service.FindDraft(owner,id)!.Revision);
        Assert.Equal(edited.Hash(),service.FindDraft(owner,id)!.Definition.Hash());
        Assert.Null(store.Read<DefinitionVersion>("active","rel-sample-01-選択と射影"));
    }

    [Fact]
    public void SampleInstallRejectsEditedDraftBeforePublishing(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rel-conflict-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var sample=CompletionSample();
        var source=sample.Source.Freeze() with{Revision="v1"};
        var file=source.Files[0];
        source.Files[0]=file with{Text=file.Text.EditorLines().Replace(";\nnamespace",";\fnamespace",StringComparison.Ordinal)};
        Assert.Contains('\f',source.Files[0].Text);
        var edited=sample with{Id=RelationalSampleDatabase.Id,Source=source};
        var draft=service.SaveDraft(owner,new(edited,0,0,0){DatabaseChange=new(null)});
        var error=Assert.Throws<ManagementException>(()=>RelationalSampleDatabase.Install(store,service,owner));
        Assert.Equal("Conflict",error.Code);
        Assert.Contains(edited.Id,error.Message);
        Assert.Null(store.Read<DefinitionVersion>("active",edited.Id));
        var after=service.FindDraft(owner,edited.Id)!;
        Assert.Equal(draft.Revision,after.Revision);
        Assert.Equal(edited.Hash(),after.Definition.Hash());
    }

    [Fact]
    public async Task ProtectedRelationalSamplesPublishAndReturnExpectedRows(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rel-samples-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        Assert.Equal(21,RelationalSampleDatabase.Install(store,service,owner));
        Assert.Equal(21,RelationalSampleDatabase.Install(store,service,owner));
        if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_SAMPLE_INSTALL")=="1"){
            ThreadMeasurement.Run("Reinstall",()=>Assert.Equal(21,RelationalSampleDatabase.Install(store,service,owner)));
        }
        var database=Assert.Single(service.Databases(owner).Items,item=>item.Name==RelationalSampleDatabase.Name);
        Assert.True(database.DeletionProtected);
        var queries=service.Queries(owner,new CatalogRequest(database.Id)).Items.OrderBy(item=>item.Definition.Id,StringComparer.Ordinal).ToArray();
        int[] expected=[1,2,3,3,5,2,1,3,1,1,1,2,1,0,1,1,7,9,1,3,2];
        Assert.Equal(expected.Length,queries.Length);
        for(var index=0;index<queries.Length;index++){
            var id=queries[index].Definition.Id;
            var source=Assert.Single(service.GetDefinition(owner,id).Definition.Source.Files).Text;
            Assert.Contains("extension(global::RELサンプル.Database.IReader q)",source,StringComparison.Ordinal);
            Assert.Contains("public global::Seamless.Collections.ISet<",source,StringComparison.Ordinal);
            Assert.DoesNotContain("Run(ManagementExecutionContext",source,StringComparison.Ordinal);
            Assert.DoesNotContain("ReadRelation",source,StringComparison.Ordinal);
            Assert.DoesNotContain("IEnumerable<",source,StringComparison.Ordinal);
            if(index==1){Assert.Contains(".顧客の注文(1);",source,StringComparison.Ordinal);}
            if(index==16){Assert.Contains(".含まれる部品;",source,StringComparison.Ordinal);}
            var result=await service.ExecuteFunctionAsync(owner,new(new(FunctionOrigin.RegisteredEntry,database.Id,id,id),[]));
            Assert.True(result.IsSequence);
            Assert.NotEmpty(result.Columns);
            Assert.Equal(expected[index],result.Rows.Length);
            if(index==20){
                Assert.Equal(new[]{(1,"佐藤",2L),(2,"鈴木",1L)},result.Rows.Select(row=>(
                    row.GetProperty("顧客ID").GetInt32(),row.GetProperty("名前").GetString()!,row.GetProperty("注文件数").GetInt64()
                )).OrderBy(row=>row.Item1));
            }
        }
        foreach(var registered in queries.Take(2)){
            var id=registered.Definition.Id;
            var registeredPlan=service.QueryPlans(owner,new(id,id){IncludeGeneratedCode=true}).Selection.UnexpandedSourcePlan;
            Assert.Contains(registeredPlan!.Nodes,step=>step.Label=="Where");
            Assert.Contains(".Where(",registeredPlan.Nodes[0].Properties[Designer.DisplayGenerated]);
        }
        var second=service.GetDefinition(owner,queries[1].Definition.Id);
        var function=second.Definition;
        var sourceFile=Assert.Single(function.Source.Files);
        var pending=service.SaveDraft(owner,new(function with{Source=function.Source with{
            Files=[sourceFile with{Text=sourceFile.Text.Replace("顧客の注文(1)","顧客の注文(2)",StringComparison.Ordinal)}]
        }},service.FindDraft(owner,function.Id)?.Revision??0,second.Version));
        var draftRequest=new QueryPlanRequest(function.Id,function.Id,second.Version,pending.Revision);
        var draftPlan=service.QueryPlans(owner,draftRequest);
        var publicPlan=service.QueryPlans(owner,draftRequest with{DraftRevision=null});
        Assert.True(draftPlan.FromDraft);
        Assert.False(publicPlan.FromDraft);
        Assert.Contains(", 2)",draftPlan.Selection.UnexpandedSourcePlan!.Nodes[0].Properties[Designer.DisplayBody]);
        Assert.Contains(", 1)",publicPlan.Selection.UnexpandedSourcePlan!.Nodes[0].Properties[Designer.DisplayBody]);
        Assert.False(draftPlan.Selection.UnexpandedSourcePlan.Nodes[0].Properties.ContainsKey(Designer.DisplayGenerated));
        service.SaveDraft(owner,new(function,pending.Revision,second.Version));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.QueryPlans(owner,draftRequest)).Code);
        var active=service.GetDefinition(owner,database.DefinitionId);
        Assert.Equal("RELサンプル.Database",active.Definition.EntryType);
        var sampleText=Assert.Single(active.Definition.Source.Files,file=>file.Path=="見本.rel").Text.ReplaceLineEndings("\n");
        Assert.Contains("顧客の注文(int 顧客ID)\n    注文\n    where 注文.顧客ID == 顧客ID",sampleText);
        var generated=service.QueryPlans(owner,new(database.DefinitionId,"顧客の注文",database.Version))
            .Selection.UnexpandedSourcePlan!.Nodes[0].Properties[Designer.RelationalCSharpProperty];
        Assert.Contains("顧客の注文(int 顧客ID)",generated);
        Assert.Matches(@"\.顧客ID\s*==\s*顧客ID\b",generated);
        foreach(var (customer,orders) in new[]{(1,new[]{10,11}),(2,new[]{12})}){
            var selected=await service.ExecuteAdHocQueryAsync(owner,new(database.Name,database.Version,$"顧客の注文({customer})"){IsRelational=true});
            Assert.True(selected.Result is not null,string.Join("\n",selected.Diagnostics.Select(item=>item.Message)));
            Assert.Equal(orders,selected.Result.Rows.Select(row=>row.GetProperty("注文ID").GetInt32()).Order());
            Assert.All(selected.Result.Rows,row=>Assert.Equal(customer,row.GetProperty("顧客ID").GetInt32()));
        }
        var aliases=await service.ExecuteAdHocQueryAsync(owner,new(database.Name,database.Version,
            "注文 as a |> join (注文 as b |> rename 注文ID -> 番号, 顧客ID -> 客) on a.顧客ID == b.客 |> where a.注文ID < b.番号"){IsRelational=true});
        Assert.True(aliases.Result is not null,string.Join("\n",aliases.Diagnostics.Select(item=>item.Message)));
        var pair=Assert.Single(aliases.Result.Rows);
        Assert.Equal(10,pair.GetProperty("注文ID").GetInt32());
        Assert.Equal(11,pair.GetProperty("番号").GetInt32());
        var catalog=service.Objects(owner,new(database.Id)).Items;
        Assert.Equal("",Assert.Single(catalog,item=>item.Id=="在庫切れ商品").Schema);
        Assert.All(catalog.Where(item=>item.Kind is "SystemView" or "SystemProperty"),item=>Assert.Equal("System",item.Schema));
        var csharp=await service.ExecuteAdHocQueryAsync(owner,new(database.Name,database.Version,"from a in q.在庫切れ商品 select a"){IncludePlan=true});
        var csPlan=Assert.IsType<Seamless.Management.ExecutionPlanDocument>(csharp.Plan?.Selection.UnexpandedSourcePlan);
        Assert.Contains(csPlan.Nodes,node=>node.Label=="Where"&&node.Layer=="Original");
        Assert.Contains(csPlan.Nodes,node=>node.Label=="Select"&&node.Layer=="Original");
        var csFinal=csPlan.Nodes[0].Properties[Designer.DisplayFinalBody];
        var csGenerated=csharp.Plan!.Selection.Plans.First(item=>item.GeneratedCode?.BodyText is not null).GeneratedCode!;
        Assert.Contains(csGenerated.BodyText!,csFinal);
        Assert.Contains("TryGetNext",csFinal);
        Assert.Contains(".商品",csFinal);
        Assert.Contains("在庫数",csFinal);
        Assert.DoesNotContain("生成本文を取得できない呼び出し先",csFinal);
        var viewPlan=service.QueryPlans(owner,new(database.DefinitionId,"東京か注文あり",database.Version){IncludeGeneratedCode=true});
        var viewFinal=viewPlan.Selection.UnexpandedSourcePlan!.Nodes[0].Properties[Designer.DisplayFinalBody];
        var viewGenerated=viewPlan.Selection.Plans.First(item=>item.StandaloneView&&item.GeneratedCode?.BodyText is not null).GeneratedCode!;
        Assert.Contains(viewGenerated.BodyText!,viewFinal);
        Assert.Contains(".顧客",viewFinal);
        Assert.Contains(".注文",viewFinal);
        Assert.DoesNotContain("生成本文を取得できない呼び出し先",viewFinal);
        var withoutCode=service.QueryPlans(owner,new(database.DefinitionId,"東京か注文あり",database.Version));
        Assert.False(withoutCode.Selection.UnexpandedSourcePlan!.Nodes[0].Properties.ContainsKey(Designer.DisplayFinalBody));
        var request=new AdHocQueryRequest(database.Name,database.Version,"在庫切れ商品"){IsRelational=true,IncludePlan=true};
        var relational=await service.ExecuteAdHocQueryAsync(owner,request);
        var querySource=Assert.Single(relational.Plan!.SnapshotSource!.Files,file=>file.Path=="RelationalQuery.g.cs").Text;
        if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_REL")=="1"){
            using var process=System.Diagnostics.Process.GetCurrentProcess();
            for(var pass=0;pass<5;pass++){
                var cpu=process.TotalProcessorTime;
                var g0=GC.CollectionCount(0);var g1=GC.CollectionCount(1);var g2=GC.CollectionCount(2);
                var pause=GC.GetTotalPauseDuration();
                var bytes=GC.GetTotalAllocatedBytes(true);
                var start=System.Diagnostics.Stopwatch.GetTimestamp();
                var measured=await service.ExecuteAdHocQueryAsync(owner,request);
                var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(start);
                bytes=GC.GetTotalAllocatedBytes(true)-bytes;
                var stopped=GC.GetTotalPauseDuration()-pause;
                output.WriteLine($"REL {querySource.Length} {bytes} {GC.CollectionCount(0)-g0} {GC.CollectionCount(1)-g1} {GC.CollectionCount(2)-g2} {stopped.TotalMilliseconds:F3} {elapsed.TotalMilliseconds:F3} {(process.TotalProcessorTime-cpu).TotalMilliseconds:F3} {process.PeakWorkingSet64}");
                Assert.Equal("みかん",Assert.Single(measured.Result!.Rows).GetProperty("名前").GetString());
            }
        }
        Assert.Contains("在庫切れ商品",querySource);
        Assert.DoesNotContain("顧客の注文",querySource);
        var expanded=Assert.IsType<Seamless.Management.ExecutionPlanDocument>(relational.Plan?.Selection.UnexpandedSourcePlan);
        Assert.Contains(expanded.Nodes,node=>node.Label=="商品"&&node.SourcePath=="見本.rel");
        Assert.Contains(expanded.Nodes,node=>node.Label=="Filter"&&node.Layer=="Original");
        Assert.Contains(".Where(",expanded.Nodes[0].Properties[Seamless.Management.DatabaseDesigner.RelationalCSharpProperty]);
        Assert.Contains(".Select(",expanded.Nodes[0].Properties[Seamless.Management.DatabaseDesigner.RelationalOptimizedExpansionProperty]);
        foreach(var response in new[]{csharp,relational}){
            Assert.True(response.Result is not null,string.Join("\n",response.Diagnostics.Select(item=>item.Message)));
            var row=Assert.Single(response.Result.Rows);
            Assert.Equal(2,row.GetProperty("商品ID").GetInt32());
            Assert.Equal("みかん",row.GetProperty("名前").GetString());
            Assert.Equal(0,row.GetProperty("在庫数").GetInt32());
        }
        var sql=await service.ExecuteObjectAsync(owner,new(database.Name,"SQL",[],ExpectedVersion:database.Version){
            SqlText="SELECT * FROM 在庫切れ商品"
        });
        var statement=Assert.Single(sql.SqlStatements!);
        Assert.Null(statement.Error);
        var sqlData=statement.Data!;
        var sqlRow=Assert.Single(sqlData.Rows);
        System.Text.Json.JsonElement SqlValue(string name)=>sqlRow.GetProperty(
            Assert.Single(sqlData.Columns,column=>(column.DisplayName??column.Name)==name).Name);
        Assert.Equal(2,SqlValue("商品ID").GetInt32());
        Assert.Equal("みかん",SqlValue("名前").GetString());
        Assert.Equal(0,SqlValue("在庫数").GetInt32());
        var denied=Assert.Throws<ManagementException>(()=>service.SaveDraft(owner,new(active.Definition,0,active.Version){
            DatabaseChange=new(database.Name){Delete=true}
        }));
        Assert.Equal("Permission",denied.Code);
        var plan=service.QueryPlans(owner,new(database.DefinitionId,"顧客別注文件数",database.Version));
        Assert.Contains(plan.Selection.UnexpandedSourcePlan!.Nodes,item=>item.Label=="Group"&&item.SourcePath=="見本.rel");
        var filter=service.QueryPlans(owner,new(database.DefinitionId,"在庫切れ商品",database.Version));
        var code=filter.Selection.UnexpandedSourcePlan!.Nodes[0].Properties[Designer.RelationalCSharpProperty];
        Assert.Contains("extension(global::RELサンプル.Database.IReader",code,StringComparison.Ordinal);
        Assert.Contains("在庫切れ商品",code,StringComparison.Ordinal);
        Assert.Contains("Where",code,StringComparison.Ordinal);
        Assert.DoesNotContain("顧客の注文",code,StringComparison.Ordinal);
        // ブラウザー試験の編集グリッドは、保護対象のリレーションとは別の試験用テーブルを使う。
        var grid=Designer.Apply(Designer.EmptyManagedDatabase("grid-test","編集試験"),new("入力行","",[new("ID","int",true)],[]));
        // NULL・空文字・改行の保存と編集取消を同じ列で検証する。
        grid=Designer.Apply(grid,new("取消確認","",[new("ID","int",true),new("備考","string?",false)],[]));
        var gridDraft=service.SaveDraft(owner,new(grid,0,0){DatabaseChange=new(null)});
        var gridPreview=service.Preview(owner,new(grid.Id,gridDraft.Revision));
        Assert.True(gridPreview.CanApply,string.Join("\n",gridPreview.Diagnostics.Select(item=>item.Message)));
        var applied=service.Apply(owner,new(grid.Id,gridDraft.Revision,gridPreview.Token,Guid.NewGuid()){BundleHash=gridPreview.BundleHash});
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        await CheckTypedSampleUpgrade(root+"-upgrade",owner,active.Definition,queries
            .Select(item=>service.GetDefinition(owner,item.Definition.Id).Definition).ToArray());
    }
    private static async Task CheckTypedSampleUpgrade(string root,UserAccount owner,Definition database,Definition[] queries){
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        Publish(Legacy(database,"RelationalSample.Shop"));
        foreach(var query in queries){Publish(Legacy(query,"RelationalSample.SampleQuery"));}
        var modified=Legacy(queries[0],"RelationalSample.SampleQuery");
        var revision=service.FindDraft(owner,modified.Id)?.Revision??0;
        var draft=service.SaveDraft(owner,new(modified with{Source=modified.Source with{
            Files=[modified.Source.Files[0] with{Text=modified.Source.Files[0].Text+"\n// 利用者による編集"}]
        }},revision,1));
        var conflict=Assert.Throws<ManagementException>(()=>RelationalSampleDatabase.Install(store,service,owner,update:true));
        Assert.Equal("Conflict",conflict.Code);
        Assert.Equal("RelationalSample.Shop",service.GetDefinition(owner,database.Id).Definition.EntryType);
        service.SaveDraft(owner,new(modified,draft.Revision,draft.BaseVersion));
        Assert.Equal(21,RelationalSampleDatabase.Install(store,service,owner,update:true));
        Assert.Equal(21,RelationalSampleDatabase.Install(store,service,owner,update:true));
        var updated=service.GetDefinition(owner,database.Id);
        Assert.Equal(2,updated.Version);
        Assert.Equal(database.EntryType,updated.Definition.EntryType);
        var result=await service.ExecuteAdHocQueryAsync(owner,new(database.Database,updated.Version,"在庫切れ商品"){IsRelational=true});
        Assert.True(result.Result is not null,string.Join("\n",result.Diagnostics.Select(item=>item.Message)));
        Assert.Equal("みかん",Assert.Single(result.Result.Rows).GetProperty("名前").GetString());
        void Publish(Definition definition){
            var draft=service.SaveDraft(owner,new(definition,0,0){
                DatabaseChange=definition.Kind==DefinitionKind.Database?new(null):null
            });
            var preview=service.Preview(owner,new(definition.Id,draft.Revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            var applied=service.Apply(owner,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()){BundleHash=preview.BundleHash});
            Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        }
        static Definition Legacy(Definition definition,string entry)=>definition with{EntryType=entry,Source=definition.Source with{
            Files=definition.Source.Files.Select(file=>file.Path.EndsWith(".cs",StringComparison.Ordinal)?file with{
                Path=file.Path=="RELサンプル.cs"?"Schema.cs":file.Path,
                Text=file.Text.Replace("RELサンプル.Database","RelationalSample.Shop",StringComparison.Ordinal)
                    .Replace("RELサンプル","RelationalSample",StringComparison.Ordinal)
                    .Replace("class Database(","class Shop(",StringComparison.Ordinal)
            }:file).ToArray()
        }};
    }
    [Fact]
    public void ManagerSavesReviewedConversionAsSeparateDraft(){
        var original=Designer.Apply(Designer.EmptyManagedDatabase("source","SourceDb"),
            new TableDesign("Item","Sales",[new("Id","int",true),new("Notes","string?",false)],[]));
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rel-ui-"+Guid.NewGuid().ToString("N"));
        string targetId;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            var source=service.SaveDraft(user,new(original,0,0){DatabaseChange=new(null)});
            var review=service.Preview(user,new(original.Id,source.Revision));
            Assert.True(review.CanApply,string.Join("\n",review.Diagnostics.Select(item=>item.Message)));
            var apply=service.Apply(user,new(original.Id,source.Revision,review.Token,Guid.NewGuid()){BundleHash=review.BundleHash});
            Assert.True(apply.State==OperationState.Succeeded,apply.Error);

            var preview=service.PreviewRelations(user,original.Id,1,"TargetDb");
            Assert.Equal(original.Source.Files.Select(file=>file.Text),preview.Source.Definition.Source.Files.Select(file=>file.Text));
            Assert.Equal(["Sales.Item","Sales.Item_Notes"],Assert.Single(preview.Tables).Relations);
            Assert.Empty(service.UnpublishedDatabases(user).Items);
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.PreviewRelations(user,original.Id,2,"TargetDb")).Code);
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.PreviewRelations(user,original.Id,1,"SourceDb")).Code);

            var target=service.SaveRelations(user,preview);
            var listed=Assert.Single(service.UnpublishedDatabases(user).Items);
            Assert.Equal(target.Definition.Id,listed.Definition.Id);
            Assert.Equal(preview.Target.Source.Hash(),service.GetDraft(user,target.Definition.Id).Definition.Source.Hash());
            Assert.Equal(new RelationalSourceVersion(original.Id,1),service.GetDraft(user,target.Definition.Id).DatabaseChange?.RelationalSource);
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.SaveRelations(user,preview)).Code);
            Assert.Equal(1,service.GetDefinition(user,original.Id).Version);
            targetId=target.Definition.Id;
        }
        using var reopened=new ManagementStore(root);
        using var restarted=new Seamless.Management.Server.ManagementService(reopened);
        var actor=restarted.Authenticate(restarted.Login(new("admin","TestPassword-123")).Token);
        var stored=restarted.GetDraft(actor,targetId);
        Assert.Equal(new RelationalSourceVersion(original.Id,1),stored.DatabaseChange?.RelationalSource);
        Assert.Equal(targetId,Assert.Single(restarted.UnpublishedDatabases(actor).Items).Definition.Id);
        Assert.Equal(["Sales"],Designer.Schemas(stored.Definition));
        Assert.Equal(["Sales.Item","Sales.Item_Notes"],Designer.Objects(stored.Definition)
            .Where(item=>item.UsesRelation&&item.Kind=="Table").Select(item=>item.Id).ToArray());
    }

    // .rel の結果は集合。取り込んだビューは重なる行を残すので、主キーで行が重ならないと分かるものだけを変換する。
    [Fact]
    public void ConvertsImportedJoinViewsOnlyWhenTheirRowsCannotRepeat(){
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        ColumnCatalog Column(int ordinal,string name)=>new(ordinal,name,number,false);
        var parents=new TableCatalog("Parents",[Column(1,"Id"),Column(2,"Rank")],new("PK_Parents",[new("Id",false)]));
        var children=new TableCatalog("Children",[Column(1,"Id"),Column(2,"ParentId")],new("PK_Children",[new("Id",false)]));
        const string join=" FROM dbo.Children c JOIN dbo.Parents p ON p.Id=c.ParentId";
        var catalog=new DatabaseCatalog("Imported",[new("dbo",[parents,children],[
            new("Known",[Column(1,"ChildId"),Column(2,"Rank")],null,"CREATE VIEW dbo.Known AS SELECT c.Id AS ChildId,p.Rank"+join),
            new("Repeated",[Column(1,"ParentId"),Column(2,"Rank")],null,"CREATE VIEW dbo.Repeated AS SELECT p.Id AS ParentId,p.Rank"+join)
        ])],"Japanese_CI_AS");
        var generated=CSharpDatabaseGenerator.CombineImportedSource(CSharpDatabaseGenerator.Generate(catalog,
            new ViewImportOptions(new Seamless.Database.SqlServer.SqlServerViewTranslator()){PreserveDuplicateRows=true}));
        // 取り込んだままの結合キー (int?)l1.ParentId は、.rel 変換がまだ読めない。キーを列のままに直した C# で、行の重なりの判定を確かめる。
        var original=new Definition("source","Imported",DefinitionKind.Database,generated.TypeFullName,"",
            new("v1",[..generated.Files.Select(file=>new SourceFile(file.RelativePath,file.Content.Replace("1=>(int?)","1=>",StringComparison.Ordinal).Replace("2=>(int?)","2=>",StringComparison.Ordinal)))],[]));
        var conversion=new RuntimeCompiler().ConvertDatabaseRelations(original,"target","TargetDb");
        Assert.All(conversion.Tables.Tables,static table=>Assert.Null(table.UnsupportedReason));
        var queries=conversion.Queries;
        Assert.Null(Assert.Single(queries,item=>item.Source=="dbo.Known").UnsupportedReason);
        var repeated=Assert.Single(queries,item=>item.Source=="dbo.Repeated");
        Assert.Null(repeated.RelationalCode);
        Assert.Contains("行が重ならない",repeated.UnsupportedReason);
    }

    [Fact]
    public void ConvertsKeyedTablesAndKeepsOptionalValuesInSeparateRelations(){
        var original=Designer.EmptyManagedDatabase("source","SourceDb");
        original=Designer.Apply(original,new TableDesign("Items","Sales",[
            new("GroupId","int",true),new("ItemId","int",true),new("Caption","string",false),
            new("Comment","string?",false),new("Score","int?",false)],[]));
        original=Designer.Apply(original,new TableDesign("Items_Comment","Sales",[new("Id","int",true)],[]));
        original=Designer.Apply(original,new TableDesign("Customer","Support",[new("Id","int",true)],[]));
        original=Designer.Apply(original,new TableDesign("Binary","Sales",[new("Id","int",true),new("Bytes","byte[]",false)],[]));
        var sourceHash=original.Source.Hash();
        var conversion=Designer.ConvertRelations(original,"target","TargetDb");

        var converted=Assert.Single(conversion.Tables,item=>item.Source=="Sales.Items");
        Assert.Null(converted.UnsupportedReason);
        Assert.Equal(["Sales.Items","Sales.Items_Comment_2","Sales.Items_Score"],converted.Relations);
        Assert.Contains("Bytes",Assert.Single(conversion.Tables,item=>item.Source=="Sales.Binary").UnsupportedReason);
        Assert.Equal(sourceHash,original.Source.Hash());
        Assert.Equal("TargetDb.DatabaseContainer",conversion.Definition.EntryType);

        var source=Assert.Single(conversion.Definition.Source.Files).Text;
        var databaseNamespace=Assert.IsType<NamespaceDeclarationSyntax>(Assert.Single(SyntaxFactory.ParseCompilationUnit(source).Members));
        Assert.Equal("TargetDb",databaseNamespace.Name.ToString());
        var relations=Assert.Single(databaseNamespace.Members.OfType<NamespaceDeclarationSyntax>());
        Assert.Equal("Relations",relations.Name.ToString());
        Assert.Equal(new[]{"Sales","Support"},relations.Members.OfType<NamespaceDeclarationSyntax>().Select(item=>item.Name.GetFirstToken().ValueText));
        Assert.DoesNotContain('\t',source);

        using var compiled=new RuntimeCompiler().Compile(conversion.Definition.Source);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(item=>item.Message)));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var catalog=Seamless.Management.Server.NativeCatalog.Read(assembly.GetType("TargetDb.DatabaseContainer",throwOnError:true)!,null).ToArray();
            var parent=Assert.Single(catalog,item=>item.Details.Object.Id=="Sales.Items").Details;
            var auxiliary=Assert.Single(catalog,item=>item.Details.Object.Id=="Sales.Items_Comment_2").Details;
            Assert.True(parent.Object.UsesRelation);
            Assert.True(auxiliary.Object.UsesRelation);
            Assert.Equal(["GroupId","ItemId","Caption"],parent.Columns.Select(column=>column.Name));
            Assert.Equal(["GroupId","ItemId","Comment"],auxiliary.Columns.Select(column=>column.Name));
            Assert.Equal(["GroupId","ItemId"],auxiliary.KeyMembers.Select(column=>column.Name));
            Assert.Equal("Sales.Items",Assert.Single(auxiliary.ForeignKeys!).ReferencedTable);
            Assert.DoesNotContain(catalog,item=>item.Details.Object.Id=="Sales.Binary");
        }finally{context.Unload();}
    }

    [ImportedAdventureWorksFact]
    [Trait("Category","Integration")]
    public async Task ConvertsAdventureWorks2016ImportedDefinition(){
        var path=Environment.GetEnvironmentVariable("SEAMLESS_AW2016_IMPORTED_SOURCE");
        Assert.True(File.Exists(path),"AdventureWorks2016 のスキーマ取り込みで作成した C# を指定してください。");
        var original=new Definition("aw-import","AdventureWorks2016",DefinitionKind.Database,"AdventureWorks2016.DatabaseContainer","",
            new("aw-2016-schema",[new("AdventureWorks2016.cs",File.ReadAllText(path!))],[]));
        var conversion=new RuntimeCompiler().ConvertDatabaseRelations(original,"aw-rel","AdventureWorks2016Rel");
        Assert.Equal(71,conversion.Tables.Tables.Length);
        Assert.Null(Assert.Single(conversion.Tables.Tables,item=>item.Source=="Person.CountryRegion").UnsupportedReason);
        Assert.Null(Assert.Single(conversion.Tables.Tables,item=>item.Source=="Person.StateProvince").UnsupportedReason);
        var person=Assert.Single(conversion.Tables.Tables,item=>item.Source=="Person.Person_6007DB63");
        Assert.Null(person.UnsupportedReason);
        Assert.Contains("XML を文字列で持ち、XML の検査を外す列: AdditionalContactInfo、Demographics",person.Notes);
        Assert.Contains("長さと桁の上限を外す列: FirstName、MiddleName、LastName",person.Notes);
        var view=Assert.Single(conversion.Queries,item=>item.Source=="Person.vStateProvinceCountryRegion");
        var scalar=Assert.Single(conversion.Queries,item=>item.Source=="dbo.ufnGetAccountingStartDate");
        Assert.Null(view.UnsupportedReason);
        Assert.Null(scalar.UnsupportedReason);
        var draftObjects=Designer.Objects(conversion.Definition);
        Assert.Contains(draftObjects,item=>item.Id=="HumanResources.Department"&&item.Kind=="Table"&&item.UsesRelation);
        Assert.Contains(draftObjects,item=>item.Id=="HumanResources.EmployeeDepartmentHistory_EndDate"&&item.Kind=="Table"&&item.UsesRelation);
        Assert.Contains(draftObjects,item=>item.Id==view.Source&&item.Kind=="View"&&item.UsesRelation&&item.SourceDeclaration is not null);
        Assert.Contains(draftObjects,item=>item.Id==scalar.Source&&item.Kind=="ScalarFunction"&&item.UsesRelation&&item.SourceDeclaration is not null);
        Assert.Contains("HumanResources",Designer.Schemas(conversion.Definition));
        var department=Assert.Single(conversion.Queries,item=>item.Source=="HumanResources.vEmployeeDepartment");
        Assert.Null(department.UnsupportedReason);
        Assert.Contains("not matching `HumanResources`.`EmployeeDepartmentHistory_EndDate`",department.RelationalCode);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"awrel-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var target=conversion.Definition;
        var draft=service.SaveDraft(user,new(target,0,0){DatabaseChange=new(null)});
        var review=service.Preview(user,new(target.Id,draft.Revision));
        Assert.True(review.CanApply,string.Join("\n",review.Diagnostics.Select(item=>item.Message)));
        var applied=service.Apply(user,new(target.Id,draft.Revision,review.Token,Guid.NewGuid()){BundleHash=review.BundleHash});
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        CompareEmployeeDepartment(original,target,Path.Combine(root,"department-comparison"));
        var tables=service.Objects(user,new("db:"+target.Id,Schema:"Person",Kind:"Table"));
        Assert.Contains(tables.Items,item=>item.Id=="Person.CountryRegion"&&item.UsesRelation);
        Assert.Empty((await service.ReadRowsAsync(user,new(target.Database,"Person.CountryRegion"))).Rows);
        Assert.True(service.ObjectDetails(user,new("db:"+target.Id,ObjectId:view.Source)).Object.UsesRelation);
        Assert.True(service.ObjectDetails(user,new("db:"+target.Id,ObjectId:scalar.Source)).Object.UsesRelation);
        Assert.Empty((await service.ExecuteObjectAsync(user,new(target.Database,view.Source,[]))).Rows);
        var value=await service.ExecuteObjectAsync(user,new(target.Database,scalar.Source,[]));
        Assert.Equal(new DateTime(2003,7,1),value.Value!.Value.GetDateTime());
        var instant=new DateTime(2001,1,1);
        await service.CommitRowsAsync(user,new(target.Database,1,Guid.NewGuid(),[
            new("Person.CountryRegion",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{countryRegionCode="X01",name="Synthetic country",modifiedDate=instant})),
            Province(1,"X01"),Province(2,"X02")
        ]));
        var result=Assert.Single((await service.ExecuteObjectAsync(user,new(target.Database,view.Source,[]))).Rows);
        Assert.Equal(1,result.GetProperty("stateProvinceID").GetInt32());
        Assert.Equal("Synthetic country",result.GetProperty("countryRegionName").GetString());
        var version=service.GetDefinition(user,target.Id).Version;
        var sql=await service.ExecuteObjectAsync(user,new(target.Database,"SQL",[],ExpectedVersion:version){
            SqlText="SELECT StateProvinceID, CountryRegionName FROM Person.vStateProvinceCountryRegion"
        });
        var statement=Assert.Single(sql.SqlStatements!);
        Assert.Null(statement.Error);
        var data=statement.Data!;
        var sqlRow=Assert.Single(data.Rows);
        Assert.Equal(new[]{"StateProvinceID","CountryRegionName"},data.Columns.Select(column=>column.DisplayName??column.Name));
        Assert.Equal(1,sqlRow.GetProperty(data.Columns[0].Name).GetInt32());
        Assert.Equal("Synthetic country",sqlRow.GetProperty(data.Columns[1].Name).GetString());
        if(Environment.GetEnvironmentVariable("SEAMLESS_AW2016_CONVERSION_OUTPUT") is{Length:>0} output){
            foreach(var source in conversion.Definition.Source.Files){File.WriteAllText(Path.Combine(output,source.Path),source.Text);}
            File.WriteAllText(Path.Combine(output,"tables.json"),System.Text.Json.JsonSerializer.Serialize(conversion.Tables.Tables,ManagementJson.Options));
            File.WriteAllText(Path.Combine(output,"queries.json"),System.Text.Json.JsonSerializer.Serialize(conversion.Queries,ManagementJson.Options));
        }

        TableRowChange Province(int id,string country)=>new("Person.StateProvince",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{
            stateProvinceID=id,stateProvinceCode="T01",countryRegionCode=country,isOnlyStateProvinceFlag=false,name="Synthetic province",territoryID=1,
            rowguid=new Guid(id,0,0,new byte[8]),modifiedDate=instant
        }));
    }

    private static void CompareEmployeeDepartment(Definition original,Definition target,string root){
        const string view="HumanResources.vEmployeeDepartment";
        var compiler=new RuntimeCompiler();
        using var before=compiler.Compile(original.Source);
        using var after=compiler.Compile(target.Source);
        Assert.DoesNotContain(before.Result.Diagnostics,item=>item.Severity=="Error");
        Assert.DoesNotContain(after.Result.Diagnostics,item=>item.Severity=="Error");
        var beforeContext=new ManagedLoadContext();
        var afterContext=new ManagedLoadContext();
        try{
            using var source=Open(before,beforeContext,original.EntryType,Path.Combine(root,"csharp"));
            using var converted=Open(after,afterContext,target.EntryType,Path.Combine(root,"relational"));
            Seed(source,false);
            Seed(converted,true);
            using var baseline=source.Queries.Single(query=>query.Name==view).Execute(source);
            var columns=source.Queries.Single(query=>query.Name==view).ResultType.GetProperties().Select(property=>property.Name).ToArray();
            var optional=new[]{"Title","MiddleName","Suffix"};
            var keyedValues=new Dictionary<string,Dictionary<string,object?>>(StringComparer.OrdinalIgnoreCase);
            foreach(var column in optional){
                var rows=Read(converted,view+"_"+column);
                keyedValues.Add(column,rows.ToDictionary(Key,row=>Value(row,column)));
            }
            var expected=((System.Collections.IEnumerable)baseline.Value!).Cast<object>().Select(row=>columns.Select(column=>Value(row,column)).ToArray()).ToArray();
            var actual=Read(converted,view).Select(row=>columns.Select(column=>keyedValues.TryGetValue(column,out var values)
                ?values.GetValueOrDefault(Key(row)):Value(row,column)).ToArray()).ToArray();
            Assert.Equal(3,expected.Length);
            Assert.Equal(3,actual.Length);
            Assert.Equal(expected.Select(Serialize).Order(StringComparer.Ordinal),actual.Select(Serialize).Order(StringComparer.Ordinal));
            Assert.Contains(actual,row=>row.Contains("Dr."));
            Assert.Contains(actual,row=>row.Contains("Jr."));
            Assert.Contains(actual,row=>row.Contains(null));
        }finally{
            beforeContext.Unload();
            afterContext.Unload();
        }

        static global::Seamless.Database.DatabaseContainer Open(CompiledSource compiled,ManagedLoadContext context,string entry,string directory){
            using var stream=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(stream).GetType(entry,throwOnError:true)!;
            var options=global::Seamless.Database.DatabaseContainerOptions.OnStorage(directory) with{
                RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
                IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
                ManagedMemoryLimitBytes=2L<<30,TemporaryDirectory=Path.Combine(directory,"temp"),MaximumQueryWorkers=1
            };
            return (global::Seamless.Database.DatabaseContainer)Activator.CreateInstance(type,[options])!;
        }
        static object[] Read(global::Seamless.Database.DatabaseContainer database,string name){
            using var rows=database.Queries.Single(query=>query.Name==name).Execute(database);
            return ((System.Collections.IEnumerable)rows.Value!).Cast<object>().ToArray();
        }
        static object? Value(object row,string column)=>row.GetType().GetProperty(column,System.Reflection.BindingFlags.Public|
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.IgnoreCase)!.GetValue(row);
        static string Serialize(object?[] values)=>System.Text.Json.JsonSerializer.Serialize(values);
        static string Key(object row)=>Serialize(row.GetType().GetProperties().Where(property=>property.Name.StartsWith("Source",StringComparison.Ordinal))
            .OrderBy(property=>property.Name,StringComparer.Ordinal).Select(property=>property.GetValue(row)).ToArray());
    }

    private static void Seed(global::Seamless.Database.DatabaseContainer database,bool relational){
        var adapter=new global::Seamless.Database.Gateway.Hosting.InProcessDatabaseAdapter(database);
        using var session=new global::Seamless.Database.Gateway.Hosting.SessionContext(1,"DepartmentTest");
        var instant=new DateTime(2014,1,1);
        var start=new DateOnly(2014,1,1);
        adapter.BeginTransaction(session);
        try{
            Insert("HumanResources.Department",("DepartmentID",(short)1),("Name","Engineering"),("GroupName","Research"),("ModifiedDate",instant));
            if(!relational){
                for(byte shift=1;shift<=2;shift++){
                    Insert("HumanResources.Shift",("ShiftID",shift),("Name","Shift "+shift),("StartTime",new TimeOnly(8,0)),("EndTime",new TimeOnly(16,0)),("ModifiedDate",instant));
                }
            }
            for(var employee=1;employee<=3;employee++){
                var id=new Guid(employee,0,0,new byte[8]);
                var title=employee==1?"Dr.":null;
                var suffix=employee==2?"Jr.":null;
                var person=new (string,object?)[]{("BusinessEntityID",employee),("PersonType","EM"),("NameStyle",false),
                    ("FirstName","First "+employee),("LastName","Last "+employee),("EmailPromotion",0),("rowguid",id),("ModifiedDate",instant)};
                if(relational){
                    Insert("Person.Person",person);
                    if(title is not null){Insert("Person.Person_6007DB63_Title",("BusinessEntityID",employee),("Title",title));}
                    if(suffix is not null){Insert("Person.Person_6007DB63_Suffix",("BusinessEntityID",employee),("Suffix",suffix));}
                    if(employee==1){Insert("Person.Person_6007DB63_MiddleName",("BusinessEntityID",employee),("MiddleName","M."));}
                    Insert("HumanResources.Employee_vEmployeeDepartment_Source",("BusinessEntityID",employee),("JobTitle","Engineer"));
                }else{
                    Insert("Person.BusinessEntity",("BusinessEntityID",employee),("rowguid",id),("ModifiedDate",instant));
                    Insert("Person.Person",[..person,("Title",title),("MiddleName",employee==1?"M.":null),("Suffix",suffix)]);
                    Insert("HumanResources.Employee",("BusinessEntityID",employee),("NationalIDNumber","1000"+employee),("LoginID","login"+employee),
                        ("JobTitle","Engineer"),("BirthDate",new DateOnly(1980,1,1)),("MaritalStatus","S"),("Gender","F"),("HireDate",start),
                        ("SalariedFlag",true),("VacationHours",(short)0),("SickLeaveHours",(short)0),("CurrentFlag",true),("rowguid",id),("ModifiedDate",instant));
                }
                if(employee<3){History(employee,1,start,null);}
                if(employee==1){History(employee,2,start.AddDays(3),null);}
                History(employee,2,start,start.AddDays(1));
            }
            adapter.CommitTransaction(session);
        }catch{
            adapter.RollbackTransaction(session);
            throw;
        }
        void History(int employee,byte shift,DateOnly begins,DateOnly? ends){
            var keys=new (string,object?)[]{("BusinessEntityID",employee),("DepartmentID",(short)1),("ShiftID",shift),("StartDate",begins)};
            if(relational){
                Insert("HumanResources.EmployeeDepartmentHistory",[..keys,("ModifiedDate",instant)]);
                if(ends is not null){Insert("HumanResources.EmployeeDepartmentHistory_EndDate",[..keys,("EndDate",ends)]);}
            }else{
                Insert("HumanResources.EmployeeDepartmentHistory",[..keys,("EndDate",ends),("ModifiedDate",instant)]);
            }
        }
        void Insert(string name,params (string Column,object? Value)[] values){
            var table=adapter.FindTable(name)??throw new InvalidOperationException(name);
            adapter.ExecuteInsert(table.IdentifierKey,values.ToDictionary(item=>item.Column,item=>item.Value),session);
        }
    }
}

internal sealed class ImportedAdventureWorksFactAttribute:FactAttribute{
    public ImportedAdventureWorksFactAttribute(){
        if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEAMLESS_AW2016_IMPORTED_SOURCE"))){
            this.Skip="AdventureWorks2016 のスキーマ取り込みで生成した C# を SEAMLESS_AW2016_IMPORTED_SOURCE に指定すると実行します。";
        }
    }
}
