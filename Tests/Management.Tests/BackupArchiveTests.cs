using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;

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
    /// <summary>違う大きい版の .NET のバックアップは、写しを作る前に止める。</summary>
    [Fact,Trait("Category","Integration")]public void VerifyDotnet(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var source=Path.Combine(root,"source");
        var copy=Path.Combine(root,"copy");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source,"row.dat"),"data");
        using var key=ECDsa.Create();
        var now=DateTimeOffset.UtcNow;
        var manifest=DatabaseBackupArchive.Seal(source,Guid.NewGuid(),new DefinitionVersion(NativeWorkflow.Database(),1,"owner",now,new string('A',64)),0,now,key,default);
        Assert.Equal(Environment.Version.Major,manifest.Dotnet);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(manifest with{Dotnet=Environment.Version.Major-1},ManagementJson.Options);
        File.WriteAllBytes(Path.Combine(source,"manifest.json"),bytes);
        File.WriteAllBytes(Path.Combine(source,"manifest.sig"),key.SignData(bytes,HashAlgorithmName.SHA256));
        var error=Assert.Throws<NotSupportedException>(()=>DatabaseBackupArchive.Verify(source,key,copy,default));
        Assert.Contains($".NET {Environment.Version.Major-1} で保存",error.Message);
        Assert.False(Directory.Exists(copy));
    }
}
