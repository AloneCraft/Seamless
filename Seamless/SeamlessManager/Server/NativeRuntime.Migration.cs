namespace Seamless.Management.Server;
internal sealed partial class NativeRuntime{
    /// <summary>DB を1つずつ開いて変更記録を当て、監査記録を監査ログへ転記してから、正しく閉じる。</summary>
    internal void Settle(CancellationToken cancellation){
        foreach(var version in this.PresentDatabases()){
            cancellation.ThrowIfCancellationRequested();
            _=this.Open(version);
            this.DrainOrigins([..this.store.PlacementRecords<AuditOrigin>("auditOrigin").Where(origin=>!origin.Drained&&origin.DefinitionId==version.Definition.Id)],cancellation);
            this.Close(version);
        }
        // 消した DB や、フォルダーのない DB の残り
        this.DrainOrigins([..this.store.PlacementRecords<AuditOrigin>("auditOrigin").Where(static origin=>!origin.Drained&&origin.RecoveredSession is null)],cancellation);
    }
    /// <summary>公開中の DB が全部開けることを確かめる。</summary>
    internal void CheckDatabases(CancellationToken cancellation){
        foreach(var version in this.PresentDatabases()){
            cancellation.ThrowIfCancellationRequested();
            _=this.Open(version);
            this.Close(version);
        }
    }
    private DefinitionVersion[] PresentDatabases()=>[..
        this.store.PlacementRecords<DefinitionVersion>("active").Where(item=>item.Definition.Kind==DefinitionKind.Database&&this.store.IsPresentDatabase(item))];
    private void Close(DefinitionVersion version){
        if(this.databases.TryRemove(version.Definition.Id,out var opened)){
            opened.Dispose();
        }else{
        }
    }
}
