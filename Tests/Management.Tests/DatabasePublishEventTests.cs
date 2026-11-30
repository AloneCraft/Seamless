using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>公開時の処理(IDatabasePublishEvent)を、Manager の公開の流れを通して確かめる。</summary>
public sealed class DatabasePublishEventTests{
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??throw new InvalidOperationException("テスト領域が必要です。"),Guid.NewGuid().ToString("N"));

    // 公開のたびに、移行元の版の番号+1 を主キーにした行を1件足す。fail が真なら、2版目からの公開で失敗する。
    private static Definition Database(string revision,bool fail=false)=>new("db","Native",DefinitionKind.Database,"Model.Db","",new(revision,[new("schema.cs","""
        using Seamless.Database;
        namespace Model{
        internal static partial class DatabaseGenerator;
        public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options),IDatabasePublishEvent{
            public Table<Keys.Row,Tables.Row> Rows=>this.Table<Keys.Row,Tables.Row>(row=>new(row.Id));
            public void Published(DatabasePublishContext context){
                if(FAIL&&context.PreviousVersion==2){throw new System.InvalidOperationException("初期化に失敗");}
                this.Rows.Insert(new Tables.Row(new(checked((int)context.PreviousVersion+1)),context.IsFirstPublication?100:200));
            }
        }
        namespace Tables{public partial struct Row{[Key] public partial int Id{get;}public partial int Value{get;}}}
        }
        // revision REVISION
        """.Replace("FAIL",fail?"true":"false",StringComparison.Ordinal).Replace("REVISION",revision,StringComparison.Ordinal))],[]));

    private static Definition Sum()=>new("sum","Native",DefinitionKind.Query,"Model.Query","Run",new("1",[new("query.cs",
        "using System.Linq;using Seamless.Management.Server;namespace Model;public static class Query{public static int Run(ManagementExecutionContext context){return context.GetDatabase<Db>().Rows.Sum(row=>row.Value);}}")],[]));

    private static (OperationInfo Result,long Revision) Apply(Seamless.Management.Server.ManagementService service,UserAccount user,Definition definition,long revision,long version){
        var draft=service.SaveDraft(user,new(definition,revision,version));
        var preview=service.Preview(user,new(definition.Id,draft.Revision));
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        return(service.Apply(user,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid())),draft.Revision);
    }

    private static int ReadSum(Seamless.Management.Server.ManagementService service,UserAccount user)=>
        Assert.Single(service.Execute(user,new("sum",null,JsonSerializer.SerializeToElement(new{})),CancellationToken.None)).Value.GetInt32();

    [Fact]public void RunsOncePerPublicationAndAFailureKeepsThePreviousVersion(){
        var root=Root();
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            var (first,revision)=Apply(service,user,Database("1"),0,0);
            Assert.Equal(OperationState.Succeeded,first.State);
            NativeWorkflow.Publish(service,user,Sum());
            Assert.Equal(100,ReadSum(service,user));

            // 2版目: 古い版の行が移行され、そのうえで1回だけ呼ばれる。
            var (second,secondRevision)=Apply(service,user,Database("2"),revision,1);
            Assert.Equal(OperationState.Succeeded,second.State);
            Assert.Equal(2,service.GetDefinition(user,"db").Version);
            Assert.Equal(300,ReadSum(service,user));

            // 3版目の公開時の処理が失敗すると、公開は失敗し、2版目のデータと版がそのまま残る。
            var (failed,failedRevision)=Apply(service,user,Database("3",fail:true),secondRevision,2);
            Assert.Equal(OperationState.Failed,failed.State);
            Assert.Contains("初期化に失敗",failed.Error,StringComparison.Ordinal);
            Assert.Equal(2,service.GetDefinition(user,"db").Version);
            Assert.Equal(300,ReadSum(service,user));

            // 直した版は、失敗の後でもそのまま公開できる。
            var (fixedResult,_)=Apply(service,user,Database("4"),failedRevision,2);
            Assert.Equal(OperationState.Succeeded,fixedResult.State);
            Assert.Equal(3,service.GetDefinition(user,"db").Version);
            Assert.Equal(500,ReadSum(service,user));
        }
        // 再起動では呼ばれず、公開時に書いた行は残る。
        using(var store=new ManagementStore(root))using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            Assert.Equal(500,ReadSum(service,user));
        }
    }
}
