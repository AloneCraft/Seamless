using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
namespace Seamless.Execution;
/// <summary>PC の空いているメモリ。OS がファイルの中身を載せておける量の目安にする。</summary>
internal static class PhysicalMemory{
    [StructLayout(LayoutKind.Sequential)]private struct Status{
        public uint Length;
        public uint Load;
        public ulong Total;
        public ulong Available;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
    [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool GlobalMemoryStatusEx(ref Status status);
    /// <summary>調べられなければ、この実行環境が使える全体の量。</summary>
    internal static long AvailableBytes{
        get{
            if(OperatingSystem.IsWindows()){
                var status=new Status{Length=(uint)Marshal.SizeOf<Status>()};
                if(GlobalMemoryStatusEx(ref status)){
                    return (long)status.Available;
                }else{
                }
            }else if(OperatingSystem.IsLinux()){
                try{
                    foreach(var line in File.ReadLines("/proc/meminfo")){
                        if(line.StartsWith("MemAvailable:",StringComparison.Ordinal)){
                            // コンテナーの上限は、ここには出ない
                            var kilobytes=long.Parse(line.AsSpan(13).Trim(" kB"),CultureInfo.InvariantCulture);
                            return Math.Min(kilobytes<<10,GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
                        }else{
                        }
                    }
                }catch(Exception error) when(error is IOException or UnauthorizedAccessException or FormatException){
                }
            }else{
            }
            return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        }
    }
}
