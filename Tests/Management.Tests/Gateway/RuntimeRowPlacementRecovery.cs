using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Database.Gateway.Tests.手書きのDB;

namespace Seamless.Database.Gateway.Tests;

internal sealed class RuntimeRowWindowsTheoryAttribute:TheoryAttribute{
    public RuntimeRowWindowsTheoryAttribute(){if(!OperatingSystem.IsWindows()){this.Skip="The durable registration boundary is Windows-specific.";}}
}

public sealed class RuntimeRowPlacementRecovery{
    private sealed record FaultHit(Guid Token,int Pid,DateTime CreatedUtc,long Affinity,RuntimeRowPublicationPhase Phase,Guid Generation,Guid Module);

    private static DatabaseContainerOptions Options(string root)=>DatabaseContainerOptions.OnStorage(root) with{
        IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,TemporaryDirectory=Path.Combine(root,"scratch")
    };

    internal static int RunWorker(string[] arguments){
        if(!OperatingSystem.IsWindows()||arguments.Length!=4||!Guid.TryParse(arguments[2],out var token)
            ||!Enum.TryParse<RuntimeRowPublicationPhase>(arguments[3],out var phase)){return 2;}
        try{
            var allowed=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!));
            var root=Path.GetFullPath(arguments[1]);
            if(!root.StartsWith(allowed+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
                ||File.ReadAllText(Path.Combine(root,"owner.txt"))!=token.ToString("N")){return 3;}
            using var database=new RuntimeSqlCatalogFixture(Options(Path.Combine(root,"database")));
            var catalog=database.RuntimeSql;
            using var worker=Process.GetCurrentProcess();
            var affinity=worker.ProcessorAffinity.ToInt64();
            using var transaction=catalog.BeginTransaction();
            catalog.AddNullableColumn("dbo","t",new("Note","nvarchar",true,Length:20));
            var row=Assert.Single(catalog.ReadRows("dbo","t",catalog.SchemaRevision));
            catalog.UpdateRow("dbo","t",row.RowId,[7,"new"]);
            var module=catalog.FindTable("dbo","t")!.RowType.Module.ModuleVersionId;
            catalog.RowPublicationProbe=(current,generation)=>{
                if(current!=phase){return;}
                using(var evidence=new FileStream(Path.Combine(root,"fault-hit.json"),FileMode.CreateNew,FileAccess.Write,FileShare.Read)){
                    JsonSerializer.Serialize(evidence,new FaultHit(token,worker.Id,worker.StartTime.ToUniversalTime(),affinity,current,generation,module));
                    evidence.Flush(true);
                }
                worker.Kill();
            };
            transaction.Commit();
            return 4;
        }catch(Exception error){Console.Error.WriteLine(error);return 5;}
    }

    [RuntimeRowWindowsTheory,Trait("Category","Integration")]
    [InlineData("AfterCommit")]
    [InlineData("AtDatabaseRoot")]
    [InlineData("RegistrationDurable")]
    public async Task ActualProcessKillPreservesRowsAndRegisteredDll(string boundary){
        if(!OperatingSystem.IsWindows()){throw new PlatformNotSupportedException();}
        var phase=Enum.Parse<RuntimeRowPublicationPhase>(boundary);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"runtime-row-crash-"+Guid.NewGuid().ToString("N"));
        var path=Path.Combine(root,"database");
        var backup=Path.Combine(root,"backup");
        long id,rowId;
        string oldAssembly;
        using(var database=new RuntimeSqlCatalogFixture(Options(path))){
            var catalog=database.RuntimeSql;
            using(var transaction=catalog.BeginTransaction()){
                id=catalog.CreateTable("dbo","t",[new("Id","int",false,IsPrimaryKey:true)]).ObjectId;
                rowId=catalog.InsertRow("dbo","t",[7]);
                transaction.Commit();
            }
            oldAssembly=catalog.FindTable("dbo","t")!.RowType.Assembly.GetName().Name!;
        }
        var token=Guid.NewGuid();
        File.WriteAllText(Path.Combine(root,"owner.txt"),token.ToString("N"));
        var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","dotnet.exe")){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,WindowStyle=ProcessWindowStyle.Hidden
        };
        foreach(var argument in new[]{typeof(RuntimeRowPlacementRecovery).Assembly.Location,"runtime-row-placement-kill",root,token.ToString("N"),boundary}){
            start.ArgumentList.Add(argument);
        }
        using var child=Process.Start(start)??throw new InvalidOperationException("The row placement worker did not start.");
        var created=child.StartTime.ToUniversalTime();
        var stderr=child.StandardError.ReadToEndAsync();
        try{await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));}
        finally{
            if(!child.HasExited&&child.StartTime.ToUniversalTime()==created){
                child.Kill(entireProcessTree:true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        var errors=await stderr;
        File.WriteAllText(Path.Combine(root,"worker-stderr.log"),errors);
        Assert.True(child.ExitCode is not (0 or 2 or 3 or 4 or 5),errors);
        var hit=JsonSerializer.Deserialize<FaultHit>(File.ReadAllText(Path.Combine(root,"fault-hit.json")));
        Assert.NotNull(hit);
        Assert.Equal((token,child.Id,phase),(hit.Token,hit.Pid,hit.Phase));global::Management.Tests.ProcessStartTime.AssertSame(created,hit.CreatedUtc);
        using(var parent=Process.GetCurrentProcess()){Assert.Equal(parent.ProcessorAffinity.ToInt64(),hit.Affinity);}
        Assert.InRange(global::System.Numerics.BitOperations.PopCount(unchecked((ulong)hit.Affinity)),1,8);

        var generation=hit.Generation.ToString("N");
        var staged=Path.Combine(path,"staging",generation,"Row_"+id+".dll");
        var published=Path.Combine(path,"dbo.t.dll");
        var registration=Path.Combine(path,"generations",generation,"published.ref");
        Assert.True(File.Exists(staged));
        Assert.Equal(phase==RuntimeRowPublicationPhase.RegistrationDurable,File.Exists(registration));
        Assert.Equal(phase==RuntimeRowPublicationPhase.AfterCommit?oldAssembly:"Seamless.RuntimeSql.Row."+generation,AssemblyName.GetAssemblyName(published).Name);

        using(var recovered=new RuntimeSqlCatalogFixture(Options(path))){
            recovered.RuntimeSql.BackupTo(backup);
            Verify(recovered);
        }
        Assert.True(File.Exists(registration));
        Assert.False(File.Exists(staged));
        using var restored=new RuntimeSqlCatalogFixture(Options(backup));
        Verify(restored);

        void Verify(RuntimeSqlCatalogFixture database){
            var catalog=database.RuntimeSql;
            var table=catalog.FindTable("dbo","t")!;
            Assert.Equal(id,table.ObjectId);
            Assert.Equal(hit.Module,table.RowType.Module.ModuleVersionId);
            var row=Assert.Single(catalog.ReadRows("dbo","t",catalog.SchemaRevision));
            Assert.Equal(rowId,row.RowId);
            Assert.Equal(new object?[]{7,"new"},row.Values);
        }
    }
}
