using System.Numerics;
using System.Runtime.InteropServices;

namespace Seamless.Management.Server;

internal static class PhysicalProcessorInventory{
    private const int ProcessorCore=0;
    private const int NumaNode=1;
    private const int Cache=2;
    private const int Package=3;
    private static int AffinitySize=>IntPtr.Size+8;

    internal static ResourceLane[] Read(List<string> diagnostics,CancellationToken cancellation){
        try{
            if(OperatingSystem.IsWindows()&&Environment.Is64BitProcess){
                return [..ReadWindows(ProcessorCore,cancellation),..ReadWindows(Cache,cancellation)];
            }
            if(OperatingSystem.IsLinux()){return ReadLinux(cancellation);}
        }catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){
            diagnostics.Add("CPU コア・キャッシュの構成: "+error.Message);
        }
        return [];
    }

    /// <summary>CPU の部品（ソケット）、NUMA、コアの区分を読む。</summary>
    internal static (PhysicalProcessorPackage[] Packages,PhysicalNumaNode[] Nodes,PhysicalCoreKind[] Kinds) ReadGroups(CancellationToken cancellation){
        if(OperatingSystem.IsWindows()&&Environment.Is64BitProcess){
            using var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name=(key?.GetValue("ProcessorNameString") as string)?.Trim();
            var megahertz=key?.GetValue("~MHz") as int?;
            var packages=new List<PhysicalProcessorPackage>();
            var nodes=new List<PhysicalNumaNode>();
            var kinds=new List<PhysicalCoreKind>();
            ReadWindows(Package,cancellation,(_,processors)=>packages.Add(new(packages.Count,name,megahertz,processors)));
            ReadWindows(NumaNode,cancellation,(entry,processors)=>nodes.Add(new(Marshal.ReadInt32(entry,8),processors)));
            ReadWindows(ProcessorCore,cancellation,(entry,processors)=>kinds.Add(new(processors,Marshal.ReadByte(entry,9))));
            return ([..packages],[..nodes],[..kinds]);
        }
        return OperatingSystem.IsLinux()?ReadLinuxGroups(cancellation):([],[],[]);
    }

    private static (PhysicalProcessorPackage[],PhysicalNumaNode[],PhysicalCoreKind[]) ReadLinuxGroups(CancellationToken cancellation){
        const string root="/sys/devices/system";
        var name=File.ReadLines("/proc/cpuinfo").FirstOrDefault(line=>line.StartsWith("model name",StringComparison.Ordinal))?.Split(':',2)[^1].Trim();
        var packages=new SortedDictionary<int,List<string>>();
        var cores=new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var cpu in Directory.EnumerateDirectories(root+"/cpu","cpu*")){
            cancellation.ThrowIfCancellationRequested();
            var package=Path.Combine(cpu,"topology","physical_package_id");
            var siblings=Path.Combine(cpu,"topology","thread_siblings_list");
            if(!int.TryParse(Path.GetFileName(cpu).AsSpan(3),out var number)||!File.Exists(package)||!File.Exists(siblings)){continue;}
            if(int.TryParse(File.ReadAllText(package).Trim(),out var owner)&&owner>=0){
                if(!packages.TryGetValue(owner,out var members)){packages.Add(owner,members=[]);}
                members.Add("cpu"+number);
            }
            var list=File.ReadAllText(siblings).Trim();
            cores.TryAdd(list,LinuxProcessors(list));
        }
        var nodes=Directory.Exists(root+"/node")?Directory.EnumerateDirectories(root+"/node","node*")
            .Where(path=>int.TryParse(Path.GetFileName(path).AsSpan(4),out _))
            .Select(path=>new PhysicalNumaNode(int.Parse(Path.GetFileName(path).AsSpan(4),System.Globalization.CultureInfo.InvariantCulture),LinuxProcessors(File.ReadAllText(Path.Combine(path,"cpulist")).Trim())))
            .OrderBy(node=>node.Number).ToArray():[];
        // 2種類のコアを持つ Intel の CPU だけ、省電力のコアの一覧が別のファイルになる。
        const string efficient="/sys/devices/cpu_atom/cpus";
        var atoms=File.Exists(efficient)?LinuxProcessors(File.ReadAllText(efficient).Trim()).ToHashSet(StringComparer.Ordinal):[];
        return ([..packages.Select(item=>new PhysicalProcessorPackage(item.Key,name,null,[..item.Value]))],nodes,
            [..cores.Values.Where(members=>members.Length>0).Select(members=>new PhysicalCoreKind(members,atoms.Count==0||members.Any(atoms.Contains)?0:1))]);
    }

    private static List<ResourceLane> ReadWindows(int relation,CancellationToken cancellation){
        var result=new List<ResourceLane>();
        ReadWindows(relation,cancellation,(entry,processors)=>{
            if(relation==ProcessorCore){
                result.Add(Core(result.Count,processors,"GetLogicalProcessorInformationEx"));
            }else{
                var level=Marshal.ReadByte(entry,8);
                var kind=Marshal.ReadInt32(entry,16) switch{0=>"統合",1=>"命令",2=>"データ",_=>"種別不明"};
                result.Add(SharedCache(result.Count,level,kind,unchecked((uint)Marshal.ReadInt32(entry,12)).ToString(),processors,"GetLogicalProcessorInformationEx"));
            }
        });
        return result;
    }

    private static void ReadWindows(int relation,CancellationToken cancellation,Action<IntPtr,string[]> add){
        var bytes=0;
        GetLogicalProcessorInformationEx(relation,IntPtr.Zero,ref bytes);
        if(bytes<=0){throw new System.ComponentModel.Win32Exception();}
        var buffer=Marshal.AllocHGlobal(bytes);
        try{
            var received=bytes;
            if(!GetLogicalProcessorInformationEx(relation,buffer,ref received)||received>bytes){
                throw new System.ComponentModel.Win32Exception();
            }
            var affinityOffset=relation==Cache?40:32;
            for(var offset=0;offset<received;){
                cancellation.ThrowIfCancellationRequested();
                if(received-offset<8){throw new IOException("CPU 構成のヘッダーが不正です。");}
                var entry=buffer+offset;
                var size=Marshal.ReadInt32(entry,4);
                if(size<affinityOffset+AffinitySize||size>received-offset){throw new IOException("CPU 構成のレコード長が不正です。");}
                var affinityCount=(ushort)Marshal.ReadInt16(entry,affinityOffset-2);
                // 古い Windows のキャッシュと NUMA のレコードは GroupCount が予約領域で、マスクは一つ。
                if(relation is Cache or NumaNode&&affinityCount==0){affinityCount=1;}
                if(affinityCount==0||affinityCount>(size-affinityOffset)/AffinitySize){
                    throw new IOException("CPU 構成のマスク数が不正です。");
                }
                var processors=new List<string>();
                for(var i=0;i<affinityCount;i++){
                    var affinity=entry+affinityOffset+i*AffinitySize;
                    var mask=unchecked((ulong)Marshal.ReadInt64(affinity));
                    var group=(ushort)Marshal.ReadInt16(affinity,IntPtr.Size);
                    while(mask!=0){
                        processors.Add($"{group},{BitOperations.TrailingZeroCount(mask)}");
                        mask&=mask-1;
                    }
                }
                if(processors.Count>0){add(entry,[..processors]);}
                offset+=size;
            }
        }finally{Marshal.FreeHGlobal(buffer);}
    }

    private static ResourceLane[] ReadLinux(CancellationToken cancellation){
        const string root="/sys/devices/system/cpu";
        var cores=new Dictionary<string,string[]>(StringComparer.Ordinal);
        var caches=new Dictionary<string,(int Level,string Kind,string Size,string[] Processors)>(StringComparer.Ordinal);
        foreach(var cpu in Directory.EnumerateDirectories(root,"cpu*")){
            cancellation.ThrowIfCancellationRequested();
            if(!int.TryParse(Path.GetFileName(cpu).AsSpan(3),out _)){continue;}
            var siblings=Path.Combine(cpu,"topology","thread_siblings_list");
            if(File.Exists(siblings)){
                var list=File.ReadAllText(siblings).Trim();
                cores.TryAdd(list,LinuxProcessors(list));
            }
            var cache=Path.Combine(cpu,"cache");
            if(!Directory.Exists(cache)){continue;}
            foreach(var entry in Directory.EnumerateDirectories(cache,"index*")){
                var level=File.ReadAllText(Path.Combine(entry,"level")).Trim();
                var kind=File.ReadAllText(Path.Combine(entry,"type")).Trim();
                var size=LinuxCacheBytes(File.ReadAllText(Path.Combine(entry,"size")).Trim());
                var list=File.ReadAllText(Path.Combine(entry,"shared_cpu_list")).Trim();
                var processors=LinuxProcessors(list);
                if(processors.Length>0&&int.TryParse(level,out var number)){
                    caches.TryAdd($"{level}:{kind}:{list}",(number,kind,size,processors));
                }
            }
        }
        return [..cores.Values.Where(processors=>processors.Length>0).Select((processors,index)=>Core(index,processors,"Linux sysfs")),
            ..caches.Values.Select((cache,index)=>SharedCache(index,cache.Level,cache.Kind,cache.Size,cache.Processors,"Linux sysfs"))];
    }

    /// <summary>sysfs の "32K" や "8M" を、Windows と同じバイト数にする。読めない表記は空にする。</summary>
    internal static string LinuxCacheBytes(string size){
        var scale=size.Length==0?1L:size[^1] switch{'K'=>1L<<10,'M'=>1L<<20,'G'=>1L<<30,_=>1L};
        var digits=scale==1?size:size[..^1];
        if(!long.TryParse(digits,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var value)||value<=0||value>long.MaxValue/scale){return "";}
        return (value*scale).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string[] LinuxProcessors(string ranges){
        var processors=new List<string>();
        foreach(var range in ranges.Split(',')){
            var ends=range.Split('-');
            if(!int.TryParse(ends[0],out var start)||start<0||ends.Length>2){continue;}
            var end=start;
            if(ends.Length==2&&!int.TryParse(ends[1],out end)){continue;}
            if(end<start||end-start>65535||end==int.MaxValue){continue;}
            for(var cpu=start;cpu<=end;cpu++){processors.Add($"cpu{cpu}");}
        }
        return processors.ToArray();
    }

    private static ResourceLane Core(int index,IEnumerable<string> members,string source)=>new(
        $"physical-core:{index}",$"コア {index}","PhysicalCore","Host","Topology","None",
        Topology:new(){["Processors"]=string.Join(';',members),["Source"]=source});

    private static ResourceLane SharedCache(int index,int level,string kind,string size,IEnumerable<string> members,string source)=>new(
        $"shared-cache:{index}",$"L{level} {kind}","SharedCache","Host","Topology","None",
        Topology:new(){["Processors"]=string.Join(';',members),["Source"]=source,["CacheSize"]=size});

    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship,IntPtr buffer,ref int length);
}
