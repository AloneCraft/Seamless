using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
/// <summary>読み始めた時点。Slot は「この時点より新しい版で消された行をまだ捨てない」という登録の番号。</summary>
readonly struct Snap{
    public readonly long V;
    public readonly int Slot;
    public Snap(long v,int s){
        this.V=v;
        this.Slot=s;
    }
    public static implicit operator long(Snap s)=>s.V;
}
/// <summary>
/// A〜D 共通の表。64区画。索引は [混ぜた数16][場所48] の8バイトの枠を続けて並べる。行は64KBの塊へ後ろから足す。
/// 行の見出し  A: [始まりの版][終わりの版][前の版の場所]  B: 固定長は無し、文字列つきは[器の大きさと不要の印]
///             C・D: [始まりの版][前の版の場所と器の大きさ]、文字列つきは[終わりの版]を足す
/// 書く人は区画の錠を取り、区画の通し番号を奇数にしてから版の番号を取る。読む人は奇数の間だけ待つ。
/// A は書いた行を変えないのでそのまま読む。B・C・D は読んだ後に通し番号が同じことを確かめ、違えば読み直す。
/// </summary>
unsafe sealed class Table:IDisposable{
    const int Fixed=56,Seg=1<<16,Parts=64;
    const long Live=long.MaxValue;
    const ulong Ptr=(1UL<<48)-1;
    readonly char mode;
    readonly bool text;
    readonly int head;
    readonly Part[] parts=new Part[Parts];
    [StructLayout(LayoutKind.Explicit,Size=192)]struct One{
        [FieldOffset(64)]public long V;
    }
    One global;
    readonly One[] readers=new One[64];
    long allocated;
    /// <summary>何回の更新ごとに新しい版の番号を取るか。1より大きい値は番号の取り合いの影響だけを測るためで、読む時点は正しく分かれない。</summary>
    public static int NumberEvery=1;
    [ThreadStatic]static int batch;
    readonly Stack<nint> pool=new();
    public long CleanTicks;
    sealed class Chain{
        public nint[] Seg=new nint[16];
        public int[] Used=new int[16];
        public int Count;
    }
    [StructLayout(LayoutKind.Sequential)]sealed class Part{
        long p0,p1,p2,p3,p4,p5,p6,p7;
        public int Lock;
        public int Seq;
        long q0,q1,q2,q3,q4,q5,q6,q7;
        public ulong* Index;
        public int Mask;
        public Chain Main=new();
        public long LiveBytes,DeadBytes,NextTry;
        // 戻し用の記録。古い順に並び、塊ごとに「最後に入れた版」を覚える
        public Queue<(nint Seg,long Last)> Undo=new();
        public nint UndoSeg;
        public int UndoUsed;
        public long UndoLast;
        public Queue<(nint Seg,long Stamp)> Retired=new();
        public long Pad()=>p0+p1+p2+p3+p4+p5+p6+p7+q0+q1+q2+q3+q4+q5+q6+q7;
    }
    public Table(char mode,int n,bool text){
        this.mode=mode;
        this.text=text;
        this.global.V=1;
        if(mode=='A'){
            this.head=24;
        }else if(mode=='B'){
            if(text){
                this.head=8;
            }else{
                this.head=0;
            }
        }else{
            if(text){
                this.head=24;
            }else{
                this.head=16;
            }
        }
        var size=(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(n/Parts*3/2+64));
        for(var i=0;i<Parts;i++){
            var p=this.parts[i]=new Part();
            p.Index=(ulong*)NativeMemory.AlignedAlloc((nuint)size*8,64);
            new Span<ulong>(p.Index,size).Clear();
            p.Mask=size-1;
            this.allocated+=size*8;
        }
    }
    public long Memory{
        get{
            lock(this.pool){
                return this.allocated;
            }
        }
    }
    nint Rent(){
        lock(this.pool){
            if(this.pool.TryPop(out var s)){
                return s;
            }
            this.allocated+=Seg;
        }
        return (nint)NativeMemory.AlignedAlloc(Seg,4096);
    }
    void Return(nint s){
        lock(this.pool){
            this.pool.Push(s);
        }
    }
    static ulong Mix(ulong v){
        v=(v^(v>>33))*0xFF51AFD7ED558CCDUL;
        v=(v^(v>>33))*0xC4CEB9FE1A85EC53UL;
        return v^(v>>33);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static int R8(int n)=>(n+7)&~7;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static byte* At(ulong s)=>(byte*)(s&Ptr);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static ref long L(byte* p,int o)=>ref *(long*)(p+o);
    // C・D の [前の版の場所と器]: 下48ビットが場所(最下位1は戻し用の記録)、上16ビットが器の大きさ/8
    static int Cap(byte* p)=>(int)((ulong)L(p,8)>>48)*8;
    int CapOf(byte* p){
        if(this.mode=='B'){
            return (int)(L(p,0)>>1);
        }
        return Cap(p);
    }
    int Size(byte* p){
        if(!this.text){
            return this.head+Fixed;
        }
        if(this.mode=='A'){
            return this.head+Fixed+R8(*(int*)(p+this.head+52));
        }
        return this.head+Fixed+this.CapOf(p);
    }
    bool Dead(byte* p){
        if(this.mode=='B'){
            return this.text&&(L(p,0)&1)!=0;
        }
        if(this.mode=='A'){
            return L(p,8)!=Live;
        }
        return this.text&&L(p,16)!=Live;
    }
    // ---- 読む時点の登録 ----
    public Snap BeginRead(){
        var i=Environment.CurrentManagedThreadId&63;
        while(true){
            ref var c=ref this.readers[i].V;
            if(Volatile.Read(ref c)==0&&Interlocked.CompareExchange(ref c,Volatile.Read(ref this.global.V),0)==0){
                break;
            }
            i=(i+1)&63;
        }
        // 登録した値は実際の時点以下なので、捨てすぎることはない
        return new(Volatile.Read(ref this.global.V),i);
    }
    public void EndRead(Snap s)=>Volatile.Write(ref this.readers[s.Slot].V,0);
    long Oldest(){
        var g=Volatile.Read(ref this.global.V);
        Interlocked.MemoryBarrier();
        for(var i=0;i<64;i++){
            var v=Volatile.Read(ref this.readers[i].V);
            if(v!=0&&v<g){
                g=v;
            }
        }
        return g;
    }
    // ---- 書く ----
    byte* Append(Chain m,int size){
        if(m.Count==0||m.Used[m.Count-1]+size>Seg){
            if(m.Count==m.Seg.Length){
                var s=new nint[m.Count*2];
                var u=new int[m.Count*2];
                m.Seg.CopyTo(s,0);
                m.Used.CopyTo(u,0);
                Volatile.Write(ref m.Used,u);
                Volatile.Write(ref m.Seg,s);
            }
            m.Seg[m.Count]=this.Rent();
            m.Used[m.Count]=0;
            Volatile.Write(ref m.Count,m.Count+1);
        }
        return (byte*)m.Seg[m.Count-1]+m.Used[m.Count-1];
    }
    static void Commit(Chain m,int size)=>Volatile.Write(ref m.Used[m.Count-1],m.Used[m.Count-1]+size);
    byte* Undo(Part p,int size,long version){
        if(p.UndoSeg==0||p.UndoUsed+size>Seg){
            if(p.UndoSeg!=0){
                p.Undo.Enqueue((p.UndoSeg,p.UndoLast));
            }
            var t=Stopwatch.GetTimestamp();
            this.TrimUndo(p,this.Oldest());
            Interlocked.Add(ref this.CleanTicks,Stopwatch.GetTimestamp()-t);
            p.UndoSeg=this.Rent();
            p.UndoUsed=0;
        }
        var r=(byte*)p.UndoSeg+p.UndoUsed;
        p.UndoUsed+=size;
        p.UndoLast=version;
        return r;
    }
    void TrimUndo(Part p,long oldest){
        while(p.Undo.TryPeek(out var u)&&u.Last<=oldest){
            p.Undo.Dequeue();
            this.Return(u.Seg);
        }
    }
    public void Upsert(long key,byte* row,int length){
        var h=Mix((ulong)key);
        var p=this.parts[h&63];
        while(Interlocked.CompareExchange(ref p.Lock,1,0)!=0){
            var w=new SpinWait();
            while(Volatile.Read(ref p.Lock)!=0){
                w.SpinOnce(sleep1Threshold:-1);
            }
        }
        Volatile.Write(ref p.Seq,p.Seq+1);
        var v=0L;
        if(this.mode!='B'){
            batch++;
            if(batch%NumberEvery==0){
                v=Interlocked.Increment(ref this.global.V);
            }else{
                v=Volatile.Read(ref this.global.V);
            }
        }
        var tag=h>>48<<48;
        var i=(int)(h>>6)&p.Mask;
        byte* old=null;
        while(true){
            var s=p.Index[i];
            if(s==0){
                break;
            }
            if((s&~Ptr)==tag){
                var o=At(s);
                if(*(long*)(o+this.head)==key){
                    old=o;
                    break;
                }
            }
            i=(i+1)&p.Mask;
        }
        if(old==null){
            this.Insert(p,i,tag,row,length,v,0,0);
        }        else if(this.mode=='A'){
            this.Insert(p,i,tag,row,length,v,(ulong)old,0);
            var z=this.Size(old);
            Volatile.Write(ref L(old,8),v);
            p.LiveBytes-=z;
            p.DeadBytes+=z;
        }        else{
            var need=R8(length-Fixed);
            if(this.text&&need>this.CapOf(old)){
                // 器に入らない。新しい場所へ移し、前の行はその場に残す
                var z=this.Size(old);
                var cap=R8(need+need/4);
                if(this.mode=='B'){
                    this.Insert(p,i,tag,row,length,v,0,cap);
                    L(old,0)|=1;
                }else{
                    this.Insert(p,i,tag,row,length,v,(ulong)old,cap);
                    L(old,16)=v;
                }
                p.LiveBytes-=z;
                p.DeadBytes+=z;
            }else{
                if(this.mode=='B'){
                    Copy(old+this.head,row,length);
                }                else if(this.mode=='C'){
                    var size=Fixed+R8(*(int*)(old+this.head+52));
                    var u=this.Undo(p,16+size,v);
                    L(u,0)=L(old,0);
                    L(u,8)=(long)((ulong)L(old,8)&Ptr);
                    Copy(u+16,old+this.head,size);
                    Copy(old+this.head,row,length);
                    L(old,8)=(long)((ulong)L(old,8)&~Ptr|(ulong)u|1);
                    L(old,0)=v;
                }else{
                    this.Delta(p,old,row,length,v);
                }
            }
        }
        Volatile.Write(ref p.Seq,p.Seq+1);
        if(p.DeadBytes>p.LiveBytes&&p.DeadBytes>p.NextTry){
            var t=Stopwatch.GetTimestamp();
            this.Compact(p,false);
            Interlocked.Add(ref this.CleanTicks,Stopwatch.GetTimestamp()-t);
        }
        Volatile.Write(ref p.Lock,0);
    }
    // 長さの変わるコピー。CopyBlockUnaligned に任せると、直前の固定長のコピーとの組み合わせで1回に約300ns余計にかかる計算機がある
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static void Words(byte* to,byte* from,int n){
        for(var i=0;i<n;i+=8){
            *(long*)(to+i)=*(long*)(from+i);
        }
    }
    static bool EqualWords(long* a,long* b,int n){
        for(var i=0;i<n;i+=8){
            if(a[i/8]!=b[i/8]){
                return false;
            }
        }
        return true;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static void Copy(byte* to,byte* from,int n){
        Unsafe.CopyBlockUnaligned(to,from,Fixed);
        if(n>Fixed){
            Words(to+Fixed,from+Fixed,n-Fixed);
        }
    }
    // D: 渡された行と列ごとに比べ、違う列の前の値だけを残して書き換える
    void Delta(Part p,byte* old,byte* row,int length,long v){
        var o=(long*)(old+this.head);
        var n=(long*)row;
        var mask=0;
        for(var c=0;c<7;c++){
            if(o[c]!=n[c]){
                mask|=1<<c;
            }
        }
        var was=0;
        if(this.text){
            was=((int*)o)[13];
            if(was!=length-Fixed||!EqualWords(o+7,n+7,was)){
                mask|=128;
            }
        }
        var count=System.Numerics.BitOperations.PopCount((uint)mask&127);
        var size=24+count*8;
        if((mask&128)!=0){
            size+=R8(was);
        }
        var u=this.Undo(p,size,v);
        L(u,0)=L(old,0);
        L(u,8)=(long)((ulong)L(old,8)&Ptr);
        L(u,16)=mask;
        var w=(long*)(u+24);
        for(var m=mask&127;m!=0;m&=m-1){
            var c=System.Numerics.BitOperations.TrailingZeroCount(m);
            *w++=o[c];
            o[c]=n[c];
        }
        if((mask&128)!=0){
            Words((byte*)w,(byte*)(o+7),was);
            Words((byte*)(o+7),(byte*)(n+7),length-Fixed);
        }
        L(old,8)=(long)((ulong)L(old,8)&~Ptr|(ulong)u|1);
        L(old,0)=v;
    }
    void Insert(Part p,int slot,ulong tag,byte* row,int length,long v,ulong prev,int cap){
        var body=Fixed+R8(length-Fixed);
        if(this.mode!='A'&&this.text){
            cap=Math.Max(cap,body-Fixed);
            body=Fixed+cap;
        }
        var size=this.head+body;
        var r=this.Append(p.Main,size);
        if(this.mode=='A'){
            L(r,0)=v;
            L(r,8)=Live;
            L(r,16)=(long)prev;
        }        else if(this.mode=='B'){
            if(this.text){
                L(r,0)=(long)cap<<1;
            }
        }        else{
            L(r,0)=v;
            L(r,8)=(long)(prev|(ulong)(cap/8)<<48);
            if(this.text){
                L(r,16)=Live;
            }
        }
        Copy(r+this.head,row,length);
        Commit(p.Main,size);
        Volatile.Write(ref p.Index[slot],tag|(ulong)r);
        p.LiveBytes+=size;
    }
    // ---- 詰め直し ----
    void Compact(Part p,bool force){
        var oldest=this.Oldest();
        while(p.Retired.TryPeek(out var q)&&q.Stamp<=oldest){
            p.Retired.Dequeue();
            this.Return(q.Seg);
        }
        if(p.DeadBytes==0){
            return;
        }
        if(!force){
            // 捨てられる量を数え、少なければ見送る
            long can=0;
            var c=p.Main;
            for(var s=0;s<c.Count;s++){
                var a=(byte*)c.Seg[s];
                for(var o=0;o<c.Used[s];){
                    var z=this.Size(a+o);
                    if(this.Dead(a+o)&&this.End(a+o)<=oldest){
                        can+=z;
                    }
                    o+=z;
                }
            }
            if(can<p.LiveBytes/2){
                p.NextTry=p.DeadBytes*2;
                return;
            }
        }
        var from=p.Main;
        var to=new Chain();
        long live=0,dead=0;
        for(var s=0;s<from.Count;s++){
            var a=(byte*)from.Seg[s];
            for(var o=0;o<from.Used[s];){
                var r=a+o;
                var z=this.Size(r);
                o+=z;
                if(this.Dead(r)){
                    continue;
                }
                var n=this.Move(to,r,z);
                live+=z;
                var key=*(long*)(r+this.head);
                var h=Mix((ulong)key);
                var i=(int)(h>>6)&p.Mask;
                while(At(p.Index[i])!=r){
                    i=(i+1)&p.Mask;
                }
                Volatile.Write(ref p.Index[i],p.Index[i]&~Ptr|(ulong)n);
                if(this.mode=='B'){
                    continue;
                }
                // まだ必要な古い行も写し、つながりを新しい場所へ直す
                var link=this.LinkAt();
                var cur=n;
                while(L(cur,0)>oldest){
                    var next=(ulong)L(cur,link)&Ptr;
                    if(next==0){
                        break;
                    }
                    if((next&1)!=0){
                        cur=(byte*)(next&~1UL);
                        link=8;
                        continue;
                    }
                    var y=(byte*)next;
                    var yz=this.Size(y);
                    var m=this.Move(to,y,yz);
                    dead+=yz;
                    Volatile.Write(ref L(cur,link),(long)((ulong)L(cur,link)&~Ptr|(ulong)m));
                    cur=m;
                    link=this.LinkAt();
                }
            }
        }
        Volatile.Write(ref p.Main,to);
        p.LiveBytes=live;
        p.DeadBytes=dead;
        p.NextTry=0;
        // 途中の読み手が前の場所を見ている間は使い回さない
        var stamp=Interlocked.Increment(ref this.global.V);
        for(var s=0;s<from.Count;s++){
            p.Retired.Enqueue((from.Seg[s],stamp));
        }
        oldest=this.Oldest();
        while(p.Retired.TryPeek(out var q)&&q.Stamp<=oldest){
            p.Retired.Dequeue();
            this.Return(q.Seg);
        }
    }
    long End(byte* p){
        if(this.mode=='A'){
            return L(p,8);
        }
        if(this.mode=='B'){
            return 0;
        }
        return L(p,16);
    }
    byte* Move(Chain to,byte* r,int z){
        var n=this.Append(to,z);
        Words(n,r,z);
        Commit(to,z);
        return n;
    }
    public void CleanAll(){
        foreach(var p in this.parts){
            var oldest=this.Oldest();
            if(p.UndoSeg!=0){
                p.Undo.Enqueue((p.UndoSeg,p.UndoLast));
                p.UndoSeg=0;
            }
            this.TrimUndo(p,oldest);
            this.Compact(p,true);
        }
        lock(this.pool){
            while(this.pool.TryPop(out var s)){
                NativeMemory.AlignedFree((void*)s);
                this.allocated-=Seg;
            }
        }
    }
    // ---- 読む ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static int Even(Part p){
        var s=Volatile.Read(ref p.Seq);
        if((s&1)!=0){
            s=Spin(p);
        }
        return s;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]static int Spin(Part p){
        var w=new SpinWait();
        while(true){
            var s=Volatile.Read(ref p.Seq);
            if((s&1)==0){
                return s;
            }
            w.SpinOnce(sleep1Threshold:-1);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static bool Same(Part p,int s){
        Volatile.ReadBarrier();
        return p.Seq==s;
    }
    /// <summary>読んだ間に書き換わっていなければ ok、書き換わっていれば -1。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static int Check(Part p,int s,int ok){
        if(Same(p,s)){
            return ok;
        }
        return -1;
    }
    int LinkAt(){
        if(this.mode=='A'){
            return 16;
        }
        return 8;
    }
    /// <summary>1件読み。行の全体を buf へ写す。</summary>
    public bool Row(long key,long at,byte* buf){
        var h=Mix((ulong)key);
        var p=this.parts[h&63];
        var tag=h>>48<<48;
        var hd=this.head;
        while(true){
            var q=Even(p);
            var i=(int)(h>>6)&p.Mask;
            while(true){
                var s=Volatile.Read(ref p.Index[i]);
                if(s==0){
                    return false;
                }
                if((s&~Ptr)==tag){
                    var r=At(s);
                    if(*(long*)(r+hd)==key){
                        if(this.mode=='A'){
                            while(L(r,0)>at){
                                r=(byte*)L(r,16);
                                if(r==null){
                                    return false;
                                }
                            }
                            Take(buf,r+hd);
                            return true;
                        }
                        if(this.Get(p,q,r,at,buf,true)==1){
                            return true;
                        }
                        break;
                        // 途中で書き換わった。引き直す
                    }
                }
                i=(i+1)&p.Mask;
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]static void Take(byte* to,byte* row){
        Unsafe.CopyBlockUnaligned(to,row,Fixed);
        var n=*(int*)(row+52);
        if(n>0){
            Words(to+Fixed,row+Fixed,Math.Min(n,200));
        }
    }
    /// <summary>B・C・D の1行を at の時点で buf に作る。1=できた、0=この場所の行ではない(走査では飛ばす)、-1=読み直し。</summary>
    int Get(Part p,int q,byte* r,long at,byte* buf,bool follow){
        var hd=this.head;
        if(this.mode=='B'){
            if(this.text&&(L(r,0)&1)!=0){
                return Check(p,q,0);
            }
            Take(buf,r+hd);
            return Check(p,q,1);
        }
        var begin=L(r,0);
        var link=(ulong)L(r,8)&Ptr;
        if(!follow&&this.text&&L(r,16)<=at){
            return Check(p,q,0);
        }
        if(begin<=at){
            Take(buf,r+hd);
            return Check(p,q,1);
        }
        if(this.mode=='D'){
            Take(buf,r+hd);
        }
        if(!Same(p,q)){
            return -1;
        }
        while(true){
            if(link==0){
                return 0;
            }
            if((link&1)==0){
                // 移す前の行。もう書き換わらない
                if(!follow){
                    return 0;
                }
                r=(byte*)link;
                begin=L(r,0);
                link=(ulong)Volatile.Read(ref L(r,8))&Ptr;
                if(begin<=at||this.mode=='D'){
                    Take(buf,r+hd);
                }
            }else{
                var u=(byte*)(link&~1UL);
                begin=L(u,0);
                link=(ulong)Volatile.Read(ref L(u,8))&Ptr;
                if(this.mode=='C'){
                    if(begin<=at){
                        Take(buf,u+16);
                    }
                }                else{
                    var m=(int)L(u,16);
                    var w=(long*)(u+24);
                    var b=(long*)buf;
                    for(var x=m&127;x!=0;x&=x-1){
                        b[System.Numerics.BitOperations.TrailingZeroCount(x)]=*w++;
                    }
                    if((m&128)!=0){
                        Words((byte*)(b+7),(byte*)w,((int*)b)[13]);
                    }
                }
            }
            if(begin<=at){
                return 1;
            }
        }
    }
    /// <summary>残高の列だけを at の時点で読む。戻り値の意味は Get と同じ。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]int Column(Part p,int q,byte* r,long at,out long value,bool follow){
        var hd=this.head;
        if(this.mode=='B'){
            value=L(r,hd+24);
            if(this.text&&(L(r,0)&1)!=0){
                return Check(p,q,0);
            }
            return Check(p,q,1);
        }
        var begin=L(r,0);
        value=L(r,hd+24);
        if(begin<=at&&(follow||!this.text||L(r,16)>at)){
            return Check(p,q,1);
        }
        return this.OldColumn(p,q,r,at,ref value,follow);
    }
    int OldColumn(Part p,int q,byte* r,long at,ref long value,bool follow){
        var hd=this.head;
        var begin=L(r,0);
        var link=(ulong)L(r,8)&Ptr;
        if(!follow&&this.text&&L(r,16)<=at){
            return Check(p,q,0);
        }
        value=L(r,hd+24);
        if(!Same(p,q)){
            return -1;
        }
        while(begin>at){
            if(link==0){
                return 0;
            }
            if((link&1)==0){
                if(!follow){
                    return 0;
                }
                r=(byte*)link;
                begin=L(r,0);
                link=(ulong)Volatile.Read(ref L(r,8))&Ptr;
                value=L(r,hd+24);
            }            else{
                var u=(byte*)(link&~1UL);
                begin=L(u,0);
                link=(ulong)Volatile.Read(ref L(u,8))&Ptr;
                if(this.mode=='C'){
                    value=L(u,16+24);
                }else{
                    var m=(int)L(u,16);
                    if((m&8)!=0){
                        value=L(u,24+8*System.Numerics.BitOperations.PopCount((uint)m&7));
                    }
                }
            }
        }
        return 1;
    }
    static long Sum(byte* row){
        var f=(long*)row;
        var s=f[0]+f[1]+f[2]+f[3]+f[4]+f[5]+f[6];
        var n=((int*)row)[13];
        for(var i=0;i<n;i+=8){
            s+=f[7+i/8];
        }
        return s;
    }
    public long Read(long key,long at){
        byte* b=stackalloc byte[264];
        if(!this.Row(key,at,b)){
            throw new InvalidDataException($"{this.mode}: {key} が無い");
        }
        return ((long*)b)[3];
    }
    public void Verify(long key,long at,long version,bool text){
        byte* b=stackalloc byte[264];
        byte* e=stackalloc byte[264];
        if(!this.Row(key,at,b)){
            throw new InvalidDataException("無い");
        }
        if(version<0){
            version=((long*)b)[3];
        }
        var n=Program.Make(e,key,version,text);
        if(!new Span<byte>(b,n).SequenceEqual(new(e,n))){
            throw new InvalidDataException($"{this.mode}: 行の中身が違う {key}");
        }
    }
    /// <summary>全件走査。byIndex は索引の枠の順、そうでなければ行の置き場所の順。</summary>
    public long Scan(long at,bool byIndex,bool full){
        long sum=0;
        byte* buf=stackalloc byte[264];
        var hd=this.head;
        var A=this.mode=='A';
        foreach(var p in this.parts){
            Even(p);
            if(byIndex){
                for(var i=0;i<=p.Mask;i++){
                    while(true){
                        var q=Even(p);
                        var s=Volatile.Read(ref p.Index[i]);
                        if(s==0){
                            break;
                        }
                        var r=At(s);
                        if(A){
                            while(L(r,0)>at){
                                r=(byte*)L(r,16);
                                if(r==null){
                                    break;
                                }
                            }
                            if(r!=null){
                                if(full){
                                    sum+=Sum(r+hd);
                                }else{
                                    sum+=L(r,hd+24);
                                }
                            }
                            break;
                        }
                        if(this.Add(p,q,r,at,full,true,buf,ref sum)){
                            break;
                        }
                    }
                }
                continue;
            }
            var c=Volatile.Read(ref p.Main);
            var count=Volatile.Read(ref c.Count);
            var segs=Volatile.Read(ref c.Seg);
            var used=Volatile.Read(ref c.Used);
            if(segs.Length<used.Length){
                segs=Volatile.Read(ref c.Seg);
            }
            for(var g=0;g<count;g++){
                var a=(byte*)segs[g];
                var end=Volatile.Read(ref used[g]);
                for(var o=0;o<end;){
                    var r=a+o;
                    o+=this.Size(r);
                    if(A){
                        if(L(r,0)<=at&&Volatile.Read(ref L(r,8))>at){
                            if(full){
                                sum+=Sum(r+hd);
                            }else{
                                sum+=L(r,hd+24);
                            }
                        }
                        continue;
                    }
                    while(!this.Add(p,Even(p),r,at,full,false,buf,ref sum)){
                    }
                }
            }
        }
        return sum;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]bool Add(Part p,int q,byte* r,long at,bool full,bool follow,byte* buf,ref long sum){
        if(!full){
            var k=this.Column(p,q,r,at,out var v,follow);
            if(k<0){
                return false;
            }
            if(k>0){
                sum+=v;
            }
            return true;
        }
        // 最新の行は写さずに合計し、読んだ後で書き換わっていないことを確かめる
        if(this.mode=='B'||L(r,0)<=at){
            var skip=!follow&&this.text&&(this.mode=='B'&&(L(r,0)&1)!=0||this.mode!='B'&&L(r,16)<=at);
            var n=*(int*)(r+this.head+52);
            if((uint)n>200){
                return false;
            }
            var s=Sum(r+this.head);
            if(!Same(p,q)){
                return false;
            }
            if(!skip){
                sum+=s;
            }
            return true;
        }
        var z=this.Get(p,q,r,at,buf,follow);
        if(z<0){
            return false;
        }
        if(z>0){
            sum+=Sum(buf);
        }
        return true;
    }
    public void Dispose(){
        foreach(var p in this.parts){
            NativeMemory.AlignedFree(p.Index);
            for(var s=0;s<p.Main.Count;s++){
                NativeMemory.AlignedFree((void*)p.Main.Seg[s]);
            }
            foreach(var u in p.Undo){
                NativeMemory.AlignedFree((void*)u.Seg);
            }
            if(p.UndoSeg!=0){
                NativeMemory.AlignedFree((void*)p.UndoSeg);
            }
            foreach(var u in p.Retired){
                NativeMemory.AlignedFree((void*)u.Seg);
            }
        }
        while(this.pool.TryPop(out var s)){
            NativeMemory.AlignedFree((void*)s);
        }
    }
}
