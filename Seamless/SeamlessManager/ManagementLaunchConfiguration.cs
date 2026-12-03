using System.Text.Json;

namespace Seamless.Management;

/// <summary>ローカル起動用の公開設定。パスワード・秘密鍵の内容は保存しない。</summary>
public sealed record ManagementLaunchConfiguration(string Root,string Certificate,string Address="127.0.0.1",int Port=14336,string? LocalUser=null){
    public const string FileName="seamless-management.local.json";
    /// <summary>運用・開発など、このサーバーの置き場所を見分ける名前。Manager の画面に出す。管理領域を写しても一緒には写らない。</summary>
    public string? EnvironmentName{get;init;}
    public const int MaximumEnvironmentNameLength=32;
    public long? MaximumBufferedRequestBytes{get;init;}
    public long? MaximumPendingWriteBytes{get;init;}
    public TimeSpan? ResponseWriteTimeout{get;init;}
    public static string WorkspacePath(){
        foreach(var start in new[]{Environment.CurrentDirectory,AppContext.BaseDirectory}){
            for(var directory=new DirectoryInfo(start);directory is not null;directory=directory.Parent){
                if(File.Exists(Path.Combine(directory.FullName,"Seamless.slnx"))||File.Exists(Path.Combine(directory.FullName,"Seamless.Management.slnx"))){return Path.Combine(directory.FullName,FileName);}
            }
        }
        throw new ManagementException("Configuration","ワークスペースを特定できません。--config <設定ファイル>を指定してください。");
    }
    public static ManagementLaunchConfiguration Read(string path){
        path=Path.GetFullPath(path);if(!File.Exists(path)){throw new ManagementException("SetupRequired","ローカルサーバーが未設定です。管理ツールでローカルサーバーの初期設定を行ってください。設定ファイル: "+path);}
        var config=JsonSerializer.Deserialize<ManagementLaunchConfiguration>(File.ReadAllText(path),ManagementJson.Options)??throw new ManagementException("Configuration","起動設定が空です。");
        if(string.IsNullOrWhiteSpace(config.Root)||string.IsNullOrWhiteSpace(config.Certificate)||!System.Net.IPAddress.TryParse(config.Address,out _)||config.Port is <0 or >65535){throw new ManagementException("Configuration","起動設定の管理領域・証明書・アドレス・ポートを確認してください。");}
        if(config.MaximumBufferedRequestBytes is<=0){throw new ManagementException("Configuration","管理RPCの受信予算には正のバイト数を指定してください。");}
        if(config.MaximumPendingWriteBytes is<=0){throw new ManagementException("Configuration","管理RPCの送信予算には正のバイト数を指定してください。");}
        if(config.ResponseWriteTimeout is{} timeout&&(timeout<=TimeSpan.Zero||timeout.TotalMilliseconds>uint.MaxValue-1)){throw new ManagementException("Configuration","管理RPCの応答送信期限が設定範囲外です。");}
        var directory=Path.GetDirectoryName(path)!;return config with{EnvironmentName=NormalizeEnvironmentName(config.EnvironmentName),Root=Path.GetFullPath(config.Root,directory),Certificate=Path.GetFullPath(config.Certificate,directory)};
    }
    /// <summary>前後の空白を除き、空なら null を返す。長すぎる名前と制御文字は取り違えの元なので受け付けない。</summary>
    public static string? NormalizeEnvironmentName(string? name){
        if(string.IsNullOrWhiteSpace(name)){return null;}
        name=name.Trim();
        if(name.Length>MaximumEnvironmentNameLength||name.Any(char.IsControl)){throw new ManagementException("Configuration","環境名は制御文字を含まない"+MaximumEnvironmentNameLength+"文字以内で指定してください。");}
        return name;
    }
}
