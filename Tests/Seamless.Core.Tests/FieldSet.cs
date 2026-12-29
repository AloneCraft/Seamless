using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using MemoryPack;
using Seamless.Database;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless;
using global::Seamless.Collections.Partitioned;
/// <summary>レコードのフィールドに入れる集合。</summary>
public partial class FieldSet{
    // ---- 作る ----
    [Fact,Trait("Category","Unit")]public void Create(){
        {
            // 0件は、初期値と同じ値で、同じバイトになる
            FieldSet<int,Line> none=[];
            Assert.Equal(default,none);
            Assert.Equal(Bytes(default(FieldSet<int,Line>)),Bytes(none));
            Assert.Null(Content(none));
            FieldSet<string> noText=[];
            Assert.Equal(default,noText);
            Assert.Null(Content(noText));
            Assert.Empty(none);
            Assert.True(noText.Count==0);
        }
        {
            // 同じ行の重複は1つにする
            FieldSet<int,Line> lines=[new(3,30),new(1,10),new(3,30),new(3,30)];
            Assert.Equal(2,lines.Count);
            FieldSet<int> numbers=[5,1,5,5];
            Assert.Equal(2,numbers.Count);
            FieldSet<string> texts=["a","b","a",new string('a',1)];
            Assert.Equal(2,texts.Count);
        }
        {
            // 同じキーで中身が違う
            var error=Assert.Throws<PrimaryKeyViolationException>(()=>{
                FieldSet<int,Line> _=[new(1,10),new(2,20),new(1,11)];
            });
            Assert.Equal(1,error.Key);
            Assert.Equal("An item with key '1' has different values.",error.Message);
            Assert.Throws<PrimaryKeyViolationException>(()=>{
                FieldSet<string,Person> _=[new("a",1,null),new("a",1,"")];
            });
        }
        {
            // 足した順番が違っても、同じバイトになる
            var random=new Random(5);
            var lines=Enumerable.Range(0,50).Select(i=>new Line(i*37-900,i)).ToArray();
            var people=Enumerable.Range(0,50).Select(i=>new Person("名"+i*7,i,NoteOf(i))).ToArray();
            var line=Bytes(global::Seamless.Collections.FieldSet.Create<int,Line>(lines));
            var person=Bytes(global::Seamless.Collections.FieldSet.Create<string,Person>(people));
            for(var turn=0;turn<20;turn++){
                random.Shuffle(lines);
                random.Shuffle(people);
                FieldSet<int,Line> added=default;
                FieldSet<string,Person> named=default;
                foreach(var item in lines){
                    added=added.Add(item);
                }
                foreach(var item in people){
                    named=named.Add(item);
                }
                Assert.Equal(line,Bytes(added));
                Assert.Equal(line,Bytes(global::Seamless.Collections.FieldSet.Create<int,Line>(lines)));
                Assert.Equal(person,Bytes(named));
                Assert.Equal(person,Bytes(global::Seamless.Collections.FieldSet.Create<string,Person>(people)));
            }
        }
        {
            // まとめて足す
            FieldSet<int,Line> lines=[new(1,1),new(2,2)];
            FieldSet<int,Line> more=[..lines,new(3,3),new(1,1)];
            Assert.Equal(3,more.Count);
        }
    }
    // ---- 探す ----
    [Fact,Trait("Category","Unit")]public void Contains(){
        FieldSet<int,Line> lines=[new(3,30),new(1,10)];
        Assert.True(lines.Contains(new(3,30)));
        // キーは同じで中身が違う
        Assert.False(lines.Contains(new(3,31)));
        Assert.False(lines.Contains(new(2,30)));
        FieldSet<string,Person> people=[new("a",1,null),new("b",2,"")];
        Assert.True(people.Contains(new("a",1,null)));
        Assert.False(people.Contains(new("a",1,"")));
        Assert.True(people.Contains(new("b",2,"")));
        Assert.False(people.Contains(new("b",2,null)));
        FieldSet<string> texts=["",new string('長',500)];
        Assert.True(texts.Contains(""));
        Assert.True(texts.Contains(new string('長',500)));
        Assert.False(texts.Contains(new string('長',499)));
        Assert.False(default(FieldSet<int,Line>).Contains(new(1,1)));
        Assert.False(default(FieldSet<string>).Contains(""));
        // 型に独自の Equals があっても、バイトで比べる
        FieldSet<int,AlwaysEqual> rows=[new(1,1)];
        Assert.False(rows.Contains(new(1,2)));
        Assert.Throws<PrimaryKeyViolationException>(()=>rows.Add(new(1,2)));
    }
    [Fact,Trait("Category","Unit")]public void ContainsKey(){
        FieldSet<int,Line> lines=[new(3,30),new(0,10),new(-1,5)];
        Assert.True(lines.ContainsKey(3));
        Assert.True(lines.ContainsKey(0));
        Assert.True(lines.ContainsKey(-1));
        Assert.False(lines.ContainsKey(1));
        Assert.False(default(FieldSet<int,Line>).ContainsKey(0));
        FieldSet<Place,Shop> shops=[new("東京",1,"x"),new("東京",2,null),new("東京都",1,null)];
        Assert.True(shops.ContainsKey(new("東京",2)));
        Assert.True(shops.ContainsKey(new("東京都",1)));
        Assert.False(shops.ContainsKey(new("東京都",2)));
        Assert.False(shops.ContainsKey(new("東",1)));
    }
    [Fact,Trait("Category","Unit")]public void TryGetValue(){
        {
            FieldSet<int,Line> lines=[new(3,30),new(1,10)];
            Assert.True(lines.TryGetValue(3,out var line));
            Assert.Equal(new(3,30),line);
            Assert.False(lines.TryGetValue(2,out line));
            Assert.Equal(default,line);
            Assert.False(default(FieldSet<int,Line>).TryGetValue(0,out _));
        }
        {
            // 空文字と null は、区別して戻る
            FieldSet<string,Person> people=[new("",1,null),new("ひと",2,""),new("ひとり",3,"😀")];
            Assert.True(people.TryGetValue("",out var person));
            Assert.Equal(new("",1,null),person);
            Assert.True(people.TryGetValue("ひと",out person));
            Assert.Equal(new("ひと",2,""),person);
            Assert.True(people.TryGetValue("ひとり",out person));
            Assert.Equal(new("ひとり",3,"😀"),person);
            Assert.False(people.TryGetValue("ひ",out _));
        }
        {
            // 大きさが混ざった列と、入れ子の構造体
            var row=new Mixed(-7,"あ",true,Color.Blue,long.MinValue,new("大阪",-1),null,new(200,-300));
            FieldSet<sbyte,Mixed> rows=[row,new(8,null,false,Color.None,1,default,"z",default)];
            Assert.True(rows.TryGetValue(-7,out var found));
            Assert.Equal(row,found);
            Assert.True(rows.TryGetValue(8,out found));
            Assert.Null(found.Place.City);
        }
        {
            // 入れ子の構造体が文字列を持つキーを、行の列から組み立てる
            var row=new Visit("m",new("京都",3),9,Color.Red);
            FieldSet<VisitKey,Visit> rows=[row,row with{Day=10},row with{Place=new("京都",-3)}];
            Assert.Equal(3,rows.Count);
            Assert.True(rows.TryGetValue(new(new("京都",3),9),out var found));
            Assert.Equal(row,found);
            Assert.False(rows.ContainsKey(new(new("京都",3),11)));
        }
    }
    // ---- 変える ----
    [Fact,Trait("Category","Unit")]public void Add(){
        FieldSet<int,Line> lines=[new(3,30),new(1,10)];
        var before=Bytes(lines);
        var more=lines.Add(new(2,20));
        Assert.Equal(3,more.Count);
        Assert.True(more.Contains(new(2,20)));
        // 元の集合は変わらない
        Assert.Equal(before,Bytes(lines));
        Assert.Equal(2,lines.Count);
        // 同じ行なら、元の集合そのもの
        Assert.Same(Content(lines),Content(lines.Add(new(3,30))));
        var error=Assert.Throws<PrimaryKeyViolationException>(()=>lines.Add(new(3,31)));
        Assert.Equal(3,error.Key);
        FieldSet<string> texts=["a"];
        Assert.Same(Content(texts),Content(texts.Add("a")));
        Assert.Equal(["a","b"],texts.Add("b"));
        Assert.Equal("x",Assert.Single(default(FieldSet<string>).Add("x")));
    }
    [Fact,Trait("Category","Unit")]public void Replace(){
        FieldSet<int,Line> lines=[new(3,30),new(1,10)];
        var before=Bytes(lines);
        var changed=lines.Replace(new(3,31));
        Assert.Equal(before,Bytes(lines));
        Assert.True(changed.Contains(new(3,31)));
        Assert.True(changed.Contains(new(1,10)));
        Assert.Equal(2,changed.Count);
        Assert.Same(Content(lines),Content(lines.Replace(new(3,30))));
        Assert.Throws<KeyNotFoundException>(()=>lines.Replace(new(2,1)));
        Assert.Throws<KeyNotFoundException>(()=>default(FieldSet<int,Line>).Replace(new(2,1)));
        // 長さが変わる行を、長いほうへも短いほうへも置き換える
        FieldSet<string,Person> people=[new("a",1,"い"),new("b",2,"ろ"),new("c",3,"は")];
        foreach(var note in new[]{null,"",new string('長',400),"x"}){
            var other=people.Replace(new("b",9,note));
            FieldSet<string,Person> expected=[new("a",1,"い"),new("b",9,note),new("c",3,"は")];
            Assert.Equal(expected,other);
            Assert.Equal(people,other.Replace(new("b",2,"ろ")));
        }
    }
    [Fact,Trait("Category","Unit")]public void Remove(){
        FieldSet<int,Line> lines=[new(3,30),new(1,10)];
        var before=Bytes(lines);
        Assert.Same(Content(lines),Content(lines.Remove(2)));
        var one=lines.Remove(3);
        Assert.Equal(new(1,10),Assert.Single(one));
        Assert.Equal(before,Bytes(lines));
        // 最後の1件を除くと、初期値と同じになる
        Assert.Null(Content(one.Remove(1)));
        Assert.Equal(default,one.Remove(1));
        Assert.Equal(default,default(FieldSet<int,Line>).Remove(1));
        FieldSet<string> texts=["a","","い"];
        Assert.Equal(["a","い"],texts.Remove(""));
        Assert.Equal(default,texts.Remove("a").Remove("い").Remove(""));
        Assert.Same(Content(texts),Content(texts.Remove("b")));
    }
    // ---- 等しさ ----
    [Fact,Trait("Category","Unit")]public void Equality(){
        FieldSet<int,Line> a=[new(3,30),new(1,10)],b=[new(1,10),new(3,30)],c=[new(1,10),new(3,31)];
        Assert.True(a.Equals(b));
        Assert.True(a.Equals((object)b));
        Assert.False(a.Equals(null));
        Assert.False(a.Equals("a"));
        Assert.True(a==b);
        Assert.False(a!=b);
        Assert.False(a==c);
        Assert.True(a!=c);
        Assert.Equal(a.GetHashCode(),b.GetHashCode());
        Assert.NotEqual(a.GetHashCode(),c.GetHashCode());
        Assert.False(a.Equals(default));
        FieldSet<string> x=["a","い"],y=["い","a"];
        Assert.True(x==y);
        Assert.False(x!=y);
        Assert.True(x.Equals((object)y));
        Assert.Equal(x.GetHashCode(),y.GetHashCode());
        // null と空文字は違う
        FieldSet<string,Person> none=[new("a",1,null)],empty=[new("a",1,"")];
        Assert.True(none!=empty);
        // 集合を持つ行も、値で比べられる
        Assert.Equal(new Order(1,"a",a,x),new Order(1,"a",b,y));
        Assert.Equal(new Order(1,"a",a,x).GetHashCode(),new Order(1,"a",b,y).GetHashCode());
    }
    // ---- 列挙と並び順 ----
    [Fact,Trait("Category","Unit")]public void GetEnumerator(){
        {
            // 数の順ではなく、下の桁のバイトから比べた順
            FieldSet<int> numbers=[1,2,256];
            Assert.Equal([256,1,2],numbers);
            var read=new List<int>();
            foreach(var number in numbers){
                read.Add(number);
            }
            Assert.Equal([256,1,2],read);
            FieldSet<short> shorts=[1,2,256,-1];
            Assert.Equal([256,1,2,-1],shorts);
            FieldSet<long> longs=[1,2,256,-1,long.MinValue];
            Assert.Equal([long.MinValue,256,1,2,-1],longs);
            FieldSet<sbyte> bytes=[-1,0,1,-128];
            Assert.Equal([0,1,-128,-1],bytes);
            FieldSet<ulong> large=[ulong.MaxValue,0,1UL<<56];
            Assert.Equal([0,1UL<<56,ulong.MaxValue],large);
            FieldSet<Int128> huge=[1,-1,(Int128)1<<100,256];
            Assert.Equal([(Int128)1<<100,256,1,-1],huge);
        }
        {
            FieldSet<bool> both=[true,false,true];
            Assert.Equal([false,true],both);
            FieldSet<Color> colors=[Color.Blue,Color.Red,Color.None];
            Assert.Equal([Color.None,Color.Red,Color.Blue],colors);
        }
        {
            // 文字列は UTF-8 のバイト順。始まりが同じなら、短いほうが先
            FieldSet<string> texts=["b","ab","あ","a","","😀","～"];
            Assert.Equal(["","a","ab","b","あ","～","😀"],texts);
        }
        {
            // 複数の列のキーは、キーの型に書いた順に比べる。メモリの中の順ではない
            FieldSet<Reversed,ReversedRow> rows=[new(1,new(2,"a")),new(2,new(1,"b")),new(3,new(1,"a"))];
            Assert.Equal([3,2,1],rows.Select(static row=>row.Value));
            FieldSet<Place> places=[new("b",1),new("a",2),new("a",256)];
            Assert.Equal([new("a",256),new("a",2),new("b",1)],places);
            // メモリの中の並びが、書いた順と違う型
            FieldSet<Moved> moved=[new(2,1),new(1,2)];
            Assert.Equal([new(1,2),new(2,1)],moved);
            FieldSet<(byte,int)> pairs=[(2,1),(1,2)];
            Assert.Equal([(1,2),(2,1)],pairs);
        }
        {
            FieldSet<int,Line> lines=[new(1,1),new(2,2)];
            IEnumerable<Line> rows=lines;
            Assert.Equal([1,2],rows.Select(static row=>row.Key));
            Assert.Equal(3,lines.Sum(static row=>row.Amount));
            Assert.Equal(2,lines.OrderByDescending(static row=>row.Key).First().Key);
            Assert.False(default(FieldSet<int,Line>).GetEnumerator().MoveNext());
            Assert.Equal(2,((System.Collections.IEnumerable)lines).Cast<Line>().Count());
        }
    }
    // ---- 値をそろえる ----
    [Fact,Trait("Category","Unit")]public void NormalizedNumbers(){
        {
            FieldSet<double> numbers=[-0.0,0.0,double.NaN,BitConverter.Int64BitsToDouble(0x7ff8000000000001),BitConverter.Int64BitsToDouble(unchecked((long)0xfff0000000000001)),1.5];
            Assert.Equal(3,numbers.Count);
            Assert.True(numbers.Contains(-0.0));
            Assert.True(numbers.Contains(-double.NaN));
            Assert.All(numbers.Where(static number=>number==0),static number=>Assert.Equal(0L,BitConverter.DoubleToInt64Bits(number)));
            Assert.Same(Content(numbers),Content(numbers.Add(-0.0)));
            Assert.Single(numbers.Remove(-0.0).Remove(BitConverter.Int64BitsToDouble(0x7ff8000000000005)));
            FieldSet<float> small=[-0f,0f,float.NaN,-float.NaN,BitConverter.Int32BitsToSingle(0x7fc00001)];
            Assert.Equal(2,small.Count);
            FieldSet<Half> half=[Half.NegativeZero,Half.Zero,Half.NaN,-Half.NaN];
            Assert.Equal(2,half.Count);
            FieldSet<Complex> complex=[new(-0.0,1),new(0.0,1)];
            Assert.Single(complex);
            FieldSet<Vector3> vectors=[new(0,-0f,1),new(-0f,0,1)];
            Assert.Single(vectors);
        }
        {
            // 小数点以下の桁数は残らない
            FieldSet<decimal> prices=[1.0m,1.00m,1m,0.00m,-0.0m];
            Assert.Equal(2,prices.Count);
            Assert.Equal(["0","1"],prices.Select(static price=>price.ToString(System.Globalization.CultureInfo.InvariantCulture)).Order());
            Assert.True(prices.Contains(1.000m));
        }
        {
            // 小数を持つ行。キーでも、ほかの列でも同じ
            FieldSet<double,Priced> rows=[new(-0.0,1.10m,float.NaN),new(2,-0.0m,-0f)];
            Assert.True(rows.TryGetValue(0.0,out var row));
            Assert.Equal("1.1",row.Price.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(0L,BitConverter.DoubleToInt64Bits(row.Key));
            Assert.True(rows.Contains(new(0.0,1.1m,-float.NaN)));
            Assert.Same(Content(rows),Content(rows.Add(new(0.0,1.100m,float.NaN))));
            Assert.Throws<PrimaryKeyViolationException>(()=>rows.Add(new(-0.0,1.2m,float.NaN)));
            Assert.Single(rows.Remove(-0.0));
            Assert.Equal(rows,global::Seamless.Collections.FieldSet.Create<double,Priced>([new(2,0m,0f),new(0.0,1.1m,float.NaN),new(-0.0,1.10m,float.NaN)]));
        }
    }
    /// <summary>構造体のすき間に残ったバイトは、集合のバイトに出ない。出ると、入れた値を探しても見つからない。</summary>
    [Fact,Trait("Category","Unit")]public void GapsDoNotDependOnTheStack(){
        var time=new DateTimeOffset(2026,12,26,1,2,3,TimeSpan.FromHours(9));
        FieldSet<DateTimeOffset> expected=[time];
        for(var i=0;i<300;i++){
            Dirty((byte)(i+1));
            FieldSet<DateTimeOffset> made=[time];
            Assert.Equal(expected,made);
            Dirty((byte)(i+7));
            Assert.True(made.Contains(time));
        }
        [MethodImpl(MethodImplOptions.NoInlining)]static void Dirty(byte value){
            Span<byte> stack=stackalloc byte[2048];
            stack.Fill(value);
        }
    }
    [Fact,Trait("Category","Unit")]public void NormalizedTimes(){
        var time=new DateTime(2026,12,26,1,2,3,DateTimeKind.Unspecified);
        {
            // 時刻は変えずに、種類を UTC にする
            FieldSet<DateTime> times=[time,DateTime.SpecifyKind(time,DateTimeKind.Local),DateTime.SpecifyKind(time,DateTimeKind.Utc)];
            var kept=Assert.Single(times);
            Assert.Equal(time.Ticks,kept.Ticks);
            Assert.Equal(DateTimeKind.Utc,kept.Kind);
            Assert.True(times.Contains(DateTime.SpecifyKind(time,DateTimeKind.Local)));
        }
        {
            // 時差0の同じ時刻にする
            var tokyo=new DateTimeOffset(time,TimeSpan.FromHours(9));
            FieldSet<DateTimeOffset> times=[tokyo,tokyo.ToUniversalTime(),tokyo.ToOffset(TimeSpan.FromHours(-5))];
            var kept=Assert.Single(times);
            Assert.Equal(tokyo,kept);
            Assert.Equal(TimeSpan.Zero,kept.Offset);
            FieldSet<DateTimeOffset,Event> events=[new(tokyo,"a")];
            Assert.True(events.ContainsKey(tokyo.ToOffset(TimeSpan.FromHours(3))));
        }
        FieldSet<Guid> ids=[Guid.Empty,new("00112233-4455-6677-8899-aabbccddeeff"),Guid.Empty];
        Assert.Equal(2,ids.Count);
        FieldSet<DateOnly> days=[new(2026,1,1),new(2026,1,1)];
        Assert.Single(days);
        FieldSet<TimeOnly> hours=[new(1,2)];
        Assert.Equal([new(1,2)],hours);
        FieldSet<TimeSpan> spans=[TimeSpan.Zero,-TimeSpan.Zero,TimeSpan.MinValue];
        Assert.Equal(2,spans.Count);
        FieldSet<char> letters=['b','a','あ'];
        Assert.Equal(3,letters.Count);
        FieldSet<nint> sizes=[1,1,-1];
        Assert.Equal(2,sizes.Count);
    }
    [Fact,Trait("Category","Unit")]public void NormalizedOptions(){
        // null の中身に、ごみが残っている
        var raw=new RawOption(false,0x77777777);
        Assert.Null(Unsafe.As<RawOption,int?>(ref raw));
        var numbers=global::Seamless.Collections.FieldSet.Create<int?>(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<RawOption,int?>(ref raw),1));
        Assert.Equal(new byte[8],Body(numbers).AsSpan(4).ToArray());
        Assert.True(numbers.Contains(null));
        Assert.Same(Content(numbers),Content(numbers.Add(null)));
        Assert.Same(Content(numbers),Content(numbers.Add(Unsafe.As<RawOption,int?>(ref raw))));
        numbers=numbers.Add(5).Add(0);
        Assert.Equal(3,numbers.Count);
        Assert.Equal([null,0,5],numbers.Order());
        FieldSet<double?> doubles=[-0.0,0.0,null,double.NaN,-double.NaN];
        Assert.Equal(3,doubles.Count);
        FieldSet<Priced2?> prices=[new(1.0m,-0.0),new(1.00m,0.0),null];
        Assert.Equal(2,prices.Count);
        // null になるキー
        FieldSet<int?,Optional> rows=[new(null,1.50m,"a"),new(3,null,null)];
        Assert.True(rows.TryGetValue(null,out var row));
        Assert.Equal(new(null,1.5m,"a"),row);
        Assert.True(rows.Contains(new(3,null,null)));
        Assert.Single(rows.Remove(null));
    }
    [Fact,Trait("Category","Unit")]public void NormalizedBuffers(){
        {
            // 同じ型を続けて置く構造体。固定長バッファーは Database.Query.Tests の FieldSetStorage で確かめる
            var line=new Lined();
            line[2]=-0.0;
            FieldSet<Lined> lines=[line,new Lined()];
            Assert.Single(lines);
            line[1]=5;
            lines=lines.Add(line);
            Assert.True(lines.Contains(line));
            Assert.Equal(2,lines.Count);
            // 参照を含む、続けて置く構造体
            var words=new Words();
            words[0]="a";
            words[1]="い";
            FieldSet<int,Holding<Words>> texts=[new(1,words)];
            Assert.True(texts.TryGetValue(1,out var found));
            Assert.Equal("a",found.Value[0]);
            Assert.Equal("い",found.Value[1]);
        }
        {
            // 重なっていても、そろえる物がなければ使える
            FieldSet<Overlapped> set=[new(){Whole=1},new(){Low=1}];
            Assert.Single(set);
            FieldSet<int,Holding3<Overlapped>> rows=[new(1,"a",new(){Whole=1L<<40|1})];
            Assert.True(rows.TryGetValue(1,out var row));
            Assert.Equal(1L<<40|1,row.Value.Whole);
        }
        {
            FieldSet<Vector128<int>> set=[Vector128.Create(1),Vector128.Create(1),Vector128.Create(2)];
            Assert.Equal(2,set.Count);
        }
    }
    [Fact,Trait("Category","Unit")]public void Gaps(){
        // すき間にごみがあっても、同じ行は同じバイトになる
        Assert.True(Unsafe.SizeOf<Gapped>()>1+8+2);
        var clean=new Gapped[]{Gapped.Create(1,2,3),Gapped.Create(4,5,6)};
        var bytes=new byte[2*Unsafe.SizeOf<Gapped>()];
        bytes.AsSpan().Fill(0xEE);
        var dirty=MemoryMarshal.Cast<byte,Gapped>(bytes.AsSpan());
        for(var i=0;i<2;i++){
            dirty[i].Id=clean[i].Id;
            dirty[i].Amount=clean[i].Amount;
            dirty[i].Kind=clean[i].Kind;
        }
        Assert.Contains((byte)0xEE,bytes);
        var set=global::Seamless.Collections.FieldSet.Create<GappedKey,Gapped>(clean);
        var other=global::Seamless.Collections.FieldSet.Create<GappedKey,Gapped>(dirty);
        Assert.Equal(Bytes(set),Bytes(other));
        Assert.Equal(set.GetHashCode(),other.GetHashCode());
        Assert.True(set.Contains(dirty[0]));
        Assert.Same(Content(set),Content(set.Add(dirty[1])));
        Assert.True(set.ContainsKey(dirty[0].Key));
        Assert.Equal(Bytes(set.Remove(clean[1].Key)),Bytes(default(FieldSet<GappedKey,Gapped>).Add(dirty[0])));
        Assert.DoesNotContain((byte)0xEE,Content(other)!);
        // 配列の中の、すき間
        FieldSet<int,Holding<Gapped[]>> a=[new(1,clean)],b=[new(1,dirty.ToArray())];
        Assert.Equal(Bytes(a),Bytes(b));
    }
    // ---- 参照型 ----
    [Fact,Trait("Category","Unit")]public void Arrays(){
        {
            // null と空の配列は、区別して戻る。要素の null も戻る
            Listed[] rows=[
                new(1,null,null,null,null),
                new(2,[],[],[],[]),
                new(3,[1,2],["a",null,"","い"],[[1.5,-0.0],null,[]],[new("p",1),default])
            ];
            FieldSet<int,Listed> set=[..rows];
            foreach(var row in rows){
                Assert.True(set.TryGetValue(row.Key,out var found));
                Assert.Equal(row.Raw,found.Raw);
                Assert.Equal(row.Texts,found.Texts);
                Assert.Equal(row.Numbers,found.Numbers);
                Assert.Equal(row.Places,found.Places);
                Assert.True(set.Contains(row));
            }
            Assert.True(set.TryGetValue(3,out var last));
            Assert.Equal(0L,BitConverter.DoubleToInt64Bits(last.Numbers![0]![1]));
            // 渡した配列は書き換えない
            Assert.True(double.IsNegative(rows[2].Numbers![0]![1]));
            // 中身が同じ別の配列なら、同じ行
            Assert.Same(Content(set),Content(set.Add(new(3,[1,2],["a",null,"","い"],[[1.5,0.0],null,[]],[new("p",1),default]))));
            Assert.False(set.Contains(new(3,[1,2],["a","","","い"],[[1.5,0.0],null,[]],[new("p",1),default])));
            Assert.False(set.Contains(new(2,null,[],[],[])));
        }
        {
            // 配列がキー。書き出した中身のバイト順
            FieldSet<byte[]> keys=[[2],[1,2],[1],[],[1,2]];
            Assert.Equal([[],[1],[1,2],[2]],keys);
            Assert.True(keys.Contains([1,2]));
            Assert.False(keys.Contains([1,3]));
            FieldSet<string?[]> texts=[["a",null],["a",""],["a",null]];
            Assert.Equal(2,texts.Count);
            Assert.True(texts.Contains(["a",null]));
            FieldSet<double[]> numbers=[[-0.0,1],[0.0,1]];
            Assert.Single(numbers);
            FieldSet<byte[],Holding2<byte[]>> rows=[new([1],1),new([],2)];
            Assert.True(rows.TryGetValue([],out var row));
            Assert.Equal(2,row.Value);
        }
    }
    [Fact,Trait("Category","Unit")]public void Objects(){
        {
            // クラスの列
            var memo=new Memo("a",1.50m,new("b",0.0m,null));
            FieldSet<int,Holding<Memo?>> set=[new(1,memo),new(2,null)];
            Assert.True(set.TryGetValue(1,out var found));
            Assert.Equal(memo,found.Value);
            Assert.NotSame(memo,found.Value);
            Assert.Equal("1.5",found.Value!.Price.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // 渡したオブジェクトは書き換えない
            Assert.Equal("1.50",memo.Price.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(set.TryGetValue(2,out found));
            Assert.Null(found.Value);
            Assert.True(set.Contains(new(1,new("a",1.500m,new("b",0m,null)))));
        }
        {
            // 要素そのものがクラス。継承元の列も書き、コンストラクターは呼ばない
            Document[] rows=[new(3,"い",[1]),new(1,null,null),new(256,"",[])];
            var made=Document.Made;
            FieldSet<int,Document> set=[..rows];
            Assert.Equal([256,1,3],set.Select(static row=>row.Key));
            foreach(var row in rows){
                Assert.True(set.TryGetValue(row.Key,out var found));
                Assert.Equal(row.Title,found.Title);
                Assert.Equal(row.Body,found.Body);
                Assert.True(set.Contains(row));
            }
            Assert.False(set.TryGetValue(5,out var none));
            Assert.Null(none);
            Assert.Equal(made,Document.Made);
            set=set.Replace(new(3,"う",null)).Remove(1);
            Assert.Equal(2,set.Count);
            Assert.Throws<ArgumentException>(()=>set.Add(null!));
            Assert.Throws<ArgumentException>(()=>set.Contains(null!));
            Assert.Throws<ArgumentException>(()=>{FieldSet<int,Document> _=[null!];});
        }
        {
            // 列が整数だけのクラス
            FieldSet<int,Counter> counters=[new(1,2),new(1,2),new(3,4)];
            Assert.Equal([new(1,2),new(3,4)],counters);
        }
        {
            // 値の集合の要素がクラス
            FieldSet<Counter> counters=[new(3,4),new(1,2),new(3,4)];
            Assert.Equal([new(1,2),new(3,4)],counters);
            Assert.True(counters.Contains(new(1,2)));
        }
        {
            // クラスのキー。そのまま持つ場合と、行の列から組み立てる場合
            FieldSet<PlaceName,Holding2<PlaceName>> held=[new(new("a",1),1),new(new("b",2),2)];
            Assert.True(held.TryGetValue(new("b",2),out var row));
            Assert.Equal(2,row.Value);
            FieldSet<PlaceName,Built> built=[new("b",1,5),new("a",2,6),new("a",256,7)];
            Assert.Equal([7,6,5],built.Select(static item=>item.Value));
            Assert.True(built.TryGetValue(new("a",2),out var found));
            Assert.Equal(new("a",2,6),found);
            Assert.Equal(2,built.Remove(new("a",2)).Count);
            Assert.Throws<ArgumentException>(()=>held.ContainsKey(new(null!,1)));
            Assert.Throws<ArgumentException>(()=>built.ContainsKey(new(null!,1)));
            Assert.Throws<ArgumentException>(()=>built.ContainsKey(null!));
        }
    }
    [Fact,Trait("Category","Unit")]public void Nested(){
        // 集合を中に持つ行
        FieldSet<int,Holding<FieldSet<string>>> set=[new(1,["b","a"]),new(2,default)];
        Assert.True(set.Contains(new(1,["a","b"])));
        Assert.True(set.TryGetValue(1,out var row));
        Assert.Equal(["a","b"],row.Value);
        Assert.True(set.TryGetValue(2,out row));
        Assert.Equal(default,row.Value);
        FieldSet<int,Order> orders=[new(1,"a",Lines,Tags),new(2,"",default,default)];
        Assert.True(orders.TryGetValue(1,out var order));
        Assert.Equal(new(1,"a",Lines,Tags),order);
    }
    [Fact,Trait("Category","Unit")]public void BadStrings(){
        // キーの中の参照型は null にできない
        Assert.Throws<ArgumentException>(()=>{FieldSet<string> _=["a",null!];});
        Assert.Throws<ArgumentException>(()=>default(FieldSet<string>).Add(null!));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<string>).Contains(null!));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<string>).Remove(null!));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<byte[]>).Add(null!));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<Memo>).Add(null!));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<Memo>).Add(new("a",1,null)));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<string,Person>).Add(new(null!,1,null)));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<string,Person>).ContainsKey(null!));
        Assert.Throws<ArgumentException>(()=>default(FieldSet<Place,Shop>).TryGetValue(new(null!,1),out _));
        Assert.Throws<ArgumentException>(()=>{FieldSet<Place> _=[default];});
        // 対になっていない代用文字は、UTF-8 に直せない
        Assert.Throws<EncoderFallbackException>(()=>{FieldSet<string> _=["\uD800"];});
        Assert.Throws<EncoderFallbackException>(()=>default(FieldSet<string>).Add("a\uDC00"));
        Assert.Throws<EncoderFallbackException>(()=>default(FieldSet<string>).Contains("\uD800a"));
        Assert.Throws<EncoderFallbackException>(()=>default(FieldSet<string,Person>).Add(new("a",1,"\uD800")));
        Assert.Throws<EncoderFallbackException>(()=>default(FieldSet<string,Person>).ContainsKey("\uD800"));
    }
    /// <summary>保存した値を読めなくしないため、バイトの並びそのものを固定の値で確かめる。</summary>
    [Fact,Trait("Category","Unit")]public void Format(){
        {
            // 件数、行の順。byte の後ろの3バイトは、すき間
            FieldSet<int,Small> rows=[new(1,2),new(256,0xFF)];
            Assert.Equal("02000000 00010000 FF000000 01000000 02000000",Hex(Body(rows)));
            FieldSet<short> shorts=[-2,1];
            Assert.Equal("02000000 0100FEFF",Hex(Body(shorts)));
            FieldSet<double> doubles=[-0.0,-double.NaN];
            Assert.Equal("02000000 00000000 00000000 00000000 0000F87F",Hex(Body(doubles)));
            // 前に、形の番号が1バイトで付く
            Assert.Equal("01020000 000100FE FF",Hex(Content(shorts)!));
            FieldSet<DateTimeOffset> times=[new(2026,12,26,1,2,3,TimeSpan.FromHours(-5))];
            Assert.Equal("01010000 00000000 00000000 0080FF2E C31563DF 08",Hex(Content(times)!));
            // さらに、MemoryPack の、列の数と長さが前に付く
            Assert.Equal("01090000 00010200 00000100 FEFF",Hex(Bytes(shorts)));
            Assert.Equal("01FFFFFF FF",Hex(Bytes(default(FieldSet<short>))));
        }
        {
            // 件数、行ごとの終わり、行の順。行は、長さの決まった列、文字列ごとの長さ、文字列の中身
            FieldSet<string,Person> rows=[new("b",1,"あ"),new("a",-1,null)];
            Assert.Equal("02000000 0D000000 1D000000 FFFFFFFF 01000000 FFFFFFFF 61"+"010000 00010000 00030000 0062E381 82",Hex(Body(rows)));
            // 文字列だけの集合は、中身だけ
            FieldSet<string> texts=["あ","","a"];
            Assert.Equal("03000000 00000000 01000000 04000000 61E38182",Hex(Body(texts)));
        }
        {
            // 宣言した順に、すき間なく置く。メモリの中の順ではない。入れ子の構造体も、その場で開く
            FieldSet<int,Declared> rows=[new(1,0x02030405,"a",new(6,0x0708),"b",new("c",9),10)];
            Assert.Equal("01000000 23000000 01050403 02060807 09000000 0A000000 00000000 01000000 01000000 01000000 616263",Hex(Body(rows)));
        }
        {
            // クラスの行も同じ。継承元の列が先
            FieldSet<int,Document> rows=[new(5,"a",[1,2])];
            Assert.Equal("01000000 0F000000 05000000 01000000 02000000 610102",Hex(Body(rows)));
            // 配列。参照を含まない要素は続けて置き、含む要素は、件数、要素ごとの終わり、要素の順
            FieldSet<int,Holding<short[]?>> numbers=[new(1,[1,-1]),new(2,[]),new(3,null)];
            Assert.Equal("03000000 0C000000 14000000 1C000000 01000000 04000000 0100FFFF 02000000 00000000 03000000 FFFFFFFF",Hex(Body(numbers)));
            FieldSet<int,Holding<string?[]?>> texts=[new(1,["a",null]),new(2,[]),new(3,null)];
            Assert.Equal("03000000 1D000000 29000000 31000000 01000000 15000000 02000000 05000000 09000000 01000000 61FFFFFF FF020000 00040000 00000000 00030000 00FFFFFF FF",Hex(Body(texts)));
        }
    }
    [Fact,Trait("Category","Unit")]public void ReadBack(){
        FieldSet<int,Line> lines=[new(3,30),new(1,10)];
        FieldSet<string,Person> people=[new("a",1,null),new("い",2,"")];
        FieldSet<string> texts=["a","い",""];
        FieldSet<Color> colors=[Color.Blue];
        FieldSet<int,Document> documents=[new(1,"a",[1])];
        Assert.Equal(lines,MemoryPackSerializer.Deserialize<FieldSet<int,Line>>(Bytes(lines)));
        Assert.Equal(people,MemoryPackSerializer.Deserialize<FieldSet<string,Person>>(Bytes(people)));
        Assert.Equal(texts,MemoryPackSerializer.Deserialize<FieldSet<string>>(Bytes(texts)));
        Assert.Equal(colors,MemoryPackSerializer.Deserialize<FieldSet<Color>>(Bytes(colors)));
        Assert.True(documents==MemoryPackSerializer.Deserialize<FieldSet<int,Document>>(Bytes(documents)));
        Assert.Equal(default,MemoryPackSerializer.Deserialize<FieldSet<int,Line>>(Bytes(default(FieldSet<int,Line>))));
        // 壊れたバイト
        Broken<FieldSet<int,Line>>(Content(lines)!,static bytes=>new(bytes));
        Broken<FieldSet<string,Person>>(Content(people)!,static bytes=>new(bytes));
        Broken<FieldSet<string>>(Content(texts)!,static bytes=>new(bytes));
        Broken<FieldSet<Color>>(Content(colors)!,static bytes=>new(bytes));
        Broken<FieldSet<int,Document>>(Content(documents)!,static bytes=>new(bytes));
        var whole=Bytes(lines);
        whole[6]++;
        Assert.Throws<InvalidDataException>(()=>MemoryPackSerializer.Deserialize<FieldSet<int,Line>>(whole));
        static void Broken<T>(byte[] bytes,Func<byte[],T> create){
            create(bytes);
            Assert.Throws<InvalidDataException>(()=>create([]));
            Assert.Throws<InvalidDataException>(()=>create([1]));
            Assert.Throws<InvalidDataException>(()=>create([1,1,0,0]));
            Assert.Throws<InvalidDataException>(()=>create([1,0,0,0,0]));
            // 形の番号のないバイトと、違う番号
            Assert.Throws<InvalidDataException>(()=>create(bytes[1..]));
            byte[] other=[2,..bytes[1..]];
            Assert.Contains("format number",Assert.Throws<InvalidDataException>(()=>create(other)).Message);
            Assert.Throws<InvalidDataException>(()=>create(bytes[..^1]));
            Assert.Throws<InvalidDataException>(()=>create([..bytes,0]));
            foreach(var count in new[]{-1,0,int.MinValue,int.MaxValue,1<<30,BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1))+1}){
                var counted=bytes.ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(counted.AsSpan(1),count);
                Assert.Throws<InvalidDataException>(()=>create(counted));
            }
        }
    }
    // ---- 使えない型 ----
    [Fact,Trait("Category","Unit")]public void Unusable(){
        RefuseValue(new object(),"is not a sealed class");
        RefuseValue<IComparable>(1,"is not a sealed class");
        RefuseValue<Action>(static ()=>{},"is a delegate");
        RefuseValue(new Open(1),"is not a sealed class");
        RefuseValue(new List<int>(),"is not a sealed class");
        RefuseValue(new Version(1,2),"is a class of .NET");
        // 継承元が .NET のクラス
        RefuseValue(new Extended(),"is a class of .NET");
        RefuseValue(new int[1,1],"more than one dimension");
        RefuseValue(new List<int>[1],"is not a sealed class");
        RefuseValue(new Tree(1,null),"contains itself");
        RefuseValue(new Branch(1,null),"contains itself");
        RefuseValue(new Hidden(),"overlapping fields");
        RefuseValue(new HiddenOption(),"overlapping fields");
        // 参照型は、違う型どうしも、同じ型どうしも重ねられない
        RefuseValue(new OverlappedReferences(),"holds a reference");
        RefuseValue(new OverlappedTexts(),"holds a reference");
        RefuseValue(new OverlappedHolder(),"holds a reference");
        RefuseValue(new OverlappedClass(),"holds a reference");
        RefuseValue(new InheritedOverlap(),"holds a reference");
        RefuseRow<int,Holding<OverlappedReferences>>(new(1,default));
        RefuseValue(Vector128<double>.Zero,"hides floating-point");
        RefuseValue(Vector256<float>.Zero,"hides floating-point");
        RefuseValue(Vector<double>.Zero,"hides floating-point");
        // 型引数が膨らみ続ける型
        RefuseValue(new Growing<int>(null),"256 or more types");
        RefuseValue(new Swelling<int>(null),"256 or more types");
        RefuseRow<int,Holding<object>>(new(1,"a"));
        RefuseRow<int,Holding<Open>>(new(1,new(1)));
        RefuseRow<int,Holding<Holding<object>[]>>(new(1,[]));
        RefuseRow<int,OpenRow>(new(1));
        // 同じ補助で、使える型は通る
        AcceptRow<int,Holding<int>>(new(1,1));
        AcceptRow<int,Holding<string>>(new(1,"a"));
        AcceptRow<int,Holding<Place>>(new(1,new("a",1)));
        // 場所を指定しても、重ならなければ使える
        AcceptRow<int,Holding<ApartReferences>>(new(1,new(){First="a",Second="b",Number=2}));
        // 調べる型は255個まで。整数は数えず、decimal は数える
        Assert.Null(global::Seamless.Collections.FieldTypes.Refusal(Chain(typeof(int),255)));
        Assert.Contains("256 or more types",global::Seamless.Collections.FieldTypes.Refusal(Chain(typeof(int),256)));
        Assert.Null(global::Seamless.Collections.FieldTypes.Refusal(Chain(typeof(decimal),254)));
        Assert.Contains("256 or more types",global::Seamless.Collections.FieldTypes.Refusal(Chain(typeof(decimal),255)));
        static Type Chain(Type inner,int count){
            for(var i=0;i<count;i++){
                inner=typeof(Link<>).MakeGenericType(inner);
            }
            return inner;
        }
    }
    [Fact,Trait("Category","Unit")]public void ComputedKeys(){
        RefuseRow<int,Doubled>(new(1));
        RefuseRow<int,Absolute>(new(-1));
        RefuseRow<string,Lowered>(new("A"));
        RefuseRow<string,Trimmed>(new("a"));
        RefuseRow<Pair,Constant>(new(1));
        RefuseRow<Pair,Twice>(new(1));
        RefuseRow<Whole,Shared>(new(new(){Whole=1}));
        RefuseRow<int,Failing>(new(1));
        RefuseRow<int,Unwrapped>(new(1));
        RefuseRow<DateTime,Converted>(new(DateTimeOffset.UnixEpoch));
        // キーの計算には、型として正しい値だけを渡す。壊れた decimal を足すと、戻ってこないことがある
        RefuseRow<decimal,Total>(new(1,2));
        RefuseRow<decimal,OptionalTotal>(new(1,2));
        RefuseRow<decimal,AbsoluteNumber>(new(-1));
        RefuseRow<decimal,RoundedNumber>(new(1.234m));
        RefuseRow<decimal,ListedTotal>(new(default));
        AcceptRow<decimal,Taxed>(new(-1.25m,2.5m));
        AcceptRow<PriceKey,Dated>(new(1.5m,new(2026,12,26,1,2,3,TimeSpan.FromHours(9)),null,new(2026,12,26)));
        AcceptRow<Price,CheckedPrice>(new(5));
        // ふだんは列そのもので、ある値だけ計算になるキーは、その値を入れたときに止める
        FieldSet<int,Rarely> rows=[new(1),new(2)];
        Assert.Throws<NotSupportedException>(()=>rows.Add(new(1234567)));
        Assert.Throws<NotSupportedException>(()=>{FieldSet<int,Rarely> _=[new(1234567)];});
        // 値の範囲を確かめるキーは使える
        AcceptRow<Positive,Checked>(new(5));
        // 列と違う順のキー、名前の違う列のキー
        AcceptRow<Pair,Crossed>(new(1,2));
        FieldSet<Pair,Crossed> crossed=[new(1,2),new(2,1)];
        Assert.True(crossed.TryGetValue(new(1,2),out var row));
        Assert.Equal(new(2,1),row);
    }
    private static void RefuseValue<T>(T item,string reason){
        Refuse(()=>global::Seamless.Collections.FieldSet.Create<T>([item]),reason);
        Refuse(()=>default(FieldSet<T>).Add(item),reason);
        Refuse(()=>default(FieldSet<T>).Contains(item),reason);
        Refuse(()=>default(FieldSet<T>).Remove(item),reason);
        Refuse(()=>new FieldSet<T>([1,0,0,0]),reason);
        Assert.True(default(FieldSet<T>).Count==0);
        Assert.False(default(FieldSet<T>).GetEnumerator().MoveNext());
    }
    private static void RefuseRow<TKey,T>(T item) where T:IRecord<TKey>{
        Refuse(()=>global::Seamless.Collections.FieldSet.Create<TKey,T>([item]));
        Refuse(()=>default(FieldSet<TKey,T>).Add(item));
        Refuse(()=>default(FieldSet<TKey,T>).Replace(item));
        Refuse(()=>default(FieldSet<TKey,T>).Contains(item));
        Refuse(()=>default(FieldSet<TKey,T>).ContainsKey(default!));
        Refuse(()=>default(FieldSet<TKey,T>).TryGetValue(default!,out _));
        Refuse(()=>default(FieldSet<TKey,T>).Remove(default!));
        Refuse(()=>new FieldSet<TKey,T>([1,0,0,0]));
        Assert.True(default(FieldSet<TKey,T>).Count==0);
        Assert.True(default(FieldSet<TKey,T>)==default);
    }
    private static void AcceptRow<TKey,T>(T item) where T:IRecord<TKey>{
        var set=global::Seamless.Collections.FieldSet.Create<TKey,T>([item]);
        Assert.True(set.Contains(item));
        Assert.True(set.TryGetValue(item.Key,out var found));
        Assert.Equal(item,found);
        Assert.Equal(default,set.Remove(item.Key));
    }
    private static void Refuse(Action use,string reason="")=>Assert.Contains(reason,Assert.IsType<NotSupportedException>(Record.Exception(use)).Message);
    // ---- 集合としての比較 ----
    [Fact,Trait("Category","Unit")]public void Relations(){
        FieldSet<int,Line> small=[new(1,1)],large=[new(1,1),new(2,2)],other=[new(1,2),new(2,2)];
        global::Seamless.Collections.ISet<Line> a=small;
        global::Seamless.Collections.ISet<int,Line> b=large;
        Assert.True(a.IsSubsetOf(b));
        Assert.True(a.IsProperSubsetOf(b));
        Assert.True(b.IsSupersetOf(a));
        Assert.True(b.IsProperSupersetOf(a));
        Assert.True(a.Overlaps(b));
        Assert.False(a.Overlaps(other));
        Assert.False(b.SetEquals(other));
        Assert.True(b.SetEquals([new(2,2),new(1,1),new(2,2)]));
        Assert.True(b.ContainsKey(2));
        Assert.True(b.TryGetValue(2,out var line));
        Assert.Equal(new(2,2),line);
        Assert.Equal(2L,b.GetLongCount());
        FieldSet<string> texts=["a","b"];
        global::Seamless.Collections.ISet<string> set=texts;
        Assert.True(set.SetEquals(["b","a"]));
        Assert.True(set.IsProperSupersetOf(["b"]));
        Assert.False(set.Overlaps(["c"]));
    }
    // ---- .NET の辞書と突き合わせる ----
    [Fact,Trait("Category","Unit")]public void FollowsDictionary(){
        Follow<int,Line>(static random=>new(random.Next(-300,300)*127,random.Next(3)),static key=>[Number(key)]);
        Follow<long,Wide>(static random=>new(random.Next(3),random.NextInt64(-40,40)*(1L<<random.Next(40))),static key=>[Number(key)]);
        Follow<string,Person>(static random=>new(Word(random),random.Next(3),Note(random)),static key=>[Encoding.UTF8.GetBytes(key)]);
        Follow<int,Named>(static random=>new(Note(random),random.Next(-100,100)*3,Note(random)),static key=>[Number(key)]);
        Follow<Place,Shop>(static random=>new(Word(random),random.Next(-3,4)*128,Note(random)),static key=>[Encoding.UTF8.GetBytes(key.City),Number(key.Number)]);
        Follow<Pair,Crossed>(static random=>new(random.Next(-12,12)*100,random.Next(-12,12)),static key=>[Number(key.A),Number(key.B)]);
        Follow<VisitKey,Visit>(static random=>new(Note(random),new(Word(random),random.Next(2)),(short)random.Next(-2,2),(Color)random.Next(3)),
            static key=>[Encoding.UTF8.GetBytes(key.Place.City),Number(key.Place.Number),Number(key.Day)]);
    }
    [Fact,Trait("Category","Unit")]public void FollowsDictionaryWithNormalizedRows(){
        Follow<double,Priced>(static random=>new(Real(random),Money(random),(float)Real(random)),static key=>[Number(key)]);
        // 配列を持つ行は、.NET の等しさでは中身を比べないので、中身を比べる式を渡す
        Follow<double,Series>(static random=>new(Real(random),Reals(random),[Note(random),Word(random)]),static key=>[Number(key)],
            static (a,b)=>a.Key.Equals(b.Key)&&Same(a.Values,b.Values)&&Same(a.Notes,b.Notes));
        Follow<int,Document>(static random=>new(random.Next(-90,90)*60,Note(random),Raw(random)),static key=>[Number(key)],
            static (a,b)=>a.Key==b.Key&&a.Title==b.Title&&Same(a.Body,b.Body));
        Follow<PlaceName,Built>(static random=>new(Word(random),random.Next(-3,4)*128,random.Next(3)),static key=>[Encoding.UTF8.GetBytes(key.City),Number(key.Number)]);
        static bool Same<TItem>(TItem[]? a,TItem[]? b){
            if(a is null||b is null){
                return a is null&&b is null;
            }else{
                return a.AsSpan().SequenceEqual(b);
            }
        }
    }
    [Fact,Trait("Category","Unit")]public void FollowsHashSet(){
        FollowValues<int>(static random=>random.Next(-200,200)*63,static value=>[Number(value)]);
        FollowValues<string>(Word,static value=>[Encoding.UTF8.GetBytes(value)]);
        FollowValues<Place>(static random=>new(Word(random),random.Next(4)),static value=>[Encoding.UTF8.GetBytes(value.City),Number(value.Number)]);
        FollowValues<Color>(static random=>(Color)random.Next(-3,300),static value=>[Number((int)value)]);
        FollowValues<double>(Real,static value=>[Number(value)]);
        FollowValues<DateTime>(static random=>new(random.Next(400)*1000L,(DateTimeKind)random.Next(3)),static value=>[Number(value.Ticks|1L<<62)]);
    }
    private static void Follow<TKey,T>(Func<Random,T> create,Func<TKey,byte[][]> columns,Func<T,T,bool>? equals=null) where T:IRecord<TKey> where TKey:notnull{
        equals??=EqualityComparer<T>.Default.Equals;
        var random=new Random(77);
        var model=new global::System.Collections.Generic.Dictionary<TKey,T>();
        FieldSet<TKey,T> set=default;
        for(var turn=0;turn<6_000;turn++){
            var item=create(random);
            var key=item.Key;
            var known=model.TryGetValue(key,out var existing);
            var before=set;
            var bytes=Content(set);
            var copy=bytes?.ToArray();
            Assert.Equal(known,set.ContainsKey(key));
            Assert.Equal(known,set.TryGetValue(key,out var found));
            if(known){
                Assert.True(equals(existing!,found!));
            }else{
            }
            var same=known&&equals(existing!,item);
            Assert.Equal(same,set.Contains(item));
            // 増える時期と減る時期を交互に作る
            var action=random.Next(10);
            if(action<2||action<6&&turn/500%2==0){
                if(known&&!same){
                    Assert.Throws<PrimaryKeyViolationException>(()=>before.Add(item));
                }else{
                    set=set.Add(item);
                    model[key]=item;
                }
            }else if(action<8){
                set=set.Remove(key);
                model.Remove(key);
            }else if(known){
                set=set.Replace(item);
                model[key]=item;
            }else{
                Assert.Throws<KeyNotFoundException>(()=>before.Replace(item));
            }
            Assert.Equal(model.Count,set.Count);
            // 前の集合は変わらない
            Assert.Same(bytes,Content(before));
            Assert.Equal(copy,bytes);
            if(turn%97==0||turn>5_990){
                // 型引数のある補助の中の LINQ は、FLinq の生成器が書き写せないので使わない
                T[] items=[..model.Values];
                Array.Sort(items,(a,b)=>Columns.Compare(columns(a.Key),columns(b.Key)));
                Assert.Equal(items,set,equals);
                random.Shuffle(items);
                var rebuilt=global::Seamless.Collections.FieldSet.Create<TKey,T>([..items,..items]);
                Assert.True(rebuilt==set);
                Assert.Equal(rebuilt.GetHashCode(),set.GetHashCode());
                Assert.Equal(Bytes(rebuilt),Bytes(set));
                Assert.True(set==MemoryPackSerializer.Deserialize<FieldSet<TKey,T>>(Bytes(set)));
                // 読み出した行から作り直しても、同じになる
                Assert.True(set==global::Seamless.Collections.FieldSet.Create<TKey,T>([..set]));
            }else{
            }
        }
        Assert.NotEmpty(model);
        foreach(var key in model.Keys){
            set=set.Remove(key);
        }
        Assert.Null(Content(set));
    }
    private static void FollowValues<T>(Func<Random,T> create,Func<T,byte[][]> columns){
        var random=new Random(78);
        var model=new global::System.Collections.Generic.HashSet<T>();
        FieldSet<T> set=default;
        for(var turn=0;turn<6_000;turn++){
            var item=create(random);
            Assert.Equal(model.Contains(item),set.Contains(item));
            if(random.Next(10)<5+(1-turn/500%2*2)*3){
                set=set.Add(item);
                model.Add(item);
            }else{
                set=set.Remove(item);
                model.Remove(item);
            }
            Assert.Equal(model.Count,set.Count);
            if(turn%97==0){
                T[] items=[..model];
                Assert.Equal(global::Seamless.Collections.FieldSet.Create<T>(items),set);
                Array.Sort(items,(a,b)=>Columns.Compare(columns(a),columns(b)));
                Assert.Equal(items,set);
                Assert.Equal(set,MemoryPackSerializer.Deserialize<FieldSet<T>>(Bytes(set)));
            }else{
            }
        }
    }
    // 製品の処理を使わずに、決まりどおりの順を作る
    private static readonly IComparer<byte[][]> Columns=Comparer<byte[][]>.Create(static (a,b)=>{
        for(var i=0;i<a.Length;i++){
            for(var at=0;at<Math.Min(a[i].Length,b[i].Length);at++){
                if(a[i][at]!=b[i][at]){
                    return a[i][at]-b[i][at];
                }else{
                }
            }
            if(a[i].Length!=b[i].Length){
                return a[i].Length-b[i].Length;
            }else{
            }
        }
        return 0;
    });
    private static byte[] Number(short value)=>[(byte)value,(byte)(value>>8)];
    private static byte[] Number(int value)=>[(byte)value,(byte)(value>>8),(byte)(value>>16),(byte)(value>>24)];
    private static byte[] Number(long value)=>[..Number((int)value),..Number((int)(value>>32))];
    private static byte[] Number(double value){
        if(value==0){
            return Number(0L);
        }else if(double.IsNaN(value)){
            return Number(0x7ff8000000000000);
        }else{
            return Number(BitConverter.DoubleToInt64Bits(value));
        }
    }
    private static double Real(Random random)=>random.Next(8) switch{
        0=>-0.0,
        1=>0.0,
        2=>double.NaN,
        3=>BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000003)),
        _=>random.Next(-150,150)/8.0,
    };
    private static string? NoteOf(int number){
        if(number%3==0){
            return null;
        }else{
            return "n"+number;
        }
    }
    private static byte[]? Raw(Random random){
        if(random.Next(4)==0){
            return null;
        }else{
            return Encoding.UTF8.GetBytes(Word(random));
        }
    }
    private static double[]? Reals(Random random){
        if(random.Next(5)==0){
            return null;
        }else{
            return Enumerable.Range(0,random.Next(4)).Select(_=>Real(random)).ToArray();
        }
    }
    private static decimal Money(Random random)=>new(random.Next(3)*100,0,0,random.Next(2)==0,(byte)random.Next(5));
    /// <summary>始まりが同じ短い文字列が、何度も出るようにする。</summary>
    private static string Word(Random random){
        string[] parts=["a","b","ab","あ","い","😀","～","A"," ","\0"];
        var text="";
        for(var i=random.Next(4);i>0;i--){
            text+=parts[random.Next(parts.Length)];
        }
        return text;
    }
    private static string? Note(Random random)=>random.Next(8) switch{
        0=>null,
        1=>new('長',random.Next(200)),
        _=>Word(random),
    };
    // ---- 保存 ----
    private static readonly FieldSet<int,Line> Lines=[new(300,3),new(-1,1),new(2,2)];
    private static readonly FieldSet<string> Tags=["急ぎ","","贈り物"];
    [Fact,Trait("Category","Unit")]public void Tsavorite(){
        using var store=CommonStore.CreateTemporary(new(){MemoryBytes=1L<<28,DiskBytes=1L<<28});
        using var data=global::Seamless.Collections.Tsavorite.StoreExtensions.CreateTsavoriteSet<int,Order>(store,"orders");
        using var set=data.Create();
        var rows=Orders(500);
        foreach(var row in rows){
            Assert.True(set.Add(row));
        }
        foreach(var row in rows){
            Assert.True(set.TryGetValue(row.Key,out var found));
            Assert.Equal(row,found);
            // 順番を変えて作った同じ集合は、同じ行になる
            Assert.False(set.Add(row with{Lines=[..row.Lines.Reverse()],Tags=[..row.Tags.Reverse()]}));
            Assert.Throws<PrimaryKeyViolationException>(()=>set.Add(row with{Lines=row.Lines.Add(new(9_999,9))}));
        }
        Assert.Equal(rows.Length,set.Count);
    }
    [Theory,InlineData(1L<<28,500),InlineData(1L<<20,6_000),Trait("Category","Unit")]public void Partitioned(long memory,int count){
        using var store=CommonStore.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=1L<<30});
        using var data=store.CreatePartitionedSet<int,Order>();
        using var set=data.Create();
        var spills=memory==1L<<20;
        var rows=Orders(count);
        foreach(var row in rows){
            Assert.True(set.Add(row));
        }
        Assert.Equal(spills,store.Budget.TemporaryStorageBytes>0);
        foreach(var row in rows){
            Assert.True(set.TryGetValue(row.Key,out var found));
            Assert.Equal(row,found);
            Assert.False(set.Add(row with{Lines=[..row.Lines.Reverse()],Tags=[..row.Tags.Reverse()]}));
        }
        // 集合のフィールドだけを書き換える。長くも短くもする
        var lines=Set<int,Order>.Columns(static row=>row.Lines);
        var tags=Set<int,Order>.Columns(static row=>row.Tags);
        for(var i=0;i<rows.Length;i++){
            var next=rows[i] with{Lines=rows[i].Lines.Add(new(10_000+i,i)),Tags=default,Name="書かない"};
            Assert.True(set.Update(next,lines));
            rows[i]=rows[i] with{Lines=next.Lines};
            if(i%2==0){
                Assert.True(set.Update(next,tags));
                rows[i]=rows[i] with{Tags=default};
            }else{
            }
        }
        foreach(var row in rows){
            Assert.True(set.TryGetValue(row.Key,out var found));
            Assert.Equal(row,found);
        }
        Assert.True(new global::System.Collections.Generic.HashSet<Order>(rows).SetEquals(set));
    }
    private static Order[] Orders(int count){
        var random=new Random(3);
        var rows=new Order[count];
        for(var i=0;i<count;i++){
            FieldSet<int,Line> lines=[..Enumerable.Range(0,random.Next(12)).Select(n=>new Line(n*51-100,i))];
            FieldSet<string> tags=[..Enumerable.Range(0,random.Next(5)).Select(n=>"印"+n*i)];
            rows[i]=new(i,"名前"+i,lines,tags);
        }
        rows[0]=rows[0] with{Lines=default,Tags=default};
        rows[1]=rows[1] with{Lines=Lines,Tags=Tags};
        return rows;
    }
    // ---- 補助 ----
    private static byte[] Bytes<T>(T value)=>MemoryPackSerializer.Serialize(value);
    /// <summary>集合が持つバイトの列そのもの。</summary>
    private static byte[]? Content<T>(T set) where T:struct{
        Assert.Equal(Unsafe.SizeOf<nint>(),Unsafe.SizeOf<T>());
        return Unsafe.As<T,byte[]?>(ref set);
    }
    /// <summary>形の番号を確かめて除いた、件数と行。</summary>
    private static byte[] Body<T>(T set) where T:struct{
        var bytes=Content(set)!;
        Assert.Equal(1,bytes[0]);
        return bytes[1..];
    }
    private static string Hex(byte[] bytes)=>string.Join(' ',Convert.ToHexString(bytes).Chunk(8).Select(static part=>new string(part)));
    // ---- 要素 ----
    internal enum Color{None,Red,Blue}
    internal readonly record struct Line(int Key,int Amount):IRecord<int>;
    internal readonly record struct Small(int Key,byte Value):IRecord<int>;
    internal readonly record struct Wide(int Value,long Key):IRecord<long>;
    internal readonly record struct Person(string Key,int Age,string? Note):IRecord<string>;
    internal readonly record struct Named(string? Name,int Key,string? Note):IRecord<int>;
    internal readonly record struct Pair(int A,int B);
    internal readonly record struct Place(string City,int Number);
    internal readonly record struct Point(byte X,short Y);
    internal readonly record struct Mixed(sbyte Key,string? Name,bool Open,Color Color,long Amount,Place Place,string? Note,Point Point):IRecord<sbyte>;
    internal readonly record struct Declared(byte First,int Key,string Name,Point Point,string Note,Place Place,long Last):IRecord<int>;
    internal readonly record struct AlwaysEqual(int Key,int Value):IRecord<int>{
        public bool Equals(AlwaysEqual other)=>true;
        public override int GetHashCode()=>0;
    }
    internal readonly record struct Shop(string City,int Number,string? Note):IRecord<Place>{
        public Place Key{
            get=>new(this.City,this.Number);
            init{
                this.City=value.City;
                this.Number=value.Number;
            }
        }
    }
    internal readonly record struct VisitKey(Place Place,short Day);
    internal readonly record struct Visit(string? Memo,Place Place,short Day,Color Color):IRecord<VisitKey>{
        public VisitKey Key{
            get=>new(this.Place,this.Day);
            init{
                this.Place=value.Place;
                this.Day=value.Day;
            }
        }
    }
    internal readonly record struct Crossed(int B,int A):IRecord<Pair>{
        public Pair Key{
            get=>new(this.A,this.B);
            init{
                this.A=value.A;
                this.B=value.B;
            }
        }
    }
    /// <summary>参照を持つので、メモリの中では文字列が先に来る。</summary>
    internal readonly record struct Reversed(int Number,string Name);
    internal readonly record struct ReversedRow(int Value,Reversed Key):IRecord<Reversed>;
    [StructLayout(LayoutKind.Explicit,Size=8)]internal readonly record struct Moved([field:FieldOffset(4)]int A,[field:FieldOffset(0)]int B);
    internal record struct GappedKey(byte Id,short Kind);
    internal record struct Gapped:IRecord<GappedKey>{
        public byte Id{get;set;}
        public long Amount{get;set;}
        public short Kind{get;set;}
        public GappedKey Key{
            get=>new(this.Id,this.Kind);
            init{
                this.Id=value.Id;
                this.Kind=value.Kind;
            }
        }
        internal static Gapped Create(byte id,long amount,short kind)=>new(){Id=id,Amount=amount,Kind=kind};
    }
    internal readonly record struct Priced(double Key,decimal Price,float Rate):IRecord<double>;
    internal readonly record struct Priced2(decimal Price,double Rate);
    internal readonly record struct Event(DateTimeOffset Key,string Name):IRecord<DateTimeOffset>;
    internal readonly record struct Optional(int? Key,decimal? Price,string? Name):IRecord<int?>;
    internal readonly record struct RawOption(bool HasValue,int Value);
    [InlineArray(3)]internal struct Lined{
        private double first;
    }
    [InlineArray(2)]internal struct Words{
        private string? first;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct Overlapped{
        [FieldOffset(0)]internal long Whole;
        [FieldOffset(0)]internal int Low;
    }
    internal readonly record struct Series(double Key,double[]? Values,string?[]? Notes):IRecord<double>;
    internal readonly record struct Listed(int Key,byte[]? Raw,string?[]? Texts,double[]?[]? Numbers,Place[]? Places):IRecord<int>;
    internal sealed record Memo(string? Text,decimal Price,Inner? Inner);
    internal sealed record Inner(string? Text,decimal Price,byte[]? Raw);
    internal abstract record Titled(int Key,string? Title):IRecord<int>;
    internal sealed record Document:Titled{
        internal static int Made;
        public byte[]? Body{get;init;}
        public Document(int key,string? title,byte[]? body):base(key,title){
            Made++;
            this.Body=body;
        }
    }
    internal sealed record Counter(int Key,int Count):IRecord<int>;
    internal sealed record PlaceName(string City,int Number);
    internal readonly record struct Built(string City,int Number,int Value):IRecord<PlaceName>{
        public PlaceName Key{
            get=>new(this.City,this.Number);
            init{
                this.City=value.City;
                this.Number=value.Number;
            }
        }
    }
    [MemoryPackable]internal readonly partial record struct Order(int Key,string Name,FieldSet<int,Line> Lines,FieldSet<string> Tags):IRecord<int>;
    internal readonly record struct Holding<T>(int Key,T Value):IRecord<int>;
    internal readonly record struct Holding2<TKey>(TKey Key,int Value):IRecord<TKey>;
    internal readonly record struct Holding3<T>(int Key,string? Name,T Value):IRecord<int>;
    // 使えない型
    internal record Open(int Value);
    internal record OpenRow(int Key):IRecord<int>;
    internal sealed class Extended:List<int>;
    internal sealed record Tree(int Value,Tree? Next);
    internal readonly record struct Branch(int Value,Branch[]? Children);
    internal sealed record Growing<T>(Growing<T[]>? Next);
    internal sealed record Swelling<T>(Swelling<Swelling<T>>? Next);
    [StructLayout(LayoutKind.Explicit)]internal struct Hidden{
        [FieldOffset(0)]internal long Whole;
        [FieldOffset(0)]internal double Real;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct HiddenOption{
        [FieldOffset(0)]internal long Whole;
        [FieldOffset(0)]internal int? Number;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct OverlappedReferences{
        [FieldOffset(0)]internal string? Text;
        [FieldOffset(0)]internal byte[]? Raw;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct OverlappedTexts{
        [FieldOffset(0)]internal string? First;
        [FieldOffset(0)]internal string? Second;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct OverlappedHolder{
        [FieldOffset(0)]internal Place Place;
        [FieldOffset(0)]internal byte[]? Raw;
    }
    [StructLayout(LayoutKind.Explicit)]internal sealed class OverlappedClass{
        [FieldOffset(0)]internal string? Text;
        [FieldOffset(0)]internal byte[]? Raw;
    }
    [StructLayout(LayoutKind.Explicit)]internal abstract class OverlappedBase{
        [FieldOffset(0)]internal string? Text;
        [FieldOffset(0)]internal byte[]? Raw;
    }
    internal sealed class InheritedOverlap:OverlappedBase;
    [StructLayout(LayoutKind.Explicit)]internal struct ApartReferences{
        [FieldOffset(0)]internal string? First;
        [FieldOffset(8)]internal string? Second;
        [FieldOffset(16)]internal long Number;
    }
    internal readonly record struct Link<T>(T Next);
    // キーを計算で作る型
    internal readonly record struct Doubled(int A):IRecord<int>{
        public int Key{get=>this.A*2;init=>this.A=value/2;}
    }
    internal readonly record struct Absolute(int A):IRecord<int>{
        public int Key{get=>Math.Abs(this.A);init=>this.A=value;}
    }
    internal readonly record struct Lowered(string Name):IRecord<string>{
        public string Key{get=>this.Name.ToLowerInvariant();init=>this.Name=value;}
    }
    internal readonly record struct Trimmed(string Name):IRecord<string>{
        public string Key{get=>this.Name.Trim();init=>this.Name=value;}
    }
    internal readonly record struct Constant(int A):IRecord<Pair>{
        public Pair Key{get=>new(this.A,5);init=>this.A=value.A;}
    }
    internal readonly record struct Twice(int A):IRecord<Pair>{
        public Pair Key{get=>new(this.A,this.A);init=>this.A=value.A;}
    }
    internal readonly record struct Whole(long A,int B);
    /// <summary>重なった2つのフィールドを、キーの別々の場所で使う。食い違うキーを作れてしまう。</summary>
    internal readonly record struct Shared(Overlapped A):IRecord<Whole>{
        public Whole Key{get=>new(this.A.Whole,this.A.Low);init=>this.A=new(){Whole=value.A};}
    }
    internal readonly record struct Failing(int A):IRecord<int>{
        public int Key{get=>throw new InvalidOperationException();init=>this.A=value;}
    }
    internal readonly record struct Unwrapped(int? A):IRecord<int>{
        public int Key{get=>this.A!.Value;init=>this.A=value;}
    }
    internal readonly record struct Converted(DateTimeOffset A):IRecord<DateTime>{
        public DateTime Key{get=>this.A.UtcDateTime;init=>this.A=value;}
    }
    internal readonly record struct Total(decimal Net,decimal Tax):IRecord<decimal>{
        public decimal Key{get=>this.Net+this.Tax;init=>this.Net=value;}
    }
    internal readonly record struct OptionalTotal(decimal? Net,decimal? Tax):IRecord<decimal>{
        public decimal Key{get=>this.Net.GetValueOrDefault()+this.Tax.GetValueOrDefault();init=>this.Net=value;}
    }
    internal readonly record struct AbsoluteNumber(decimal A):IRecord<decimal>{
        public decimal Key{get=>Math.Abs(this.A);init=>this.A=value;}
    }
    internal readonly record struct RoundedNumber(decimal A):IRecord<decimal>{
        public decimal Key{get=>decimal.Round(this.A,2);init=>this.A=value;}
    }
    [InlineArray(3)]internal struct Prices{
        private decimal first;
    }
    internal readonly record struct ListedTotal(Prices A):IRecord<decimal>{
        public decimal Key{get=>this.A[0]+this.A[1]+this.A[2];init=>throw new NotSupportedException();}
    }
    // 列そのもののキー
    internal readonly record struct Taxed(decimal Tax,decimal Net):IRecord<decimal>{
        public decimal Key{get=>this.Net;init=>this.Net=value;}
    }
    internal readonly record struct PriceKey(decimal Net,DateTimeOffset At,decimal? Tax,DateOnly Day);
    internal readonly record struct Dated(decimal Net,DateTimeOffset At,decimal? Tax,DateOnly Day):IRecord<PriceKey>{
        public PriceKey Key{get=>new(this.Net,this.At,this.Tax,this.Day);init=>(this.Net,this.At,this.Tax,this.Day)=(value.Net,value.At,value.Tax,value.Day);}
    }
    /// <summary>範囲の中の値だけを受け付ける。</summary>
    internal readonly record struct Price{
        public decimal Value{get;}
        public Price(decimal value){
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value,1000);
            this.Value=value;
        }
    }
    internal readonly record struct CheckedPrice(decimal A):IRecord<Price>{
        public Price Key{get=>new(this.A);init=>this.A=value.Value;}
    }
    internal readonly record struct Rarely(int A):IRecord<int>{
        public int Key{
            get{
                if(this.A==1234567){
                    return 0;
                }else{
                    return this.A;
                }
            }
            init=>this.A=value;
        }
    }
    internal readonly record struct Positive{
        public int Value{get;}
        public Positive(int value){
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value,1000);
            this.Value=value;
        }
    }
    internal readonly record struct Checked(int A):IRecord<Positive>{
        public Positive Key{get=>new(this.A);init=>this.A=value.Value;}
    }
}
