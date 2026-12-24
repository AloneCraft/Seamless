using EqualityEmpty = Seamless.Collections.Tsavorite.EqualityEmpty;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpanByteStoreAllocator = Tsavorite.core.SpanByteAllocator<
    Tsavorite.core.StoreFunctions<
        Tsavorite.core.SpanByteComparer,
        Tsavorite.core.DefaultRecordTriggers
    >
>;
using SpanByteStoreFunctions = Tsavorite.core.StoreFunctions<
    Tsavorite.core.SpanByteComparer,
    Tsavorite.core.DefaultRecordTriggers
>;
using Garnet.common;
using Seamless.Collections;
using Tsavorite.core;
namespace Seamless.Collections.Tsavorite;

public readonly record struct TsavoriteStorageDevicePair(IDevice LogDevice,IDevice ObjectLogDevice):IDisposable {
    public void Dispose() {
        this.ObjectLogDevice.Dispose();
        this.LogDevice.Dispose();
    }
}

public static class TsavoriteStorageDevices {
    public static TsavoriteStorageDevicePair CreatePair(
        string logPath,
        string objectLogPath,
        StorageTuning? tuning = null,
        bool preallocateFile = false,
        bool deleteOnClose = false,
        long capacity = -1,
        bool recoverDevice = false,
        bool readOnly = false,
        int numCompletionThreads = 0) {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectLogPath);

        var actualTuning = tuning??StorageTuning.Default;
        var logDevice = Create(logPath,actualTuning,preallocateFile,deleteOnClose,capacity,recoverDevice,readOnly,numCompletionThreads);
        try {
            var objectLogDevice = Create(objectLogPath,actualTuning,preallocateFile,deleteOnClose,capacity,recoverDevice,readOnly,numCompletionThreads);
            return new(logDevice,objectLogDevice);
        } catch {
            logDevice.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Windows の既定のデバイスは、番号を足して 260 文字を超えうる名前を断る。長い名前だけ、上限の無い書き方(\\?\)にする。
    /// </summary>
    internal static string DevicePath(string path) {
        const int limit = 260-11;
        if(!OperatingSystem.IsWindows()) {
            return path;
        }
        path=Path.GetFullPath(path);
        if(path.Length<=limit||path.StartsWith(@"\\?\",StringComparison.Ordinal)) {
            return path;
        }
        return path.StartsWith(@"\\",StringComparison.Ordinal) ? @"\\?\UNC\"+path[2..] : @"\\?\"+path;
    }

    public static IDevice Create(
        string path,
        StorageTuning tuning,
        bool preallocateFile = false,
        bool deleteOnClose = false,
        long capacity = -1,
        bool recoverDevice = false,
        bool readOnly = false,
        int numCompletionThreads = 0) {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var deviceType = tuning.AccessPattern==StorageAccessPattern.Random
            ? DeviceType.RandomAccess
            : DeviceType.FileStream;
        var disableFileBuffering = tuning.BufferingMode==StorageBufferingMode.Unbuffered;
        if(disableFileBuffering) {
            deviceType=DeviceType.Native;
        }

        return global::Tsavorite.core.Devices.CreateLogDevice(
            DevicePath(path),
            deviceType: deviceType,
            preallocateFile: preallocateFile,
            deleteOnClose: deleteOnClose,
            capacity: capacity,
            recoverDevice: recoverDevice,
            disableFileBuffering: disableFileBuffering,
            readOnly: readOnly,
            numCompletionThreads: numCompletionThreads);
    }
}
