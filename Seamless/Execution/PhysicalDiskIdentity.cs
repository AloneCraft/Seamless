using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Seamless.Execution;

/// <summary>Resolves a storage directory to the local disks backing its actual volume.</summary>
internal static class PhysicalDiskIdentity{
    private const uint OpenExisting=3;
    private const uint BackupSemantics=0x02000000;
    private const uint VolumeNameGuid=1;
    private const uint GetVolumeDiskExtents=0x00560000;
    private const uint StorageQueryProperty=0x002D1400;

    internal static IReadOnlySet<string>? Resolve(string directory,bool stable=false){
        if(OperatingSystem.IsLinux()){return ResolveLinux(directory,stable);}
        if(!OperatingSystem.IsWindows()||!Environment.Is64BitProcess){return null;}
        using var file=CreateFile(directory,0,7,IntPtr.Zero,OpenExisting,BackupSemantics,IntPtr.Zero);
        if(file.IsInvalid){return null;}

        // Open the directory normally so Windows follows the same junctions and mount points as the store.
        var path=new char[32768];
        var length=GetFinalPathNameByHandle(file,path,(uint)path.Length,VolumeNameGuid);
        if(length==0||length>=path.Length){return null;}
        var finalPath=path.AsSpan(0,(int)length);
        if(!finalPath.StartsWith(@"\\?\Volume{",StringComparison.OrdinalIgnoreCase)){return null;}
        var volumeEnd=finalPath.IndexOf('}');
        if(volumeEnd<0){return null;}
        using var volume=CreateFile(finalPath[..(volumeEnd+1)].ToString(),0,7,IntPtr.Zero,OpenExisting,0,IntPtr.Zero);
        if(volume.IsInvalid){return null;}

        // The structure aligns DISK_EXTENT to eight bytes on 64-bit Windows.
        const int headerSize=8;
        const int extentSize=24;
        var extents=new byte[headerSize+extentSize*128];
        if(!DeviceIoControl(volume,GetVolumeDiskExtents,null,0,extents,extents.Length,out var returned,IntPtr.Zero)||returned<headerSize){return null;}
        var count=BinaryPrimitives.ReadInt32LittleEndian(extents);
        if(count<=0||count>(returned-headerSize)/extentSize){return null;}
        var disks=new HashSet<string>(StringComparer.Ordinal);
        for(var index=0;index<count;index++){
            var number=BinaryPrimitives.ReadUInt32LittleEndian(extents.AsSpan(headerSize+index*extentSize));
            var id=DirectDiskId(number,stable);
            if(id is null){return null;}
            disks.Add(id);
        }
        return disks;
    }

    private static IReadOnlySet<string>? ResolveLinux(string directory,bool stable){
        try{
            var full=RealPath(directory,IntPtr.Zero);
            if(full==IntPtr.Zero){return null;}
            string path;
            try{path=Marshal.PtrToStringUTF8(full)!;}
            finally{Free(full);}

            string? device=null;
            var longest=0;
            foreach(var line in File.ReadLines("/proc/self/mountinfo")){
                var fields=line.Split(' ');
                if(fields.Length<6){continue;}
                var mount=fields[4].Replace("\\040"," ",StringComparison.Ordinal).Replace("\\011","\t",StringComparison.Ordinal)
                    .Replace("\\012","\n",StringComparison.Ordinal).Replace("\\134","\\",StringComparison.Ordinal);
                if(mount.Length<longest||!(path==mount||path.StartsWith(mount.TrimEnd('/')+"/",StringComparison.Ordinal))){continue;}
                longest=mount.Length;
                device=fields[2];
            }
            if(device is null||new DirectoryInfo(Path.Combine("/sys/dev/block",device)).ResolveLinkTarget(true) is not DirectoryInfo block){return null;}

            var disks=new HashSet<string>(StringComparer.Ordinal);
            return ResolveLinuxBlock(block,disks,new(StringComparer.Ordinal),stable)&&disks.Count!=0?disks:null;
        }catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
    }

    private static bool ResolveLinuxBlock(DirectoryInfo block,HashSet<string> disks,HashSet<string> parents,bool stable){
        if(File.Exists(Path.Combine(block.FullName,"partition"))){
            if(block.Parent is not{} disk){return false;}
            block=disk;
        }
        if(!parents.Add(block.FullName)){return false;}
        try{
            var slaves=Path.Combine(block.FullName,"slaves");
            var hasSlaves=false;
            if(Directory.Exists(slaves)){
                foreach(var item in new DirectoryInfo(slaves).EnumerateDirectories()){
                    hasSlaves=true;
                    if(item.ResolveLinkTarget(true) is not DirectoryInfo slave||!ResolveLinuxBlock(slave,disks,parents,stable)){return false;}
                }
            }
            if(hasSlaves){return true;}
            if(block.FullName.StartsWith("/sys/devices/virtual/",StringComparison.Ordinal)){return false;}
            var identity=File.ReadAllText(Path.Combine(block.FullName,"dev")).Trim();
            if(identity.Length==0){return false;}
            if(stable){
                var persistent=new[]{"wwid","device/wwid","device/serial","serial"}
                    .Select(name=>Path.Combine(block.FullName,name)).Where(File.Exists)
                    .Select(name=>File.ReadAllText(name).Trim()).FirstOrDefault(value=>value.Length!=0);
                if(persistent is null){return false;}
                identity+=":"+persistent;
            }
            disks.Add("linux-block:"+identity);
            return true;
        }finally{parents.Remove(block.FullName);}
    }

    private static string? DirectDiskId(uint number,bool stable){
        using var disk=CreateFile(@"\\.\PhysicalDrive"+number.ToString(CultureInfo.InvariantCulture),0,7,IntPtr.Zero,OpenExisting,0,IntPtr.Zero);
        if(disk.IsInvalid){return null;}
        // StorageDeviceProperty, PropertyStandardQuery. A virtual, RAID or network device does not identify its backing disks.
        var query=new byte[12];
        var descriptor=new byte[1024];
        if(!DeviceIoControl(disk,StorageQueryProperty,query,query.Length,descriptor,descriptor.Length,out var returned,IntPtr.Zero)||returned<32){return null;}
        var bus=BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(28));
        if(bus is not (2 or 3 or 7 or 10 or 11 or 12 or 13 or 17 or 18 or 19)){return null;}
        var identity="windows-disk:"+number.ToString(CultureInfo.InvariantCulture);
        if(!stable){return identity;}
        var offset=BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(24));
        if(offset<32||offset>=returned){return null;}
        var end=Array.IndexOf(descriptor,(byte)0,offset,returned-offset);
        if(end<=offset){return null;}
        var serial=Encoding.Latin1.GetString(descriptor,offset,end-offset).Trim();
        return serial.Length==0?null:identity+":"+serial;
    }

    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern SafeFileHandle CreateFile(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);

    [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle,[Out]char[] path,uint size,uint flags);

    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle,uint code,byte[]? input,int inputLength,[Out]byte[] output,int outputLength,out int returned,IntPtr overlapped);

    [DllImport("libc",EntryPoint="realpath",SetLastError=true)]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)]string path,IntPtr buffer);

    [DllImport("libc",EntryPoint="free")]
    private static extern void Free(IntPtr buffer);
}
