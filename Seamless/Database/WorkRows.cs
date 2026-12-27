using Seamless.Collections;
using Seamless.Execution;

namespace Seamless.Database;

/// <summary>
/// 手続きの中だけで使う行の置き場。同じ値の行が2つあっても、別の行として足した順に残る。
/// 行とキーは、少ないうちはメモリーに置き、増えたらファイルへ移す。どちらも、手続きが終わると無くなる。
/// 製品ごとの決まり(エラーの番号、取引の扱い)は持たない。
/// </summary>
/// <typeparam name="TRow">1行。作るときの引数が列の順に並ぶ record struct。</typeparam>
public abstract class WorkRows<TRow> where TRow:struct{
    private readonly ExecutionScope scope;
    private readonly WorkKeyShape<TRow>[] shapes;
    private readonly Func<TRow,int,TRow> keyOf;
    private WorkRowBuffer<TRow> rows;
    // null なら、次に要るときに、いまの行から作り直す。
    private WorkKeySet<TRow>? keys;

    /// <param name="scope">手続きの間だけ使える作業領域。</param>
    /// <param name="uniqueColumns">重なってはいけない列の組。列は、行の型での位置で指す。</param>
    /// <param name="keyOf">行と、何番目のキーかから、キーの列を比べられる形にそろえた行を作る。</param>
    private protected WorkRows(ExecutionScope scope,int[][] uniqueColumns,Func<TRow,int,TRow> keyOf){
        ArgumentNullException.ThrowIfNull(scope);
        (this.scope,this.shapes,this.keyOf)=(scope,Array.ConvertAll(uniqueColumns,WorkRowShape<TRow>.Key),keyOf);
        this.rows=this.CreateBuffer();
    }
    private WorkRowBuffer<TRow> CreateBuffer()=>new(this.scope,WorkRowShape<TRow>.ExtraBytes);

    /// <summary>入れ替えた前の並びを、残しておくか。取引を取り消すと戻す表だけが true にする。</summary>
    private protected bool KeepsReplaced{get;set;}
    private protected long Count=>this.rows.Count;
    /// <summary>いまの行。この後で足した行は読まない。</summary>
    private protected IUnorderedEnumerable<TRow> Read()=>this.rows.Read(this.rows.Count);
    /// <summary>行を全部読み終えて、別の置き場に写す。</summary>
    private protected WorkRowBuffer<TRow> Copy(IEnumerable<TRow> source){
        var copy=this.CreateBuffer();
        try{
            foreach(var row in source){copy.Add(row);}
            return copy;
        }catch{
            copy.Dispose();
            throw;
        }
    }

    // ---- 前の状態へ戻す ----
    /// <summary>いまの行へ戻す処理を作る。この後の書き込みは、いまの行を書き換えない。</summary>
    private protected Action Remember(){
        var (rows,count)=(this.rows,this.rows.Count);
        return ()=>{
            // 手続きが先に終わっていれば、行はもう無い。
            if(this.scope.IsDisposed){return;}
            if(!ReferenceEquals(this.rows,rows)){this.rows.Release();}
            this.rows=rows;
            this.Truncate(count);
        };
    }
    /// <summary>始めの <paramref name="count"/> 行だけを残す。</summary>
    private protected void Truncate(long count){
        if(this.rows.Count==count){return;}
        this.ForgetKeys();
        if(!this.rows.TryTruncate(count)){this.Swap(this.Copy(this.rows.Read(count)));}
    }
    private void Swap(WorkRowBuffer<TRow> next){
        var before=this.rows;
        this.rows=next;
        if(!this.KeepsReplaced){before.Release();}
    }

    // ---- 書く ----
    /// <summary>行を足す。</summary>
    private protected void Append(TRow row)=>this.rows.Add(row);
    /// <summary>番号の並びにある行を、同じ順に並んだ行と入れ替える。キーは、先に合わせておく。</summary>
    private protected void Replace(WorkRowBuffer<long> positions,WorkRowBuffer<TRow> changed){
        if(positions.Count==0){return;}
        var index=0L;
        if(!this.KeepsReplaced&&this.rows.CanEdit){
            while(index<positions.Count&&this.rows.TrySet(positions[index],changed[index])){index++;}
            if(index==positions.Count){return;}
        }
        var next=this.CreateBuffer();
        try{
            for(var position=0L;position<this.rows.Count;position++){
                next.Add(index<positions.Count&&positions[index]==position?changed[index++]:this.rows[position]);
            }
        }catch{
            next.Dispose();
            throw;
        }
        this.Swap(next);
    }
    /// <summary>番号の並びにある行を取り除く。</summary>
    private protected void Remove(WorkRowBuffer<long> positions){
        if(positions.Count==0){return;}
        if(this.keys is{CanRemove:true}){
            foreach(var position in positions.Read(positions.Count)){this.keys.Remove(this.rows[position]);}
        }else{this.ForgetKeys();}
        if(!this.KeepsReplaced&&this.rows.CanEdit){
            this.rows.Remove(positions.Read(positions.Count));
            return;
        }
        this.Swap(this.Copy(Kept()));

        IEnumerable<TRow> Kept(){
            var removed=0L;
            for(var position=0L;position<this.rows.Count;position++){
                if(removed<positions.Count&&positions[removed]==position){removed++;}
                else{yield return this.rows[position];}
            }
        }
    }
    /// <summary>条件に合う行の番号を、順に集める。条件が同じ表を読んでも、書く前の行を読む。</summary>
    private protected WorkRowBuffer<long> Find(Func<TRow,bool> predicate){
        var found=new WorkRowBuffer<long>(this.scope,static _=>0);
        try{
            for(var position=0L;position<this.rows.Count;position++){
                if((position&1023)==0){this.scope.ThrowIfUnavailable();}
                if(predicate(this.rows[position])){found.Add(position);}
            }
            return found;
        }catch{
            found.Dispose();
            throw;
        }
    }
    private protected TRow At(long position)=>this.rows[position];

    // ---- 重なり ----
    private protected bool HasKeys=>this.shapes.Length!=0;
    /// <summary>この表と同じキーを持つ、空の集合を作る。使い終わったら呼んだ側が片付ける。</summary>
    private protected WorkKeySet<TRow> CreateKeySet()=>new(this.scope,this.shapes,this.keyOf);
    /// <summary>行のキーを足す。重なったら true を返し、何番目のキーかを <paramref name="key"/> に入れる。そのときは、続けて <see cref="ForgetKeys"/> を呼ぶ。</summary>
    private protected bool TryFindDuplicate(TRow row,out int key){
        if(this.HasKeys){this.PrepareKeys();}
        return this.TryFindDuplicate(this.keys,row,out key);
    }
    /// <summary>渡した集合に行のキーを足す。重なったら true。</summary>
    private protected bool TryFindDuplicate(WorkKeySet<TRow>? target,TRow row,out int key){
        for(key=0;key<this.shapes.Length;key++){
            if(!target!.Add(row,key)){return true;}
        }
        return false;
    }
    /// <summary>行を入れ替えた後の全部の行で、重なりを調べる。重なったら、そのキーと行を返す。行を入れ替えただけなら重ならない。</summary>
    private protected bool TryFindDuplicate(WorkRowBuffer<long> positions,WorkRowBuffer<TRow> changed,out int key,out TRow duplicate){
        (key,duplicate)=(0,default);
        if(!this.HasKeys||!KeysChange()){return false;}
        this.PrepareKeys();
        if(this.keys!.CanRemove){
            foreach(var position in positions.Read(positions.Count)){this.keys.Remove(this.rows[position]);}
            foreach(var row in changed.Read(changed.Count)){
                if(this.TryFindDuplicate(this.keys,row,out key)){duplicate=row;return true;}
            }
            return false;
        }
        this.ForgetKeys();
        var next=this.CreateKeySet();
        try{
            var index=0L;
            for(var position=0L;position<this.rows.Count;position++){
                var row=index<positions.Count&&positions[index]==position?changed[index++]:this.rows[position];
                if(this.TryFindDuplicate(next,row,out key)){
                    duplicate=row;
                    next.Dispose();
                    return true;
                }
            }
        }catch{
            next.Dispose();
            throw;
        }
        this.keys=next;
        return false;

        bool KeysChange(){
            for(var index=0L;index<positions.Count;index++){
                var (before,after)=(this.rows[positions[index]],changed[index]);
                for(var item=0;item<this.shapes.Length;item++){
                    if(!this.shapes[item].Same(this.keyOf(before,item),this.keyOf(after,item))){return true;}
                }
            }
            return false;
        }
    }
    /// <summary>キーを忘れる。次に要るときに、いまの行から作り直す。途中で失敗した書き込みの後に呼ぶ。</summary>
    private protected void ForgetKeys(){
        this.keys?.Dispose();
        this.keys=null;
    }
    private void PrepareKeys(){
        if(this.keys is not null){return;}
        var keys=this.CreateKeySet();
        try{
            foreach(var row in this.Read()){
                if(this.TryFindDuplicate(keys,row,out _)){throw new InvalidOperationException("作業表の行のキーが重なっています。");}
            }
        }catch{
            keys.Dispose();
            throw;
        }
        this.keys=keys;
    }
}
