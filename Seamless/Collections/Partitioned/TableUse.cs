using System;
namespace Seamless.Collections.Partitioned;
/// <summary>使用区間の中の、1つの表の分。同じ錠で守る表は、まとめて使い始め、まとめて終える。</summary>
internal abstract class TableUse{
    /// <summary>守っている錠。錠なしの表では null。</summary>
    internal SharedLock? Gate;
    /// <summary>表を変えてよいか。</summary>
    internal bool Writes;
    /// <summary>表全体を、書く側で押さえるか。範囲の錠では、大量に変えるときと、まれな処理の間だけ true。</summary>
    internal bool Whole;
    /// <summary>読む側の錠を取ったときの番号。</summary>
    internal int Slot;
    /// <summary>読む側の錠か、使用中の印を持っているか。</summary>
    internal bool IsInside;
    /// <summary>まとめて使い始めた、範囲の錠の表。1つだけなら null。</summary>
    internal TableUse[]? Companions;
    /// <summary>まとめて使い始めたときの、まとまり。</summary>
    internal TableGroup? Group;
    /// <summary>読む準備をする。錠はもう持っている。作業用のメモリを借りられなければ false。</summary>
    internal abstract bool TryPrepare();
    /// <summary>読むための作業用のメモリを、塊をファイルへ移してでも借りる。書く側の錠はもう持っている。</summary>
    internal abstract void Reserve();
    /// <summary>書く準備をする。書く側の錠はもう持っている。</summary>
    internal abstract void StartWriting();
    /// <summary>使い始めるのをやめる。</summary>
    internal abstract void Cancel();
    /// <summary>使い終わる。錠はまだ持っている。</summary>
    internal abstract void Close();
    /// <summary>
    /// 錠を離した後、書き出すと決めた塊をファイルへ書く。書き終わりを、錠を持ったまま待つ人がいるので、ほかの錠を待つ前に行う。
    /// </summary>
    internal abstract void WriteOut();
    /// <summary>錠を離した後の、残りの後始末。</summary>
    internal abstract void Finish();
    /// <summary>
    /// 行の操作の切れ目で、使用中の印を外す。1つの表だけ外すと、外さなかった表を待つ人と互いに待ち続けることがあるので、まとめて外す。
    /// </summary>
    internal void Leave(){
        if(this.Companions is null){
            LeaveOne(this);
        }else{
            foreach(var use in this.Companions){
                LeaveOne(use);
            }
        }
        static void LeaveOne(TableUse use){
            if(use.IsInside){
                use.IsInside=false;
                use.Gate!.ExitRead(use.Slot);
            }else{
            }
        }
    }
    /// <summary>外した印を、決まった順番で付け直す。</summary>
    internal void Return(){
        var self=this;
        ReadOnlySpan<TableUse> uses=new(in self);
        if(this.Companions is not null){
            uses=this.Companions;
        }else{
        }
        for(var i=0;i<uses.Length;i++){
            if(!uses[i].IsInside){
                Enter(uses[i..(i+1)]);
            }else{
            }
        }
    }
    /// <summary>同じ錠で守る表を使い始める。1つでも全体を押さえる表があれば、書く側の錠を取る。</summary>
    internal static void Enter(ReadOnlySpan<TableUse> uses){
        if(uses[0].Gate is not {} gate){
            foreach(var use in uses){
                use.StartWriting();
            }
        }else if(AnyWhole(uses)){
            gate.EnterWrite();
            try{
                foreach(var use in uses){
                    if(use.Whole){
                        use.StartWriting();
                    }else if(!use.TryPrepare()){
                        use.Reserve();
                        use.TryPrepare();
                    }else{
                    }
                }
            }catch{
                gate.ExitWrite();
                throw;
            }
        }else{
            while(!TryEnterRead(gate,uses)){
                // 読む人は場所を空けられないので、書く人として空けてから入り直す
                gate.EnterWrite();
                try{
                    foreach(var use in uses){
                        use.Reserve();
                    }
                }finally{
                    gate.ExitWrite();
                }
            }
        }
    }
    private static bool TryEnterRead(SharedLock gate,ReadOnlySpan<TableUse> uses){
        var slot=gate.EnterRead();
        var ready=true;
        try{
            foreach(var use in uses){
                use.Slot=slot;
                ready&=use.TryPrepare();
            }
        }catch{
            gate.ExitRead(slot);
            throw;
        }
        foreach(var use in uses){
            use.IsInside=ready;
        }
        if(!ready){
            gate.ExitRead(slot);
        }else{
        }
        return ready;
    }
    /// <summary>同じ錠で守る表を使い終わり、錠を離す。</summary>
    internal static void Exit(ReadOnlySpan<TableUse> uses){
        try{
            foreach(var use in uses){
                use.Close();
            }
        }finally{
            if(uses[0].Gate is not {} gate){
            }else if(AnyWhole(uses)){
                gate.ExitWrite();
            }else if(uses[0].IsInside){
                foreach(var use in uses){
                    use.IsInside=false;
                }
                gate.ExitRead(uses[0].Slot);
            }else{
                // 表が途中で破棄されて、付け直せなかった
            }
        }
    }
    /// <summary>錠を全部離した後の後始末をする。</summary>
    internal static void Finish(ReadOnlySpan<TableUse> uses){
        foreach(var use in uses){
            use.WriteOut();
        }
        foreach(var use in uses){
            use.Finish();
        }
    }
    private static bool AnyWhole(ReadOnlySpan<TableUse> uses){
        foreach(var use in uses){
            if(use.Whole){
                return true;
            }else{
            }
        }
        return false;
    }
}
