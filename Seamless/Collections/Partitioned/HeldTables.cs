using System;
using System.Collections.Generic;
using System.Linq;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// ストアの保存と読み直しの間、複数の人が使う表を全部まとめて押さえる。書く人も読む人も待つので、どの表も同じ時点の内容になる。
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
    public void Dispose(){
        for(var i=this.gates.Count-1;i>=0;i--){
            this.gates[i].ExitWrite();
        }
    }
}
