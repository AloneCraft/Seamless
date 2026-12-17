namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    /// <summary>接続先ホストの構成を計測し、管理DBに確定する。</summary>
    public async Task<PhysicalHostReading> ReadPhysicalHostAsync(UserAccount user,CancellationToken cancellation){
        this.AuthorizeQueryTrace(user);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellation,this.resourceReadStopping.Token);
        var token=lifetime.Token;
        var reading=await this.store.ObservePhysicalHostAsync(diagnostics=>this.PreparePhysicalLocations(user,diagnostics,token),
            ()=>this.AuthorizeQueryTrace(user),token).ConfigureAwait(false);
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

    private Func<(PhysicalStoreLocation Location,string LogicalPath)[]> PreparePhysicalLocations(UserAccount user,List<string> diagnostics,CancellationToken token){
        DefinitionVersion[] databases;
        string catalog;
        lock(this.store.Gate){
            this.AuthorizeQueryTrace(user);
            catalog=this.CatalogToken("");
            databases=this.PlacedDatabases(this.CurrentActor(user)).ToArray();
        }
        // 初回の Roslyn 解析中も DB ツリーの一覧照合を受け付ける。保存先は解析後に現行の版で読み取る。
        var tables=new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var database in databases){
            token.ThrowIfCancellationRequested();
            try{tables.Add(database.Definition.Id,DatabaseDesigner.Tables(database.Definition));}
            catch(ManagementException error){diagnostics.Add(database.Database+" のテーブル別配置を取得できませんでした。"+error.Message);}
        }
        return ()=>{
            _=this.CatalogToken(catalog);
            var result=new List<(PhysicalStoreLocation,string)>();
            foreach(var database in databases){
                token.ThrowIfCancellationRequested();
                var locations=this.Locations(database).ToArray();
                var shared=locations.FirstOrDefault(location=>location.Role=="store-v2"&&location.Status=="Available");
                foreach(var location in locations){
                    if(location.Status=="Available"&&location.ResolvedPath is not null){Add(location);}
                }
                if(shared is null||!tables.TryGetValue(database.Definition.Id,out var names)){continue;}
                var existing=locations.Select(location=>location.Role).ToHashSet(StringComparer.Ordinal);
                foreach(var name in names){
                    var role="Table:"+name;
                    if(!existing.Contains(role)){Add(shared with{Role=role});}
                }
                void Add(LocationRow location){
                    result.Add((new PhysicalStoreLocation(location.DatabaseId,database.Database,location.Role,location.ResolvedPath!,null){
                        Dedicated=location.Role.StartsWith("Table:",StringComparison.Ordinal)&&location.ResolvedPath!=shared?.ResolvedPath,
                        PublishedVersion=location.PublishedVersion
                    },location.LogicalPath));
                }
            }
            return result.ToArray();
        };
    }
}
