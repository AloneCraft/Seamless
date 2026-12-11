namespace Seamless.Management.Server;

public sealed partial class ConcurrentManagementOperations:IManagementExportOperations{
    Task<DatabaseExportPreview> IManagementExportOperations.PreviewExportAsync(DatabaseExportRequest request,CancellationToken cancellationToken)=>
        this.InvokeTaskAsync(()=>this.Transfer.PreviewExportAsync(this.service,this.owner,request,cancellationToken),cancellationToken);

    Task<DatabaseExportResult> IManagementExportOperations.ExportAsync(DatabaseExportRequest request,string previewToken,bool confirmOmissions,CancellationToken cancellationToken)=>
        this.InvokeTaskAsync(()=>this.Transfer.ExportAsync(this.service,this.owner,request,previewToken,confirmOmissions,cancellationToken),cancellationToken);
}

public sealed partial class InProcessManagementHost:IManagementExportOperations{
    private readonly ExternalTransferService exportTransfer=new(null,null,new WindowsCredentialStore());

    Task<DatabaseExportPreview> IManagementExportOperations.PreviewExportAsync(DatabaseExportRequest request,CancellationToken cancellationToken)=>
        this.InvokeAsync((service,user)=>this.exportTransfer.PreviewExportAsync(service,user,request,cancellationToken).GetAwaiter().GetResult(),cancellationToken).AsTask();

    Task<DatabaseExportResult> IManagementExportOperations.ExportAsync(DatabaseExportRequest request,string previewToken,bool confirmOmissions,CancellationToken cancellationToken)=>
        this.InvokeAsync((service,user)=>this.exportTransfer.ExportAsync(service,user,request,previewToken,confirmOmissions,cancellationToken).GetAwaiter().GetResult(),cancellationToken).AsTask();
}

public sealed partial class BrowserManagementOperations:IManagementExportOperations{
    private IManagementExportOperations Exports=>this.operations as IManagementExportOperations??
        throw new ManagementException("Unsupported","この接続はDBのエクスポートに対応していません。");

    Task<DatabaseExportPreview> IManagementExportOperations.PreviewExportAsync(DatabaseExportRequest request,CancellationToken cancellationToken)=>
        this.InvokeAsync(()=>this.Exports.PreviewExportAsync(request,cancellationToken));

    Task<DatabaseExportResult> IManagementExportOperations.ExportAsync(DatabaseExportRequest request,string previewToken,bool confirmOmissions,CancellationToken cancellationToken)=>
        this.InvokeAsync(()=>this.Exports.ExportAsync(request,previewToken,confirmOmissions,cancellationToken));
}
