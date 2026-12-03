namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    /// <summary>接続先ホストの構成を計測し、管理DBに確定する。</summary>
    public async Task<PhysicalHostReading> ReadPhysicalHostAsync(UserAccount user,CancellationToken cancellation){
        this.AuthorizeQueryTrace(user);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellation,this.resourceReadStopping.Token);
        var token=lifetime.Token;
        var reading=await this.store.ObservePhysicalHostAsync(diagnostics=>this.PlacedDatabases(this.CurrentActor(user))
            .SelectMany(database=>{
                var locations=this.PhysicalLocations(database,diagnostics,token).ToArray();
                var shared=locations.FirstOrDefault(location=>location.Role=="store-v2");
                return locations.Select(location=>(database.Database,Location:location,Dedicated:location.Role.StartsWith("Table:",StringComparison.Ordinal)&&location.ResolvedPath!=shared?.ResolvedPath));
            })
            .Where(item=>item.Location.Status=="Available"&&item.Location.ResolvedPath is not null)
            .Select(item=>(new PhysicalStoreLocation(item.Location.DatabaseId,item.Database,item.Location.Role,item.Location.ResolvedPath!,null){
                Dedicated=item.Dedicated,PublishedVersion=item.Location.PublishedVersion
            },item.Location.LogicalPath))
            .ToArray(),()=>this.AuthorizeQueryTrace(user),token).ConfigureAwait(false);
        return reading with{StoreMoveSupported=true,StorePlacementComparisonSupported=true};
    }

    internal bool SavePhysicalPlacementMeasurements(UserAccount user,PhysicalPlacementMeasurements measurements,CancellationToken cancellation){
        lock(this.store.Gate){
            cancellation.ThrowIfCancellationRequested();
            this.AuthorizeQueryTrace(user);
            this.store.SavePhysicalMeasurements(measurements);
            return true;
        }
    }

    private IEnumerable<LocationRow> PhysicalLocations(DefinitionVersion database,List<string> diagnostics,CancellationToken token){
        token.ThrowIfCancellationRequested();
        var locations=this.Locations(database).ToArray();
        var shared=locations.FirstOrDefault(location=>location.Role=="store-v2"&&location.Status=="Available");
        if(shared is null){return locations;}
        try{
            // 公開定義の表一覧は Manager の関係図と同じ解析から得る。
            // 実行用 DLL をロードせず、確認済みの保存先と照合できる。
            var tables=DatabaseDesigner.Tables(database.Definition).Select(table=>"Table:"+table).ToArray();
            var existing=locations.Select(location=>location.Role).ToHashSet(StringComparer.Ordinal);
            return [..locations,..tables.Where(table=>!existing.Contains(table)).Select(table=>shared with{Role=table})];
        }catch(ManagementException error){
            diagnostics.Add(database.Database+" のテーブル別配置を取得できませんでした。"+error.Message);
            return locations;
        }
    }
}
