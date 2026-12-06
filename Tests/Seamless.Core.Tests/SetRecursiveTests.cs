using System.Collections;
using Seamless.Linq;

namespace Seamless.Core.Tests;

// Set.Recursive(再帰の定義の一番小さい答え)の振る舞い。設計: Document/関係代数言語/言語仕様.md の「再帰」。
public sealed class SetRecursiveTests {
    private readonly record struct Edge(int From,int To);

    // 1→2→3→1 の輪と 3→4、離れた 5→6。到達の答えは13行。
    private static readonly Edge[] Graph=[new(1,2),new(2,3),new(3,1),new(3,4),new(5,6)];

    [Fact]
    public void ReachMatchesHandWrittenClosureEvenWithCycles() {
        var edges=new CountingSet<Edge>(Graph);
        var withoutInput=Set.Recursive<Edge>(edges,delta=>System.Linq.Enumerable.Join(delta,edges,static a=>a.To,static x=>x.From,static (a,x)=>new Edge(a.From,x.To)));
        var withInput=Set.Recursive<Edge,Edge>(edges,edges,static (delta,input)=>System.Linq.Enumerable.Join(delta,input,static a=>a.To,static x=>x.From,static (a,x)=>new Edge(a.From,x.To)));
        var expected=Closure(Graph);
        Assert.Equal(expected,Sorted(withoutInput));
        Assert.Equal(expected,Sorted(withInput));
        Assert.Equal(13,withInput.Count);
        Assert.True(withInput.Contains(new Edge(2,4)));
        Assert.False(withInput.Contains(new Edge(4,1)));
    }

    [Fact]
    public void InputIsReadOncePerEnumerationAndRoundsDoNotRereadIt() {
        var edges=new CountingSet<Edge>(Graph);
        var reach=Set.Recursive<Edge,Edge>(edges,edges,static (delta,input)=>System.Linq.Enumerable.Join(delta,input,static a=>a.To,static x=>x.From,static (a,x)=>new Edge(a.From,x.To)));
        edges.Reads=0;
        _=Sorted(reach);
        // 基底として1回、変わらない入力として1回。繰り返しの回数(この図では4回)によらない。
        Assert.Equal(2,edges.Reads);
        _=Sorted(reach);
        Assert.Equal(4,edges.Reads);
    }

    [Fact]
    public void EachEnumerationUsesTheCurrentInput() {
        var edges=new CountingSet<Edge>([new(1,2)]);
        var reach=Set.Recursive<Edge,Edge>(edges,edges,static (delta,input)=>System.Linq.Enumerable.Join(delta,input,static a=>a.To,static x=>x.From,static (a,x)=>new Edge(a.From,x.To)));
        Assert.Equal(new[]{new Edge(1,2)},Sorted(reach));
        edges.Add(new Edge(2,3));
        Assert.Equal(new[]{new Edge(1,2),new Edge(1,3),new Edge(2,3)},Sorted(reach));
    }

    [Fact]
    public void EmptySeedGivesEmptySetWithoutCallingTheStep() {
        var called=false;
        var empty=Set.Recursive<Edge>(new CountingSet<Edge>([]),delta=>{called=true;return delta;});
        Assert.Empty(Sorted(empty));
        Assert.False(called);
    }

    [Fact]
    public void RoundLimitStopsLongRecursionAndZeroMeansNoLimit() {
        // 1本道 1→2→…→6 は、基底の後に5回まわる(4回目で長さ5の道 1>6 が増え、5回目はそこから何も増えずに終わる)。
        Edge[] chain=[new(1,2),new(2,3),new(3,4),new(4,5),new(5,6)];
        var source=new CountingSet<Edge>(chain);
        System.Func<Seamless.Collections.ISet<Edge>,Seamless.Collections.ISet<Edge>,IEnumerable<Edge>> step=
            static (delta,input)=>System.Linq.Enumerable.Join(delta,input,static a=>a.To,static x=>x.From,static (a,x)=>new Edge(a.From,x.To));
        Assert.Equal(15,Sorted(Set.Recursive(source,source,step,maxRounds:5)).Length);
        Assert.Equal(15,Sorted(Set.Recursive(source,source,step)).Length);
        var error=Assert.Throws<InvalidOperationException>(()=>Sorted(Set.Recursive(source,source,step,maxRounds:4)));
        Assert.Contains("4",error.Message,StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(()=>Set.Recursive(source,source,step,maxRounds:-1));
    }

    private static Edge[] Sorted(Seamless.Collections.ISet<Edge> rows) {
        var list=new List<Edge>();
        foreach(var row in (IEnumerable<Edge>)rows){list.Add(row);}
        list.Sort(static (a,b)=>a.From!=b.From?a.From.CompareTo(b.From):a.To.CompareTo(b.To));
        return [..list];
    }

    private static Edge[] Closure(Edge[] edges) {
        var all=new System.Collections.Generic.HashSet<Edge>(edges);
        for(var changed=true;changed;) {
            changed=false;
            foreach(var a in new List<Edge>(all)) {
                foreach(var x in edges) {
                    if(a.To==x.From&&all.Add(new Edge(a.From,x.To))){changed=true;}
                }
            }
        }
        var list=new List<Edge>(all);
        list.Sort(static (a,b)=>a.From!=b.From?a.From.CompareTo(b.From):a.To.CompareTo(b.To));
        return [..list];
    }

    /// <summary>列挙された回数を数える集合(入力を何回読んだかを見る)。</summary>
    private sealed class CountingSet<T>(IEnumerable<T> rows):Seamless.Collections.ISet<T> {
        private readonly System.Collections.Generic.HashSet<T> rows=[..rows];
        public int Reads{get;set;}
        public int Count=>this.rows.Count;
        public void Add(T row)=>this.rows.Add(row);
        public bool Contains(T item)=>this.rows.Contains(item);
        public IEnumerator<T> GetEnumerator(){this.Reads++;return this.rows.GetEnumerator();}
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}
