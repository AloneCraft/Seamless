using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal static class PhysicalStorageTopology{
    private const string ProcessorSource="Intel 743844";
    private const string ChipsetSource="Intel 743835";

    internal static ResourceLane[] Read(IEnumerable<PhysicalVolume> volumes,List<string> diagnostics,CancellationToken cancellation){
        var nodes=new Dictionary<string,ResourceLane>(StringComparer.Ordinal);
        if(OperatingSystem.IsWindows()){
            try{ReadWindows(nodes,cancellation);}
            catch(System.ComponentModel.Win32Exception error){diagnostics.Add("Windows のストレージ構成を取得できません。 "+error.Message);}
        }
        foreach(var volume in volumes){
            cancellation.ThrowIfCancellationRequested();
            try{
                var disks=PhysicalDiskIdentity.Resolve(volume.Root);
                if(disks is not{Count:1}){continue;}
                var id=disks.Single();
                if(OperatingSystem.IsLinux()){ReadLinuxDisk(id,nodes);}
                if(nodes.ContainsKey(id)){
                    nodes.TryAdd("volume:"+volume.Root,Lane("volume:"+volume.Root,volume.Root,"StorageVolume",id,
                        OperatingSystem.IsWindows()?"Windows ボリュームのディスク範囲":"/proc/self/mountinfo と sysfs",volume.Root));
                }
            }catch(IOException error){diagnostics.Add(volume.Root+" の接続先を取得できません。 "+error.Message);}
            catch(UnauthorizedAccessException error){diagnostics.Add(volume.Root+" の接続先を取得できません。 "+error.Message);}
        }
        return nodes.Values.ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static void ReadWindows(Dictionary<string,ResourceLane> nodes,CancellationToken cancellation){
        var diskInterface=new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        var devices=SetupDiGetClassDevsW(ref diskInterface,IntPtr.Zero,IntPtr.Zero,0x12);
        if(devices==new IntPtr(-1)){throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());}
        try{
            for(uint index=0;index<1024;index++){
                cancellation.ThrowIfCancellationRequested();
                var entry=new DeviceInterface{Size=(uint)Marshal.SizeOf<DeviceInterface>()};
                if(!SetupDiEnumDeviceInterfaces(devices,IntPtr.Zero,ref diskInterface,index,ref entry)){
                    var error=Marshal.GetLastWin32Error();
                    if(error==259){break;}
                    throw new System.ComponentModel.Win32Exception(error);
                }
                var info=new DeviceInfo{Size=(uint)Marshal.SizeOf<DeviceInfo>()};
                _=SetupDiGetDeviceInterfaceDetailW(devices,ref entry,IntPtr.Zero,0,out var length,ref info);
                if(length is <8 or >32768){continue;}
                var detail=Marshal.AllocHGlobal((int)length);
                try{
                    Marshal.WriteInt32(detail,IntPtr.Size==8?8:6);
                    if(!SetupDiGetDeviceInterfaceDetailW(devices,ref entry,detail,length,out _,ref info)){continue;}
                    var devicePath=Marshal.PtrToStringUni(detail+4);
                    if(devicePath is null){continue;}
                    using var disk=CreateFileW(devicePath,0,7,IntPtr.Zero,3,0,IntPtr.Zero);
                    if(disk.IsInvalid||!DeviceIoControl(disk,0x002D1080,IntPtr.Zero,0,out var number,12,out var bytes,IntPtr.Zero)||bytes<12){continue;}
                    var id="windows-disk:"+number.Number.ToString(CultureInfo.InvariantCulture);
                    var name=DeviceName(info.Node,0xD)??DeviceName(info.Node,1)??"ディスク "+number.Number;
                    nodes[id]=Lane(id,name,"StorageDevice",AddParents(info.Node,nodes),"Windows PnP");
                }finally{Marshal.FreeHGlobal(detail);}
            }
        }finally{_=SetupDiDestroyDeviceInfoList(devices);}
    }

    /// <summary>機器の上にある PCI の機器を、外側から順に足す。返り値は、すぐ上の機器の Id。</summary>
    [SupportedOSPlatform("windows")]
    internal static string? AddParents(uint node,Dictionary<string,ResourceLane> nodes){
        var chain=new List<(string Id,string Label,string? Product)>();
        for(var depth=0;depth<32&&CM_Get_Parent(out var next,node,0)==0;depth++){
            node=next;
            var buffer=new StringBuilder(4096);
            if(CM_Get_Device_IDW(node,buffer,buffer.Capacity,0)!=0){break;}
            var instance=buffer.ToString();
            if(!instance.StartsWith("PCI\\",StringComparison.OrdinalIgnoreCase)){continue;}
            var hardware=instance.AsSpan(4);
            var product=hardware.StartsWith("VEN_8086&DEV_",StringComparison.OrdinalIgnoreCase)&&hardware.Length>=17
                ?hardware.Slice(13,4).ToString():null;
            chain.Add(("pci:"+instance,DeviceName(node,0xD)??DeviceName(node,1)??instance,product));
        }
        string? parent=null;
        foreach(var item in chain.AsEnumerable().Reverse()){
            parent=AddController(nodes,item.Id,item.Label,item.Product,parent,"Windows PnP");
        }
        return parent;
    }

    [SupportedOSPlatform("windows")]
    internal static string? DeviceName(uint node,uint property){
        var bytes=new byte[2048];
        var length=(uint)bytes.Length;
        if(CM_Get_DevNode_Registry_PropertyW(node,property,out var kind,bytes,ref length,0)!=0||kind!=1||length<2||length>bytes.Length){return null;}
        return Encoding.Unicode.GetString(bytes,0,(int)length).TrimEnd('\0');
    }

    private static void ReadLinuxDisk(string id,Dictionary<string,ResourceLane> nodes){
        const string prefix="linux-block:";
        if(nodes.ContainsKey(id)||!id.StartsWith(prefix,StringComparison.Ordinal)||
            new DirectoryInfo(Path.Combine("/sys/dev/block",id[prefix.Length..])).ResolveLinkTarget(true) is not DirectoryInfo block){return;}
        nodes.Add(id,Lane(id,block.Name,"StorageDevice",AddLinuxParents(block.Parent,nodes),"Linux sysfs"));
    }

    /// <summary>sysfs の親をたどり、上にある PCI の機器を外側から順に足す。返り値は、すぐ上の機器の Id。</summary>
    internal static string? AddLinuxParents(DirectoryInfo? start,Dictionary<string,ResourceLane> nodes){
        var chain=new List<(string Id,string Label,string? Product)>();
        for(var path=start;path is not null&&path.FullName.StartsWith("/sys/devices/",StringComparison.Ordinal);path=path.Parent){
            if(!File.Exists(Path.Combine(path.FullName,"class"))||!File.Exists(Path.Combine(path.FullName,"vendor"))||
                !File.Exists(Path.Combine(path.FullName,"device"))||!System.Text.RegularExpressions.Regex.IsMatch(path.Name,@"^[0-9a-fA-F]{4}:[0-9a-fA-F]{2}:[0-9a-fA-F]{2}\.[0-7]$")){continue;}
            var vendor=File.ReadAllText(Path.Combine(path.FullName,"vendor")).Trim();
            var device=File.ReadAllText(Path.Combine(path.FullName,"device")).Trim();
            var category=File.ReadAllText(Path.Combine(path.FullName,"class")).Trim();
            var label=category.StartsWith("0x0108",StringComparison.Ordinal)?"NVMe コントローラー":
                category.StartsWith("0x0106",StringComparison.Ordinal)?"SATA コントローラー":"PCIe";
            chain.Add(("pci:"+path.Name,label+" "+path.Name,vendor=="0x8086"&&device.Length==6?device[2..]:null));
        }
        string? parent=null;
        foreach(var item in chain.AsEnumerable().Reverse()){
            parent=AddController(nodes,item.Id,item.Label,item.Product,parent,"Linux sysfs");
        }
        return parent;
    }

    private static string AddController(Dictionary<string,ResourceLane> nodes,string id,string label,string? product,string? parent,string source){
        // PCI 機能の所属は資料で識別し、実装機器の親子関係は OS で取得する。
        var owner=product?.ToUpperInvariant() switch{
            "A70D" or "A74D"=>("pci:processor","CPU 内蔵 PCIe",ProcessorSource),
            "7A37" or "7A3C" or "7A62"=>("pci:pch","チップセット PCH",ChipsetSource),
            _=>default
        };
        if(owner.Item1 is{} ownerId){
            const string cpu="pci:cpu";
            nodes.TryAdd(cpu,Lane(cpu,"CPU","IoController",null,ProcessorSource+" / "+ChipsetSource));
            nodes.TryAdd(ownerId,Lane(ownerId,owner.Item2!,"IoController",cpu,
                ownerId=="pci:pch"?"DMI / "+owner.Item3:owner.Item3!));
            parent=ownerId;
            source+=" / "+owner.Item3;
        }
        nodes.TryAdd(id,Lane(id,label,"IoController",parent,source));
        return id;
    }

    private static ResourceLane Lane(string id,string label,string kind,string? parent,string source,string? volume=null){
        var topology=new Dictionary<string,string>{{"Source",source}};
        if(volume is not null){topology.Add("Volume",volume);}
        return new(id,label,kind,"Host","Topology","",parent,Topology:topology);
    }

    [StructLayout(LayoutKind.Sequential)]private struct DeviceInterface{internal uint Size;internal Guid Class;internal uint Flags;internal IntPtr Reserved;}
    [StructLayout(LayoutKind.Sequential)]private struct DeviceInfo{internal uint Size;internal Guid Class;internal uint Node;internal IntPtr Reserved;}
    [StructLayout(LayoutKind.Sequential)]private struct DiskNumber{internal uint Type,Number,Partition;}
    [DllImport("setupapi.dll",ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid guid,IntPtr enumerator,IntPtr window,uint flags);
    [DllImport("setupapi.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr devices,IntPtr device,ref Guid guid,uint index,ref DeviceInterface entry);
    [DllImport("setupapi.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr devices,ref DeviceInterface entry,IntPtr detail,uint length,out uint required,ref DeviceInfo info);
    [DllImport("setupapi.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr attributes,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file,uint code,IntPtr input,uint inputLength,out DiskNumber number,uint outputLength,out uint returned,IntPtr overlapped);
    [DllImport("cfgmgr32.dll",ExactSpelling=true)]
    private static extern int CM_Get_Parent(out uint parent,uint node,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int CM_Get_Device_IDW(uint node,StringBuilder buffer,int length,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int CM_Get_DevNode_Registry_PropertyW(uint node,uint property,out uint kind,[Out]byte[] buffer,ref uint length,uint flags);
}
