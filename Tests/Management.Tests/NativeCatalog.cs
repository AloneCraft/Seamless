using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class NativeCatalog{
    [Fact]public void AuditProgressDoesNotInvalidateTheObjectCatalogButPermissionChangesDo(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Seamless.Management.Server.ManagementService(store){AuditDeliveryPaused=true};var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);NativeWorkflow.Publish(service,user,NativeWorkflow.Database());var page=service.Databases(user);var db=page.Items.Single(item=>!item.IsSystem);var request=new CatalogRequest(db.Id,page.VersionToken);var origin=Assert.Single(store.List<AuditOrigin>("auditOrigin").Items);store.Write(()=>store.Put("auditOrigin",origin.WalId.ToString("N"),origin with{DurableLsn=0,AcknowledgedLsn=0}));Assert.NotEmpty(service.Objects(user,request).Items);Assert.Equal(page.VersionToken,service.Databases(user).VersionToken);
        var revision=store.CatalogRevision;Assert.Throws<InvalidOperationException>(()=>store.Write(()=>{store.Put("active","rollback-probe",service.GetDefinition(user,"db"));throw new InvalidOperationException("rollback");}));Assert.Equal(revision,store.CatalogRevision);Assert.NotEmpty(service.Objects(user,request).Items);
        service.ChangeUser(user,new("viewer","ViewerPassword-123",[new("Native",ManagementPermission.View)]));Assert.Equal("CatalogChanged",Assert.Throws<ManagementException>(()=>service.Objects(user,request)).Code);
    }
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
    [Fact]public void ObjectsAndSource(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Seamless.Management.Server.ManagementService(store);var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=NativeWorkflow.Database();var text=definition.Source.Files[0].Text.Replace("public Table<Keys.Row,Tables.Row> Rows=>", "public Sales Sales=>new(this);public StoredProcedure<int> Rebuild()=>throw new System.InvalidOperationException();public Table<Keys.Row,Tables.Row> Rows=>");// ビュー・関数は生成される入口(Db.IReader)への拡張メンバー。
        text+="\nnamespace Model.Views{public readonly record struct All(int Id,int Value);}namespace Model{public static class DbQueries{extension(Db.IReader q){public global::Seamless.Collections.ISet<Views.All> All=>throw new System.InvalidOperationException();public int Total(int minimum)=>throw new System.InvalidOperationException();public global::Seamless.Collections.ISet<Tables.Row> Find(int minimum)=>throw new System.InvalidOperationException();}}}";
        text=text.Replace("public Sales Sales=>","public Empty Empty=>new(this);public Sales Sales=>").Replace("public Table<Keys.Row,Tables.Row> Rows=>","[SqlName(\"OriginalRows\")]public Table<Keys.Row,Tables.Row> Rows=>");
        text+="\nnamespace Model{public sealed partial class Empty(DatabaseContainer db):DatabaseSchema(db);public sealed partial class Sales(DatabaseContainer db):DatabaseSchema(db){public Table<Keys.Row,Tables.Row> Orders=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id));}}";
        text+="\nnamespace Model{public static class NamespaceQueries{extension(IReader q){public int NamespaceTotal(int minimum)=>throw new System.InvalidOperationException();}extension(global::Model.Sales.IReader q){public global::Seamless.Collections.ISet<Tables.Row> NamespaceRows=>throw new System.InvalidOperationException();}}}";
        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Files=[new("schema.cs",text)]}});
        var databases=service.Databases(user);Assert.Equal(2,databases.Items.Length);var db=databases.Items.Single(item=>!item.IsSystem);var request=new CatalogRequest(db.Id,databases.VersionToken);
        Assert.Equal(new[]{"","Empty","Sales","System"},service.Schemas(user,request).Items.Select(item=>item.Name));
        var objects=service.Objects(user,request).Items;Assert.Contains(objects,item=>item.Name=="Orders"&&item.Schema=="Sales");Assert.Contains(objects,item=>item.Name=="OriginalRows"&&item.Schema==""&&item.Id=="Rows");
        Assert.All(new[]{"Table","View","ScalarFunction","TableFunction","StoredProcedure","SystemView"},kind=>Assert.Contains(objects,item=>item.Kind==kind));
        var details=service.ObjectDetails(user,request with{ObjectId="Sales.Orders"});Assert.Contains(details.Columns,item=>item.Name=="Value"&&item.Type=="System.Int32");Assert.Equal("Id",Assert.Single(details.KeyMembers).Name);
        var source=service.ObjectSource(user,request with{ObjectId="Sales.Orders"});Assert.True(source.Location.Available);Assert.Equal(db.ArtifactHash,source.Location.ArtifactHash);Assert.Equal("Orders",source.Definition!.Definition.Source.Files[0].Text.Substring(source.Location.Start,source.Location.Length));
        Assert.Equal("minimum",Assert.Single(service.ObjectDetails(user,request with{ObjectId="Total"}).Parameters).Name);
        Assert.Equal("minimum",Assert.Single(service.ObjectDetails(user,request with{ObjectId="NamespaceTotal"}).Parameters).Name);
        var namespaceView=service.ObjectDetails(user,request with{ObjectId="Sales.NamespaceRows"});
        Assert.Equal("View",namespaceView.Object.Kind);
        Assert.Equal("Sales",namespaceView.Object.Schema);
        Assert.Equal("NamespaceRows",text.Substring(namespaceView.Source.Start,namespaceView.Source.Length));
        var system=service.Objects(user,new("system",databases.VersionToken));Assert.Contains(system.Items,item=>item.Name=="Entries"&&item.Kind=="SystemTable");Assert.False(service.ObjectSource(user,new("system",databases.VersionToken,ObjectId:"Entries")).Location.Available);
        service.ChangeUser(user,new("viewer","ViewerPassword-123",[new("Native",ManagementPermission.View)]));var viewer=service.Authenticate(service.Login(new("viewer","ViewerPassword-123")).Token);
        Assert.Single(service.Databases(viewer).Items);Assert.Throws<ManagementException>(()=>service.Objects(viewer,new("system")));Assert.Throws<ManagementException>(()=>service.Objects(viewer,new("db:unknown")));
        Assert.Equal("CatalogChanged",Assert.Throws<ManagementException>(()=>service.Objects(user,request)).Code);
        var registered=new Definition("sales-orders","Native",DefinitionKind.Query,"Model.SalesQueries","OrderCount",new("1",[new("Query.cs","""
            namespace Model;
            public static partial class SalesQueries{
                extension(global::Model.Sales.IReader q){
                    public int OrderCount=>q.Orders.Count;
                }
            }
            """)],[]));
        NativeWorkflow.Publish(service,user,registered);
        Assert.Equal(0,Assert.Single(service.Execute(user,new(registered.Id,null,ManagementJson.Element(new{})),CancellationToken.None)).Value.GetInt32());
    }

    // 読み取りと書き込み、手で書いた形と取り込んだ形(this 引数)、スキーマの中と外の手続きを一覧に出す。中身は実行しない。
    [Fact]public async Task ProceduresAreListedWithTheirDefinitionButStayOutOfQueries(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        const string text="""
            using System.Linq;using Seamless.Database;using Seamless.Collections;
            namespace Model{
            internal static partial class DatabaseGenerator;
            public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
            namespace Tables{public partial struct Rows{[Key]public partial int Id{get;}public partial int Value{get;}}}
            namespace Tables.Sales{public partial struct Orders{[Key]public partial int Id{get;}}}
            namespace Views{public static class V{extension(Db.IReader r){public int Total()=>r.Rows.Sum(x=>x.Value);}}}
            namespace Procedures{
            public static class Written{
            extension(Db.IReader r){[Procedure]public int CountRows(int minimum)=>r.Rows.Count(x=>x.Value>=minimum);}
            extension(Db.ITransaction t){[Procedure]public void AddRow(int id,int value)=>t.Rows.Insert(new(new(id),value));}
            }
            public static partial class Sales{
            [Procedure][SqlName("count orders")]public static int CountOrders(this Db.Readers.Sales.IReader q,IProcedureExecution sql,string? name)=>q.Orders.Count;
            [Procedure]public static int AddOrder(this Db.ISalesTransaction t,int id)=>throw new System.InvalidOperationException();
            [Procedure]public static System.Collections.Generic.List<string?>? Pick(this Db.Readers.Sales.IReader q,IProcedureExecution sql,int[] ids,int? max)=>throw new System.InvalidOperationException();
            }}}
            """;
        NativeWorkflow.Publish(service,user,new("db","Native",DefinitionKind.Database,"Model.Db","",new("1",[new("schema.cs",text)],[])));
        var request=new CatalogRequest("db:db");
        Assert.Equal([("","AddRow","AddRow"),("","CountRows","CountRows"),("Sales","AddOrder","Sales.AddOrder"),("Sales","count orders","Sales.CountOrders"),("Sales","Pick","Sales.Pick")],
            service.Objects(user,request with{Kind="StoredProcedure"}).Items.Select(static item=>(item.Schema,item.Name,item.Id)).Order());
        Assert.Equal(["Sales.AddOrder","Sales.CountOrders","Sales.Pick"],service.Objects(user,request with{Schema="Sales"}).Items.Where(static item=>item.Kind=="StoredProcedure").Select(static item=>item.Id).Order(StringComparer.Ordinal));
        var read=service.ObjectDetails(user,request with{ObjectId="CountRows"});
        Assert.Equal([("minimum","System.Int32")],read.Parameters.Select(static item=>(item.Name,item.Type)));
        Assert.Equal("System.Int32",read.ReturnType);
        Assert.Equal("[Procedure]public int CountRows(int minimum)=>r.Rows.Count(x=>x.Value>=minimum);",read.ViewSource!.OriginalCSharp);
        Assert.Equal("CountRows",text.Substring(read.Source.Start,read.Source.Length));
        Assert.Null(service.ObjectDetails(user,request with{ObjectId="AddRow"}).ReturnType);
        // 結果や取引を受け渡す引数は、呼び出す側の引数として出さない。
        var imported=service.ObjectDetails(user,request with{ObjectId="Sales.CountOrders"});
        Assert.Equal(["name"],imported.Parameters.Select(static item=>item.Name));
        Assert.Contains("q.Orders.Count",imported.ViewSource!.OriginalCSharp,StringComparison.Ordinal);
        // 関数の一覧と、クエリから呼べる物には混ぜない。
        Assert.Equal(["Total"],service.Functions(user,request).Items.Select(static item=>item.Name));
        // 一覧にも、引数と戻り値の型を載せる。戻り値がなければ載せない。
        var listed=service.Objects(user,request with{Kind="StoredProcedure"}).Items.ToDictionary(static item=>item.Id);
        Assert.Equal(("minimum","System.Int32"),listed["CountRows"].Parameters!.Select(static item=>(item.Name,item.Type)).Single());
        Assert.Equal("System.Int32",listed["CountRows"].ReturnType);
        Assert.Null(listed["AddRow"].ReturnType);
        Assert.True(Assert.Single(listed["Sales.CountOrders"].Parameters!).IsNullable);
        Assert.Equal("System.Collections.Generic.List<System.String?>?",listed["Sales.Pick"].ReturnType);
        // 関数も戻り値の型を載せる。C# のソースから読む一覧も同じ。
        var total=Assert.Single(service.Objects(user,request with{Kind="ScalarFunction"}).Items);
        Assert.Equal("System.Int32",total.ReturnType);
        Assert.Equal("int",Seamless.Management.DatabaseDesigner.Objects(new("db","Native",DefinitionKind.Database,"Model.Db","",new("1",[new("schema.cs",text)],[]))).Single(static item=>item.Name=="Total").ReturnType);
        Assert.Equal([("System.Int32[]",false),("System.Int32?",true)],listed["Sales.Pick"].Parameters!.Select(static item=>(item.Type,item.IsNullable)));
        Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.ExecuteObjectAsync(user,new("Native","CountRows",[ManagementJson.Element(5)],100,1)))).Code);
        // 見るだけの利用者と、公開情報だけを読む入口には、本文を渡さない。
        Assert.Null(service.PublishedObjectDetails(user,request with{ObjectId="CountRows"}).ViewSource);
        service.ChangeUser(user,new("viewer","ViewerPassword-123",[new("Native",ManagementPermission.View)]));
        var viewer=service.Authenticate(service.Login(new("viewer","ViewerPassword-123")).Token);
        var hidden=service.ObjectDetails(viewer,request with{ObjectId="CountRows"});
        Assert.Null(hidden.ViewSource);
        Assert.False(hidden.Source.Available);
        Assert.Equal("minimum",Assert.Single(hidden.Parameters).Name);
    }

    [Fact]
    public async Task EnumerableRowsAreViewsAndTableFunctionsWhileOtherSequencesStayValues(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=NativeWorkflow.Database();
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new("queries.cs","""
            using System.Collections.Generic;
            namespace Model.Views{public readonly record struct Amount(int Value);}
            namespace Model{
                public static class DbQueries{
                    extension(Db.IReader q){
                        public IEnumerable<Views.Amount> Amounts=>System.Linq.Enumerable.Select(q.Rows,row=>new Views.Amount(row.Value));
                        public global::Seamless.Collections.ISet<Views.Amount> UniqueAmounts=>global::Seamless.Linq.Set.Select(q.Rows,row=>new Views.Amount(row.Value));
                        public IEnumerable<Views.Amount> AmountsFrom(int minimum)=>
                            System.Linq.Enumerable.Select(System.Linq.Enumerable.Where(q.Rows,row=>row.Value>=minimum),row=>new Views.Amount(row.Value));
                        public string Text=>"text";
                        public byte[] Bytes=>new byte[]{1,2};
                        public IEnumerable<int> Numbers=>new int[]{1,1};
                        public List<Views.Amount> Listed=>new List<Views.Amount>{new(1),new(1)};
                        public IEnumerable<int> NumbersFrom(int minimum)=>new int[]{minimum,minimum};
                    }
                }
            }
            """)]}};
        NativeWorkflow.Publish(service,user,definition);
        await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),Enumerable.Range(1,3).Select(id=>
            new TableRowChange("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Value=id<3?7:8}))).ToArray()));
        var database=service.Databases(user).Items.Single(item=>!item.IsSystem);
        var expected=new Dictionary<string,string>{
            ["Amounts"]="View",["UniqueAmounts"]="View",["AmountsFrom"]="TableFunction",["Text"]="Property",["Bytes"]="Property",
            ["Numbers"]="Property",["Listed"]="Property",["NumbersFrom"]="ScalarFunction"
        };
        var objects=service.Objects(user,new(database.Id)).Items;
        var designed=Seamless.Management.DatabaseDesigner.Objects(definition);
        foreach(var (name,kind) in expected){
            Assert.Equal((name,kind),(name,Assert.Single(objects,item=>item.Id==name).Kind));
            // 公開前のソースから読む設計器も、公開した型から読む目録と同じに分ける。
            Assert.Equal((name,kind),(name,Assert.Single(designed,item=>item.Id==name).Kind));
        }
        Assert.Equal("Value",Assert.Single(service.ObjectDetails(user,new(database.Id,ObjectId:"Amounts")).Columns).Name);
        Assert.Equal(3,(await service.ExecuteObjectAsync(user,new("Native","Amounts",[]))).Rows.Length);
        Assert.Equal(2,(await service.ExecuteObjectAsync(user,new("Native","UniqueAmounts",[]))).Rows.Length);
        Assert.Equal(3,(await service.ExecuteObjectAsync(user,new("Native","AmountsFrom",[ManagementJson.Element(7)]))).Rows.Length);
        var system=(await service.ReadRowsAsync(user,new("Native","System.DatabaseObjects"))).Rows
            .ToDictionary(row=>row.Values.GetProperty("name").GetString()!,row=>row.Values.GetProperty("returnType").GetString());
        Assert.StartsWith("IEnumerable<",system["Amounts"]);
        Assert.StartsWith("IEnumerable<",system["AmountsFrom"]);
        Assert.StartsWith("ISet<",system["UniqueAmounts"]);
    }

    [Fact]public async Task DatabaseSystemSchemaFiltersPrivilegedMetadata(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store);
        var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        NativeWorkflow.Publish(service,admin,NativeWorkflow.Database());
        service.ChangeUser(admin,new("viewer","ViewerPassword-123",[new("Native",ManagementPermission.View)]));
        service.ChangeUser(admin,new("manager","ManagerPassword-123",[new("Native",ManagementPermission.View|ManagementPermission.Manage)]));
        var viewer=service.Authenticate(service.Login(new("viewer","ViewerPassword-123")).Token);
        var manager=service.Authenticate(service.Login(new("manager","ManagerPassword-123")).Token);
        var db=service.Databases(admin).Items.Single(item=>!item.IsSystem);
        var metadata=new CatalogRequest(db.Id,Schema:"System");
        Assert.Equal(4,service.Objects(admin,metadata).Items.Length);
        Assert.Equal(2,service.Objects(viewer,metadata).Items.Length);
        Assert.Equal(3,service.Objects(manager,metadata).Items.Length);
        Assert.Equal("SystemProperty",service.ObjectDetails(viewer,metadata with{ObjectId="System.DatabaseInfo"}).Object.Kind);
        Assert.Equal("System.DatabaseObjects",service.ObjectDetails(viewer,metadata with{ObjectId="DatabaseObjects"}).Object.Id);
        var info=Assert.Single((await service.ReadRowsAsync(viewer,new("Native","System.DatabaseInfo"))).Rows).Values;
        Assert.Equal("Native",info.GetProperty("name").GetString());
        Assert.Equal(1,info.GetProperty("publishedVersion").GetInt64());
        Assert.NotEmpty((await service.ReadRowsAsync(viewer,new("Native","System.DatabaseObjects"))).Rows);
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.ReadRowsAsync(viewer,new("Native","System.Permissions")))).Code);
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(async()=>await service.ReadRowsAsync(manager,new("Native","System.StorageLocation")))).Code);
        var permissions=await service.ReadRowsAsync(manager,new("Native","System.Permissions"));
        Assert.Contains(permissions.Rows,row=>row.Values.GetProperty("user").GetString()=="viewer");
        Assert.DoesNotContain(permissions.Columns!,column=>column.Name.Contains("password",StringComparison.OrdinalIgnoreCase));
    }
    [Fact]public void PagesAndPublishedIdentity(){
        using var store=ManagementStore.Initialize(Root(),"admin","TestPassword-123");using var service=new Seamless.Management.Server.ManagementService(store);var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=NativeWorkflow.Database();var source=definition.Source.Files[0].Text+"\nnamespace Model.Views{"+string.Concat(Enumerable.Range(0,205).Select(index=>"public readonly record struct V"+index.ToString("D3")+"(int Id);"))+"}"
            +"\nnamespace Model{public static class DbQueries{extension(Db.IReader q){"+string.Concat(Enumerable.Range(0,205).Select(index=>"public global::Seamless.Collections.ISet<Views.V"+index.ToString("D3")+"> V"+index.ToString("D3")+"=>throw new System.InvalidOperationException();"))+"}}}";
        source+="\nnamespace Model{public static class ReportFunctions{extension(Db.IReader q){"+string.Concat(Enumerable.Range(0,101).Select(i=>"public int Report"+i.ToString("D3")+"(int value)=>value;"))+"}}}";
        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Files=[new("schema.cs",source)]}});
        var db=service.Databases(user).Items.Single(item=>!item.IsSystem);var request=new CatalogRequest(db.Id,Kind:"View");var first=service.Objects(user,request);Assert.Equal(100,first.Items.Length);Assert.True(first.HasMore);
        var second=service.Objects(user,request with{VersionToken=first.VersionToken,Cursor=first.NextCursor});var third=service.Objects(user,request with{VersionToken=first.VersionToken,Cursor=second.NextCursor});Assert.Equal(100,second.Items.Length);Assert.Equal(5,third.Items.Length);Assert.False(third.HasMore);Assert.Equal(205,first.Items.Concat(second.Items).Concat(third.Items).Select(item=>item.Id).Distinct().Count());
        var functions=new CatalogRequest(db.Id,first.VersionToken,NameFilter:"Report");
        var head=service.Functions(user,functions);
        Assert.True(head.HasMore);Assert.Equal(100,head.Items.Length);
        var tail=service.Functions(user,functions with{Cursor=head.NextCursor});
        Assert.False(tail.HasMore);Assert.Single(tail.Items);
        Assert.Equal(101,head.Items.Concat(tail.Items).Select(item=>item.Target.ObjectId).Distinct().Count());
        service.SaveDraft(user,new(definition with{Source=definition.Source with{Revision="2"}},1,1));var published=service.ObjectSource(user,new(db.Id,ObjectId:"Rows"));Assert.Equal(source,published.Definition!.Definition.Source.Files[0].Text);
        Assert.Equal(first.VersionToken,service.Objects(user,request with{VersionToken=first.VersionToken}).VersionToken);
        NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="2"}},2,1);Assert.Equal("CatalogChanged",Assert.Throws<ManagementException>(()=>service.Objects(user,request with{VersionToken=first.VersionToken})).Code);
    }
}
