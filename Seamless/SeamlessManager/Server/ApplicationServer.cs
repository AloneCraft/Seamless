using Seamless.Database;
namespace Seamless.Management.Server;
/// <summary>利用者の Server が使う DB と、同じ PC の所有者だけが使える管理用の接続口をまとめて開く。</summary>
/// <remarks>
/// 開発ソリューションのビルド出力から起動すると、開発用 DB の行を今の定義へ移してから開く。
/// generations の中の Server は運用用 DB をそのまま開き、定義も行の形も変えない。
/// </remarks>
public sealed class ApplicationServer<T>:IAsyncDisposable where T:DatabaseContainer{
    private readonly ManagementStore store;
    private readonly ManagementService service;
    private readonly TaskCompletionSource stopRequested=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ManagementServer? pipe;
    private LocalManagerConnection? endpoint;
    public T Database{get;}
    /// <summary>DB の行と管理情報を置いているフォルダー。</summary>
    public string StoreDirectory=>this.store.Root;
    /// <summary>開発用 DB を開いているか。運用用 DB なら false。</summary>
    public bool IsDevelopment{get;}
    private ApplicationServer(ManagementStore store,ManagementService service,T database,bool development){
        this.store=store;
        this.service=service;
        this.Database=database;
        this.IsDevelopment=development;
    }
    public static async Task<ApplicationServer<T>> OpenAsync(CancellationToken cancellationToken=default){
        if(ApplicationCommand.Read() is{} command){
            Environment.Exit(await ApplicationRelease<T>.RunAsync(command,cancellationToken).ConfigureAwait(false));
        }
        if(ApplicationCommand.ProductionStore() is{} production){
            ApplicationCommand.RequireCurrentGeneration(production);
            return await OpenProductionAsync(production,true).ConfigureAwait(false);
        }
        var projects=DevelopmentProjects.Find(AppContext.BaseDirectory)
            ??throw new ManagementException("NotFound","SeamlessDB のソリューションが見つかりません。ソリューションの中のビルド出力から起動してください。");
        return await OpenDevelopmentAsync(projects,cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Ctrl+C、または IDE からの停止の要求を待つ。</summary>
    public async Task WaitForShutdownAsync(CancellationToken cancellationToken=default){
        ConsoleCancelEventHandler cancel=(_,e)=>{e.Cancel=true;this.stopRequested.TrySetResult();};
        Console.CancelKeyPress+=cancel;
        try{await this.stopRequested.Task.WaitAsync(cancellationToken).ConfigureAwait(false);}
        finally{Console.CancelKeyPress-=cancel;}
    }
    internal static Task<ApplicationServer<T>> OpenProductionAsync(string root,bool listen)=>OpenStoreAsync(root,false,listen,(service,_)=>
        Task.FromResult((T)service.OpenProductionDatabase(typeof(T))),default);
    internal static async Task<ApplicationServer<T>> OpenDevelopmentAsync(DevelopmentProjects projects,CancellationToken cancellationToken){
        var root=projects.DevelopmentStore;
        ManagedFiles.CheckLinks(root);
        if(ManagementStore.CanInitialize(root)){await ApplicationCommand.InitializeDevelopmentStoreAsync(projects,cancellationToken).ConfigureAwait(false);}
        return await OpenStoreAsync(root,true,true,async (service,token)=>
            (T)await service.OpenDevelopmentDatabaseAsync(projects,typeof(T),token).ConfigureAwait(false),cancellationToken).ConfigureAwait(false);
    }
    private static async Task<ApplicationServer<T>> OpenStoreAsync(string root,bool development,bool listen,Func<ManagementService,CancellationToken,Task<T>> open,CancellationToken cancellation){
        ManagedFiles.CheckLinks(root);
        ManagementStore? store=null;
        ManagementService? service=null;
        ApplicationServer<T>? result=null;
        try{
            store=development?new(root,await ManagementStore.WaitForExclusiveLockAsync(root,TimeSpan.FromSeconds(30),cancellation).ConfigureAwait(false)):new(root);
            service=new(store);
            var database=await open(service,cancellation).ConfigureAwait(false);
            result=new(store,service,database,development);
            service.Application=new(development,()=>result.stopRequested.TrySetResult());
            if(listen){result.Listen();}
            return result;
        }catch{
            if(result is not null){await result.DisposeAsync().ConfigureAwait(false);}
            else{
                service?.Dispose();
                store?.Dispose();
            }
            throw;
        }
    }
    internal Dictionary<string,long> ReadRowCounts()=>this.service.ReadRowCounts();
    private void Listen(){
        this.pipe=ManagementServer.ForLocalOwner(this.service);
        this.pipe.Start();
        this.endpoint=LocalManagerConnection.Publish(this.store.Root,this.store.InstanceId,this.pipe.PipeName!);
    }
    public async ValueTask DisposeAsync(){
        this.endpoint?.Remove(this.store.Root);
        this.endpoint=null;
        if(this.pipe is not null){await this.pipe.DisposeAsync().ConfigureAwait(false);}
        this.pipe=null;
        this.service.Dispose();
        this.store.Dispose();
    }
}
