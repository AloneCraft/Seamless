namespace Seamless.Database.Gateway.Hosting;

/// <summary>接続が所有する SQL の論理取引。内側の COMMIT では保存先を確定しない。</summary>
public sealed partial class LogicalTransaction:IDisposable{
    internal LogicalTransaction(long ownerSessionId,Guid? id=null){this.OwnerSessionId=ownerSessionId;if(id is{} chosen){this.Id=chosen;}else{this.Id=Guid.NewGuid();}}
    public Guid Id{get;}
    public long OwnerSessionId{get;}
    public int Depth{get;internal set;}=1;
    public string? Name{get;internal set;}
    internal GatewayTransactionManager? Manager{get;set;}
    internal SessionContext? Session{get;set;}
    internal global::Seamless.Transactions.TransactionScope? Scope{get;set;}
    internal IDisposable? Completion{get;set;}
    internal bool Completing,Statement;
    internal Dictionary<int,GatewayParticipant> Participants{get;}=[];
    internal List<GatewayParticipant> RetiredParticipants{get;}=[];
    internal long NextVersion{get;set;}
    internal List<GatewaySavepoint> Savepoints{get;}=[];
    // 取り消しのときに、データベースの外にある状態(手続きの作業表)を戻す処理。預けた順に並ぶ。
    private readonly List<(object Owner,Action Restore)> restores=[];
    internal int RestoreCount=>this.restores.Count;
    internal void RestoreOnRollback(object owner,Action restore){
        // 最後の途中の場所より後に、同じ持ち主が預けていれば、古い方だけで足りる。
        for(var index=this.Savepoints.Count==0?0:this.Savepoints[^1].RestoreCount;index<this.restores.Count;index++){
            if(ReferenceEquals(this.restores[index].Owner,owner)){return;}
        }
        this.restores.Add((owner,restore));
    }
    internal void RestoreTo(int count){
        while(this.restores.Count>count){
            var restore=this.restores[^1].Restore;
            this.restores.RemoveAt(this.restores.Count-1);
            restore();
        }
    }
    // 途中の場所が無くなると、その前後で預けた分が1つの区間になる。
    internal void MergeRestores(){
        var start=this.Savepoints.Count==0?0:this.Savepoints[^1].RestoreCount;
        var owners=new HashSet<object>(ReferenceEqualityComparer.Instance);
        var kept=this.restores.Skip(start).Where(item=>owners.Add(item.Owner)).ToArray();
        this.restores.RemoveRange(start,this.restores.Count-start);
        this.restores.AddRange(kept);
    }
    internal void ForgetRestores()=>this.restores.Clear();
    internal Dictionary<GatewayTransactionManager.ValueKey,GatewayTransactionManager.ValueReservation> LegacyIdentityChanges{get;set;}=[];
    internal Dictionary<string,GatewayNativeQueryVersion> NativeChanges{get;}=new(StringComparer.Ordinal);
    internal List<GatewayNativeQueryVersion> NativeVersions{get;}=[];
    internal bool Doomed{get;set;}
    internal bool Closed{get;set;}
    internal global::Seamless.Execution.ResourceReservation? Memory{get;set;}
    internal bool IsRollbackOnly=>this.Doomed||this.Participants.Values.Concat(this.RetiredParticipants).Any(static participant=>participant.Transaction?.IsRollbackOnly==true);
    public void Dispose(){if(!this.Closed&&this.Manager is not null){this.Manager.Rollback(this.Session!);}}
}

internal sealed class GatewayParticipant(InProcessDatabaseAdapter adapter,IDisposable admissionLease){
    internal bool InitialWriteLock{get;init;}
    internal InProcessDatabaseAdapter Adapter{get;set;}=adapter;
    internal IDisposable AdmissionLease{get;}=admissionLease;
    internal IDisposable? WriteLease{get;set;}
    internal IGatewayDatabaseTransaction? Transaction{get;set;}
    internal IDisposable? SchemaLease{get;set;}
    internal long Version{get;init;}
    internal long Epoch{get;set;}
    internal DatabaseRegistration? Registration{get;set;}
    internal GatewayGenerationCandidate? Candidate{get;set;}
    internal GatewayPreparedGeneration? Prepared{get;set;}
    internal bool KeepPrepared{get;set;}
    internal bool Closed{get;set;}
    internal IDisposable? VersionedContext{get;set;}
    internal bool Written,GenerationChanged;
}
internal sealed record GatewaySavepoint(string Name,string PhysicalName,int[] Participants,int[] Writers,IReadOnlyDictionary<int,GatewayParticipant> Versions,IReadOnlyDictionary<string,GatewayNativeQueryVersion> NativeVersions,
    IReadOnlyDictionary<GatewayTransactionManager.ValueKey,GatewayTransactionManager.ValueReservation>? IdentityChanges=null){
    internal int RestoreCount{get;init;}
}
