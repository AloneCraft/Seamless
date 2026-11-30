using System;
using System.IO;
using Garnet.common;
using Tsavorite.core;

namespace Seamless.Collections.Tsavorite.Scans;

internal sealed class IndexScan<TStoreFunctions,TAllocator>:IDisposable
    where TStoreFunctions:IStoreFunctions
    where TAllocator:IAllocator<TStoreFunctions>{
    private readonly TsavoriteKV<TStoreFunctions,TAllocator> store;
    private readonly TsavoriteKV<TStoreFunctions,TAllocator>.IndexChainCursor index;
    private readonly SpanByteScanIterator<TStoreFunctions,TAllocator> record;
    private SpanByteScanIterator<TStoreFunctions,TAllocator>? newerRecord;
    private readonly long untilAddress;
    private readonly IndexedScanNumaSamples? numaSamples;
    private long bucket;
    private ushort tag;
    private long address;
    private long chainHead;

    internal IndexScan(TsavoriteKV<TStoreFunctions,TAllocator> store,long untilAddress=-1,long startBucket=0,long endBucket=long.MaxValue,
        IndexedScanNumaSamples? numaSamples=null){
        this.store=store;
        this.numaSamples=numaSamples;
        this.untilAddress=untilAddress<0?store.Log.TailAddress:untilAddress;
        this.index=store.OpenIndexChainCursor(startBucket,endBucket);
        try{
            this.record=store.OpenIndexedRecordReader();
        }catch{this.index.Dispose();throw;}
    }

    internal bool Next<TScanFunctions>(ref TScanFunctions functions) where TScanFunctions:IScanIteratorFunctions{
        var begin=this.store.Log.BeginAddress;
        if(!functions.OnStart(begin,this.untilAddress)){return false;}
        long accepted=0;
        try{
            while(true){
                if(this.address<begin){
                    if(!this.index.MoveNext(out this.bucket,out this.tag,out this.address,this.numaSamples?.Overflow)){break;}
                    this.chainHead=this.address;
                }
                var candidate=this.address;
                if(!this.ReadCandidate(candidate)){
                    this.address=0;
                    continue;
                }
                var info=this.record.Info;
                this.address=info.PreviousAddress;
                if(this.address>=candidate){throw new InvalidDataException("A hash index chain must link to an earlier record.");}
                if(candidate>=this.untilAddress||info.Invalid||info.Tombstone){continue;}
                var key=this.record.Key;
                if(!this.index.Owns(this.bucket,this.tag,(FixedSpanByteKey)key)||this.HasNewerKey(key,candidate)){continue;}
                if(!functions.Reader(in this.record,this.record.CurrentMetadata,accepted,out var result)){break;}
                if((result&CursorRecordResult.Accept)!=0){accepted++;}
                if((result&CursorRecordResult.RetryLastRecord)!=0){this.address=candidate;}
                if((result&CursorRecordResult.EndBatch)!=0){
                    functions.OnStop(true,accepted);
                    return true;
                }
            }
            functions.OnStop(false,accepted);
            return false;
        }catch(Exception exception){
            functions.OnException(exception,accepted);
            throw;
        }
    }

    private bool ReadCandidate(long address){
        bool read;
        if(this.numaSamples is{} samples&&samples.TryReserveRead()){
            read=this.record.TryReadIndexedRecord(address,out var node);
            samples.RecordRead(read,node);
        }else{
            read=this.record.TryReadIndexedRecord(address);
        }
        this.ObservePossibleDiskRead(address);
        return read;
    }

    private void ObservePossibleDiskRead(long address){
        // HeadAddress は前進のみ。読み取り後の境界を使い、並行退避の可能性も拾う。
        if(this.numaSamples is{NeedsDiskCheck:true} samples&&address<this.store.Log.HeadAddress){samples.MarkPossibleDiskRead();}
    }

    private bool HasNewerKey(ReadOnlySpan<byte> key,long candidate){
        var newer=this.chainHead;
        while(newer>candidate){
            this.newerRecord??=this.store.OpenIndexedRecordReader();
            if(!this.newerRecord.TryReadIndexedRecord(newer)){
                throw new InvalidDataException("An earlier index chain record could not be read again.");
            }
            this.ObservePossibleDiskRead(newer);
            var info=this.newerRecord.Info;
            if(newer<this.untilAddress&&!info.Invalid&&this.newerRecord.Key.SequenceEqual(key)){return true;}
            if(info.PreviousAddress>=newer){throw new InvalidDataException("A hash index chain must link to an earlier record.");}
            newer=info.PreviousAddress;
        }
        return false;
    }

    public void Dispose(){
        try{this.newerRecord?.Dispose();}
        finally{try{this.record.Dispose();}finally{this.index.Dispose();}}
    }
}
