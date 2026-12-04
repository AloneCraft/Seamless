namespace Seamless.Database;

internal sealed record DB校正位置(Guid WalId,long AppliedLsn,string PlacementHash){
    public string? PhysicalStorageFingerprint{get;init;}
    public string? StorageScopeFingerprint{get;init;}
}
