using System;
using System.Buffers;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Seamless.Linq;
using System.IO;
using System.Buffers.Binary;
using Seamless.Execution;
namespace Seamless.Linq;
internal static class ExternalSort<T,TKey>{
    private readonly record struct Row(long Position,TKey Key,T Value);
    internal static IEnumerable<T> Sort(ExecutionScope scope,IEnumerable<T> source,Func<T,TKey> selector,IComparer<TKey> keyComparer,
        IQueryStorageSource? inputStorage=null,SequentialTemporaryFiles? sequentialFiles=null){
        using var metadata=scope.Budget.ReserveMemory(2048);
        using var memory=scope.Budget.ReserveMemory(0);
        var runs=new TemporaryFile?[64];
        var rows=new List<Row>();
        var comparer=Comparer<Row>.Create((x,y)=>{
            var comparison=keyComparer.Compare(x.Key,y.Key);
            if(comparison!=0){return comparison;}
            return x.Position.CompareTo(y.Position);
        });
        var canEncode=scope.Codecs.CanEncode<(long,TKey,T)>();
        global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)>? codec=null;
        if(canEncode){codec=scope.Codecs.Get<(long,TKey,T)>();}
        // 組み込みの値codecで同期読み取りする退避だけを、別の枝へ引き渡す。
        if(sequentialFiles is not null&&(!canEncode||!scope.Codecs.CanUseParallelCodec<(long,TKey,T)>())){sequentialFiles=null;}
        long position=0,values=0;
        TemporaryFile? final=null;
        string? spillRoot=null;
        var resolvedPlacement=false;
        try{
            foreach(var value in source){
                scope.ThrowIfUnavailable();
                var row=new Row(position,selector(value),value);
                position=checked(position+1);
                long size=96;
                if(codec is not null){size=checked(size+4L*codec.GetEncodedLength((row.Position,row.Key,row.Value)));}
                // 入力側の演算子も同じ親予算を使う。今の空きとこのバッファの予約から退避の境界を決める。
                var threshold=Math.Max(1,(scope.Budget.AvailableMemoryBytes+memory.Bytes)/3);
                if(rows.Count>0&&memory.Bytes+size+Unsafe.SizeOf<Row>()*2L>threshold){
                    AddRun(WriteRun(),runs,scope,codec!,comparer,spillRoot,sequentialFiles);
                }
                var capacity=rows.Capacity;
                if(rows.Count==capacity){capacity=Math.Max(4,checked(capacity*2));}
                var required=checked(values+size+capacity*(long)(Unsafe.SizeOf<Row>()+16));
                if(required>scope.Budget.MemoryLimitBytes){throw new ResourceLimitException(ResourceLimitKind.SingleElement,required,scope.Budget.MemoryLimitBytes);}
                memory.Resize(required);
                if(capacity!=rows.Capacity){rows.Capacity=capacity;}
                rows.Add(row);values+=size;
            }
            if(runs.All(static x=>x is null)){
                rows.Sort(comparer);
                foreach(var row in rows){scope.ThrowIfUnavailable();yield return row.Value;}
                yield break;
            }
            if(rows.Count>0){AddRun(WriteRun(),runs,scope,codec!,comparer,spillRoot,sequentialFiles);}
            foreach(var run in runs){
                if(run is null){continue;}
                if(final is null){final=run;}
                else{final=Merge(scope,final,run,codec!,comparer,spillRoot,sequentialFiles);}
            }
            if(final is not null){
                using var reader=new Cursor(scope,final,codec!);
                while(reader.MoveNext()){yield return reader.Current.Value;}
            }
        }finally{
            final?.Dispose();
            foreach(var run in runs){run?.Dispose();}
        }
        TemporaryFile WriteRun(){
            if(codec is null){throw new CodecUnavailableException(typeof((long,TKey,T)));}
            rows.Sort(comparer);
            var placement=resolvedPlacement?default:QuerySpillPlacement.SelectPlacement(inputStorage,scope.Budget,QuerySpillPlacement.OrderBy,
                QuerySpillPlacement.MergeRuns,scope.TemporaryDirectory,scope.Budget.MemoryLimitBytes,scope.Budget.TemporaryStorageLimitBytes);
            if(!resolvedPlacement){spillRoot=placement.Directory;}
            var file=scope.CreateTemporaryFile(spillRoot,sequentialFiles);
            try{
                if(!resolvedPlacement){
                    resolvedPlacement=true;
                    QuerySpillPlacement.RecordOpened("OrderBySpillPlacement",placement);
                }
                foreach(var row in rows){Write(scope,file,codec,row);}
                rows.Clear();rows.Capacity=0;values=0;memory.Resize(0);
                file.Position=0;return file;
            }catch{file.Dispose();throw;}
        }
    }
    private static void AddRun(TemporaryFile file,TemporaryFile?[] runs,ExecutionScope scope,global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)> codec,IComparer<Row> comparer,string? spillRoot,SequentialTemporaryFiles? sequentialFiles){
        try{
            for(var level=0;level<runs.Length;level++){
                if(runs[level] is null){runs[level]=file;return;}
                var previous=runs[level]!;
                runs[level]=null;
                file=Merge(scope,previous,file,codec,comparer,spillRoot,sequentialFiles);
            }
            throw new OverflowException("The number of sort runs exceeds Int64 capacity.");
        }catch{file.Dispose();throw;}
    }
    private static TemporaryFile Merge(ExecutionScope scope,TemporaryFile first,TemporaryFile second,global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)> codec,IComparer<Row> comparer,string? spillRoot,SequentialTemporaryFiles? sequentialFiles){
        TemporaryFile? output=null;
        try{
            output=scope.CreateTemporaryFile(spillRoot,sequentialFiles);
            using var left=new Cursor(scope,first,codec);
            using var right=new Cursor(scope,second,codec);
            var hasLeft=left.MoveNext();var hasRight=right.MoveNext();
            while(hasLeft||hasRight){
                scope.ThrowIfUnavailable();
                if(hasLeft&&(!hasRight||comparer.Compare(left.Current,right.Current)<=0)){
                    Write(scope,output,codec,left.Current);hasLeft=left.MoveNext();
                }else{
                    Write(scope,output,codec,right.Current);hasRight=right.MoveNext();
                }
            }
            output.Position=0;
            return output;
        }catch{output?.Dispose();throw;}
        finally{first.Dispose();second.Dispose();}
    }
    private static void Write(ExecutionScope scope,TemporaryFile file,global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)> codec,Row row){
        var tuple=(row.Position,row.Key,row.Value);
        var size=codec.GetEncodedLength(tuple);
        if(size is >=0 and <=128){
            var reserved=size+64L;
            if(reserved>scope.Budget.MemoryLimitBytes){
                throw new ResourceLimitException(ResourceLimitKind.SingleElement,reserved,scope.Budget.MemoryLimitBytes);
            }
            using var reservation=scope.Budget.ReserveMemory(reserved);
            Span<byte> record=stackalloc byte[size+sizeof(int)];
            var bytes=record[sizeof(int)..];
            bytes.Clear();
            scope.ThrowIfUnavailable();
            codec.Encode(tuple,bytes);
            BinaryPrimitives.WriteInt32LittleEndian(record,size);
            file.Write(record);
            return;
        }
        using var buffer=scope.Rent(size);
        codec.Encode(tuple,buffer.Memory.Span);
        WriteRecord(file,buffer.Memory.Span);
    }
    private static void WriteRecord(TemporaryFile file,ReadOnlySpan<byte> bytes){
        Span<byte> length=stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length,bytes.Length);
        file.Write(length);file.Write(bytes);
    }
    private struct Cursor:IDisposable{
        private readonly ExecutionScope scope;
        private readonly TemporaryFile file;
        private readonly long end;
        private readonly global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)> codec;
        private readonly ResourceReservation memory;
        public Cursor(ExecutionScope scope,TemporaryFile file,global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)> codec){
            this.scope=scope;this.file=file;this.codec=codec;
            file.Position=0;
            this.end=file.Length;
            this.memory=scope.Budget.ReserveMemory(0);
        }
        public Row Current{get;private set;}
        public bool MoveNext(){
            this.Current=default;this.memory.Resize(0);
            if(this.file.Position==this.end){return false;}
            Span<byte> prefix=stackalloc byte[4];this.file.ReadExactly(prefix);
            var length=BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if(length<0||length>this.end-this.file.Position){throw new InvalidDataException("Invalid sort record length.");}
            this.memory.Resize(checked(96+4L*length));
            if(length is >=0 and <=128){
                Span<byte> stackBuffer=stackalloc byte[length];
                this.file.ReadExactly(stackBuffer);
                var decoded=this.codec.Decode(stackBuffer);
                this.Current=new(decoded.Item1,decoded.Item2,decoded.Item3);
                return true;
            }
            using var buffer=this.scope.Rent(length);
            this.file.ReadExactly(buffer.Memory.Span);
            var decodedLarge=this.codec.Decode(buffer.Memory.Span);
            this.Current=new(decodedLarge.Item1,decodedLarge.Item2,decodedLarge.Item3);
            return true;
        }
        public void Dispose(){this.Current=default;this.memory.Dispose();}
    }
}
