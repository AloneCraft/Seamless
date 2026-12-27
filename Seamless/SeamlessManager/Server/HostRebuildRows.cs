using System.Globalization;
using Seamless.Database.Transfer;
namespace Seamless.Management.Server;
// 停止中の旧ホストと現ホストの間で、版をまたぐ書き出しの形（RowTransfer）で行を受け渡す。
// 現ホストは新世代に取り込み、再オープン後に全部の行と件数を、もう一度旧ホストから読んで照合する。
internal static class HostRebuildRows{
    internal const string ExportCommand="export-database-for-host-rebuild";
    /// <summary>旧ホストを起動して読む。途中で切れたら、起動し直して同じ表から続ける。</summary>
    internal static RowTransfer Open(string executable,string root,string receipt,string id,long version,string artifact,TimeSpan idleLimit,CancellationToken cancellation)=>
        new(new RowPipe(()=>SourceHost.Connect(executable,Arguments(ExportCommand,root,id,version,artifact),idleLimit,cancellation)),receipt);
    /// <summary>旧ホストに渡す引数。検証と書き出しで同じ対象を指す。</summary>
    internal static string[] Arguments(string command,string root,string id,long version,string artifact)=>
        [command,"--root",root,"--database-id",id,"--version",version.ToString(CultureInfo.InvariantCulture),"--artifact",artifact];
    internal static void Export(DatabaseInstance instance,string directory,string receipt){
        SourceWorkspace.CheckLinks(directory);
        try{
            RowTransfer.Export(instance.Database,directory,receipt);
        }catch(NotSupportedException error){
            throw new ManagementException("Unsupported",error.Message);
        }
    }
    /// <summary>標準入力で頼まれた表を、標準出力へ返す。終わりを頼まれるまで続ける。</summary>
    internal static void Serve(DatabaseInstance instance,string receipt,Stream requests,Stream output){
        try{
            RowPipe.Serve(instance.Database,receipt,requests,output);
        }catch(NotSupportedException error){
            throw new ManagementException("Unsupported",error.Message);
        }
    }
}
