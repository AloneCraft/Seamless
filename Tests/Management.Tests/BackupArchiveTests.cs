using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.TestKit;

namespace Management.Tests;

public sealed class BackupArchiveTests{
    [Theory]
    [InlineData("cancel")]
    [InlineData("copy")]
    [InlineData("null-db")]
    [InlineData("empty-part")]
    [InlineData("trailing")]
    [InlineData("backslash")]
    [InlineData("colon")]
    [InlineData("null-file")]
    [InlineData("tampered")]
    [InlineData("dot-part")]
    [InlineData("space")]
    [InlineData("duplicate")]
    [InlineData("bad-hash")]
    public void VerifyBeforeCreatingRestoreDirectory(string scenario){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var source=Path.Combine(root,"source");
        var copy=Path.Combine(root,"copy");
        Directory.CreateDirectory(Path.Combine(source,"表"));
        File.WriteAllText(Path.Combine(source,"表","row.dat"),"data");
        using var key=ECDsa.Create();
        var now=DateTimeOffset.UtcNow;
        var version=new DefinitionVersion(NativeWorkflow.Database(),1,"owner",now,new string('A',64));
        var manifest=DatabaseBackupArchive.Seal(source,Guid.NewGuid(),version,0,now,key,default);
        var file=Assert.Single(manifest.Files);
        if(scenario=="copy"){
            DatabaseBackupArchive.Verify(source,key,copy,default,copyEnvelope:true);
            var verified=DatabaseBackupArchive.Verify(copy,key,null,default);
            Assert.Equal(file,Assert.Single(verified.Files));
            Assert.Equal("data",File.ReadAllText(Path.Combine(copy,"表","row.dat")));
            return;
        }
        if(scenario=="cancel"){
            Assert.Throws<OperationCanceledException>(()=>DatabaseBackupArchive.Verify(source,key,copy,new CancellationToken(true)));
        }else{
            manifest=scenario switch{
                "null-db"=>manifest with{Database=null!},
                "duplicate"=>manifest with{Files=[file,file with{Path="表/ROW.dat"}]},
                "bad-hash"=>manifest with{Files=[file with{Sha256=new string('z',64)}]},
                "empty-part"=>manifest with{Files=[file with{Path="表//row.dat"}]},
                "trailing"=>manifest with{Files=[file with{Path="表/"}]},
                "backslash"=>manifest with{Files=[file with{Path=@"表\row.dat"}]},
                "colon"=>manifest with{Files=[file with{Path="表/row:dat"}]},
                "null-file"=>manifest with{Files=[null!]},
                "tampered"=>manifest with{Position=1},
                "dot-part"=>manifest with{Files=[file with{Path="表/../row.dat"}]},
                "space"=>manifest with{Files=[file with{Path="表 /row.dat"}]},
                _=>throw new ArgumentException(scenario)
            };
            var bytes=JsonSerializer.SerializeToUtf8Bytes(manifest,ManagementJson.Options);
            File.WriteAllBytes(Path.Combine(source,"manifest.json"),bytes);
            if(scenario!="tampered"){
                File.WriteAllBytes(Path.Combine(source,"manifest.sig"),key.SignData(bytes,HashAlgorithmName.SHA256));
            }
            Assert.Throws<InvalidDataException>(()=>DatabaseBackupArchive.Verify(source,key,copy,default));
        }
        Assert.False(Directory.Exists(copy));
    }
    /// <summary>.NET の大きい版か保存形式の番号が違うバックアップは、写しを作る前に止める。Seamless の版、OS、CPU の違いだけでは止めない。</summary>
    [Fact,Trait("Category","Integration")]public void Verify(){
        var root=NewRoot();
        var source=Path.Combine(root,"source");
        var copy=Path.Combine(root,"copy");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source,"row.dat"),"data");
        using var key=ECDsa.Create();
        var now=DateTimeOffset.UtcNow;
        var manifest=DatabaseBackupArchive.Seal(source,Guid.NewGuid(),new DefinitionVersion(NativeWorkflow.Database(),1,"owner",now,new string('A',64)),0,now,key,default);
        Assert.Equal((Environment.Version.Major,5),(manifest.Dotnet,manifest.SavedFormat));
        Assert.False(DatabaseBackupArchive.IsOtherEnvironment(manifest));
        {
            //違う大きい版
            Sign(source,key,manifest with{Dotnet=Environment.Version.Major-1});
            var error=Assert.Throws<NotSupportedException>(()=>DatabaseBackupArchive.Verify(source,key,copy,default));
            Assert.Contains($".NET {Environment.Version.Major-1} で保存",error.Message);
            Assert.False(Directory.Exists(copy));
        }
        foreach(var number in new[]{0,4,6}){
            //違う保存形式の番号と、番号のない前のバックアップ
            Sign(source,key,manifest with{SavedFormat=number,ProductVersion="0.0.1-old"});
            var error=Assert.Throws<NotSupportedException>(()=>DatabaseBackupArchive.Verify(source,key,copy,default));
            Assert.Contains($"保存形式は {number} で、今の Seamless の保存形式は 5",error.Message);
            Assert.Contains("Seamless 0.0.1-old を使ってください",error.Message);
            Assert.False(Directory.Exists(copy));
        }
        foreach(var other in new[]{manifest with{ProductVersion="0.0.1-old"},manifest with{OperatingSystem="macOS"},manifest with{Architecture="S390x"}}){
            //見本は、開いて復元するときに確かめる
            Sign(source,key,other);
            Assert.True(DatabaseBackupArchive.IsOtherEnvironment(DatabaseBackupArchive.Verify(source,key,null,default)));
        }
    }
    /// <summary>別の版、OS、CPU のバックアップは、全部の表の見本が同じときだけ復元する。</summary>
    [Fact,Trait("Category","Integration")]public async Task RestoreOnlineBackup(){
        using var key=ECDsa.Create();
        var plain=await CreateBackupAsync(NativeWorkflow.Database(),key,new{Id=1,Value=10});
        var old=Other(plain) with{OperatingSystem="macOS",Architecture="S390x"};
        {
            //見本が同じなら、開いて行を読める
            Sign(plain,key,old);
            var root=NewRoot();
            using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
            using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
                var tables=new List<DatabaseBackupReadCheck>();
                Assert.Equal(1,runtime.RestoreOnlineBackup(plain,key,"admin",default,tableRead:tables.Add).Version);
                Assert.Equal(new("Rows",1),Assert.Single(tables));
            }
            using(var store=new ManagementStore(root))
            using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
                var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
                Assert.Equal(10,Assert.Single((await service.ReadRowsAsync(user,new("Native","Rows"))).Rows).Values.GetProperty("value").GetInt32());
            }
        }
        {
            //見本が違えば、記録にある版で動いていても止める
            var changed=Copy(plain);
            EditStore(changed,static saved=>{
                var sample=saved["Rows"]!["Rows"]!["Row"]!["Samples"]![1]!;
                sample["Bytes"]="00"+(string)sample["Bytes"]!;
            });
            Sign(changed,key,old);
            var message=Refuse<InvalidDataException>(changed,key);
            Assert.Contains("見本の値 1",message);
            Assert.Contains("復元先の DB と登録は変更していません",message);
            Assert.Contains("バックアップを作ったとき: Seamless 0.0.1-old、macOS、S390x",message);
            Assert.Contains("同じ版の Seamless を",message);
        }
        {
            //列の型が違う
            var changed=Copy(plain);
            EditStore(changed,static saved=>saved["Rows"]!["Rows"]!["Row"]!["Columns"]![1]!["Type"]="System.Int64");
            Sign(changed,key,Other(changed));
            Assert.Contains("System.Int64",Refuse<InvalidDataException>(changed,key));
        }
        {
            //見本のない表、書けなかった見本、見本のないファイルは、確かめられないので止める
            var changed=Copy(plain);
            EditStore(changed,static saved=>saved["Rows"]!.AsObject().Remove("Rows"));
            Sign(changed,key,Other(changed));
            Assert.Contains("表 Rows",Refuse<NotSupportedException>(changed,key));
            changed=Copy(plain);
            EditStore(changed,static saved=>saved["Rows"]!["Rows"]!["Row"]!["Samples"]![1]!["Reads"]=false);
            Sign(changed,key,Other(changed));
            Assert.Contains("表 Rows",Refuse<NotSupportedException>(changed,key));
            changed=Copy(plain);
            File.WriteAllText(Path.Combine(changed,"database","data","extra.dat"),"data");
            Sign(changed,key,Other(changed));
            Assert.Contains("データのフォルダーの extra.dat",Refuse<NotSupportedException>(changed,key));
        }
        {
            //今の Seamless で使えない DLL
            var changed=Copy(plain);
            var broken=new byte[]{1,2,3};
            var hash=Convert.ToHexString(SHA256.HashData(broken));
            var before=Read(changed).ArtifactHash;
            File.WriteAllBytes(Path.Combine(changed,"database","module.dll"),broken);
            foreach(var path in new[]{Path.Combine(changed,"registration.json"),Path.Combine(changed,"database","manifest.json")}){
                File.WriteAllText(path,File.ReadAllText(path).Replace(before,hash,StringComparison.Ordinal));
            }
            Sign(changed,key,Other(changed) with{ArtifactHash=hash});
            Assert.Contains("DLL を今の Seamless で使えません",Refuse<NotSupportedException>(changed,key));
        }
        {
            //計算して保存した列は、版が違えば止める。照合順序を指定した列は、OS が違うときだけ止める
            var computed=await CreateBackupAsync(WithColumn("[global::Seamless.Database.ComputedColumn(1)]"),key,new{Id=1,Value=10,Name="名前"});
            Sign(computed,key,Other(computed));
            Assert.Contains("計算して保存した列 Rows.Name",Refuse<NotSupportedException>(computed,key));
            var collated=await CreateBackupAsync(WithColumn("[global::Seamless.Database.Collation(\"Latin1_General_100_CI_AI\")]"),key,new{Id=1,Value=10,Name="名前"});
            var version=Other(collated);
            Sign(collated,key,version with{OperatingSystem="macOS"});
            Assert.Contains("列 Rows.Name の文字の並べ方",Refuse<NotSupportedException>(collated,key));
            Sign(collated,key,version);
            using var store=ManagementStore.Initialize(NewRoot(),"admin","TestPassword-123");
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            Assert.Equal(1,runtime.RestoreOnlineBackup(collated,key,"admin",default).Version);
        }
    }
    private static Definition WithColumn(string attribute){
        var definition=NativeWorkflow.Database();
        var source=definition.Source.Files.Single();
        const string value="public partial int Value{get;}";
        return definition with{Source=definition.Source with{Files=[source with{Text=source.Text.Replace(value,value+attribute+"public partial string Name{get;}",StringComparison.Ordinal)}]}};
    }
    private static async Task<string> CreateBackupAsync(Definition definition,ECDsa key,object row){
        using var store=ManagementStore.Initialize(NewRoot(),"admin","TestPassword-123");
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            NativeWorkflow.Publish(service,user,definition);
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(row))]));
        }
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        var parent=NewRoot();
        var id=Guid.NewGuid();
        runtime.CreateOnlineBackup(definition.Id,id,parent,key,default);
        return Path.Combine(parent,definition.Id,id.ToString("N"));
    }
    private static string Copy(string backup){
        var copy=NewRoot();
        foreach(var path in Directory.EnumerateFiles(backup,"*",SearchOption.AllDirectories)){
            var target=Path.Combine(copy,Path.GetRelativePath(backup,path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path,target);
        }
        return copy;
    }
    private static void EditStore(string backup,Action<JsonNode> change){
        var path=Path.Combine(backup,"database","data","store-v2","store.json");
        var root=JsonNode.Parse(File.ReadAllText(path))!;
        change(root["Saved"]!);
        File.WriteAllText(path,root.ToJsonString());
    }
    private static DatabaseBackupManifest Read(string backup)=>JsonSerializer.Deserialize<DatabaseBackupManifest>(File.ReadAllBytes(Path.Combine(backup,"manifest.json")),ManagementJson.Options)!;
    private static DatabaseBackupManifest Other(string backup)=>Read(backup) with{ProductVersion="0.0.1-old"};
    /// <summary>今のファイルの中身で一覧を作り直し、署名する。</summary>
    private static void Sign(string backup,ECDsa key,DatabaseBackupManifest manifest){
        var files=Directory.EnumerateFiles(backup,"*",SearchOption.AllDirectories).Select(path=>(Path:path,Name:Path.GetRelativePath(backup,path).Replace(Path.DirectorySeparatorChar,'/')))
            .Where(static file=>file.Name is not("manifest.json" or "manifest.sig"))
            .Select(static file=>new DatabaseBackupFile(file.Name,new FileInfo(file.Path).Length,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file.Path)))))
            .OrderBy(static file=>file.Path,StringComparer.Ordinal).ToArray();
        var bytes=JsonSerializer.SerializeToUtf8Bytes(manifest with{Files=files},ManagementJson.Options);
        File.WriteAllBytes(Path.Combine(backup,"manifest.json"),bytes);
        File.WriteAllBytes(Path.Combine(backup,"manifest.sig"),key.SignData(bytes,HashAlgorithmName.SHA256));
    }
    /// <summary>復元が例外で止まり、バックアップも、復元先のフォルダーも登録も変わらないこと。例外の文を返す。</summary>
    private static string Refuse<TException>(string backup,ECDsa key) where TException:Exception{
        var root=NewRoot();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        var before=FolderContents.Read(backup);
        var entries=Directory.GetFileSystemEntries(root,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var revision=store.Revision;
        var opened=false;
        var error=Assert.Throws<TException>(()=>runtime.RestoreOnlineBackup(backup,key,"admin",default,databaseOpened:()=>opened=true));
        Assert.False(opened);
        Assert.Equal(before,FolderContents.Read(backup));
        Assert.Equal(entries,Directory.GetFileSystemEntries(root,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal));
        Assert.Equal(revision,store.Revision);
        Assert.Null(store.FindDatabase("Native"));
        return error.Message;
    }
    private static string NewRoot()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
}
