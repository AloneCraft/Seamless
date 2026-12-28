using System;
using System.Collections.Generic;
using System.Linq;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 段階に分けて保存する子資源。ストアは、全部の表の錠を持って <see cref="Prepare"/> と <see cref="Capture"/> を呼び、錠を離してから <see cref="IStoreComponent.Save"/> と <see cref="IStoreComponent.Flush"/> を呼ぶ。
/// 途中で例外になっても、<see cref="Finish"/> は必ず呼ぶ。
/// </summary>
internal interface ISteppedSave{
    /// <summary>メモリの要る準備を済ませる。</summary>
    void Prepare();
    /// <summary>保存する内容を決める。この時点の内容が保存される。</summary>
    void Capture();
    /// <summary>保存が終わった。</summary>
    /// <param name="committed">ストアの目録が、新しい保存を指しているか。</param>
    void Finish(bool committed);
}
/// <summary>
/// ストアの保存する内容を決める間と、読み直しの間、複数の人が使う表を全部まとめて押さえる。書く人も読む人も待つので、どの表も同じ時点の内容になる。
/// ストアの錠より先に取る。逆だと、表を使いながらストアを呼ぶ人と、互いに待ち続けることがある。
/// </summary>
internal sealed class HeldTables:IDisposable{
    private readonly List<SharedLock> gates=[];
    /// <summary>まとめて使い始めるときと同じ順番で取る。範囲の錠の表は最後。</summary>
    internal static HeldTables Enter(IEnumerable<IStoreComponent> components){
        var held=new HeldTables();
        foreach(var gate in components.OfType<IMemorySharer>().OrderBy(static table=>table.UsesRanges).Select(static table=>table.Gate).OfType<SharedLock>().Distinct()){
            if(held.gates.Count==0){
                ThreadUsage.Check();
            }else{
            }
            gate.EnterWrite();
            held.gates.Add(gate);
        }
        return held;
    }
    /// <summary>この子資源の中の表を、全部押さえているか。</summary>
    internal bool Covers(IEnumerable<IStoreComponent> components)=>components.OfType<IMemorySharer>().All(table=>table.Gate is null||this.gates.Contains(table.Gate));
    /// <summary>早く離したいときは、続けて2回呼んでもよい。</summary>
    public void Dispose(){
        for(var i=this.gates.Count-1;i>=0;i--){
            this.gates[i].ExitWrite();
        }
        this.gates.Clear();
    }
}
