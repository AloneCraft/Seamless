using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed partial class SourceProjectBuildInspection{
    // 画面と IDE の試験をまたいで同じ隔離データを照合する。既存の保存先を初期化しない。
    internal static async Task<int> DevelopmentSampleProcess(string[] args){
        string directory;
        if(args is ["new"]){
            var root=Path.Combine(@"F:\Seamless","manager-inline-"+Guid.NewGuid().ToString("N"));
            directory=Path.Combine(root,"rel-samples-"+Guid.NewGuid().ToString("N"));
            SourceWorkspace.CheckLinks(root);
            if(Path.Exists(root)){throw new IOException("隔離先が既に存在します。");}
            Directory.CreateDirectory(root);
            CreateSampleV3(directory);
        }else if(args is ["record" or "verify" or "verify-profile",var existing]){
            directory=Path.GetFullPath(existing);
            if(!System.Text.RegularExpressions.Regex.IsMatch(directory,@"\AF:\\Seamless\\manager-inline-[a-f0-9]{32}\\rel-samples-[a-f0-9]{32}\z")||
                !File.Exists(Path.Combine(directory,"management.lock"))){throw new ArgumentException("画面試験用の隔離先を指定してください。");}
            SourceWorkspace.CheckLinks(directory);
        }else{throw new ArgumentException("--development-sample new | record <試験用 DB> | verify <試験用 DB> | verify-profile <試験用 DB>");}
        var profile=args[0]=="verify-profile";
        var verify=profile||args[0]=="verify";
        var output=Path.GetDirectoryName(directory)!;
        var baseline=Path.Combine(output,"before-release.json");
        using var host=InProcessManagementHost.Open(directory);
        var db=await host.GetDefinitionAsync(RelationalSampleDatabase.Id);
        Assert.Equal(profile?5L:verify?4L:3L,db.Version);
        var queries=await SampleQueries(host,directory,db);
        var rows=await SampleRows(host);
        var drafts=new SortedDictionary<string,string>(StringComparer.Ordinal);
        foreach(var path in Directory.EnumerateFiles(Path.Combine(directory,"drafts"),"*",SearchOption.AllDirectories)){
            // 21 件の登録クエリと別ユーザーの下書きは編集・適用の対象外。
            if(Path.GetFileName(path)!="Draft.cs"){
                const string header="// Seamless draft: ";
                var line=File.ReadLines(path).First();
                Assert.StartsWith(header,line);
                using var metadata=JsonDocument.Parse(line[header.Length..]);
                if(metadata.RootElement.GetProperty("row").GetProperty("owner").GetString()!="sample-editor"){continue;}
            }
            drafts.Add(Path.GetRelativePath(directory,path),Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        }
        Assert.Equal(22,drafts.Count);
        var content=JsonSerializer.Serialize(new{Directory=directory,Rows=rows,Queries=queries.Select(item=>new{item.Id,item.Hash,item.Rows}),Drafts=drafts});
        if(verify){
            Assert.Equal(File.ReadAllText(baseline),content);
            Assert.Contains(db.Definition.Source.Files,file=>file.Path=="追加.cs");
            Assert.Contains(db.Definition.Source.Files,file=>file.Path=="見本.rel"&&file.Text.Contains("顧客の注文(int 対象顧客)",StringComparison.Ordinal));
            var solution=Path.Combine(output,"solution");
            var built=Path.Combine(solution,"Server","bin",profile?"Release-O0":"Release-O3","Off","net10.0","Database","Seamless.UserDatabase.dll");
            if(profile){
                Assert.Equal(File.ReadAllText(Path.Combine(output,"after-release.json")),content);
                var previous=JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllBytes(
                    Path.Combine(directory,"generations",db.Database,"v000004","manifest.json")),ManagementJson.Options)!;
                Assert.Equal(previous.ReadDefinition(Path.Combine(directory,"generations",db.Database,"v000004")).Hash(),db.Definition.Hash());
                Assert.NotEqual(previous.Sha256,db.ArtifactHash);
            }
            var generation=Path.Combine(directory,db.StoragePath);
            Assert.Equal(File.ReadAllBytes(built),File.ReadAllBytes(Path.Combine(generation,"module.dll")));
            Assert.Empty(Directory.EnumerateFiles(generation,"*.pdb",SearchOption.AllDirectories));
            var symbols=Path.Combine(solution,".seamless","symbols",db.ArtifactHash!,"module.pdb");
            Assert.Equal(File.ReadAllBytes(Path.ChangeExtension(built,".pdb")),File.ReadAllBytes(symbols));
            await CheckSampleQueries(host,db.Version);
        }
        using var stream=new FileStream(verify?Path.Combine(output,profile?"after-profile.json":"after-release.json"):baseline,FileMode.CreateNew);
        using var writer=new StreamWriter(stream);
        writer.Write(content);
        Console.WriteLine($"公開版 v{db.Version} / {rows.Length}行 / 登録クエリ{queries.Length}件 / 下書き{drafts.Count}件 / {db.ArtifactHash}");
        Console.WriteLine(directory);
        return 0;
    }
    [Fact]
    public async Task DevelopmentSampleV3PreservesRegisteredQueriesDraftsAndCurrentRows(){
        const string name=RelationalSampleDatabase.Name;
        const string id=RelationalSampleDatabase.Id;
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sample-v3-"+Guid.NewGuid().ToString("N"));
        var published=Path.Combine(root,"published");
        var solution=Path.Combine(root,"solution");
        var database=CreateSampleV3(published);
        var files=Directory.EnumerateFiles(Path.Combine(published,"drafts"),"*",SearchOption.AllDirectories)
            .ToDictionary(path=>Path.GetRelativePath(published,path),File.ReadAllBytes);
        Assert.Equal(22,files.Count);
        void CheckDrafts(){
            foreach(var pair in files){Assert.Equal(pair.Value,File.ReadAllBytes(Path.Combine(published,pair.Key)));}
        }
        using var source=InProcessManagementHost.Open(published);
        var queries=await SampleQueries(source,published,database);
        var baseline=await SampleRows(source);
        var drafts=files.ToDictionary(pair=>pair.Key,pair=>Convert.ToHexString(SHA256.HashData(pair.Value)));
        Record("v3",database,queries,baseline);
        var draft=source.Invoke((service,user)=>service.FindDraft(user,id));
        var project=await CreateDevelopmentProjectAsync(solution,database.Definition,database.Version,draft?.Revision??0);
        var relPath=Path.Combine(solution,"Server","Database","見本.rel");
        var rel=File.ReadAllText(relPath);
        Assert.Equal(Assert.Single(database.Definition.Source.Files,file=>file.Path=="見本.rel").Text,rel);
        Assert.DoesNotContain("SampleQuery",rel);
        const string debug="Debug-O0";
        await Build(project.ProjectPath,Path.Combine(root,"build"),debug,databaseOnly:true);
        Task<ManagementApplicationHost> Start()=>ManagementApplicationHost.StartDevelopmentAsync(solution,debug,DevelopmentAssembly(solution,debug),"Default");
        var request=new DevelopmentDataRequest(project.ProjectPath,id,Guid.NewGuid(),DevelopmentDataAction.Prepare);
        Task<DevelopmentDataResult> Import(DevelopmentDataAction action)=>((IDevelopmentDataOperations)source).TransferAsync(request with{Action=action},default);
        string[] edited;
        await using(var first=await Start()){
            var info=Assert.IsType<TestDatabaseInfo>((await first.Operations.InfoAsync()).TestDatabase);
            Assert.Equal(3,info.BaseVersion);
            Assert.Null(info.DataSavedAt);
            // 公開元からは未取得。初回の空 DB に対してこの見本自身の Published が初期行を作る。
            Assert.Equal(baseline,await SampleRows(first.Operations));
            await SetStock(first.Operations,1,2,47);
            var preview=await Import(DevelopmentDataAction.Prepare);
            Assert.Equal(3,preview.PublishedVersion);
            Assert.Equal(baseline.Length,preview.Rows);
            Assert.NotEqual(baseline,await SampleRows(first.Operations));
            var done=await Import(DevelopmentDataAction.Confirm);
            Assert.Equal(2,done.TestVersion);
            Assert.Equal(baseline,await SampleRows(first.Operations));
            await CheckSampleQueries(first.Operations,2);
            await SetStock(first.Operations,2,2,23);
            edited=await SampleRows(first.Operations);
            Assert.NotEqual(baseline,edited);
        }
        await using(var second=await Start()){
            Assert.Equal(edited,await SampleRows(second.Operations));
            Assert.Equal(baseline,await SampleRows(source));
        }
        CheckDrafts();
        var renamed=rel.Replace("顧客の注文(int 顧客ID)","顧客の注文(int 対象顧客)",StringComparison.Ordinal)
            .Replace("注文.顧客ID == 顧客ID","注文.顧客ID == 対象顧客",StringComparison.Ordinal);
        Assert.Contains("注文.顧客ID == 対象顧客",renamed);
        File.WriteAllText(relPath,renamed);
        File.WriteAllText(Path.Combine(solution,"Server","Database","追加.cs"),"namespace RELサンプル; internal static class 追加{internal const int 版=4;}");
        const string release="Release-O3";
        await Build(project.ProjectPath,Path.Combine(root,"build"),release,databaseOnly:true);
        var assembly=DevelopmentAssembly(solution,release);
        var input=await SourceProjectService.ReadSolutionInputAsync(new(project.ProjectPath,"net10.0"){Configuration=release},default);
        var definition=database.Definition with{Source=input.Source};
        var saved=source.Invoke((service,user)=>service.SaveDraft(user,new(definition,draft?.Revision??0,3)));
        var context=new SourceBuildInspectionContext(project.Id,new(definition,3,saved.Revision),new(project.ProjectPath,input.Files){Configuration=release});
        var inspected=SourceBuildArtifactInspector.Inspect(context,assembly,default);
        var confirmation=source.Invoke((service,user)=>{
            using var use=service.SourceBuilds.Use();
            var build=service.SourceBuilds.Capture(context,assembly,inspected.BundleHash,default);
            service.BindImportedSourceBuild(user,build);
            return service.Preview(user,new(id,saved.Revision){BundleHash=build.BundleHash});
        });
        Assert.True(confirmation.CanApply,string.Join("\n",confirmation.Diagnostics.Select(item=>item.Message)));
        await SetStock(source,3,1,11);
        var latest=await SampleRows(source);
        Assert.NotEqual(baseline,latest);
        var expected=await SampleQueries(source,published,database);
        Assert.Equal(queries.Select(item=>item.Hash),expected.Select(item=>item.Hash));
        var applied=source.Invoke((service,user)=>service.Apply(user,new(id,saved.Revision,confirmation.Token,Guid.NewGuid()){BundleHash=inspected.BundleHash}));
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        var active=await source.GetDefinitionAsync(id);
        Assert.Equal(4,active.Version);
        Assert.Equal(inspected.BundleHash,active.ArtifactHash);
        Assert.Equal(renamed,active.Definition.Source.Files.Single(file=>file.Path=="見本.rel").Text);
        Assert.Contains(active.Definition.Source.Files,file=>file.Path=="追加.cs");
        var released=await SampleRows(source);
        Assert.Equal(latest,released);
        var actual=await SampleQueries(source,published,active);
        Assert.Equal(expected,actual);
        CheckDrafts();
        await CheckSampleQueries(source,4);
        Record("v4",active,actual,released);
        File.WriteAllText(Path.Combine(root,"test-and-current.json"),JsonSerializer.Serialize(new{TestRows=edited,BeforeApply=latest}));

        void Record(string label,DefinitionVersion version,(string Id,string Hash,string Rows)[] entries,string[] rows){
            var result=new{
                version.Definition.Id,version.Version,version.ArtifactHash,
                Queries=entries.Select(item=>new{item.Id,item.Hash,item.Rows}),Rows=rows,Drafts=drafts
            };
            File.WriteAllText(Path.Combine(root,label+".json"),JsonSerializer.Serialize(result));
        }

        static async Task SetStock(IManagementOperations operations,long version,int product,int amount){
            var row=(await operations.ReadRowsAsync(new(name,"商品"))).Rows.Single(item=>item.Values.GetProperty("商品ID").GetInt32()==product);
            var values=row.Values.EnumerateObject().ToDictionary(item=>item.Name,item=>item.Value);
            values["在庫数"]=ManagementJson.Element(amount);
            await operations.CommitRowsAsync(new(name,version,Guid.NewGuid(),[new("商品",TableRowChangeKind.Replace,row.Key,row.Stamp,ManagementJson.Element(values))]));
        }
    }
    private static DefinitionVersion CreateSampleV3(string directory){
        static SourceFile Read(string path){
            using var stream=typeof(RelationalSampleDatabase).Assembly.GetManifestResourceStream("Seamless.Management.RelationalSample."+path)!;
            using var reader=new StreamReader(stream);
            return new(path,reader.ReadToEnd());
        }
        const string name=RelationalSampleDatabase.Name;
        var schema=Read(name+".cs");
        var rel=Read("見本.rel");
        using var store=ManagementStore.Initialize(directory,"sample-editor","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=LocalOwnerIdentity.Capture().Account();
        // 実機や利用者の保存領域に頼らず、現行の同梱定義に至る三世代を通常の公開処理で作る。
        for(var version=0;version<3;version++){
            var file=version==2?schema:schema with{Text=schema.Text+"\n// 隔離環境の準備 "+version};
            var db=new Definition(RelationalSampleDatabase.Id,name,DefinitionKind.Database,name+".Database","",new("v1",[file,rel],[]));
            NativeWorkflow.Publish(service,owner,db,service.FindDraft(owner,db.Id)?.Revision??0,version);
        }
        Assert.Equal(21,RelationalSampleDatabase.Install(store,service,owner));
        var active=service.GetDefinition(owner,RelationalSampleDatabase.Id);
        Assert.Equal(3,active.Version);
        var editor=service.Authenticate(service.Login(new("sample-editor","TestPassword-123")).Token);
        var extra=active.Definition.Source with{Files=[schema with{Text=schema.Text+"\n// 別の利用者の未適用の編集"},rel]};
        service.SaveDraft(editor,new(active.Definition with{Source=extra},0,3));
        return active;
    }
    private static async Task<string[]> SampleRows(IManagementOperations operations){
        var rows=new List<string>();
        foreach(var (relation,count) in new[]{("商品",3),("顧客",3),("注文",3),("注文明細",5),("部品構成",4)}){
            var page=await operations.ReadRowsAsync(new(RelationalSampleDatabase.Name,relation));
            Assert.False(page.HasMore);
            Assert.Equal(count,page.Rows.Length);
            rows.AddRange(page.Rows.Select(row=>relation+" "+row.Values.GetRawText()).Order(StringComparer.Ordinal));
        }
        return rows.ToArray();
    }
    private static async Task<(string Id,string Hash,string Rows)[]> SampleQueries(IManagementOperations operations,string root,DefinitionVersion db){
        var result=new List<(string,string,string)>();
        const string database="db:"+RelationalSampleDatabase.Id;
        var registered=(await operations.QueriesAsync(new(database))).Items.OrderBy(item=>item.Definition.Id,StringComparer.Ordinal).ToArray();
        Assert.Equal(21,registered.Length);
        foreach(var item in registered){
            var id=item.Definition.Id;
            var active=await operations.GetDefinitionAsync(id);
            var manifest=JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllBytes(Path.Combine(root,active.StoragePath,"manifest.json")),ManagementJson.Options);
            Assert.Equal(db.ArtifactHash,manifest!.DatabaseArtifact);
            var rows=await operations.ExecuteFunctionAsync(new(new(FunctionOrigin.RegisteredEntry,database,id,id),[]));
            Assert.True(rows.IsSequence);
            result.Add((id,active.Definition.Hash(),string.Join("\n",rows.Rows.Select(row=>row.GetRawText()).Order(StringComparer.Ordinal))));
        }
        return result.ToArray();
    }
    private static async Task CheckSampleQueries(IManagementOperations operations,long version){
        const string name=RelationalSampleDatabase.Name;
        foreach(var query in new[]{new AdHocQueryRequest(name,version,"from a in q.在庫切れ商品 select a"),new(name,version,"在庫切れ商品"){IsRelational=true}}){
            var response=await operations.ExecuteAdHocQueryAsync(query);
            Assert.True(response.Result is not null,string.Join("\n",response.Diagnostics.Select(item=>item.Message)));
            var row=Assert.Single(response.Result.Rows);
            Assert.Equal(2,row.GetProperty("商品ID").GetInt32());
            Assert.Equal("みかん",row.GetProperty("名前").GetString());
            Assert.Equal(0,row.GetProperty("在庫数").GetInt32());
        }
        var sql=await operations.ExecuteObjectAsync(new(name,"SQL",[],ExpectedVersion:version){SqlText="SELECT * FROM 在庫切れ商品"});
        var statement=Assert.Single(sql.SqlStatements!);
        Assert.Null(statement.Error);
        var data=statement.Data!;
        var single=Assert.Single(data.Rows);
        JsonElement Column(string column)=>single.GetProperty(data.Columns.Single(item=>(item.DisplayName??item.Name)==column).Name);
        Assert.Equal(2,Column("商品ID").GetInt32());
        Assert.Equal("みかん",Column("名前").GetString());
        Assert.Equal(0,Column("在庫数").GetInt32());
        foreach(var (customer,orders) in new[]{(1,new[]{10,11}),(2,new[]{12})}){
            var response=await operations.ExecuteAdHocQueryAsync(new(name,version,$"顧客の注文({customer})"){IsRelational=true});
            Assert.True(response.Result is not null,string.Join("\n",response.Diagnostics.Select(item=>item.Message)));
            Assert.Equal(orders,response.Result.Rows.Select(row=>row.GetProperty("注文ID").GetInt32()).Order());
            Assert.All(response.Result.Rows,row=>Assert.Equal(customer,row.GetProperty("顧客ID").GetInt32()));
        }
    }
}
