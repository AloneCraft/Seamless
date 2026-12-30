using System.Buffers.Binary;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Seamless.Management.Server;

/// <summary>CPU の型番、メモリの差し口、GPU、ネットワーク、ディスクの種類を OS から読む。管理者の権限は使わない。</summary>
internal static class PhysicalHardwareInventory{
    private const string DisplayClass="{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string NetworkClass="{4d36e972-e325-11ce-bfc1-08002be10318}";

    internal static PhysicalHardware Read(ResourceLane[] storage,List<string> diagnostics,CancellationToken cancellation){
        var connections=new Dictionary<string,ResourceLane>(StringComparer.Ordinal);
        var devices=new Dictionary<string,PhysicalDevice>(StringComparer.Ordinal);
        PhysicalMemorySlot[] slots=[];
        if(OperatingSystem.IsWindows()){
            Try("メモリの差し口",()=>slots=ReadMemorySlots(FirmwareTable()));
            Try("GPU",()=>ReadWindowsDevices(DisplayClass,"Gpu",devices,connections,cancellation));
            Try("ネットワーク",()=>ReadWindowsDevices(NetworkClass,"Network",devices,connections,cancellation));
            Try("ディスクの種類",()=>ReadWindowsDisks(storage,devices,cancellation));
            Try("PCI Express",()=>{
                foreach(var lane in storage.Concat(connections.Values).Where(lane=>lane.Id.StartsWith("pci:PCI\\",StringComparison.OrdinalIgnoreCase))){
                    if(Locate(lane.Id[4..]) is{} node&&Link(node) is{} link){
                        devices.TryAdd(lane.Id,new(lane.Id,"Bridge",lane.Label,lane.ParentId){Link=link});
                    }
                }
            });
        }else if(OperatingSystem.IsLinux()){
            diagnostics.Add("メモリの差し口: Linux では管理者の権限が要るため、取れません。");
            Try("機器",()=>ReadLinuxDevices(storage,devices,connections,cancellation));
        }
        PhysicalProcessorPackage[] packages=[];
        PhysicalNumaNode[] nodes=[];
        PhysicalCoreKind[] kinds=[];
        Try("CPU の型番と区分",()=>(packages,nodes,kinds)=PhysicalProcessorInventory.ReadGroups(cancellation));
        var total=GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return new(packages,nodes,kinds,slots,[..devices.Values],[..connections.Values]){
            MemoryBytes=slots.Sum(slot=>slot.CapacityBytes??0) is>0 and var installed?installed:total>0?total:null
        };

        void Try(string name,Action read){
            cancellation.ThrowIfCancellationRequested();
            try{read();}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException or NetworkInformationException){
                diagnostics.Add(name+"を読めません。 "+error.Message);
            }
        }
    }

    /// <summary>基板の情報（SMBIOS）の、メモリの差し口（種類17）だけを読む。製造番号は読まない。</summary>
    internal static PhysicalMemorySlot[] ReadMemorySlots(ReadOnlySpan<byte> table){
        var result=new List<PhysicalMemorySlot>();
        while(table.Length>=4){
            int kind=table[0],length=table[1];
            if(length<4||length>table.Length||kind==127){break;}
            var record=table[..length];
            var rest=table[length..];
            var end=0;
            while(end+1<rest.Length&&(rest[end]!=0||rest[end+1]!=0)){end++;}
            if(kind==17&&length>=0x15){
                var size=BinaryPrimitives.ReadUInt16LittleEndian(record[0x0C..]);
                long? capacity=size switch{
                    0xFFFF=>null,
                    0x7FFF=>length>=0x20?(BinaryPrimitives.ReadUInt32LittleEndian(record[0x1C..])&0x7FFFFFFF)*(1L<<20):null,
                    _=>(size&0x8000)!=0?(size&0x7FFFL)<<10:(long)size<<20
                };
                result.Add(new(Text(rest,record[0x10])??"差し口 "+(result.Count+1),capacity,capacity==0?null:MemoryType(record[0x12]),
                    capacity==0?null:Speed(record,0x15,0x54),capacity==0?null:Speed(record,0x20,0x58)));
            }
            table=rest[Math.Min(rest.Length,end+2)..];
        }
        return [..result];

        static int? Speed(ReadOnlySpan<byte> record,int offset,int extended){
            if(record.Length<offset+2){return null;}
            var value=BinaryPrimitives.ReadUInt16LittleEndian(record[offset..]);
            if(value==0xFFFF&&record.Length>=extended+4){return (int)(BinaryPrimitives.ReadUInt32LittleEndian(record[extended..])&0x7FFFFFFF);}
            return value is 0 or 0xFFFF?null:value;
        }
        static string? Text(ReadOnlySpan<byte> strings,int number){
            for(var index=1;number>0&&strings.Length>0&&strings[0]!=0;index++){
                var length=strings.IndexOf((byte)0);
                if(length<0){break;}
                if(index==number){
                    var text=Encoding.UTF8.GetString(strings[..length]).Trim();
                    return text.Length==0?null:text;
                }
                strings=strings[(length+1)..];
            }
            return null;
        }
        static string? MemoryType(byte value)=>value switch{0x18=>"DDR3",0x1A=>"DDR4",0x1B=>"LPDDR",0x1C=>"LPDDR2",0x1D=>"LPDDR3",0x1E=>"LPDDR4",0x20=>"HBM",0x21=>"HBM2",0x22=>"DDR5",0x23=>"LPDDR5",0x24=>"HBM3",_=>null};
    }

    [SupportedOSPlatform("windows")]
    private static byte[] FirmwareTable(){
        const uint provider=0x52534D42;
        var length=GetSystemFirmwareTable(provider,0,null,0);
        if(length<8){throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());}
        var buffer=new byte[length];
        if(GetSystemFirmwareTable(provider,0,buffer,length) is var received&&(received<8||received>length)){throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());}
        return buffer[8..];
    }

    [SupportedOSPlatform("windows")]
    private static void ReadWindowsDevices(string deviceClass,string kind,Dictionary<string,PhysicalDevice> devices,Dictionary<string,ResourceLane> connections,CancellationToken cancellation){
        const uint presentInClass=0x300;
        if(CM_Get_Device_ID_List_SizeW(out var length,deviceClass,presentInClass)!=0||length==0){return;}
        var buffer=new char[length];
        if(CM_Get_Device_ID_ListW(deviceClass,buffer,length,presentInClass)!=0){return;}
        var speeds=kind=="Network"?NetworkInterface.GetAllNetworkInterfaces().Where(item=>item.OperationalStatus==OperationalStatus.Up&&item.Speed>0)
            .ToDictionary(item=>item.Id,item=>item.Speed,StringComparer.OrdinalIgnoreCase):[];
        foreach(var instance in new string(buffer).Split('\0',StringSplitOptions.RemoveEmptyEntries)){
            cancellation.ThrowIfCancellationRequested();
            // 仮想の機器は、PCI や USB にはつながっていない。
            if(!instance.StartsWith("PCI\\",StringComparison.OrdinalIgnoreCase)&&!instance.StartsWith("USB\\",StringComparison.OrdinalIgnoreCase)||Locate(instance) is not{} node){continue;}
            var driver=PhysicalStorageTopology.DeviceName(node,0xA);
            using var key=driver is null?null:Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\"+driver);
            var id="pci:"+instance;
            devices[id]=new(id,kind,PhysicalStorageTopology.DeviceName(node,0xD)??PhysicalStorageTopology.DeviceName(node,1)??instance,
                PhysicalStorageTopology.AddParents(node,connections)){
                Link=Link(node),
                Bus=instance.StartsWith("USB\\",StringComparison.OrdinalIgnoreCase)?"USB":"PCI Express",
                CapacityBytes=kind=="Gpu"&&key?.GetValue("HardwareInformation.qwMemorySize") is long memory&&memory>0?memory:null,
                BitsPerSecond=key?.GetValue("NetCfgInstanceId") is string adapter&&speeds.TryGetValue(adapter,out var speed)?speed:null
            };
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ReadWindowsDisks(ResourceLane[] storage,Dictionary<string,PhysicalDevice> devices,CancellationToken cancellation){
        const string prefix="windows-disk:";
        var buffer=new byte[1024];
        foreach(var lane in storage.Where(lane=>lane.Id.StartsWith(prefix,StringComparison.Ordinal))){
            cancellation.ThrowIfCancellationRequested();
            using var disk=CreateFileW(@"\\.\PhysicalDrive"+lane.Id[prefix.Length..],0,7,IntPtr.Zero,3,0,IntPtr.Zero);
            if(disk.IsInvalid){continue;}
            devices[lane.Id]=new(lane.Id,"Disk",lane.Label,lane.ParentId){
                Bus=Query(0x002D1400,[0,0,0])>=32?BusName(BitConverter.ToInt32(buffer,28)):null,
                Rotational=Query(0x002D1400,[7,0,0])>=9?buffer[8]!=0:null,
                CapacityBytes=Query(0x000700A0,[])>=32?BitConverter.ToInt64(buffer,24):null
            };

            uint Query(uint code,int[] input)=>DeviceIoControl(disk,code,input,(uint)input.Length*4,buffer,(uint)buffer.Length,out var bytes,IntPtr.Zero)?bytes:0;
        }
    }
    private static string? BusName(int value)=>value switch{1=>"SCSI",3=>"ATA",7=>"USB",8=>"RAID",9=>"iSCSI",10=>"SAS",11=>"SATA",12=>"SD",13=>"MMC",14=>"仮想",15=>"仮想（ファイル）",16=>"記憶域スペース",17=>"NVMe",19=>"UFS",_=>null};

    [SupportedOSPlatform("windows")]
    private static uint? Locate(string instance)=>CM_Locate_DevNodeW(out var node,instance,0)==0?node:null;

    [SupportedOSPlatform("windows")]
    private static PhysicalPciLink? Link(uint node){
        var link=new PhysicalPciLink(Number(9),Number(10),Number(11),Number(12));
        return link is{Generation:null,Width:null,MaximumGeneration:null,MaximumWidth:null}?null:link;

        int? Number(uint id){
            var key=new PropertyKey{Category=new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62"),Id=id};
            var bytes=new byte[4];
            var length=4u;
            return CM_Get_DevNode_PropertyW(node,ref key,out var kind,bytes,ref length,0)==0&&kind==7&&length==4&&BitConverter.ToInt32(bytes) is>0 and var value?value:null;
        }
    }

    private static void ReadLinuxDevices(ResourceLane[] storage,Dictionary<string,PhysicalDevice> devices,Dictionary<string,ResourceLane> connections,CancellationToken cancellation){
        foreach(var (root,pattern,kind) in new[]{("/sys/class/drm","card*","Gpu"),("/sys/class/net","*","Network")}){
            if(!Directory.Exists(root)){continue;}
            foreach(var entry in Directory.EnumerateFileSystemEntries(root,pattern)){
                cancellation.ThrowIfCancellationRequested();
                var name=Path.GetFileName(entry);
                if(kind=="Gpu"&&!int.TryParse(name.AsSpan(4),out _)||
                    new DirectoryInfo(Path.Combine(entry,"device")).ResolveLinkTarget(true) is not DirectoryInfo device){continue;}
                var id="pci:"+device.Name;
                devices[id]=new(id,kind,name+" "+device.Name,PhysicalStorageTopology.AddLinuxParents(device.Parent,connections)){
                    Link=LinuxLink(device.FullName),
                    BitsPerSecond=kind=="Network"&&long.TryParse(LinuxText(Path.Combine(entry,"speed")),out var speed)&&speed>0?speed*1_000_000:null
                };
            }
        }
        const string prefix="linux-block:";
        foreach(var lane in storage.Concat(connections.Values)){
            if(lane.Id.StartsWith(prefix,StringComparison.Ordinal)){
                var block=Path.Combine("/sys/dev/block",lane.Id[prefix.Length..]);
                devices[lane.Id]=new(lane.Id,"Disk",lane.Label,lane.ParentId){
                    Rotational=LinuxText(Path.Combine(block,"queue","rotational")) switch{"1"=>true,"0"=>false,_=>null},
                    CapacityBytes=long.TryParse(LinuxText(Path.Combine(block,"size")),out var sectors)&&sectors>0?sectors*512:null,
                    Bus=lane.Label.StartsWith("nvme",StringComparison.Ordinal)?"NVMe":null
                };
            }else if(lane.Id.StartsWith("pci:",StringComparison.Ordinal)&&LinuxLink("/sys/bus/pci/devices/"+lane.Id[4..]) is{} link){
                devices.TryAdd(lane.Id,new(lane.Id,"Bridge",lane.Label,lane.ParentId){Link=link});
            }
        }
    }

    private static PhysicalPciLink? LinuxLink(string device){
        var link=new PhysicalPciLink(LinuxGeneration(LinuxText(Path.Combine(device,"current_link_speed"))),Width("current_link_width"),
            LinuxGeneration(LinuxText(Path.Combine(device,"max_link_speed"))),Width("max_link_width"));
        return link is{Generation:null,Width:null,MaximumGeneration:null,MaximumWidth:null}?null:link;

        int? Width(string name)=>int.TryParse(LinuxText(Path.Combine(device,name)),out var value)&&value is>0 and<=32?value:null;
    }
    /// <summary>"16.0 GT/s PCIe" のような表記を、PCI Express の世代の番号にする。</summary>
    internal static int? LinuxGeneration(string? speed)=>speed?.Split(' ')[0] switch{"2.5"=>1,"5"or"5.0"=>2,"8"or"8.0"=>3,"16"or"16.0"=>4,"32"or"32.0"=>5,"64"or"64.0"=>6,_=>null};
    private static string? LinuxText(string path){
        try{return File.Exists(path)?File.ReadAllText(path).Trim():null;}
        // つながっていないネットワークの速さは、読むと誤りになる。
        catch(IOException){return null;}
    }

    [StructLayout(LayoutKind.Sequential)]private struct PropertyKey{internal Guid Category;internal uint Id;}
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    private static extern uint GetSystemFirmwareTable(uint provider,uint table,[Out]byte[]? buffer,uint length);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr attributes,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file,uint code,[In]int[] input,uint inputLength,[Out]byte[] output,uint outputLength,out uint returned,IntPtr overlapped);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint length,string filter,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int CM_Get_Device_ID_ListW(string filter,[Out]char[] buffer,uint length,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int CM_Locate_DevNodeW(out uint node,string instance,uint flags);
    [DllImport("cfgmgr32.dll",ExactSpelling=true)]
    private static extern int CM_Get_DevNode_PropertyW(uint node,ref PropertyKey key,out uint kind,[Out]byte[] buffer,ref uint length,uint flags);
}
