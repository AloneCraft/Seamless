using System.Diagnostics;
using Seamless.FLinq;

internal sealed class Measurements:IDisposable{
    private readonly Process process=Process.GetCurrentProcess();
    private readonly long allocated=GC.GetTotalAllocatedBytes(true);
    private readonly ProcessIo.Counters before;
    private long fileBytes;
    private int files,handles;
    public int ObservedSets{get;set;}
    public object Inventory=>new{files,fileBytes,handles,ObservedSets};
    public string Directory{get;}=Path.Combine(Path.GetTempPath(),"group-probe-"+Guid.NewGuid().ToString("N"));
    public Measurements(){
        System.IO.Directory.CreateDirectory(Directory);
        before=ProcessIo.Read(process.Handle);
    }
    public void ObserveHandles(){
        process.Refresh();
        handles=Math.Max(handles,process.HandleCount);
    }
    public void Snapshot(){
        ObserveHandles();
        long bytes=0;
        int count=0;
        foreach(var path in System.IO.Directory.EnumerateFiles(Directory,"*",SearchOption.AllDirectories)){
            bytes+=new FileInfo(path).Length;
            count++;
        }
        fileBytes=Math.Max(fileBytes,bytes);
        files=Math.Max(files,count);
    }
    public object Stop(){
        var io=ProcessIo.Read(process.Handle);
        return new{allocated=GC.GetTotalAllocatedBytes(true)-allocated,workingSetPeak=process.PeakWorkingSet64,
            readBytes=io.ReadBytes-before.ReadBytes,writeBytes=io.WriteBytes-before.WriteBytes,
            readOperations=io.ReadOperations-before.ReadOperations,writeOperations=io.WriteOperations-before.WriteOperations,
            files,fileBytes,handles};
    }
    [LinqIntercept(false)]
    public void VerifyClean(){
        if(System.IO.Directory.EnumerateFileSystemEntries(Directory).Any()){
            throw new IOException($"Temporary grouping files remain in {Directory}");
        }
    }
    public void Dispose(){
        process.Dispose();
        System.IO.Directory.Delete(Directory,false);
    }
}
