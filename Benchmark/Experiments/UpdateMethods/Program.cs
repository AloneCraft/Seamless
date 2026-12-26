// 行の更新方法 A〜D を、同じ索引・同じ錠・同じ読み取りの保証で比べる。
// A: 新しい行を後ろに足す(死んだ行の印と詰め直しつき)
// B: その場で上書きし、古い版を残さない(読み始めの時点は見せられない)
// C: その場で上書きし、前の行を丸ごと別に残す
// D: その場で上書きし、変わった列だけを別に残す(丸ごと渡された行と比べて探す)
// 索引、錠、版の番号、行の並びは Table.cs にあり、4つで共通。文字列の長さは固定長側の最後の4バイトに置く。
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
unsafe class Program{
    const int Fixed=56;
    static long sink;
    static void Main(string[] a){
        var what=a[0];
        Console.WriteLine($"# {what} cpu={Environment.ProcessorCount} {RuntimeInformation.FrameworkDescription}");
        if(what=="check"){
            Check();
            return;
        }
        if(what=="single"){
            Single(int.Parse(a[1]),a[2]=="text",a[3]=="hot",int.Parse(a[4]));
        }
        if(what=="long"){
            Long(int.Parse(a[1]),a[2]=="text",a[3]=="hot",int.Parse(a[4]));
        }
        if(what=="threads"){
            if(a.Length>5){
                Table.NumberEvery=int.Parse(a[5]);
            }
            Threads(int.Parse(a[1]),a[2]=="text",a[3]=="hot",int.Parse(a[4]));
        }
        Console.WriteLine($"# sink={sink}");
    }
    static readonly char[] Modes=['A','B','C','D'];
    static string Type(bool text){
        if(text){
            return "文字列";
        }
        return "固定長";
    }
    static string Spread(bool hot){
        if(hot){
            return "集中";
        }
        return "均等";
    }
    static double Med(double[] v){
        var s=(double[])v.Clone();
        Array.Sort(s);
        return s[s.Length/2];
    }
    static string Show(double[] v)=>$"{Med(v):F1}\t{v.Min():F1}\t{v.Max():F1}";
    static uint Rnd(ref uint x){
        x^=x<<13;
        x^=x>>17;
        x^=x<<5;
        return x;
    }
    static int Pick(ref uint x,int n,bool hot){
        if(hot&&Rnd(ref x)%10<9){
            return (int)(Rnd(ref x)%(uint)(n/100))*100;
        }
        return (int)(Rnd(ref x)%(uint)n);
    }
    // 更新1回分の行を作る。行は丸ごと渡す。変えるのは「残高」の1列と、文字列つきの型では文字列。
    public static int Make(byte* row,long key,long version,bool text){
        var f=(long*)row;
        f[0]=key;
        f[1]=key*3;
        f[2]=key*5;
        f[3]=version;
        f[4]=key*7;
        f[5]=key*11;
        var i=(int*)(row+48);
        i[0]=(int)(key%97);
        var len=0;
        // 文字列は更新のたびに伸びる。40バイトまで8バイトずつ伸び、その後は40バイトのまま中身が変わる
        if(text){
            len=(int)Math.Min(8+version*8,40L);
            var c=(long)(ulong)('a'+version%26)*0x0101010101010101L;
            for(var j=0;j<len;j+=8){
                *(long*)(row+Fixed+j)=c;
            }
        }
        i[1]=len;
        return Fixed+len;
    }
    static void Load(Table t,int n,bool text){
        var row=stackalloc byte[256];
        for(var i=0;i<n;i++){
            t.Upsert(i,row,Make(row,i,0,text));
        }
    }
    // ---- 1人で使う ----
    static void Single(int n,bool text,bool hot,int reps){
        var row=stackalloc byte[256];
        foreach(var factor in new[]{0,1,10}){
            var r=new Dictionary<string,double[]>();
            double[] G(char m,string k){
                if(!r.TryGetValue(m+k,out var v)){
                    r[m+k]=v=new double[reps];
                }
                return v;
            }
            string[] keys=["更新(ns/回)","1件読み(ns/回)","1列の合計・場所の順(ns/行)","1列の合計・索引の順(ns/行)","全列・場所の順(ns/行)","全列・索引の順(ns/行)","詰め直しと片付け(ms)","更新のうち詰め直しと片付け(ns/回)","使ったメモリ(バイト/行)","最後に全部を片付ける(ms)","片付けた後のメモリ(バイト/行)"];
            for(var rep=-1;rep<reps;rep++){
                // 毎回、方式の順番を回して偏りを避ける
                for(var o=0;o<4;o++){
                    var m=Modes[(o+rep+4)%4];
                    using var t=new Table(m,n,text);
                    Load(t,n,text);
                    t.CleanTicks=0;
                    var ops=(long)n*factor;
                    uint x=77;
                    var ver=new int[n];
                    var s=Stopwatch.GetTimestamp();
                    for(long i=0;i<ops;i++){
                        var k=Pick(ref x,n,hot);
                        var len=Make(row,k,ver[k]+1L,text);
                        ver[k]++;
                        t.Upsert(k,row,len);
                    }
                    var up=Stopwatch.GetElapsedTime(s).TotalNanoseconds;
                    void Put(string k,double v){
                        if(rep>=0){
                            G(m,k)[rep]=v;
                        }
                    }
                    long expected=0;
                    for(var i=0;i<n;i++){
                        expected+=ver[i];
                    }
                    if(ops>0){
                        Put(keys[0],up/ops);
                        Put(keys[6],t.CleanTicks*1000.0/Stopwatch.Frequency);
                        Put(keys[7],t.CleanTicks*1e9/Stopwatch.Frequency/ops);
                    }
                    Put(keys[8],(double)t.Memory/n);
                    var snap=t.BeginRead();
                    const int Q=1_000_000;
                    var ask=new int[Q];
                    x=99;
                    for(var i=0;i<Q;i++){
                        ask[i]=Pick(ref x,n,hot);
                    }
                    long sum=0;
                    s=Stopwatch.GetTimestamp();
                    foreach(var k in ask){
                        sum+=t.Read(k,snap);
                    }
                    Put(keys[1],Stopwatch.GetElapsedTime(s).TotalNanoseconds/Q);
                    sink+=sum;
                    s=Stopwatch.GetTimestamp();
                    sum=t.Scan(snap,false,false);
                    Put(keys[2],Stopwatch.GetElapsedTime(s).TotalNanoseconds/n);
                    Same(sum,expected,m);
                    s=Stopwatch.GetTimestamp();
                    sum=t.Scan(snap,true,false);
                    Put(keys[3],Stopwatch.GetElapsedTime(s).TotalNanoseconds/n);
                    Same(sum,expected,m);
                    s=Stopwatch.GetTimestamp();
                    sum=t.Scan(snap,false,true);
                    Put(keys[4],Stopwatch.GetElapsedTime(s).TotalNanoseconds/n);
                    var full=sum;
                    s=Stopwatch.GetTimestamp();
                    sum=t.Scan(snap,true,true);
                    Put(keys[5],Stopwatch.GetElapsedTime(s).TotalNanoseconds/n);
                    Same(sum,full,m);
                    t.EndRead(snap);
                    s=Stopwatch.GetTimestamp();
                    t.CleanAll();
                    Put(keys[9],Stopwatch.GetElapsedTime(s).TotalMilliseconds);
                    Put(keys[10],(double)t.Memory/n);
                }
            }
            foreach(var k in keys){
                foreach(var m in Modes){
                    if(r.TryGetValue(m+k,out var v)){
                        Console.WriteLine($"{Type(text)}\t{Spread(hot)}\t{factor}倍\t{k}\t{m}\t{Show(v)}");
                    }
                }
            }
        }
    }
    static void Same(long a,long b,char m){
        if(a!=b){
            throw new InvalidDataException($"{m}: {a} != {b}");
        }
    }
    // ---- 長い読み取りが開いたまま ----
    static void Long(int n,bool text,bool hot,int reps){
        var row=stackalloc byte[256];
        foreach(var factor in new[]{1,10}){
            foreach(var m in Modes){
                double[] up=new double[reps],old=new double[reps],oldI=new double[reps],now=new double[reps],mem=new double[reps],clean=new double[reps],after=new double[reps],rd=new double[reps];
                for(var rep=-1;rep<reps;rep++){
                    using var t=new Table(m,n,text);
                    Load(t,n,text);
                    var snap=t.BeginRead();
                    var ops=(long)n*factor;
                    uint x=77;
                    var ver=new int[n];
                    var s=Stopwatch.GetTimestamp();
                    for(long i=0;i<ops;i++){
                        var k=Pick(ref x,n,hot);
                        var len=Make(row,k,ver[k]+1L,text);
                        ver[k]++;
                        t.Upsert(k,row,len);
                    }
                    var u=Stopwatch.GetElapsedTime(s).TotalNanoseconds/ops;
                    long expected=0;
                    for(var i=0;i<n;i++){
                        expected+=ver[i];
                    }
                    var q=Math.Max(0,rep);
                    up[q]=u;
                    mem[q]=(double)t.Memory/n;
                    var fresh=t.BeginRead();
                    s=Stopwatch.GetTimestamp();
                    Same(t.Scan(fresh,false,false),expected,m);
                    now[q]=Stopwatch.GetElapsedTime(s).TotalNanoseconds/n;
                    t.EndRead(fresh);
                    if(m!='B'){
                        // 読み始めた時点では、残高はすべて0
                        s=Stopwatch.GetTimestamp();
                        Same(t.Scan(snap,false,false),0,m);
                        old[q]=Stopwatch.GetElapsedTime(s).TotalNanoseconds/n;
                        s=Stopwatch.GetTimestamp();
                        Same(t.Scan(snap,true,false),0,m);
                        oldI[q]=Stopwatch.GetElapsedTime(s).TotalNanoseconds/n;
                        s=Stopwatch.GetTimestamp();
                        long z=0;
                        for(var i=0;i<200_000;i++){
                            z+=t.Read(Pick(ref x,n,hot),snap);
                        }
                        rd[q]=Stopwatch.GetElapsedTime(s).TotalNanoseconds/200_000;
                        Same(z,0,m);
                    }
                    t.EndRead(snap);
                    s=Stopwatch.GetTimestamp();
                    t.CleanAll();
                    clean[q]=Stopwatch.GetElapsedTime(s).TotalMilliseconds;
                    after[q]=(double)t.Memory/n;
                }
                var h=$"{Type(text)}\t{Spread(hot)}\t{factor}倍・読み取り開いたまま";
                Console.WriteLine($"{h}\t更新(ns/回)\t{m}\t{Show(up)}\n{h}\t最新の1列の合計(ns/行)\t{m}\t{Show(now)}\n{h}\tたまったメモリ(バイト/行)\t{m}\t{Show(mem)}\n{h}\t読み終えた後の片付け(ms)\t{m}\t{Show(clean)}\n{h}\t片付けた後のメモリ(バイト/行)\t{m}\t{Show(after)}");
                if(m!='B'){
                    Console.WriteLine($"{h}\t古い時点の1列の合計・場所の順(ns/行)\t{m}\t{Show(old)}\n{h}\t古い時点の1列の合計・索引の順(ns/行)\t{m}\t{Show(oldI)}\n{h}\t古い時点の1件読み(ns/回)\t{m}\t{Show(rd)}");
                }
            }
        }
    }
    // ---- 複数スレッド ----
    static void Threads(int n,bool text,bool hot,int reps){
        var plans=new (string Name,int W,int R,int S)[]{("更新だけ1人",1,0,0),("更新だけ2人",2,0,0),("更新だけ4人",4,0,0),("読み取りだけ4人",0,4,0),("更新1人と読み取り3人",1,3,0),("更新3人と全件走査1人",3,0,1)};
        foreach(var (name,w,rd,sc) in plans){
            double[][] up=new double[4][],rr=new double[4][],ss=new double[4][];
            for(var i=0;i<4;i++){
                up[i]=new double[reps];
                rr[i]=new double[reps];
                ss[i]=new double[reps];
            }
            for(var rep=-1;rep<reps;rep++){
                for(var o=0;o<4;o++){
                    var mi=(o+rep+4)%4;
                    using var t=new Table(Modes[mi],n,text);
                    Load(t,n,text);
                    long ud=0,rds=0,sd=0;
                    var stop=false;
                    var go=new Barrier(w+rd+sc+1);
                    var ts=new List<Thread>();
                    Exception? bad=null;
                    void Go(Action<int> body,int id){
                        var th=new Thread(()=>{
                            go.SignalAndWait();
                            try{
                                body(id);
                            }catch(Exception e){
                                bad=e;
                            }
                        });
                        ts.Add(th);
                        th.Start();
                    }
                    for(var i=0;i<w;i++){
                        Go(id=>{
                            uint x=(uint)(id*7919+13);
                            var row=stackalloc byte[256];
                            long c=0;
                            while(!Volatile.Read(ref stop)){
                                for(var j=0;j<64;j++){
                                    var k=Pick(ref x,n,hot);
                                    t.Upsert(k,row,Make(row,k,1+(c&31),text));
                                    c++;
                                }
                            }
                            Interlocked.Add(ref ud,c);
                        },i);
                    }
                    for(var i=0;i<rd;i++){
                        Go(id=>{
                            uint x=(uint)(id*104729+17);
                            long c=0,z=0;
                            while(!Volatile.Read(ref stop)){
                                var snap=t.BeginRead();
                                for(var j=0;j<64;j++){
                                    z+=t.Read(Pick(ref x,n,hot),snap);
                                    c++;
                                }
                                t.EndRead(snap);
                            }
                            Interlocked.Add(ref rds,c);
                            Interlocked.Add(ref sink,z);
                        },i);
                    }
                    for(var i=0;i<sc;i++){
                        Go(id=>{
                            long c=0,z=0;
                            while(!Volatile.Read(ref stop)){
                                var snap=t.BeginRead();
                                z+=t.Scan(snap,false,false);
                                t.EndRead(snap);
                                c+=n;
                            }
                            Interlocked.Add(ref sd,c);
                            Interlocked.Add(ref sink,z);
                        },i);
                    }
                    go.SignalAndWait();
                    var s=Stopwatch.GetTimestamp();
                    Thread.Sleep(300);
                    Volatile.Write(ref stop,true);
                    foreach(var th in ts){
                        th.Join();
                    }
                    var sec=Stopwatch.GetElapsedTime(s).TotalSeconds;
                    if(bad is not null){
                        throw new Exception(Modes[mi]+" "+name,bad);
                    }
                    if(rep>=0){
                        up[mi][rep]=ud/sec/1e6;
                        rr[mi][rep]=rds/sec/1e6;
                        ss[mi][rep]=sd/sec/1e6;
                    }
                }
            }
            for(var i=0;i<4;i++){
                var h=$"{Type(text)}\t{Spread(hot)}\t{name}";
                if(w>0){
                    Console.WriteLine($"{h}\t更新(百万回/秒)\t{Modes[i]}\t{Med(up[i]):F2}\t{up[i].Min():F2}\t{up[i].Max():F2}");
                }
                if(rd>0){
                    Console.WriteLine($"{h}\t読み取り(百万回/秒)\t{Modes[i]}\t{Med(rr[i]):F2}\t{rr[i].Min():F2}\t{rr[i].Max():F2}");
                }
                if(sc>0){
                    Console.WriteLine($"{h}\t走査(百万行/秒)\t{Modes[i]}\t{Med(ss[i]):F2}\t{ss[i].Min():F2}\t{ss[i].Max():F2}");
                }
            }
        }
    }
    // ---- 正しさ: 手本と比べる ----
    static void Check(){
        var row=stackalloc byte[256];
        foreach(var text in new[]{false,true}){
            foreach(var m in Modes){
                const int n=3000;
                using var t=new Table(m,n,text);
                var model=new long[n];
                var rnd=new Random(5);
                Load(t,n,text);
                var open=new List<(Snap Snap,long[] Copy)>();
                long steps=0;
                for(var i=0;i<400_000;i++){
                    var k=rnd.Next(30);
                    if(rnd.Next(4)==0){
                        k=rnd.Next(n);
                    }
                    var v=model[k]+1;
                    model[k]=v;
                    t.Upsert(k,row,Make(row,k,v,text));
                    steps++;
                    if(rnd.Next(4000)==0&&open.Count<4){
                        open.Add((t.BeginRead(),(long[])model.Clone()));
                    }
                    if(rnd.Next(4000)==0&&open.Count>0){
                        var j=rnd.Next(open.Count);
                        var (s,c)=open[j];
                        if(m!='B'){
                            for(var q=0;q<n;q++){
                                var g=t.Read(q,s);
                                if(g!=c[q]){
                                    throw new Exception($"{m} read {q}: {g} {c[q]}");
                                }
                                t.Verify(q,s,c[q],text);
                            }
                            Same(t.Scan(s,false,false),c.Sum(),m);
                            Same(t.Scan(s,true,false),c.Sum(),m);
                            Same(t.Scan(s,true,true),t.Scan(s,false,true),m);
                        }
                        t.EndRead(s);
                        open.RemoveAt(j);
                    }
                    if(rnd.Next(20000)==0&&open.Count==0){
                        t.CleanAll();
                    }
                }
                foreach(var (s,_) in open){
                    t.EndRead(s);
                }
                t.CleanAll();
                var last=t.BeginRead();
                for(var q=0;q<n;q++){
                    t.Verify(q,last,model[q],text);
                }
                Same(t.Scan(last,false,false),model.Sum(),m);
                Console.WriteLine($"{m} {Type(text)} OK {steps} 残り {t.Memory/n} バイト/行");
            }
            // 複数スレッド: 各書き手は自分のキーの2行をいつも同じ数だけ増やす。走査した合計と、行の中の列どうしの関係が崩れないこと
            foreach(var m in Modes){
                const int n=4096;
                using var t=new Table(m,n,text);
                Load(t,n,text);
                var stop=false;
                Exception? bad=null;
                var ts=new List<Thread>();
                long checks=0;
                for(var w=0;w<2;w++){
                    var id=w;
                    ts.Add(new(()=>{
                        try{
                            var row=stackalloc byte[256];
                            uint x=(uint)id+3;
                            var ver=new long[n];
                            while(!Volatile.Read(ref stop)){
                                var k=(int)(Rnd(ref x)%(uint)(n/2))*2+id;
                                ver[k]++;
                                t.Upsert(k,row,Make(row,k,ver[k],text));
                            }
                        }catch(Exception e){
                            bad=e;
                        }
                    }));
                }
                for(var r=0;r<2;r++){
                    var id=r;
                    ts.Add(new(()=>{
                        try{
                            uint x=(uint)id+9;
                            var seen=new long[n];
                            while(!Volatile.Read(ref stop)){
                                var s=t.BeginRead();
                                for(var j=0;j<50;j++){
                                    var k=(int)(Rnd(ref x)%n);
                                    var a=t.Read(k,s);
                                    if(m!='B'){
                                        var b=t.Read(k,s);
                                        if(a!=b){
                                            throw new Exception($"{m} 同じ時点で値が変わった {a} {b}");
                                        }
                                    }
                                    if(a<seen[k]){
                                        throw new Exception($"{m} 値が戻った");
                                    }
                                    seen[k]=a;
                                    var want=a;
                                    if(m=='B'){
                                        want=-1;
                                    }
                                    t.Verify(k,s,want,text);
                                }
                                if(m!='B'){
                                    var p=t.Scan(s,false,false);
                                    var q=t.Scan(s,true,false);
                                    Same(p,q,m);
                                }else{
                                    t.Scan(s,false,true);
                                }
                                t.EndRead(s);
                                Interlocked.Increment(ref checks);
                            }
                        }catch(Exception e){
                            bad=e;
                        }
                    }));
                }
                foreach(var h in ts){
                    h.Start();
                }
                Thread.Sleep(1500);
                Volatile.Write(ref stop,true);
                foreach(var h in ts){
                    h.Join();
                }
                if(bad is not null){
                    throw new Exception($"{m} text={text}",bad);
                }
                Console.WriteLine($"{m} {Type(text)} 同時 OK 照合 {checks} 回");
            }
        }
    }
}
