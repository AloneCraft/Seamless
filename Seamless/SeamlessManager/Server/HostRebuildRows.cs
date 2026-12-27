using Seamless.Database.Transfer;
namespace Seamless.Management.Server;
// 停止中の旧ホストと現ホストの間で、版をまたぐ書き出しの形（RowTransfer）で行を受け渡す。
// 現ホストは新世代に取り込み、再オープン後に全キーの値と件数を照合する。
internal sealed class HostRebuildRows:IDisposable{
    private readonly RowTransfer rows;
    internal HostRebuildRows(string directory,string receipt){
        SourceWorkspace.CheckLinks(directory);
        if(Directory.Exists(directory)){
            foreach(var path in Directory.EnumerateFileSystemEntries(directory)){
                SourceWorkspace.CheckLinks(path);
            }
        }else{
        }
        this.rows=new(directory,receipt);
    }
    internal static void Export(DatabaseInstance instance,string directory,string receipt){
        SourceWorkspace.CheckLinks(directory);
        try{
            RowTransfer.Export(instance.Database,directory,receipt);
        }catch(NotSupportedException error){
            throw new ManagementException("Unsupported",error.Message);
        }
    }
    internal void Import(DatabaseInstance instance,CancellationToken cancellation)=>this.rows.Import(instance.Database,cancellation);
    internal void Verify(DatabaseInstance instance,CancellationToken cancellation)=>this.rows.Verify(instance.Database,cancellation);
    public void Dispose()=>this.rows.Dispose();
}
