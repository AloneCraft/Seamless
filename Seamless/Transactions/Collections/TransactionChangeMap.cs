using System;
using System.Collections.Generic;
namespace Seamless.Transactions.Collections;

/// <summary>メモリー上の変更1件。大きさの数え方と、要らなくなった値の片付け方を、保存する形ごとに決める。</summary>
internal interface ITransactionChangeValue{
    /// <summary>行が増えるときだけ数える分。</summary>
    long KeyBytes{get;}
    /// <summary>上書きのたびに入れ替わる分。戻すために残した値も、この大きさで数える。</summary>
    long ChangeBytes{get;}
    void DisposeKey();
    void DisposeChange();
}

/// <summary>
/// メモリー上の変更と、保存点へ戻すための記録。
/// キーは巻き戻しでしか減らないので、並びの番号は動かない。保存点の後に増えた行は件数だけで分かり、記録が要るのは、保存点より前からある行の上書き前の値だけになる。
/// </summary>
internal sealed class TransactionChangeMap<TKey,TValue>(IEqualityComparer<TKey>? comparer) where TKey:notnull where TValue:struct,ITransactionChangeValue{
    private sealed class Point(int count){
        internal readonly int Count=count;
        /// <summary>この保存点の後、次の保存点までに上書きした行の、上書き前の値。鍵は行の番号。</summary>
        internal Dictionary<int,TValue>? Before;
    }
    private readonly OrderedDictionary<TKey,TValue> current=new(comparer);
    private readonly List<Point> points=[];
    internal int Count=>this.current.Count;
    /// <summary>今の変更と、戻すために残した値の大きさの合計。</summary>
    internal long Bytes{get;private set;}
    /// <summary>戻すために残した値の数。</summary>
    internal int RetainedCount{get;private set;}
    internal int IndexOf(TKey key)=>this.current.IndexOf(key);
    internal KeyValuePair<TKey,TValue> At(int index)=>this.current.GetAt(index);
    /// <summary>この行を上書きするとき、最後の保存点のために今の値を残すか。</summary>
    internal bool MustRetain(int index){
        if(this.points.Count==0){return false;}
        var point=this.points[^1];
        return index<point.Count&&point.Before?.ContainsKey(index)!=true;
    }
    internal void Add(TKey key,TValue value){
        this.current.Add(key,value);
        this.Bytes=checked(this.Bytes+value.KeyBytes+value.ChangeBytes);
    }
    internal void Overwrite(int index,TValue value){
        var previous=this.current.GetAt(index).Value;
        if(this.MustRetain(index)){
            (this.points[^1].Before??=[]).Add(index,previous);
            this.RetainedCount++;
            this.current.SetAt(index,value);
        }else{
            this.current.SetAt(index,value);
            this.Discard(previous);
        }
        this.Bytes=checked(this.Bytes+value.ChangeBytes);
    }
    private void Discard(TValue value){
        this.Bytes-=value.ChangeBytes;
        value.DisposeChange();
    }
    internal void OpenPoint()=>this.points.Add(new(this.current.Count));
    /// <summary>保存点をなくす。一つ前の保存点へ戻すのに要る値だけを、そちらへ渡す。</summary>
    internal void ReleasePoint(int position){
        var point=this.points[position];
        this.points.RemoveAt(position);
        if(point.Before is not{} before){return;}
        Point? outer=null;
        if(position>0){outer=this.points[position-1];}
        foreach(var (index,value) in before){
            // 一つ前の保存点より後に増えた行と、そちらが先に残した行は、もう使わない。
            if(outer is not null&&index<outer.Count&&(outer.Before??=[]).TryAdd(index,value)){continue;}
            this.RetainedCount--;
            this.Discard(value);
        }
    }
    /// <summary>保存点の時点へ戻し、それより後の保存点をなくす。メモリーを新しく使わない。</summary>
    internal void Rewind(int position){
        for(var last=this.points.Count-1;last>=position;last--){
            var point=this.points[last];
            if(point.Before is{} before){
                foreach(var (index,value) in before){
                    var discarded=this.current.GetAt(index).Value;
                    this.current.SetAt(index,value);
                    this.RetainedCount--;
                    this.Discard(discarded);
                }
                point.Before=null;
            }
            if(last>position){this.points.RemoveAt(last);}
        }
        // 後に増えた行を末尾から消すので、残る行の番号と並びは保存点の時点と同じになる。
        for(var index=this.current.Count-1;index>=this.points[position].Count;index--){
            var added=this.current.GetAt(index).Value;
            this.current.RemoveAt(index);
            this.Bytes-=added.KeyBytes;
            this.Discard(added);
            added.DisposeKey();
        }
    }
    /// <summary>
    /// 最も古い保存点の時点の中身から順に書き出す。書き終えた位置が、それぞれの保存点の位置になる。
    /// 途中で失敗しても、この変更と記録は元のまま残る。
    /// </summary>
    internal void Replay(Action<TKey,TValue> write,Action<int> reached){
        for(var position=this.points.Count-1;position>=0;position--){this.Swap(position);}
        var restored=0;
        try{
            var index=0;
            if(this.points.Count>0){WriteAdded(this.points[0].Count);}
            while(restored<this.points.Count){
                reached(restored);
                var before=this.points[restored].Before;
                this.Swap(restored++);
                if(before is not null){
                    foreach(var overwritten in before.Keys){this.Write(overwritten,write);}
                }
                if(restored<this.points.Count){WriteAdded(this.points[restored].Count);}
            }
            WriteAdded(this.current.Count);
            void WriteAdded(int end){for(;index<end;index++){this.Write(index,write);}}
        }finally{
            while(restored<this.points.Count){this.Swap(restored++);}
        }
    }
    private void Write(int index,Action<TKey,TValue> write){
        var pair=this.current.GetAt(index);
        write(pair.Key,pair.Value);
    }
    /// <summary>今の値と残した値を入れ替える。新しい保存点から順に行うと過去へ進み、古い方から順に行うと元へ戻る。</summary>
    private void Swap(int position){
        if(this.points[position].Before is not{} before){return;}
        foreach(var index in before.Keys){
            var value=this.current.GetAt(index).Value;
            this.current.SetAt(index,before[index]);
            before[index]=value;
        }
    }
    internal void Clear(){
        foreach(var point in this.points){
            if(point.Before is{} before){foreach(var value in before.Values){value.DisposeChange();}}
        }
        foreach(var value in this.current.Values){try{value.DisposeChange();}finally{value.DisposeKey();}}
        this.points.Clear();
        this.current.Clear();
        this.Bytes=0;
        this.RetainedCount=0;
    }
}
