using Seamless.Database;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class NativeRowEditingTests{
    [Fact]
    public async Task ManagerEditsRuntimeRowsUsingPublishedSchemaAndRejectsStaleEdits(){
        var root=Root();
        var template=NativeWorkflow.Database();
        var source=template.Source.Files.Single();
        var definition=template with{Source=template.Source with{Files=[source with{
            Text=source.Text.Replace("DatabaseContainer(options)",
                "global::Seamless.Database.Query.RuntimeSqlDatabaseContainer(options, \"manager-runtime-rows\")",StringComparison.Ordinal)
        }]}};
        using(var denied=new RuntimeCompiler().Compile(definition.Source with{Files=[definition.Source.Files.Single() with{
            Text=definition.Source.Files.Single().Text.Replace("public Table<Keys.Row,Tables.Row> Rows",
                "public void Disallowed(){RuntimeSql.BeginTransaction();} public Table<Keys.Row,Tables.Row> Rows",StringComparison.Ordinal)
        }]})){
            Assert.Empty(denied.AssemblyBytes);
            Assert.Contains(denied.Result.Diagnostics,issue=>issue.Code=="ManagementCodePolicy");
        }
        DefinitionVersion version;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            NativeWorkflow.Publish(service,user,definition);
            version=service.GetDefinition(user,definition.Id);
            Assert.Equal(version.ArtifactHash,PublishedAssemblyHash());
        }
        ChangeRuntime(catalog=>{
            catalog.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true),new("SQL Label","nvarchar",true,Length:32)]);
            catalog.InsertRow("dbo","Scores",[7,"original"]);
        });

        TableRowChange earlier;
        using(var store=new ManagementStore(root))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            var databases=service.Databases(user);
            var database=Assert.Single(databases.Items,item=>item.Name=="Native");
            var table=Assert.Single(service.Objects(user,new(database.Id,databases.VersionToken)).Items,item=>item.Name=="Scores");
            var metadata=service.PublishedObjectDetails(user,new(database.Id,databases.VersionToken,ObjectId:table.Id));
            Assert.Equal(["Id","SQL Label"],metadata.Columns.Select(column=>column.Name));
            Assert.True(metadata.Columns[1].IsNullable);
            Assert.Equal("Id",Assert.Single(metadata.KeyMembers).Name);
            var page=await service.ReadRowsAsync(user,new("Native",table.Id));
            Assert.NotNull(page.RuntimeSchemaRevision);
            var row=Assert.Single(page.Rows);
            var changed=RuntimeEdit(table.Id,row,page.RuntimeSchemaRevision,7,"");
            earlier=changed;
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[changed,Insert("Rows",new{Id=1,Value=10})]));
            Assert.Equal("",(await Current(service,user,table.Id)).Values.GetProperty("SQL Label").GetString());
            Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows);
            Assert.Equal("RowConflict",(await Assert.ThrowsAsync<ManagementException>(()=>
                service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[earlier])))).Code);
            var fresh=await Current(service,user,table.Id);
            var invalid=RuntimeEdit(table.Id,fresh,page.RuntimeSchemaRevision,"bad","broken");
            Assert.Equal("Validation",(await Assert.ThrowsAsync<ManagementException>(()=>
                service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[invalid,Insert("Rows",new{Id=2,Value=20})])))).Code);
            Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows);
            var insert=new TableRowChange(table.Id,TableRowChangeKind.Insert,Values:ManagementJson.Element(
                new Dictionary<string,object?>{["Id"]="0008",["SQL Label"]="delete me"})){RuntimeSchemaRevision=page.RuntimeSchemaRevision};
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[insert]));
            var inserted=Assert.Single((await service.ReadRowsAsync(user,new("Native",table.Id))).Rows,
                item=>item.Values.GetProperty("Id").GetInt32()==8);
            var deletion=new TableRowChange(table.Id,TableRowChangeKind.Delete,inserted.Key,inserted.Stamp){RuntimeSchemaRevision=page.RuntimeSchemaRevision};
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[deletion]));
            Assert.Equal(7,(await Current(service,user,table.Id)).Values.GetProperty("Id").GetInt32());
            earlier=RuntimeEdit(table.Id,fresh,page.RuntimeSchemaRevision,7,null);
        }

        ChangeRuntime(catalog=>catalog.AddNullableColumn("dbo","Scores",new("Qty","int",true)));
        var backup=Path.Combine(root,"backups","runtime-rows");
        using(var store=new ManagementStore(root))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
            runtime.BackupGeneration(version,backup,CancellationToken.None);
            var archivedData=Path.Combine(backup,"data");
            Assert.True(File.Exists(Path.Combine(archivedData,"dbo.Scores.dll")));
            Assert.False(Directory.Exists(Path.Combine(archivedData,"staging")));
            Assert.False(Directory.Exists(Path.Combine(archivedData,"generations")));
            using var restored=new DatabaseInstance(version.Definition,archivedData,runtime.ReadArtifact(version));
            restored.Open();
            var runtimeCatalog=((Seamless.Database.Query.RuntimeSqlDatabaseContainer)restored.Database).RuntimeSql;
            var restoredRow=Assert.Single(runtimeCatalog.ReadRows("dbo","Scores",runtimeCatalog.SchemaRevision));
            Assert.Equal(earlier.Key!.Value.GetInt64(),restoredRow.RowId);
            Assert.Equal(new object?[]{7,"",null},restoredRow.Values);
        }
        using(var store=new ManagementStore(root))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            Assert.Equal("SchemaMismatch",(await Assert.ThrowsAsync<ManagementException>(()=>
                service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[earlier])))).Code);
            var latest=await service.ReadRowsAsync(user,new("Native",earlier.Table));
            Assert.NotEqual(earlier.RuntimeSchemaRevision,latest.RuntimeSchemaRevision);
            var edit=RuntimeEdit(earlier.Table,Assert.Single(latest.Rows),latest.RuntimeSchemaRevision,7,null);
            await service.CommitRowsAsync(user,new("Native",version.Version,Guid.NewGuid(),[edit]));
            var saved=await Current(service,user,earlier.Table);
            Assert.Equal(System.Text.Json.JsonValueKind.Null,saved.Values.GetProperty("SQL Label").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null,saved.Values.GetProperty("Qty").ValueKind);
            NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="2"}},1,version.Version);
            Assert.Equal(service.GetDefinition(user,definition.Id).ArtifactHash,PublishedAssemblyHash());
            var carried=await service.ReadRowsAsync(user,new("Native",earlier.Table));
            Assert.Equal(latest.RuntimeSchemaRevision,carried.RuntimeSchemaRevision);
            Assert.Equal(saved.Key.GetInt64(),Assert.Single(carried.Rows).Key.GetInt64());
            Assert.Equal(System.Text.Json.JsonValueKind.Null,carried.Rows[0].Values.GetProperty("SQL Label").ValueKind);
        }

        string PublishedAssemblyHash()=>Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(
            File.ReadAllBytes(Path.Combine(root,"generate","Native","Database.dll"))));

        void ChangeRuntime(Action<Seamless.Database.Query.RuntimeSqlCatalog> change){
            using var store=new ManagementStore(root);
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            using var instance=new DatabaseInstance(version.Definition,
                Path.Combine(ManagementPlacement.GenerationPath(root,version.StoragePath),"data"),runtime.ReadArtifact(version));
            instance.Open();
            var catalog=((Seamless.Database.Query.RuntimeSqlDatabaseContainer)instance.Database).RuntimeSql;
            using var transaction=catalog.BeginTransaction();
            change(catalog);
            transaction.Commit();
        }

        static async Task<TableRowSnapshot> Current(Seamless.Management.Server.ManagementService service,UserAccount user,string table)=>
            Assert.Single((await service.ReadRowsAsync(user,new("Native",table))).Rows);
        static TableRowChange RuntimeEdit(string table,TableRowSnapshot row,long? revision,object id,string? label)=>
            new(table,TableRowChangeKind.Replace,row.Key,row.Stamp,ManagementJson.Element(
                new Dictionary<string,object?>{["Id"]=id,["SQL Label"]=label})){RuntimeSchemaRevision=revision};
    }

    [Fact]public async Task PagesCoverEveryRowOnceAndRejectChangedPrefixes(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"paging-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=Admin(service);var definition=NativeWorkflow.Database();
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file with{Text=file.Text.Replace("public Table<Keys.Row,Tables.Row> Rows=>","public Table<Keys.Row,Tables.Row> Empty=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id));public Table<Keys.Row,Tables.Row> Rows=>")}).ToArray()}};
        NativeWorkflow.Publish(service,user,definition);
        var empty=await service.ReadRowsAsync(user,new("Native","Rows"));
        Assert.Empty(empty.Rows);Assert.False(empty.HasMore);Assert.Null(empty.NextCursor);
        Assert.Contains(empty.KeyMembers,column=>column.Name=="id");Assert.Equal(2,empty.Columns!.Length);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),Enumerable.Range(1,205).Select(id=>Insert("Rows",new{Id=id,Value=id*10})).ToArray()));
        var page=await service.ReadRowsAsync(user,new("Native","Rows"));
        var initial=page;var rows=page.Rows.ToList();Assert.Equal(100,page.Rows.Length);
        while(page.HasMore){
            Assert.NotNull(page.NextCursor);
            var request=new TableRowsRequest("Native","Rows",100,page.Version){Cursor=page.NextCursor};
            request=ManagementJson.Read<TableRowsRequest>(ManagementJson.Element(request));
            page=await service.ReadRowsAsync(user,request);rows.AddRange(page.Rows);
        }
        Assert.Null(page.NextCursor);Assert.Equal(5,page.Rows.Length);
        Assert.Equal(Enumerable.Range(1,205),rows.Select(row=>row.Key.GetProperty("id").GetInt32()).Order());
        var exact=await service.ReadRowsAsync(user,new("Native","Rows",Key:rows[0].Key));
        Assert.Single(exact.Rows);Assert.False(exact.HasMore);Assert.Null(exact.NextCursor);
        var selected=rows[0];await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Replace,selected.Key,selected.Stamp,ManagementJson.Element(new{Id=selected.Key.GetProperty("id").GetInt32(),Value=-1}))]));
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.ReadRowsAsync(user,new("Native","Rows",ExpectedVersion:1){Cursor=initial.NextCursor}));
        Assert.Equal("RowConflict",error.Code);
        var refreshed=await service.ReadRowsAsync(user,new("Native","Rows"));Assert.Equal(100,refreshed.Rows.Length);
        Assert.Equal("InvalidRequest",(await Assert.ThrowsAsync<ManagementException>(()=>service.ReadRowsAsync(user,new("Native","Rows"){Cursor=new(1,"bad")}))).Code);
    }
    [Fact]public async Task CyclesCommitAsOneBatchAndOrphansRollBackEveryTable(){
        var root=Root();
        var definition=new Definition("relations","Relations",DefinitionKind.Database,"Relations.Db","",new("1",[new("relations.cs",NativeRelations.Source)],[]));
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Nodes","Graph",[new("Id","int",true),new("Parent","int",false)],
            [new("Self","Graph.Nodes",["Parent"],["Id"])]));
        var committed=Guid.NewGuid();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            NativeWorkflow.Publish(service,user,definition);
            var batch=new TableRowBatch("Relations",1,committed,[
                Insert("As",new{Id=1,Other=2}),Insert("Bs",new{Id=2,Other=1}),
                Insert("Graph.Nodes",new{Id=3,Parent=4}),Insert("Graph.Nodes",new{Id=4,Parent=3})
            ]);
            var result=await service.CommitRowsAsync(user,batch);
            Assert.Equal(4,result.ChangedRows);
            Assert.Equal(committed,result.OperationId);
            await Assert.ThrowsAsync<ForeignKeyViolationException>(()=>service.CommitRowsAsync(user,new("Relations",1,Guid.NewGuid(),[
                Insert("Graph.Nodes",new{Id=5,Parent=5}),Insert("As",new{Id=6,Other=999})
            ])));
            Assert.Empty((await service.ReadRowsAsync(user,new("Relations","Graph.Nodes",Key:ManagementJson.Element(new{Id=5})))).Rows);
            var page=await service.ReadRowsAsync(user,new("Relations","Graph.Nodes",Limit:1));
            Assert.Single(page.Rows);
            Assert.True(page.HasMore);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            AuditEvent[] events;
            do{
                events=service.AuditEvents(user,new(Database:"Relations",Action:AuditAction.DataChange)).Items;
                if(events.Length==0){await Task.Delay(50,deadline.Token);}
            }while(events.Length==0);
            Assert.Equal(committed,Assert.Single(events).OperationId);
        }
        using(var store=new ManagementStore(root))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=Admin(service);
            var first=Assert.Single((await service.ReadRowsAsync(user,new("Relations","As"))).Rows);
            var second=Assert.Single((await service.ReadRowsAsync(user,new("Relations","Bs"))).Rows);
            await service.CommitRowsAsync(user,new("Relations",1,Guid.NewGuid(),[
                new("As",TableRowChangeKind.Delete,first.Key,first.Stamp),new("Bs",TableRowChangeKind.Delete,second.Key,second.Stamp)
            ]));
            Assert.Empty((await service.ReadRowsAsync(user,new("Relations","As"))).Rows);
            Assert.Empty((await service.ReadRowsAsync(user,new("Relations","Bs"))).Rows);
            Assert.Equal(2,(await service.ReadRowsAsync(user,new("Relations","Graph.Nodes"))).Rows.Length);
        }
    }

    [Fact]public async Task StaleRowsAndGenerationsCannotOverwriteCurrentData(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=Admin(service);
        var definition=NativeWorkflow.Database();
        NativeWorkflow.Publish(service,user,definition);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            Insert("Rows",new{Id=1,Value=10}),Insert("Rows",new{Id=2,Value=20})
        ]));
        var first=await Read(1);
        var second=await Read(2);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Replace,first.Key,first.Stamp,ManagementJson.Element(new{Id=2,Value=11})),
            new("Rows",TableRowChangeKind.Replace,second.Key,second.Stamp,ManagementJson.Element(new{Id=1,Value=22}))
        ]));
        Assert.Equal(22,(await Read(1)).Values.GetProperty("value").GetInt32());
        Assert.Equal("RowConflict",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,
            new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Delete,first.Key,first.Stamp)])))).Code);

        first=await Read(1);
        second=await Read(2);
        var mixed=await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[
            Insert("Rows",new{Id=2,Value=202}),
            new("Rows",TableRowChangeKind.Replace,second.Key,second.Stamp,ManagementJson.Element(new{Id=1,Value=101})),
            new("Rows",TableRowChangeKind.Delete,first.Key,first.Stamp)
        ]));
        Assert.Equal(3,mixed.ChangedRows);
        Assert.Equal(101,(await Read(1)).Values.GetProperty("value").GetInt32());
        Assert.Equal(202,(await Read(2)).Values.GetProperty("value").GetInt32());

        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="next"}},1,1);
        Assert.Equal("SchemaMismatch",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,
            new("Native",1,Guid.NewGuid(),[Insert("Rows",new{Id=3,Value=30})])))).Code);
        Assert.Equal(2,(await service.ReadRowsAsync(user,new("Native","Rows"))).Rows.Length);

        async Task<TableRowSnapshot> Read(int id)=>Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows",Key:ManagementJson.Element(new{Id=id})))).Rows);
    }

    [Fact]public async Task PublishedRowAccessRequiresPermissionsAndExcludesSystemData(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var admin=Admin(service);
        NativeWorkflow.Publish(service,admin,NativeWorkflow.Database());
        var viewer=new UserAccount("viewer","",[new("Native",ManagementPermission.View|ManagementPermission.Execute|ManagementPermission.Edit)]);
        var reader=viewer with{Grants=[new("Native",ManagementPermission.View|ManagementPermission.ReadRows)]};
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.ReadRowsAsync(viewer,new("Native","Rows")))).Code);
        Assert.Empty((await service.ReadRowsAsync(reader,new("Native","Rows"))).Rows);
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.CommitRowsAsync(reader,
            new("Native",1,Guid.NewGuid(),[Insert("Rows",new{Id=1,Value=1})])))).Code);
        Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.ReadRowsAsync(admin,new("system","Entries")))).Code);
        var legacyAdministrator=admin with{Grants=[new("*",(ManagementPermission)63)]};
        Assert.Empty((await service.ReadRowsAsync(legacyAdministrator,new("Native","Rows"))).Rows);
    }

    // 取引を通さない表(Set<T>)も目録に出し、行の一覧と編集ができる。衝突は値の比較だけで見つけ、取引で書く表と一緒には保存できない。
    // 行の型は固定長の値だけにする(Manager の内蔵のコンパイルは MemoryPack の生成器を使わず、Set<T> の既定の符号化が文字列を含む行を扱えない。段階7の SDK のビルドで解く)。
    [Fact]public async Task DirectSetRowsAreListedAndEditedWithValueComparison(){
        var root=Root();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=Admin(service);var definition=NativeWorkflow.Database();
        var text=definition.Source.Files[0].Text
            .Replace("public Table<Keys.Row,Tables.Row> Rows=>","public Set<int,Logs.Entry> Logs=>this.Set<int,Logs.Entry>();public Set<string> Tags=>this.Set<string>();public Table<Keys.Row,Tables.Row> Rows=>")
            .Replace("namespace Tables{","namespace Logs{public readonly record struct Entry(int Key,long Amount):Seamless.Collections.IRecord<int>;} namespace Tables{");
        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Files=[new("schema.cs",text)]}});
        var databases=service.Databases(user);var db=databases.Items.Single(item=>!item.IsSystem);
        var objects=service.Objects(user,new(db.Id,databases.VersionToken)).Items;
        Assert.Contains(objects,item=>item.Name=="Logs"&&item.Kind=="Set");Assert.Contains(objects,item=>item.Name=="Tags"&&item.Kind=="Set");
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),Enumerable.Range(1,150).Select(id=>Insert("Logs",new{Key=id,Amount=id*10L})).ToArray()));
        var page=await service.ReadRowsAsync(user,new("Native","Logs"));
        Assert.True(page.ValueComparisonOnly);Assert.Equal(100,page.Rows.Length);Assert.True(page.HasMore);
        var all=page.Rows.ToList();
        while(page.HasMore){page=await service.ReadRowsAsync(user,new TableRowsRequest("Native","Logs",100,page.Version){Cursor=page.NextCursor});all.AddRange(page.Rows);}
        Assert.Equal(Enumerable.Range(1,150),all.Select(row=>row.Key.GetInt32()).Order());
        var first=all.Single(row=>row.Key.GetInt32()==1);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Logs",TableRowChangeKind.Replace,first.Key,first.Stamp,ManagementJson.Element(new{Key=1,Amount=-1L}))]));
        var exact=await service.ReadRowsAsync(user,new("Native","Logs",Key:first.Key));Assert.Equal(-1L,Assert.Single(exact.Rows).Values.GetProperty("amount").GetInt64());
        // 読んだ後に値が変わった行は、値の比較で衝突になる。
        Assert.Equal("RowConflict",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Logs",TableRowChangeKind.Delete,first.Key,first.Stamp)])))).Code);
        // 取引で書く表と一緒には保存できない(取り消せる書き込みと取り消せない書き込みを混ぜない)。
        Assert.Equal("InvalidRequest",(await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[Insert("Logs",new{Key=500,Amount=5L}),Insert("Rows",new{Id=500,Value=1})])))).Code);
        Assert.Empty((await service.ReadRowsAsync(user,new("Native","Logs",Key:ManagementJson.Element(500)))).Rows);
        // キー無しの表は行そのものがキー。
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[Insert("Tags",(object)"a"),Insert("Tags",(object)"b")]));
        var tags=await service.ReadRowsAsync(user,new("Native","Tags"));Assert.True(tags.ValueComparisonOnly);Assert.Equal(new[]{"a","b"},tags.Rows.Select(row=>row.Key.GetString()).Order());
        var a=tags.Rows.Single(row=>row.Key.GetString()=="a");
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Tags",TableRowChangeKind.Delete,a.Key,a.Stamp)]));
        Assert.Equal(new[]{"b"},(await service.ReadRowsAsync(user,new("Native","Tags"))).Rows.Select(row=>row.Key.GetString()));
        // 公開し直す(新しい保存先へ写す)と、取引を通さない表の行も写る。
        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="2",Files=[new("schema.cs",text)]}},1,1);
        Assert.Equal(150,(await service.ReadRowsAsync(user,new("Native","Logs",Limit:1000))).Rows.Length);
        Assert.Equal(new[]{"b"},(await service.ReadRowsAsync(user,new("Native","Tags"))).Rows.Select(row=>row.Key.GetString()));
    }
    private static TableRowChange Insert(string table,object values)=>new(table,TableRowChangeKind.Insert,Values:ManagementJson.Element(values));
    private static UserAccount Admin(Seamless.Management.Server.ManagementService service)=>service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
}
