using System.Diagnostics;
using System.Security.Cryptography;
using Seamless.Collections.Tsavorite;
namespace Test.Seamless.Stores;
public class SnapshotLinkProbe {
    [Fact]
    public void SealedSegmentSurvivesCompaction(){
        var root=Path.Combine(Path.GetTempPath(),"snapshot-link-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
        var path=Path.Combine(root,"source");
        string digest;
        var alias=Path.Combine(root,"snapshot");
        var tuning=new TsavoriteTuning{PageSize=4096,SegmentSize=65536,LogMemorySize=65536,IndexSize=4096};
        // 別のプロセスが、ハードリンクを作り、開いたまま内容を2回読む。
        using var reader=new Process();
        reader.StartInfo=new ProcessStartInfo{UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true};
        reader.StartInfo.Environment["LINK_PATH"]=alias;
        if(OperatingSystem.IsWindows()){
            reader.StartInfo.FileName="powershell";
            reader.StartInfo.ArgumentList.Add("-NoProfile");
            reader.StartInfo.ArgumentList.Add("-Command");
            reader.StartInfo.ArgumentList.Add("""
                $ErrorActionPreference='Stop'
                New-Item -ItemType HardLink -Path $env:TAIL_LINK -Target $env:TAIL_PATH | Out-Null
                New-Item -ItemType HardLink -Path $env:LINK_PATH -Target $env:SOURCE_PATH | Out-Null
                $f=[IO.File]::Open($env:LINK_PATH,'Open','Read','ReadWrite,Delete')
                function ReadDigest { $f.Position=0; [Console]::WriteLine([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($f)).Replace('-','')) }
                ReadDigest
                if([Console]::ReadLine() -eq 'check'){ReadDigest}
                $f.Dispose()
                """);
        }else{
            reader.StartInfo.FileName="/bin/sh";
            reader.StartInfo.ArgumentList.Add("-c");
            reader.StartInfo.ArgumentList.Add("""
                set -e
                ln "$TAIL_PATH" "$TAIL_LINK"
                ln "$SOURCE_PATH" "$LINK_PATH"
                exec 3<"$LINK_PATH"
                read_digest(){ sha256sum /proc/self/fd/3 | cut -c1-64 | tr a-f A-F; }
                read_digest
                read -r line
                if [ "$line" = check ]; then read_digest; fi
                """);
        }
        using(var owner=global::Seamless.Execution.Store.Open(path)){
            using var data=owner.CreateTsavorite<long,long>("records",tuning);
            using(var d=data.Create()){
                for(long i=0;i<20000;i++)d[i]=i;
            }
            Assert.True(data.Store.Log.TailAddress>2*tuning.SegmentSize);
            owner.Save();
            long end=data.Store.Log.TailAddress;
            int length=(int)(end%65536);
            Assert.InRange(length,1,65535);
            data.Store.Log.ShiftReadOnlyAddress(end,wait:false);
            var tail=Path.Combine(path,"data","records","hlog."+(end/65536));
            var link=Path.Combine(root,"tail");
            Assert.True(SpinWait.SpinUntil(()=>data.Store.Log.FlushedUntilAddress>=end,TimeSpan.FromSeconds(10)));
            reader.StartInfo.Environment["TAIL_LINK"]=link;
            reader.StartInfo.Environment["TAIL_PATH"]=tail;
            var expected=new byte[length];
            using(var before=File.Open(tail,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
                before.ReadExactly(expected);
            }
            var source=Path.Combine(path,"data","records","hlog.0");
            using(var file=File.Open(source,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
                digest=Convert.ToHexString(SHA256.HashData(file));
            }
            reader.StartInfo.Environment["SOURCE_PATH"]=source;
            Assert.True(reader.Start());
            try{
                Assert.Equal(digest,reader.StandardOutput.ReadLine());
                using(var d=data.Create()){
                    for(long i=1024;i<20000;i++)Assert.True(d.Remove(i,out _));
                    for(long i=20000;i<40000;i++)d[i%1024]=i;
                }
                data.Compact();
                owner.Save();
                using var prefix=File.Open(link,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                var actual=new byte[length];
                prefix.ReadExactly(actual);
                Assert.Equal(expected,actual);
                var removed=!File.Exists(source);
                reader.StandardInput.WriteLine("check");
                Assert.Equal(digest,reader.StandardOutput.ReadLine());
                Assert.True(removed,"Original still present: "+source);
            }finally{
                reader.StandardInput.Close();
                Assert.True(reader.WaitForExit(10000));
            }
        }
        using(var owner=global::Seamless.Execution.Store.Open(path)){
            using var data=owner.CreateTsavorite<long,long>("records",tuning);
            using var d=data.Create();
            for(long i=40000-1024;i<40000;i++)Assert.Equal(i,d[i%1024]);
            Assert.Equal(digest,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(alias))));
        }
        }finally{Directory.Delete(root,true);}
    }
}
