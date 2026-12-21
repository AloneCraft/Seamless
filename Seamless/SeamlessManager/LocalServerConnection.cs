using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Seamless.Management;

/// <summary>明示された同一マシンの管理領域だけを読む。秘密情報は含めない。</summary>
public sealed record LocalServerConnection(Guid InstanceId,string Host,int Port,int Pid,DateTime CreationUtc,string CertificateSha256,string? PipeName=null){
    public string? LoopbackAddress{get;init;}
    public string? ProcessIdentity{get;init;}
    public string? UnixPipePath{get;init;}
    private const string PipeNamePrefix="seamless-management-";
    private static int pipeSequence;
    /// <summary>起動ごとに新しいIPCの名前を作る。プロセス番号と、同じプロセス内の通し番号でできている。</summary>
    /// <remarks>インスタンスIDからは作らない。管理領域を写すとIDも同じになり、運用と写しが同じ名前で待ち受けて、つなぐ先を取り違えるため。
    /// つなぐ側は、名前を作らずに接続情報ファイルやサーバー情報から受け取る。</remarks>
    public static string NewPipeName()=>PipeNamePrefix+Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)+"-"+Interlocked.Increment(ref pipeSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>接続情報ファイルから読んだ名前が、このサーバーの作る形かを確かめる。</summary>
    public static bool IsPipeName(string? name)=>name is not null&&name.Length<=PipeNamePrefix.Length+24&&name.StartsWith(PipeNamePrefix,StringComparison.Ordinal)&&
        name.AsSpan(PipeNamePrefix.Length) is{Length:>0} rest&&!rest.ContainsAnyExcept("0123456789-");
    public const string FileName="local-connection.json";
    public const string CertificateFileName="local-server.cer";
    public static LocalServerConnection? Read(string root){
        var path=Path.Combine(root,FileName);if(!File.Exists(path)){return null;}
        var info=JsonSerializer.Deserialize<LocalServerConnection>(File.ReadAllText(path),ManagementJson.Options)??throw new InvalidDataException("ローカル接続情報が空です。");
        if(info.PipeName is not null&&!IsPipeName(info.PipeName)){throw new InvalidDataException("IPC接続情報が不正です。");}
        _=info.GetPipeEndpoint();
        _=info.GetLoopbackAddress();
        if(info.InstanceId==Guid.Empty||info.Port is <1 or >65535||info.Host!="localhost"&&(!System.Net.IPAddress.TryParse(info.Host,out var address)||!System.Net.IPAddress.IsLoopback(address))){throw new InvalidDataException("ローカル接続情報が不正です。");}
        if(!LocalProcessIdentity.Matches(info.Pid,info.CreationUtc,info.ProcessIdentity)){return null;}
        var bytes=File.ReadAllBytes(Path.Combine(root,CertificateFileName));if(Convert.ToHexString(SHA256.HashData(bytes))!=info.CertificateSha256){throw new InvalidDataException("ローカル接続情報と公開証明書が一致しません。");}
        return info;
    }
    public string? GetPipeEndpoint()=>ResolvePipeEndpoint(this.PipeName,this.UnixPipePath);
    public static string PipeEndpointFor(string pipeName){
        if(OperatingSystem.IsLinux()||OperatingSystem.IsMacOS()){return Path.GetFullPath(Path.Combine(Path.GetTempPath(),"CoreFxPipe_"+pipeName));}
        return pipeName;
    }
    public static string? ResolvePipeEndpoint(string? pipeName,string? unixPipePath){
        if(unixPipePath is not null){
            if(pipeName is null||!unixPipePath.StartsWith("/",StringComparison.Ordinal)||unixPipePath.Contains('\0')
                ||Path.GetFileName(unixPipePath)!="CoreFxPipe_"+pipeName||unixPipePath.Split('/').Any(static part=>part is "." or "..")){
                throw new InvalidDataException("Unix IPCの接続先が不正です。");
            }
            if(OperatingSystem.IsLinux()||OperatingSystem.IsMacOS()){return unixPipePath;}
        }
        return pipeName;
    }
    internal IPAddress? GetLoopbackAddress(){
        if(this.LoopbackAddress is null){return null;}
        if(!IPAddress.TryParse(this.LoopbackAddress,out var address)||!IPAddress.IsLoopback(address)){
            throw new InvalidDataException("ローカル待受けアドレスが不正です。");
        }
        return address;
    }
    public static LocalServerConnection Publish(string root,Guid instanceId,int port,X509Certificate2 certificate,string? pipeName=null)=>Publish(root,instanceId,port,certificate,pipeName,null);
    public static LocalServerConnection Publish(string root,Guid instanceId,int port,X509Certificate2 certificate,string? pipeName,IPAddress? loopbackAddress){
        string? unixPipePath=null;
        if((OperatingSystem.IsLinux()||OperatingSystem.IsMacOS())&&pipeName is not null){unixPipePath=PipeEndpointFor(pipeName);}
        return Publish(root,instanceId,port,certificate,pipeName,loopbackAddress,unixPipePath);
    }
    public static LocalServerConnection Publish(string root,Guid instanceId,int port,X509Certificate2 certificate,string? pipeName,IPAddress? loopbackAddress,string? unixPipePath){
        var bytes=certificate.Export(X509ContentType.Cert);using var process=Process.GetCurrentProcess();
        var createdUtc=process.StartTime.ToUniversalTime();
        var info=new LocalServerConnection(instanceId,"localhost",port,process.Id,createdUtc,Convert.ToHexString(SHA256.HashData(bytes)),pipeName){LoopbackAddress=loopbackAddress?.ToString(),ProcessIdentity=LocalProcessIdentity.Capture(process.Id,createdUtc),UnixPipePath=unixPipePath};
        _=info.GetPipeEndpoint();
        _=info.GetLoopbackAddress();
        File.WriteAllBytes(Path.Combine(root,CertificateFileName),bytes);
        var temporary=Path.Combine(root,FileName+"."+Guid.NewGuid().ToString("N"));
        try{File.WriteAllText(temporary,JsonSerializer.Serialize(info,ManagementJson.Options));File.Move(temporary,Path.Combine(root,FileName),overwrite:true);}finally{if(File.Exists(temporary)){File.Delete(temporary);}}
        return info;
    }
    public void Remove(string root){
        var path=Path.Combine(root,FileName);if(!File.Exists(path)){return;}
        var current=JsonSerializer.Deserialize<LocalServerConnection>(File.ReadAllText(path),ManagementJson.Options);
        if(current==this){File.Delete(path);}
    }
}
