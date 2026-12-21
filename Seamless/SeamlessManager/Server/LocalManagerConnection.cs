using System.Diagnostics;
using System.Text.Json;

namespace Seamless.Management.Server;

/// <summary>ネイティブTCPの待受け場所に依存しない、同一OS所有者のブラウザー起動入口。</summary>
public sealed record LocalManagerConnection(Guid InstanceId,string PipeName,int Pid,DateTime CreationUtc){
    public string? ProcessIdentity{get;init;}
    public string? UnixPipePath{get;init;}
    public string GetPipeEndpoint()=>LocalServerConnection.ResolvePipeEndpoint(this.PipeName,this.UnixPipePath)!;
    public const string FileName="manager-connection.json";
    public static LocalManagerConnection? Read(string root){
        var path=Path.Combine(root,FileName);
        if(!File.Exists(path)){return null;}
        var connection=JsonSerializer.Deserialize<LocalManagerConnection>(File.ReadAllText(path),ManagementJson.Options)??throw new InvalidDataException("Managerの接続情報が空です。");
        if(connection.InstanceId==Guid.Empty||!LocalServerConnection.IsPipeName(connection.PipeName)){throw new InvalidDataException("ManagerのIPC接続情報が不正です。");}
        _=connection.GetPipeEndpoint();
        if(!LocalProcessIdentity.Matches(connection.Pid,connection.CreationUtc,connection.ProcessIdentity)){return null;}
        return connection;
    }
    public static LocalManagerConnection Publish(string root,Guid instanceId,string pipeName){
        string? unixPipePath=null;
        if(OperatingSystem.IsLinux()||OperatingSystem.IsMacOS()){unixPipePath=LocalServerConnection.PipeEndpointFor(pipeName);}
        return Publish(root,instanceId,pipeName,unixPipePath);
    }
    public static LocalManagerConnection Publish(string root,Guid instanceId,string pipeName,string? unixPipePath){
        using var process=Process.GetCurrentProcess();
        var createdUtc=process.StartTime.ToUniversalTime();
        var connection=new LocalManagerConnection(instanceId,pipeName,process.Id,createdUtc){ProcessIdentity=LocalProcessIdentity.Capture(process.Id,createdUtc),UnixPipePath=unixPipePath};
        _=connection.GetPipeEndpoint();
        var path=Path.Combine(root,FileName);
        StartupFile.Publish(path,JsonSerializer.Serialize(connection,ManagementJson.Options),overwrite:true);
        return connection;
    }
    public void Remove(string root){
        var path=Path.Combine(root,FileName);
        if(File.Exists(path)&&JsonSerializer.Deserialize<LocalManagerConnection>(File.ReadAllText(path),ManagementJson.Options)==this){File.Delete(path);}
    }
}

internal static class StartupFile{
    // 読み手はファイルの出現を起動完了とみなす。書き込みを閉じてから同じディレクトリ内で公開する。
    internal static void Publish(string path,string text,bool overwrite=false,CancellationToken cancellation=default){
        cancellation.ThrowIfCancellationRequested();
        var destination=Path.GetFullPath(path);
        var temporary=Path.Combine(Path.GetDirectoryName(destination)!,Path.GetRandomFileName());
        var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try{
            using(stream){stream.Write(System.Text.Encoding.UTF8.GetBytes(text));}
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary,destination,overwrite);
        }catch{
            File.Delete(temporary);
            throw;
        }
    }
}
