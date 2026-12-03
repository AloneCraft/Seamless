namespace Seamless.Database;

internal readonly record struct GatewayDatabaseOwner(Guid AuthorityId,string SubjectId);

public abstract partial class DatabaseContainer{
    internal StoredTable<int,GatewayDatabaseOwner>? GatewayOwner{get;private set;}

    internal void RegisterGatewayOwner(){
        if(this.Options.GatewayProfile is null||this.sharedReady){
            throw new InvalidOperationException("Register Gateway system tables before opening the saved generation.");
        }
        this.GatewayOwner=this.GetTable<int,GatewayDatabaseOwner>(static _=>1,"$database_owner");
    }
}
