using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Execution;
namespace Seamless.Linq;
/// <summary>並べ替えた行を全部返す。型引数として渡し、1行ごとには調べない。</summary>
internal readonly struct AllRows;
/// <summary>並べ替えた先頭の行だけを返す。返すことのない行は、読んだ所で捨てる。</summary>
internal readonly struct FirstRows;
/// <summary>
/// 上限のある並べ替え。キーが同じ行は、入力の順に並ぶ。メモリに入らなければ、並べ替えた区切りを一時ファイルへ続けて書き、
/// 最後に全部の区切りを先頭から同時にたどって、小さい順に返す。区切りが多すぎるときだけ、先にいくつかをまとめて書き直す。
/// </summary>
internal static unsafe class ExternalSort<T,TKey>{
    private readonly record struct Row(long Position,TKey Key,T Value);
    internal static IEnumerable<T> Sort(ExecutionScope scope,IEnumerable<T> source,Func<T,TKey> selector,IComparer<TKey> comparer,IQueryStorageSource? inputStorage=null,SequentialTemporaryFiles? sequentialFiles=null)=>
        Sort<AllRows>(scope,source,selector,comparer,long.MaxValue,inputStorage,sequentialFiles);
    /// <summary>並べ替えた先頭の <paramref name="first"/> 行だけを返す。メモリに置くのは、その2倍の行数まで。</summary>
    internal static IEnumerable<T> SortFirst(ExecutionScope scope,IEnumerable<T> source,Func<T,TKey> selector,IComparer<TKey> comparer,long first,IQueryStorageSource? inputStorage=null)=>
        Sort<FirstRows>(scope,source,selector,comparer,first,inputStorage,null);
    private static IEnumerable<T> Sort<TRows>(ExecutionScope scope,IEnumerable<T> source,Func<T,TKey> selector,IComparer<TKey> comparer,long first,IQueryStorageSource? inputStorage,SequentialTemporaryFiles? sequentialFiles) where TRows:struct{
        using var metadata=scope.Budget.ReserveMemory(2048);
        using var memory=scope.Budget.ReserveMemory(0);
        Comparison<Row> order=(x,y)=>{
            var result=comparer.Compare(x.Key,y.Key);
            if(result!=0){
                return result;
            }else{
                return x.Position.CompareTo(y.Position);
            }
        };
        var rows=new List<Row>();
        global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)>? codec=null;
        if(scope.Codecs.CanEncode<(long,TKey,T)>()){
            codec=scope.Codecs.GetOriginal<(long,TKey,T)>();
        }else{
        }
        // 組み込みの値codecで同期読み取りする退避だけを、別の枝へ引き渡す。
        if(sequentialFiles is not null&&(codec is null||!scope.Codecs.CanUseParallelCodec<(long,TKey,T)>())){
            sequentialFiles=null;
        }else{
        }
        long position=0;
        // 行の中身の見積もり。配列の分は含まない
        long values=0;
        // 今までの行のうち、先頭から first 番目のキー。後から来た行は、これと同じか大きければ、返すことがない
        var hasLast=false;
        TKey last=default!;
        Runs? runs=null;
        try{
            foreach(var value in source){
                scope.ThrowIfUnavailable();
                var row=new Row(position,selector(value),value);
                position=checked(position+1);
                if(typeof(TRows)==typeof(FirstRows)&&hasLast&&comparer.Compare(row.Key,last)>=0){
                    continue;
                }else{
                }
                var size=SizeOf(in row);
                // 予約を増やすときだけ、入力側の演算子も使う今の空きから、ファイルへ移す境目を決める
                if(rows.Count>0&&values+size+Slots(rows.Capacity)>memory.Bytes){
                    var available=scope.Budget.AvailableMemoryBytes+memory.Bytes;
                    if(memory.Bytes+size+Unsafe.SizeOf<Row>()*2L>Math.Max(1,available/3)){
                        if(codec is null){
                            throw new CodecUnavailableException(typeof((long,TKey,T)));
                        }else{
                        }
                        runs??=Open();
                        if(typeof(TRows)==typeof(FirstRows)&&rows.Count>first){
                            KeepFirst();
                        }else{
                        }
                        runs.Write(CollectionsMarshal.AsSpan(rows),order);
                        rows.Clear();
                        rows.Capacity=0;
                        values=0;
                        memory.Resize(0);
                    }else{
                    }
                }else{
                }
                var capacity=rows.Capacity;
                if(rows.Count==capacity){
                    capacity=Math.Max(4,checked(capacity*2));
                }else{
                }
                var required=checked(values+size+Slots(capacity));
                if(required>scope.Budget.MemoryLimitBytes){
                    throw new ResourceLimitException(ResourceLimitKind.SingleElement,required,scope.Budget.MemoryLimitBytes);
                }else if(required>memory.Bytes&&!memory.TryResize(checked(required+values/4))){
                    memory.Resize(required);
                }else{
                }
                if(capacity!=rows.Capacity){
                    rows.Capacity=capacity;
                }else{
                }
                rows.Add(row);
                values+=size;
                // 1行ごとに捨てる行を探さず、2倍たまるごとにまとめて捨てる
                if(typeof(TRows)==typeof(FirstRows)&&rows.Count/2>=first){
                    KeepFirst();
                }else{
                }
            }
            if(runs is null){
                CollectionsMarshal.AsSpan(rows).Sort(order);
                var count=(int)Math.Min(rows.Count,first);
                for(var i=0;i<count;i++){
                    scope.ThrowIfUnavailable();
                    yield return rows[i].Value;
                }
                yield break;
            }else{
            }
            if(rows.Count>0){
                runs.Write(CollectionsMarshal.AsSpan(rows),order);
                rows.Clear();
                rows.Capacity=0;
                memory.Resize(0);
            }else{
            }
            using var merge=runs.MergeAll(order);
            for(var left=first;left>0&&merge.MoveNext();left--){
                yield return merge.Current.Value;
            }
        }finally{
            runs?.Dispose();
        }
        // 行の配列の外にある、キーと値の大きさの見積もり
        long SizeOf(ref readonly Row row){
            if(codec is null){
                return 96;
            }else{
                return checked(96+4L*codec.GetEncodedLength((row.Position,row.Key,row.Value)));
            }
        }
        void KeepFirst(){
            CollectionsMarshal.AsSpan(rows).Sort(order);
            var count=(int)first;
            rows.RemoveRange(count,rows.Count-count);
            hasLast=true;
            last=rows[count-1].Key;
            values=0;
            foreach(ref readonly var row in CollectionsMarshal.AsSpan(rows)){
                values+=SizeOf(in row);
            }
        }
        static long Slots(int capacity)=>capacity*(long)(Unsafe.SizeOf<Row>()+16);
        Runs Open(){
            var placement=QuerySpillPlacement.SelectPlacement(inputStorage,scope.Budget,QuerySpillPlacement.OrderBy,
                QuerySpillPlacement.MergeRuns,scope.TemporaryDirectory,scope.Budget.MemoryLimitBytes,scope.Budget.TemporaryStorageLimitBytes);
            // 区切りをたどる間は、区切りごとに1行だけをメモリに置く。1つの区切りの行数までなら、書くときと同じメモリで済む
            var opened=new Runs(scope,codec!,placement.Directory,sequentialFiles,Math.Clamp(rows.Count,2,1024));
            QuerySpillPlacement.RecordOpened("OrderBySpillPlacement",placement);
            return opened;
        }
    }
    /// <summary>書いた区切り。段ごとに1本のファイルに続けて置く。1つの段が一杯になったら、全部をまとめて次の段の1つの区切りにし、その段のファイルを先頭から使い直す。</summary>
    private sealed class Runs(ExecutionScope scope,global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)> codec,string? root,SequentialTemporaryFiles? sequentialFiles,int fanIn):IDisposable{
        internal sealed class Level(MappedTemporaryFile file){
            public readonly MappedTemporaryFile File=file;
            public readonly List<(long Start,long End)> Runs=[];
            public long End;
        }
        private readonly List<Level> levels=[];
        internal ExecutionScope Scope=>scope;
        internal global::Seamless.Execution.Codecs.IAdapter<(long,TKey,T)> Codec=>codec;
        internal void Write(Span<Row> rows,Comparison<Row> order){
            rows.Sort(order);
            var level=this.LevelAt(0,order);
            var start=level.End;
            foreach(ref readonly var row in rows){
                scope.ThrowIfUnavailable();
                this.Append(level,in row);
            }
            this.Finish(level,start);
        }
        /// <summary>空きのある段を返す。一杯なら、先に次の段へまとめる。</summary>
        private Level LevelAt(int number,Comparison<Row> order){
            if(number==this.levels.Count){
                this.levels.Add(new(new(scope,scope.CreateTemporaryFile(root,sequentialFiles),1<<12)));
            }else if(this.levels[number].Runs.Count==fanIn){
                this.Raise(number,order);
            }else{
            }
            return this.levels[number];
        }
        /// <summary>段の全部の区切りを、次の段の1つの区切りにまとめる。</summary>
        private void Raise(int number,Comparison<Row> order){
            var to=this.LevelAt(number+1,order);
            var from=this.levels[number];
            var start=to.End;
            using(var merge=new Merge(this,[from],order)){
                while(merge.MoveNext()){
                    this.Append(to,in merge.Current);
                }
            }
            this.Finish(to,start);
            from.Runs.Clear();
            from.End=0;
        }
        private void Append(Level level,ref readonly Row row){
            var tuple=(row.Position,row.Key,row.Value);
            var length=codec.GetEncodedLength(tuple);
            var next=checked(level.End+4+length);
            level.File.EnsureCapacity(next);
            var at=level.File.Start+level.End;
            Unsafe.WriteUnaligned(at,length);
            var to=new Span<byte>(at+4,length);
            to.Clear();
            codec.Encode(tuple,to);
            level.End=next;
        }
        private void Finish(Level level,long start){
            level.Runs.Add((start,level.End));
            for(var left=level.End-start;left>0;left-=int.MaxValue){
                scope.Budget.RecordTemporaryWrite((int)Math.Min(left,int.MaxValue));
            }
        }
        internal Merge MergeAll(Comparison<Row> order){
            // 残った区切りの合計が1回でたどれる数になるまで、少ない段からまとめる
            for(var number=0;number+1<this.levels.Count&&this.Count()>fanIn;number++){
                this.Raise(number,order);
            }
            return new(this,this.levels,order);
        }
        private int Count(){
            var count=0;
            foreach(var level in this.levels){
                count+=level.Runs.Count;
            }
            return count;
        }
        public void Dispose(){
            foreach(var level in this.levels){
                level.File.Dispose();
            }
            this.levels.Clear();
        }
    }
    /// <summary>並べ替え済みの区切りを同時にたどり、小さい順に返す。</summary>
    private sealed class Merge:IDisposable{
        private struct Cursor{
            public MappedTemporaryFile File;
            public long At;
            public long End;
            /// <summary>この区切りの行のために予約した量。いちばん大きい行の分だけを持ち続ける。</summary>
            public long Reserved;
            public Row Row;
        }
        private readonly Runs runs;
        private readonly Comparison<Row> order;
        private readonly Cursor[] cursors;
        /// <summary>行が残っている区切りの番号。先頭がいちばん小さく、親は子より大きくならない。</summary>
        private readonly int[] heap;
        private readonly ResourceReservation memory;
        private int count;
        private bool started;
        internal Merge(Runs runs,IReadOnlyList<Runs.Level> levels,Comparison<Row> order){
            this.runs=runs;
            this.order=order;
            var cursors=new List<Cursor>();
            foreach(var level in levels){
                foreach(var (start,end) in level.Runs){
                    cursors.Add(new(){File=level.File,At=start,End=end});
                }
            }
            this.cursors=cursors.ToArray();
            this.heap=new int[this.cursors.Length];
            this.memory=runs.Scope.Budget.ReserveMemory(0);
            try{
                for(var i=0;i<this.cursors.Length;i++){
                    if(this.Read(ref this.cursors[i])){
                        this.heap[this.count]=i;
                        this.count++;
                    }else{
                    }
                }
                for(var i=this.count/2-1;i>=0;i--){
                    this.Sink(i);
                }
            }catch{
                this.memory.Dispose();
                throw;
            }
        }
        internal ref readonly Row Current=>ref this.cursors[this.heap[0]].Row;
        internal bool MoveNext(){
            this.runs.Scope.ThrowIfUnavailable();
            if(!this.started){
                this.started=true;
            }else if(this.Read(ref this.cursors[this.heap[0]])){
                this.Sink(0);
            }else{
                this.count--;
                this.heap[0]=this.heap[this.count];
                this.Sink(0);
            }
            return this.count!=0;
        }
        private void Sink(int at){
            var moving=this.heap[at];
            while(true){
                var child=at*2+1;
                if(child>=this.count){
                    break;
                }else if(child+1<this.count&&this.Compare(this.heap[child+1],this.heap[child])<0){
                    child++;
                }else{
                }
                if(this.Compare(moving,this.heap[child])<=0){
                    break;
                }else{
                    this.heap[at]=this.heap[child];
                    at=child;
                }
            }
            this.heap[at]=moving;
        }
        private int Compare(int x,int y)=>this.order(this.cursors[x].Row,this.cursors[y].Row);
        private bool Read(ref Cursor cursor){
            if(cursor.At==cursor.End){
                cursor.Row=default;
                return false;
            }else{
            }
            var start=cursor.File.Start+cursor.At;
            var length=Unsafe.ReadUnaligned<int>(start);
            var size=checked(96+4L*length);
            if(size>cursor.Reserved){
                this.memory.Resize(checked(this.memory.Bytes+size-cursor.Reserved));
                cursor.Reserved=size;
            }else{
            }
            var (position,key,value)=this.runs.Codec.Decode(new(start+4,length));
            cursor.Row=new(position,key,value);
            cursor.At+=4+length;
            this.runs.Scope.Budget.RecordTemporaryRead(4+length);
            return true;
        }
        public void Dispose()=>this.memory.Dispose();
    }
}
