using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Seamless.Collections;
using Seamless.Execution;
using global::Tsavorite.core;

namespace Seamless.Database;

/// <summary>費用モデルの基礎値として、既存の直接読取経路で順次・ランダム読取を計測する。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class StorageReadCalibrationBenchmark{
    private const int ページのバイト数=4096;
    private const int 大きい要求のバイト数=65536;
    private const int 要求数=1024;
    private const int 定常試行の組数=6;
    private const int 乱数シード=7417;

    public sealed record Result(int SchemaVersion,Guid ComparisonId,DateTimeOffset StartedAt,DateTimeOffset FinishedAt,
        string Measurement,string RuntimeIdentity,Guid BenchmarkModuleId,string ProbeDirectory,string[]? PhysicalDeviceIds,
        string OperatingSystem,string Architecture,int LogicalProcessors,long FileBytes,int QueueDepth,int Seed,
        string FileCache,string DeviceCache,Trial[] Trials,UnitCost[] SteadyCosts){
        public string? DeviceType{get;init;}
        public uint? DeviceSectorBytes{get;init;}
        public string? IssueSchedule{get;init;}
    }

    public sealed record Trial(Guid ExecutionId,int Pair,StorageAccessPattern Pattern,int RequestBytes,
        long ReadRequests,long ReadBytes,double ElapsedMilliseconds,double IoCallMilliseconds,
        double MedianIoCallMilliseconds,double P95IoCallMilliseconds,double BytesPerSecond){
        public int RequestedQueueDepth{get;init;}=1;
        public int PeakInFlight{get;init;}=1;
    }

    public sealed record UnitCost(StorageAccessPattern Pattern,int RequestBytes,int SteadyTrials,
        double MedianIoCallMillisecondsPerRequest,double MinimumIoCallMillisecondsPerRequest,double MaximumIoCallMillisecondsPerRequest,
        double MedianBytesPerSecond){
        public int RequestedQueueDepth{get;init;}=1;
        public int MinimumPeakInFlight{get;init;}=1;
        public int MaximumPeakInFlight{get;init;}=1;
    }

    public static Result Measure(string directory,CancellationToken cancellation=default)=>ストレージを計測する(directory,false,cancellation);

    /// <summary>通常のファイル保存テーブルと同じTsavoriteのログデバイスを計測する。</summary>
    public static Result MeasureTsavorite(string directory,CancellationToken cancellation=default)=>ストレージを計測する(directory,true,cancellation);

    private static Result ストレージを計測する(string 計測用ディレクトリ,bool Tsavoriteを使うか,CancellationToken 取消トークン){
        ArgumentException.ThrowIfNullOrWhiteSpace(計測用ディレクトリ,"directory");
        if(!OperatingSystem.IsWindows()){
            throw new PlatformNotSupportedException("The OS file cache bypass is available on Windows.");
        }
        var 計測ディレクトリ=Path.GetFullPath(計測用ディレクトリ);
        if(!Directory.Exists(計測ディレクトリ)){throw new DirectoryNotFoundException("The storage benchmark requires an existing scratch directory.");}
        取消トークン.ThrowIfCancellationRequested();
        var 物理ディスク一覧=PhysicalDiskIdentity.Resolve(計測ディレクトリ,stable:true)?.Order(StringComparer.Ordinal).ToArray();
        var 校正開始時刻=DateTimeOffset.UtcNow;
        var 比較ID=Guid.NewGuid();
        var 計測ファイルのパス=Path.Combine(計測ディレクトリ,"seamless-storage-calibration-"+比較ID.ToString("N")+".bin");
        var 計測ファイルのバイト数=大きい要求のバイト数*要求数;
        var タグのバイト数=Tsavoriteを使うか?512:ページのバイト数;
        var 照合用のタグ=new ulong[計測ファイルのバイト数/タグのバイト数];
        var バッファ=new byte[大きい要求のバイト数];
        var 乱数生成器=new Random(乱数シード);
        var 連続読取位置=Enumerable.Range(0,要求数).ToArray();
        var ランダム読取位置=new int[要求数];
        var 読取時間=new long[要求数];
        var 試行一覧=new List<Trial>();
        string? デバイスの種類=null;
        uint? セクターのバイト数=null;
        var 計測ファイルを作成したか=false;
        try{
            using(var 書込器=new FileStream(計測ファイルのパス,FileMode.CreateNew,FileAccess.Write,FileShare.None,大きい要求のバイト数,FileOptions.SequentialScan)){
                計測ファイルを作成したか=true;
                for(var オフセット=0;オフセット<計測ファイルのバイト数;オフセット+=バッファ.Length){
                    取消トークン.ThrowIfCancellationRequested();
                    乱数生成器.NextBytes(バッファ);
                    for(var ページ=0;ページ<バッファ.Length;ページ+=タグのバイト数){
                        照合用のタグ[(オフセット+ページ)/タグのバイト数]=照合タグを取得する(バッファ.AsSpan(ページ,タグのバイト数));
                    }
                    書込器.Write(バッファ);
                }
                書込器.Flush(flushToDisk:true);
            }
            if(Tsavoriteを使うか){
                using var ログデバイス=Devices.CreateLogDevice(計測ファイルのパス,readOnly:true);
                if(ログデバイス is not LocalStorageDevice||ログデバイス.SectorSize==0||512%ログデバイス.SectorSize!=0){
                    throw new NotSupportedException("The default Tsavorite device does not support aligned native 512-byte reads.");
                }
                デバイスの種類=ログデバイス.GetType().Name;
                セクターのバイト数=ログデバイス.SectorSize;
                ログデバイス.Initialize(-1,omitSegmentIdFromFilename:true);
                using var 読取器=new Tsavoriteの一括読取器(ログデバイス);
                計測系列を実行する([512,1024,ページのバイト数],2,(要求バイト数,同時発行数,計測の組番号,読取パターン,ブロック一覧,開始オフセット)=>
                    Tsavoriteで計測する(読取器,要求バイト数,同時発行数,計測の組番号,読取パターン,ブロック一覧,開始オフセット));
            }else{
                var ストレージ設定=new StorageTuning(FileAccess.Read,StorageAccessPattern.Auto,StorageBufferingMode.Unbuffered,
                    StorageBufferSizeStrategy.Explicit,大きい要求のバイト数);
                using var ストリーム=new NativeUnbufferedStream(計測ファイルのパス,FileMode.Open,FileAccess.Read,FileShare.Read,ストレージ設定);
                計測系列を実行する([ページのバイト数,大きい要求のバイト数],1,(要求バイト数,_,計測の組番号,読取パターン,ブロック一覧,開始オフセット)=>
                    無バッファ読取を計測する(ストリーム,要求バイト数,計測の組番号,読取パターン,ブロック一覧,開始オフセット));
            }
            var 読取単価一覧=試行一覧.Where(読取試行=>読取試行.Pair>0).GroupBy(読取試行=>(読取試行.Pattern,読取試行.RequestBytes,読取試行.RequestedQueueDepth)).Select(同じ条件の試行群=>{
                var 入出力時間=同じ条件の試行群.Select(読取試行=>読取試行.IoCallMilliseconds/読取試行.ReadRequests).Order().ToArray();
                var 速度一覧=同じ条件の試行群.Select(読取試行=>読取試行.BytesPerSecond).Order().ToArray();
                return new UnitCost(同じ条件の試行群.Key.Pattern,同じ条件の試行群.Key.RequestBytes,入出力時間.Length,中央値を取得する(入出力時間),入出力時間[0],入出力時間[^1],中央値を取得する(速度一覧)){
                    RequestedQueueDepth=同じ条件の試行群.Key.RequestedQueueDepth,MinimumPeakInFlight=同じ条件の試行群.Min(読取試行=>読取試行.PeakInFlight),
                    MaximumPeakInFlight=同じ条件の試行群.Max(読取試行=>読取試行.PeakInFlight)
                };
            }).ToArray();
            return new(1,比較ID,校正開始時刻,DateTimeOffset.UtcNow,Tsavoriteを使うか?"TsavoriteDefaultNativeRead":"PersistedUnbufferedRead",
                ProfileEvidence.Current.LibraryVersion,typeof(StorageReadCalibrationBenchmark).Module.ModuleVersionId,計測ディレクトリ,物理ディスク一覧,
                RuntimeInformation.OSDescription,RuntimeInformation.ProcessArchitecture.ToString(),Environment.ProcessorCount,
                計測ファイルのバイト数,Tsavoriteを使うか?2:1,乱数シード,"Bypassed","Unknown",試行一覧.ToArray(),読取単価一覧){
                    DeviceType=デバイスの種類,DeviceSectorBytes=セクターのバイト数,IssueSchedule=Tsavoriteを使うか?"WaitForBatch":"Blocking"
                };
        }finally{
            if(計測ファイルを作成したか){File.Delete(計測ファイルのパス);}
        }

        void 計測系列を実行する(int[] サイズ一覧,int 最大の深さ,Action<int,int,int,StorageAccessPattern,int[],int> 読取処理){
            var 順序=new Random(乱数シード+1);
            foreach(var 要求バイト数 in サイズ一覧){
                for(var 計測の組番号=0;計測の組番号<=定常試行の組数;計測の組番号++){
                    var 計測範囲のバイト数=要求バイト数*要求数;
                    var 開始オフセット=(計測の組番号%(計測ファイルのバイト数/計測範囲のバイト数))*計測範囲のバイト数;
                    連続読取位置.CopyTo(ランダム読取位置,0);
                    順序.Shuffle(ランダム読取位置.AsSpan());
                    for(var 手順番号=0;手順番号<最大の深さ;手順番号++){
                        var 同時発行数=計測の組番号%2==0?1+手順番号:最大の深さ-手順番号;
                        if(計測の組番号%2==1){
                            読取処理(要求バイト数,同時発行数,計測の組番号,StorageAccessPattern.Random,ランダム読取位置,開始オフセット);
                            読取処理(要求バイト数,同時発行数,計測の組番号,StorageAccessPattern.Sequential,連続読取位置,開始オフセット);
                        }else{
                            読取処理(要求バイト数,同時発行数,計測の組番号,StorageAccessPattern.Sequential,連続読取位置,開始オフセット);
                            読取処理(要求バイト数,同時発行数,計測の組番号,StorageAccessPattern.Random,ランダム読取位置,開始オフセット);
                        }
                    }
                }
            }
        }

        void 無バッファ読取を計測する(NativeUnbufferedStream 観測したストリーム,int 観測した要求バイト数,int 観測した計測の組番号,StorageAccessPattern 観測した読取パターン,int[] 観測したブロック一覧,int 観測した開始オフセット){
            var 実行回数=new WorkKeyComparisonCounters();
            var 直前の値=WorkKeyComparison.Counters;
            long 開始位置=0,終端=0;
            try{
                WorkKeyComparison.Counters=実行回数;
                開始位置=Stopwatch.GetTimestamp();
                for(var 位置=0;位置<観測したブロック一覧.Length;位置++){
                    取消トークン.ThrowIfCancellationRequested();
                    var オフセット=観測した開始オフセット+観測したブロック一覧[位置]*観測した要求バイト数;
                    var 変更前=実行回数.DirectReadTicks;
                    if(観測したストリーム.ReadAt(オフセット,バッファ.AsSpan(0,観測した要求バイト数))!=観測した要求バイト数){
                        throw new InvalidDataException("The storage benchmark returned a short read.");
                    }
                    読取時間[位置]=実行回数.DirectReadTicks-変更前;
                    読取内容を照合する(バッファ.AsSpan(0,観測した要求バイト数),オフセット);
                }
                終端=Stopwatch.GetTimestamp();
            }finally{
                WorkKeyComparison.Counters=直前の値;
            }
            if(実行回数.DirectReadRequests!=観測したブロック一覧.Length||実行回数.DirectReadBytes!=(long)観測したブロック一覧.Length*観測した要求バイト数){
                throw new NotSupportedException("The requested storage block size does not match the direct I/O alignment.");
            }
            試行結果を記録する(観測した要求バイト数,1,1,観測した計測の組番号,観測した読取パターン,実行回数.DirectReadBytes,Stopwatch.GetElapsedTime(開始位置,終端));
        }

        void Tsavoriteで計測する(Tsavoriteの一括読取器 観測した読取器,int 観測した要求バイト数,int 観測した同時発行数,int 観測した計測の組番号,StorageAccessPattern 観測した読取パターン,int[] 観測したブロック一覧,int 観測した開始オフセット){
            観測した読取器.ピークを初期化する();
            long バイト数=0;
            var 開始位置=Stopwatch.GetTimestamp();
            for(var 位置=0;位置<観測したブロック一覧.Length;位置+=観測した同時発行数){
                取消トークン.ThrowIfCancellationRequested();
                var 発行件数=0;
                try{
                    for(;発行件数<観測した同時発行数;発行件数++){
                        観測した読取器.読取を発行する(発行件数,観測した開始オフセット+観測したブロック一覧[位置+発行件数]*観測した要求バイト数,観測した要求バイト数);
                    }
                }finally{
                    // 取消や発行失敗時も、完了通知が済むまで読み込み先を返さない。
                    for(var 枠=0;枠<発行件数;枠++){観測した読取器.完了を待つ(枠);}
                }
                for(var 枠=0;枠<発行件数;枠++){
                    var 完了済み=観測した読取器.完了した読取を取得する(枠,観測した要求バイト数);
                    読取時間[位置+枠]=完了済み.Ticks;
                    バイト数+=完了済み.完了バイト数;
                    読取内容を照合する(観測した読取器.読取内容を取得する(枠,観測した要求バイト数),観測した開始オフセット+観測したブロック一覧[位置+枠]*観測した要求バイト数);
                }
            }
            試行結果を記録する(観測した要求バイト数,観測した同時発行数,観測した読取器.発行数のピーク,観測した計測の組番号,観測した読取パターン,バイト数,Stopwatch.GetElapsedTime(開始位置));
        }

        void 読取内容を照合する(ReadOnlySpan<byte> 本文,int 観測したオフセット){
            for(var ページ=0;ページ<本文.Length;ページ+=タグのバイト数){
                if(照合タグを取得する(本文.Slice(ページ,タグのバイト数))!=照合用のタグ[(観測したオフセット+ページ)/タグのバイト数]){
                    throw new InvalidDataException("Sequential and random storage reads did not return the prepared data.");
                }
            }
        }

        void 試行結果を記録する(int 観測した要求バイト数,int 観測した同時発行数,int 最大値,int 観測した計測の組番号,StorageAccessPattern 観測した読取パターン,long 観測したバイト数,TimeSpan 経過時間){
            var 経過刻み=読取時間.Sum();
            if(経過時間<=TimeSpan.Zero||経過刻み<=0){throw new InvalidOperationException("The direct read time is unavailable.");}
            Array.Sort(読取時間);
            var 経過時間の中央値=(読取時間[(読取時間.Length-1)/2]+読取時間[読取時間.Length/2])/2.0;
            var 上位五パーセント境界の刻み=読取時間[(読取時間.Length*95+99)/100-1];
            試行一覧.Add(new(Guid.NewGuid(),観測した計測の組番号,観測した読取パターン,観測した要求バイト数,要求数,観測したバイト数,経過時間.TotalMilliseconds,ミリ秒に換算する(経過刻み),
                ミリ秒に換算する(経過時間の中央値),ミリ秒に換算する(上位五パーセント境界の刻み),観測したバイト数/経過時間.TotalSeconds){RequestedQueueDepth=観測した同時発行数,PeakInFlight=最大値});
        }
    }

    private static ulong 照合タグを取得する(ReadOnlySpan<byte> ページ)=>
        BinaryPrimitives.ReadUInt64LittleEndian(ページ)^BinaryPrimitives.ReadUInt64LittleEndian(ページ[^sizeof(ulong)..]);

    private static double ミリ秒に換算する(double 刻み数)=>刻み数*1000/Stopwatch.Frequency;
    private static double 中央値を取得する(double[] 整列済み)=>(整列済み[(整列済み.Length-1)/2]+整列済み[整列済み.Length/2])/2;

    private sealed unsafe class Tsavoriteの一括読取器:IDisposable{
        private readonly IDevice デバイス;
        private readonly 読取枠[] 読取枠一覧;
        private readonly byte* バッファー;
        private int 未完了の要求数;
        private int 同時発行数のピーク;

        internal Tsavoriteの一括読取器(IDevice デバイス){
            this.デバイス=デバイス;
            this.読取枠一覧=[new(this),new(this)];
            // 512 Bの読取でも、渡すメモリの先頭はファイルの物理整列に合わせる。
            this.バッファー=(byte*)NativeMemory.AlignedAlloc(2*ページのバイト数,ページのバイト数);
            if(this.バッファー is null){throw new OutOfMemoryException();}
        }

        internal int 発行数のピーク=>Volatile.Read(ref this.同時発行数のピーク);
        internal void ピークを初期化する()=>Volatile.Write(ref this.同時発行数のピーク,0);
        internal void 読取を発行する(int 枠番号,int ファイル位置,int 読取幅){
            var 枠=this.読取枠一覧[枠番号];
            枠.開始時刻=Stopwatch.GetTimestamp();
            var 処理中の要求=Interlocked.Increment(ref this.未完了の要求数);
            if(処理中の要求>this.発行数のピーク){Volatile.Write(ref this.同時発行数のピーク,処理中の要求);}
            try{
                this.デバイス.ReadAsync((ulong)ファイル位置,(IntPtr)(this.バッファー+枠番号*ページのバイト数),(uint)読取幅,読取完了を記録する,枠);
            }catch{
                Interlocked.Decrement(ref this.未完了の要求数);
                throw;
            }
        }

        internal void 完了を待つ(int 枠番号)=>this.読取枠一覧[枠番号].完了通知.Wait();

        internal (long Ticks,uint 完了バイト数) 完了した読取を取得する(int 枠番号,int 期待バイト数){
            var 枠=this.読取枠一覧[枠番号];
            if(枠.エラー番号!=0||枠.読取例外 is not null){throw new IOException($"Tsavorite read failed ({枠.エラー番号}).",枠.読取例外);}
            if(枠.完了バイト数!=期待バイト数){throw new InvalidDataException("The Tsavorite device reported a short read.");}
            return (枠.完了までの刻み,枠.完了バイト数);
        }

        internal ReadOnlySpan<byte> 読取内容を取得する(int 枠番号,int 読取幅)=>new(this.バッファー+枠番号*ページのバイト数,読取幅);

        public void Dispose(){
            NativeMemory.AlignedFree(this.バッファー);
            foreach(var 枠 in this.読取枠一覧){枠.完了通知.Dispose();}
        }

        private static void 読取完了を記録する(uint エラー,uint 完了バイト数,object 読取のコンテキスト,Exception 失敗の例外){
            var 枠=(読取枠)読取のコンテキスト;
            枠.完了までの刻み=Stopwatch.GetTimestamp()-枠.開始時刻;
            枠.エラー番号=エラー;
            枠.完了バイト数=完了バイト数;
            枠.読取例外=失敗の例外;
            Interlocked.Decrement(ref 枠.一括読取器.未完了の要求数);
            枠.完了通知.Release();
        }

        private sealed class 読取枠(Tsavoriteの一括読取器 親の読取器){
            internal readonly Tsavoriteの一括読取器 一括読取器=親の読取器;
            internal readonly SemaphoreSlim 完了通知=new(0,1);
            internal long 開始時刻,完了までの刻み;
            internal uint エラー番号,完了バイト数;
            internal Exception? 読取例外;
        }
    }
}
