using System;
namespace Seamless.Collections.Partitioned;
/// <summary>使用区間の中の、1つの表の分。同じ錠で守る表は、まとめて使い始め、まとめて終える。</summary>
internal abstract class TableUse{
    /// <summary>守っている錠。錠なしの表では null。</summary>
    internal SharedLock? Gate;
    /// <summary>表を変えてよいか。</summary>
    internal bool Writes;
    /// <summary>読む側の錠を取ったときの番号。</summary>
    internal int Slot;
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
    /// <summary>同じ錠で守る表を使い始める。1つでも書く表があれば、書く側の錠を取る。</summary>
    internal static void Enter(ReadOnlySpan<TableUse> uses){
        if(uses[0].Gate is not {} gate){
            foreach(var use in uses){
                use.StartWriting();
            }
        }else if(AnyWrites(uses)){
            gate.EnterWrite();
            try{
                foreach(var use in uses){
                    if(use.Writes){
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
            }else if(AnyWrites(uses)){
                gate.ExitWrite();
            }else{
                gate.ExitRead(uses[0].Slot);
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
    private static bool AnyWrites(ReadOnlySpan<TableUse> uses){
        foreach(var use in uses){
            if(use.Writes){
                return true;
            }else{
            }
        }
        return false;
    }
}
