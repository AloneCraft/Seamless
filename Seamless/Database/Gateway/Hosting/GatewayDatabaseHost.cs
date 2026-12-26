using Seamless.Database.Rdbms;
using Seamless.Execution;
using Seamless.Transactions;

namespace Seamless.Database.Gateway.Hosting;

/// <summary>新規の Gateway 保存プロファイル。全世代を復旧してから接続用 registry を返す。</summary>
public sealed class GatewayDatabaseHost:IDisposable{
    private GatewayDatabaseHost(GatewayTransactionManager transactions,DatabaseRegistry databases,GatewayGenerationStore generations){this.Transactions=transactions;this.Databases=databases;this.Generations=generations;}
    public GatewayTransactionManager Transactions{get;}
    public DatabaseRegistry Databases{get;}
    public GatewayGenerationStore Generations{get;}
    public static Task<GatewayDatabaseHost> OpenAsync(string directory,GeneratedAssemblyBuilder builder,DatabaseContainerOptions databaseOptions,IReadOnlyList<DatabaseCatalog>? initialCatalogs=null,WalOptions? walOptions=null,ResourceBudget? budget=null,Action<GatewayCommitPhase,int>? failureInjection=null,CancellationToken cancellationToken=default,Func<DatabaseCatalog,GeneratedDatabase,IDatabaseImportSource>? initialDataSource=null)
        =>OpenCoreAsync(directory,builder,databaseOptions,initialCatalogs,walOptions,budget,failureInjection,cancellationToken,initialDataSource,null);
    /// <summary>公開済みの一つのDBの確定データと対応するDLLを、独立したGatewayの新規保存領域へ保存する。</summary>
    public Task<GatewayDatabaseHost> CopyDatabaseAsync(string database,string destination,GeneratedAssemblyBuilder builder,DatabaseContainerOptions databaseOptions,CancellationToken cancellationToken=default){
        cancellationToken.ThrowIfCancellationRequested();
        if(!Path.IsPathFullyQualified(destination)){throw new ArgumentException("Gateway storage requires an absolute directory.",nameof(destination));}
        if(Path.Exists(destination)){throw new IOException("The destination Gateway directory already exists.");}
        var publication=this.Transactions.PublishedCatalog().SingleOrDefault(item=>item.Name.Equals(database,StringComparison.OrdinalIgnoreCase))
            ??throw new KeyNotFoundException("Published database not found: "+database);
        return OpenCoreAsync(destination,builder,databaseOptions,[publication.Schema.Definition],null,null,null,cancellationToken,null,new(this.Transactions,publication));
    }
    private static async Task<GatewayDatabaseHost> OpenCoreAsync(string directory,GeneratedAssemblyBuilder builder,DatabaseContainerOptions databaseOptions,IReadOnlyList<DatabaseCatalog>? initialCatalogs,WalOptions? walOptions,ResourceBudget? budget,Action<GatewayCommitPhase,int>? failureInjection,CancellationToken cancellationToken,Func<DatabaseCatalog,GeneratedDatabase,IDatabaseImportSource>? initialDataSource,GatewayTransactionManager.CopySource? copy){
        if(!Path.IsPathFullyQualified(directory)){throw new ArgumentException("Gateway storage requires an absolute directory.",nameof(directory));}
        // 共通の取引の記録を開くと、ファイルが増える。その前に、全部の世代が開いてよい版かを確かめる
        global::Seamless.Execution.Store.CheckSavedUnder(directory);
        budget??=new(Math.Max(256L<<20,databaseOptions.ManagedMemoryLimitBytes),Math.Max(16L<<30,databaseOptions.TemporaryStorageLimitBytes));
        var transactions=new GatewayTransactionManager(Path.Combine(directory,"transactions"),walOptions,budget,failureInjection,databaseOptions);
        try{
            if(copy is not null&&!transactions.NeedsBootstrap){throw new IOException("The destination Gateway already contains databases.");}
            Func<GatewayDatabaseProfile,GatewayVersionedBinding>? binding=null;if(transactions.IsVersioned){binding=transactions.CreateVersionedBinding;}
            var generations=new GatewayGenerationStore(Path.Combine(directory,"generations"),builder,databaseOptions with{ParentBudget=budget},budget,binding,Path.Combine(directory,"generate"));
            var registry=new DatabaseRegistry(transactions:transactions);transactions.ConfigureGenerations(generations,registry);transactions.ConfigureNativeQueries(new(Path.Combine(directory,"native"),builder,budget));
            if(transactions.NeedsBootstrap){await transactions.BootstrapAsync(initialCatalogs??throw new InvalidOperationException("A new Gateway requires initial database catalogs."),cancellationToken,initialDataSource,copy).ConfigureAwait(false);}
            transactions.Recover();transactions.CompleteStartupCollection();return new(transactions,registry,generations);
        }
        catch{transactions.Dispose();throw;}
    }
    public void Dispose()=>this.Transactions.Dispose();
}
