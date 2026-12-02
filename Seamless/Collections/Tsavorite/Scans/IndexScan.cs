using System;
using System.Diagnostics;
using System.IO;
using Seamless.Execution;
using Garnet.common;
using Tsavorite.core;

namespace Seamless.Collections.Tsavorite.Scans;

internal sealed class IndexScan<TStoreFunctions,TAllocator>:IDisposable
    where TStoreFunctions:IStoreFunctions
    where TAllocator:IAllocator<TStoreFunctions>{
    private readonly TsavoriteKV<TStoreFunctions,TAllocator> store;
    private readonly TsavoriteKV<TStoreFunctions,TAllocator>.IndexChainCursor index;
    internal const string ReadAheadSwitch="Seamless.Tsavorite.IndexedReadAhead";
    internal const string DemandOnlyComparisonSwitch="Seamless.Tsavorite.CompareIndexedReadAheadDemandOnly";
    private static readonly ActivitySource activities=new("Seamless.Tsavorite.IndexScan");
    private readonly bool observe=activities.HasListeners();
    private readonly IndexedScanPageTimeline? pageTimeline;
    private readonly bool ownsPageTimeline;
    private SpanByteScanIterator<TStoreFunctions,TAllocator> record;
    private SpanByteScanIterator<TStoreFunctions,TAllocator>? spare;
    private readonly ResourceBudget? readAheadBudget;
    private readonly bool issueReadAhead;
    private ResourceReservation? spareReservation;
    private bool spareReservationDenied;
    private long protectedPageAddress=-1;
    private long issued,used,discarded;
    private long observedPage=-1;
    internal bool CanPrefetch=>this.readAheadBudget is not null;
    private SpanByteScanIterator<TStoreFunctions,TAllocator>? newerRecord;
    private readonly long untilAddress;
    private readonly IndexedScanNumaSamples? numaSamples;
    private long bucket;
    private ushort tag;
    private long address;
    private long chainHead;

    internal IndexScan(TsavoriteKV<TStoreFunctions,TAllocator> store,long untilAddress=-1,long startBucket=0,long endBucket=long.MaxValue,
        IndexedScanNumaSamples? numaSamples=null,ResourceBudget? readAheadBudget=null,bool tracePages=false,QueryScanInput? input=null,
        IndexedScanPageTimeline? workerTimeline=null){
        this.store=store;
        this.numaSamples=numaSamples;
        this.readAheadBudget=readAheadBudget;
        this.issueReadAhead=readAheadBudget is not null&&
            !(AppContext.TryGetSwitch(DemandOnlyComparisonSwitch,out var demandOnly)&&demandOnly);
        this.untilAddress=untilAddress<0?store.Log.TailAddress:untilAddress;
        this.index=store.OpenIndexChainCursor(startBucket,endBucket);
        try{
            this.pageTimeline=workerTimeline;
            if(tracePages&&workerTimeline is null){
                using var binding=input?.Open();
                this.pageTimeline=IndexedScanPageTimeline.Create();
                this.ownsPageTimeline=true;
            }
            this.record=this.OpenReader(0);
        }catch{
            try{this.index.Dispose();}finally{if(this.ownsPageTimeline){this.pageTimeline?.Dispose();}}
            throw;
        }
    }

    private SpanByteScanIterator<TStoreFunctions,TAllocator> OpenReader(int lane)=>
        this.pageTimeline is {} timeline?this.store.OpenIndexedRecordReader(timeline,lane):this.store.OpenIndexedRecordReader();

    internal bool Next<TScanFunctions>(ref TScanFunctions functions) where TScanFunctions:IScanIteratorFunctions
        =>this.Scan(ref functions,allowSpare:false,issueReadAhead:false);

    internal bool NextWithPrefetch<TScanFunctions>(ref TScanFunctions functions) where TScanFunctions:IScanIteratorFunctions
        =>this.Scan(ref functions,allowSpare:this.CanPrefetch,issueReadAhead:this.issueReadAhead);

    private bool Scan<TScanFunctions>(ref TScanFunctions functions,bool allowSpare,bool issueReadAhead) where TScanFunctions:IScanIteratorFunctions{
        var begin=this.store.Log.BeginAddress;
        if(!functions.OnStart(begin,this.untilAddress)){return false;}
        long accepted=0;
        try{
            while(true){
                var newEntry=this.address<begin;
                if(newEntry){
                    if(!this.index.MoveNext(out this.bucket,out this.tag,out this.address,this.numaSamples?.Overflow)){break;}
                    this.chainHead=this.address;
                    this.protectedPageAddress=-1;
                }
                var candidate=this.address;
                if(!this.ReadCandidate(candidate,allowSpare,issueReadAhead,newEntry,begin)){
                    this.address=0;
                    continue;
                }
                var info=this.record.Info;
                this.address=info.PreviousAddress;
                if(this.address>=candidate){throw new InvalidDataException("A hash index chain must link to an earlier record.");}
                if(candidate>=this.untilAddress||info.Invalid||info.Tombstone){continue;}
                var key=this.record.Key;
                if(!this.index.Owns(this.bucket,this.tag,(FixedSpanByteKey)key)||this.HasNewerKey(key,candidate)){continue;}
                this.pageTimeline?.RecordEmission();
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

    private bool ReadCandidate(long address,bool allowSpare,bool issueReadAhead,bool newEntry,long begin){
        if((allowSpare||this.spare is not null)&&address<this.store.Log.HeadAddress){
            this.SelectIndexedReader(address,allowSpare);
            if(this.observe&&this.observedPage==this.Page(address)&&this.record.HasIndexedPage(address)){
                this.used++;
                this.observedPage=-1;
            }
            if(issueReadAhead&&newEntry&&this.index.TryPeekNextInBucket(out var next)){
                this.TryPrefetchSameBucket(address,next,begin);
            }
        }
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

    private void SelectIndexedReader(long address,bool allowSpare){
        if(this.record.HasIndexedPage(address)){return;}
        var alternate=this.spare;
        if(allowSpare){alternate??=this.TryOpenSpareReader();}
        if(alternate is null){return;}
        var protectedPage=this.protectedPageAddress>=0&&alternate.HasIndexedPage(this.protectedPageAddress);
        if(alternate.HasIndexedPage(address)||(allowSpare&&!protectedPage&&alternate.IsIndexedFrameIdle)){
            this.record.ReleaseIndexedRecord();
            this.spare=this.record;
            this.record=alternate;
        }
    }

    private long Page(long address)=>address/this.store.Log.PageSizeBytes;

    private void TryPrefetchSameBucket(long address,long next,long begin){
        if(next<begin||next>=this.store.Log.HeadAddress||
            this.Page(next)==this.Page(address)||this.record.HasIndexedPage(next)){return;}
        var alternate=this.spare??this.TryOpenSpareReader();
        if(alternate is null||!alternate.TryPrefetchPageContaining(next)){return;}
        // A demand read inside the current chain must not replace this frame.
        this.protectedPageAddress=next;
        if(this.observe){
            if(this.observedPage>=0){this.discarded++;}
            this.observedPage=this.Page(next);
            this.issued++;
        }
    }

    private SpanByteScanIterator<TStoreFunctions,TAllocator>? TryOpenSpareReader(){
        if(this.spareReservationDenied||this.readAheadBudget is null){return null;}
        ResourceReservation reservation;
        try{reservation=this.readAheadBudget.ReserveMemory(this.record.IndexedReadFrameBytes);}
        catch(ResourceLimitException){this.spareReservationDenied=true;return null;}
        try{
            this.spare=this.OpenReader(1);
            this.spareReservation=reservation;
            return this.spare;
        }catch{reservation.Dispose();throw;}
    }

    private void ObservePossibleDiskRead(long address){
        // HeadAddress は前進のみ。読み取り後の境界を使い、並行退避の可能性も拾う。
        if(this.numaSamples is{NeedsDiskCheck:true} samples&&address<this.store.Log.HeadAddress){samples.MarkPossibleDiskRead();}
    }

    private bool HasNewerKey(ReadOnlySpan<byte> key,long candidate){
        var newer=this.chainHead;
        while(newer>candidate){
            this.newerRecord??=this.OpenReader(2);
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
        finally{
            try{this.record.Dispose();}
            finally{
                try{this.spare?.Dispose();}
                finally{
                    try{try{this.spareReservation?.Dispose();}finally{this.index.Dispose();}}
                    finally{if(this.ownsPageTimeline){this.pageTimeline?.Dispose();}}
                }
            }
        }
        if(this.observe){
            using var activity=activities.StartActivity("IndexScanFrames");
            activity?.SetTag("two.frames",this.spareReservation is not null);
            activity?.SetTag("requests",this.issued);
            activity?.SetTag("uses",this.used);
            activity?.SetTag("unused",this.discarded+Convert.ToInt64(this.observedPage>=0));
            activity?.SetTag("spare.reservation.denied",this.spareReservationDenied);
        }
    }
}
