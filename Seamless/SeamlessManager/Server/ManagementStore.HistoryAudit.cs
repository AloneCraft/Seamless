namespace Seamless.Management.Server;

public sealed partial class ManagementStore{
    private void AppendHistoryAudit(HistoryEntry entry){
        var action=AuditAction.Other;if(entry.Action is "Applied" or "Rebuilt" or "UpdateAuditEnabled"){action=AuditAction.SchemaChange;}else if(entry.Action is "UserChanged" or "PasswordReset"){action=AuditAction.AccountChange;}else if(entry.Action.StartsWith("Validation",StringComparison.Ordinal)){action=AuditAction.Validation;}
        string? code=null;QueryAuditMetadata? metadata=null;if(entry.Action is "Applied" or "Rebuilt" or "UpdateAuditEnabled"){var version=this.Read<DefinitionVersion>("version",entry.DefinitionId+":"+entry.Version);code=version?.ArtifactHash;if(version is not null){metadata=this.Read<QueryAuditMetadata>("queryAudit",version.ArtifactHash);if(metadata is not null){QueryAuditMetadataBuilder.Validate(metadata,version.Definition.Source.Hash(),version.ArtifactHash);}}}
        var outcome=AuditOutcome.Succeeded;if(entry.Action=="ValidationFailed"){outcome=AuditOutcome.Failed;}
        this.AppendAuditInside(new(Key("audit-history",this.InstanceId.ToString("N")+":"+entry.Sequence),null,entry.At,entry.At,this.InstanceId,"legacy-history:"+Normalize(entry.User),entry.Database,entry.DefinitionId,action,outcome,null,code,null,entry.Action,entry.Action,metadata?.Namespace,metadata?.TypeName,metadata?.MethodName,metadata?.MethodSignature,metadata?.QueryTemplate,metadata?.ModuleId,metadata?.MetadataToken));
    }
}
