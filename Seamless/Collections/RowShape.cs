using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Serializers;
namespace Seamless.Collections;
/// <summary>保存の目録に記録する、表1つの行の形。キーだけを書く表では <paramref name="Row"/> が null。</summary>
internal sealed record RowShape(RowPart Key,RowPart? Row){
    /// <summary>見本の作り方の番号。<see cref="RowSamples"/> の値を変えたら増やす。</summary>
    internal const int SampleRule=1;
    /// <summary>既定の書き方の表。</summary>
    internal static RowShape Of<TKey,TRow>()=>With<TKey,Auto<TKey>,TRow,Auto<TRow>>();
    internal static RowShape Of<T>()=>KeyWith<T,Auto<T>>();
    internal static RowShape With<TKey,TKeyStrategy,TRow,TRowStrategy>() where TKeyStrategy:IStrategy<TKey> where TRowStrategy:IStrategy<TRow> =>
        new(RowPart<TKey,TKeyStrategy>.Current,RowPart<TRow,TRowStrategy>.Current);
    internal static RowShape KeyWith<T,TStrategy>() where TStrategy:IStrategy<T> =>new(RowPart<T,TStrategy>.Current,null);
    /// <summary>どの見本も書いて読み戻せるか。1つでもできなければ、<see cref="Difference"/> が null でも、形が同じとは言い切れない。</summary>
    [JsonIgnore]internal bool SamplesAreComplete=>this.Key.SamplesAreComplete&&this.Row?.SamplesAreComplete!=false;
    /// <summary>違う所の説明。同じ形なら null。</summary>
    internal string? Difference(RowShape current){
        if(this.Row is null!=current.Row is null){
            return "キーと行の分け方が違います。";
        }else if(this.Key.Difference(current.Key) is {} key){
            return "キー: "+key;
        }else if(this.Row?.Difference(current.Row!) is {} row){
            return "行: "+row;
        }else{
            return null;
        }
    }
}
/// <summary>列1つ。場所と長さは、メモリの並びのまま書く型と、決めた形（<see cref="SavedLayout"/>）で書く型だけに入れる。列の番号は、並んだ順に1から数える。改名しても読めるので、名前の違いは比べない。</summary>
internal sealed record RowColumn(string Name,string Type,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]int? At=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]int? Bytes=null);
/// <summary>見本の値を1つ書き出したもの。書き出せない値では <paramref name="Bytes"/> が null。<paramref name="Reads"/> は、読み戻すと元の値になるか。</summary>
internal sealed record RowSample(string? Bytes,bool Reads);
/// <summary>キーか行の、書き方と列と見本。<paramref name="Names"/> は、配列や集合の中の列まで開いた名前。列の入れ替えを見つけるために使う。</summary>
internal sealed record RowPart(string Encoding,RowColumn[] Columns,string[] Names,RowSample[] Samples){
    /// <summary>2つのバイトを今の版で読むと同じ値になるか。目録から読んだものでは null。</summary>
    [JsonIgnore]internal Func<byte[],byte[],bool>? ReadsSame{get;init;}
    [JsonIgnore]internal bool SamplesAreComplete=>this.Samples.Length>0&&this.Samples.All(static sample=>sample.Bytes is not null&&sample.Reads);
    internal string? Difference(RowPart current){
        if(this.Encoding!=current.Encoding){
            return $"書き方が {this.Encoding} から {current.Encoding} に変わりました。";
        }else if(this.Columns.Length!=current.Columns.Length){
            return $"列の数が {this.Columns.Length} から {current.Columns.Length} に変わりました。";
        }else{
        }
        for(var i=0;i<this.Columns.Length;i++){
            var before=this.Columns[i];
            var after=current.Columns[i];
            if(before with{Name=after.Name}!=after){
                return $"列 {after.Name} が {Describe(before)} から {Describe(after)} に変わりました。";
            }else{
            }
        }
        if(this.Names.Length!=current.Names.Length){
            return $"中まで開いた列の数が {this.Names.Length} から {current.Names.Length} に変わりました。";
        }else{
        }
        for(var i=0;i<this.Names.Length;i++){
            // 同じ型の列を入れ替えると、形は同じなのに値が入れ替わる。前からある名前が別の番号に移っていれば、改名でなく入れ替えとみなす
            if(this.Names[i]!=current.Names[i]&&Array.IndexOf(current.Names,this.Names[i])>=0){
                return $"列 {this.Names[i]} の並ぶ順が変わりました。";
            }else{
            }
        }
        if(this.Samples.Length!=current.Samples.Length){
            return "見本の数が違います。";
        }else{
        }
        for(var i=0;i<this.Samples.Length;i++){
            if(!Same(this.Samples[i],current.Samples[i],current.ReadsSame!)){
                return $"見本の値 {i} を書いたバイトが {this.Samples[i].Bytes??"なし"} から {current.Samples[i].Bytes??"なし"} に変わったか、読み戻した値が変わりました。";
            }else{
            }
        }
        return null;
    }
    private static bool Same(RowSample saved,RowSample current,Func<byte[],byte[],bool> readsSame){
        if(saved.Reads&&!current.Reads){
            return false;
        }else if(saved.Bytes==current.Bytes){
            return true;
        }else if(saved.Bytes is null||current.Bytes is null||saved.Bytes.Length!=current.Bytes.Length){
            return false;
        }else{
            // MemoryPack は構造体のすき間も書く。すき間の中身は決まっていないので、長さが同じで、読んだ値も同じなら、形は同じとみなす
            return readsSame(Convert.FromHexString(saved.Bytes),Convert.FromHexString(current.Bytes));
        }
    }
    private static string Describe(RowColumn column){
        if(column.At is null){
            return column.Type;
        }else{
            return $"{column.Type}（場所 {column.At}、長さ {column.Bytes}）";
        }
    }
}
/// <summary>今の版での、型1つの形。型と書き方ごとに1回だけ作る。</summary>
internal static class RowPart<T,TStrategy> where TStrategy:IStrategy<T>{
    internal static readonly RowPart Current=new(Encoding(),Columns(),RowSamples.ColumnNames(typeof(T)),Samples()){ReadsSame=ReadsSame};
    /// <summary>Seamless が決めた形で書くか。</summary>
    private static bool IsSavedLayout=>typeof(TStrategy)==typeof(SavedValue<T>);
    private static string Encoding(){
        if(IsSavedLayout){
            return SavedLayout.Encoding;
        }else if(typeof(TStrategy)!=typeof(Auto<T>)){
            return typeof(TStrategy).Name.Split('`')[0];
        }else if(RuntimeHelpers.IsReferenceOrContainsReferences<T>()){
            return "MemoryPack";
        }else{
            return "Memory";
        }
    }
    private static RowColumn[] Columns(){
        if(IsSavedLayout){
            SavedLayout<T,DetectedCopies>.ThrowIfRefused();
            return [..SavedLayout<T,DetectedCopies>.Columns.Select(static column=>new RowColumn(column.Name,column.Type,column.At,column.Length))];
        }else{
        }
        var columns=new List<RowColumn>();
        AddColumns(columns,"",typeof(T),typeof(TStrategy)==typeof(Auto<T>)&&!RuntimeHelpers.IsReferenceOrContainsReferences<T>(),0);
        return [..columns];
    }
    /// <summary>利用者の構造体の中の列は、「住所.市」のように開いて並べる。</summary>
    private static void AddColumns(List<RowColumn> columns,string name,Type type,bool placed,int at){
        if(!RowSamples.IsOpened(type)&&(name.Length!=0||RowSamples.IsSingle(type))){
            if(placed){
                columns.Add(new(name,RowSamples.NameOf(type),at,Padding.SizeOf(type)));
            }else{
                columns.Add(new(name,RowSamples.NameOf(type)));
            }
            return;
        }else{
        }
        foreach(var field in RowSamples.Fields(type)){
            var place=0;
            if(placed){
                place=at+Padding.OffsetOf(type,field);
            }else{
            }
            var inner=RowSamples.ColumnName(field);
            if(name.Length!=0){
                inner=name+"."+inner;
            }else{
            }
            AddColumns(columns,inner,field.FieldType,placed,place);
        }
    }
    private static RowSample[] Samples(){
        var samples=new RowSample[RowSamples.Count];
        for(var i=0;i<samples.Length;i++){
            try{
                var value=(T)RowSamples.Create(typeof(T),i)!;
                Padding<T>.Clear(ref value);
                var bytes=TStrategy.Serialize(ref value).ToArray();
                samples[i]=new(Convert.ToHexString(bytes),RowSamples.Same(TStrategy.Deserialize(bytes),value));
            }catch(Exception){
                // 利用者の変換が受け付けない値は、「書き出せない」と記録する。後の版で書き出せるようになっても、違いとして見つかる
                samples[i]=new(null,false);
            }
        }
        return samples;
    }
    private static bool ReadsSame(byte[] first,byte[] second){
        try{
            return RowSamples.Same(TStrategy.Deserialize(first),TStrategy.Deserialize(second));
        }catch(Exception){
            return false;
        }
    }
}
/// <summary>見本の値。型ごとに決まった値で作るので、いつ、どの版で作っても同じ値になる。</summary>
internal static class RowSamples{
    /// <summary>行1つの型から作る見本の数。番号ごとに、全部の列を違う値にする。</summary>
    internal const int Count=5;
    /// <summary>値を比べるときに、中へ進む深さの上限。見本は自分を中に持たないので、ふつうは届かない。</summary>
    private const int MaximumDepth=32;
    private const BindingFlags Declared=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
    private static readonly global::System.Collections.Generic.Dictionary<Type,object[]> Scalars=new(){
        [typeof(bool)]=[false,true,false,true,false],
        [typeof(char)]=['\0',char.MaxValue,'あ','A','z'],
        [typeof(byte)]=[(byte)0,byte.MaxValue,(byte)1,(byte)2,(byte)3],
        [typeof(sbyte)]=[(sbyte)0,sbyte.MaxValue,sbyte.MinValue,(sbyte)1,(sbyte)-2],
        [typeof(short)]=[(short)0,short.MaxValue,short.MinValue,(short)1,(short)-2],
        [typeof(ushort)]=[(ushort)0,ushort.MaxValue,(ushort)1,(ushort)2,(ushort)3],
        [typeof(int)]=[0,int.MaxValue,int.MinValue,1,-2],
        [typeof(uint)]=[0U,uint.MaxValue,1U,2U,3U],
        [typeof(long)]=[0L,long.MaxValue,long.MinValue,1L,-2L],
        [typeof(ulong)]=[0UL,ulong.MaxValue,1UL,2UL,3UL],
        [typeof(nint)]=[(nint)0,(nint)int.MaxValue,(nint)int.MinValue,(nint)1,(nint)(-2)],
        [typeof(nuint)]=[(nuint)0,(nuint)uint.MaxValue,(nuint)1,(nuint)2,(nuint)3],
        [typeof(Int128)]=[Int128.Zero,Int128.MaxValue,Int128.MinValue,Int128.One,(Int128)(-2)],
        [typeof(UInt128)]=[UInt128.Zero,UInt128.MaxValue,UInt128.One,(UInt128)2,(UInt128)3],
        [typeof(Half)]=[Half.Zero,Half.MaxValue,Half.MinValue,(Half)1.5,(Half)(-2)],
        [typeof(float)]=[0F,float.MaxValue,float.MinValue,1.5F,-2F],
        [typeof(double)]=[0D,double.MaxValue,double.MinValue,1.5D,-2D],
        [typeof(decimal)]=[0M,decimal.MaxValue,decimal.MinValue,1.50M,-0.0001M],
        [typeof(Guid)]=[Guid.Empty,Guid.AllBitsSet,new Guid("00112233-4455-6677-8899-aabbccddeeff"),new Guid("ffeeddcc-bbaa-9988-7766-554433221100"),new Guid("00000000-0000-0000-0000-000000000001")],
        [typeof(DateTime)]=[DateTime.MinValue,DateTime.MaxValue,new DateTime(2026,12,26,1,2,3,DateTimeKind.Utc).AddTicks(1234567),new DateTime(2026,12,26,1,2,3),new DateTime(1900,1,1)],
        [typeof(DateTimeOffset)]=[DateTimeOffset.MinValue,DateTimeOffset.MaxValue,new DateTimeOffset(2026,12,26,1,2,3,TimeSpan.FromHours(-5)),new DateTimeOffset(2026,12,26,1,2,3,TimeSpan.FromHours(9)),new DateTimeOffset(1900,1,1,0,0,0,TimeSpan.FromMinutes(-1))],
        [typeof(TimeSpan)]=[TimeSpan.Zero,TimeSpan.MaxValue,TimeSpan.MinValue,TimeSpan.FromTicks(1),TimeSpan.FromMinutes(-300)],
        [typeof(DateOnly)]=[DateOnly.MinValue,DateOnly.MaxValue,new DateOnly(2026,12,26),new DateOnly(1900,1,1),new DateOnly(2000,2,29)],
        [typeof(TimeOnly)]=[TimeOnly.MinValue,TimeOnly.MaxValue,new TimeOnly(1,2,3),new TimeOnly(12,0),new TimeOnly(1)]
    };
    private static readonly string?[] Texts=[null,"","日本語","絵文字\U0001F600","text"];
    /// <summary>番号ごとの要素の数。番号 0 は null になるので使わない。</summary>
    private static readonly int[] Lengths=[0,0,1,3,2];
    /// <summary>値1つの型の、見本の値。</summary>
    internal static object[] Values(Type type)=>Scalars[type];
    internal static object? Create(Type type,int number)=>Create(type,number,[]);
    /// <summary><paramref name="outer"/> は、この型を中に持つ型。自分を中に持つ型で止まるために使う。</summary>
    private static object? Create(Type type,int number,Type[] outer){
        if(Nullable.GetUnderlyingType(type) is {} value){
            if(number==0){
                return null;
            }else{
                return Create(value,number,outer);
            }
        }else if(Scalars.TryGetValue(type,out var values)){
            return values[number];
        }else if(type.IsEnum){
            return Enum.ToObject(type,Scalars[Enum.GetUnderlyingType(type)][number]);
        }else if(type==typeof(string)){
            return Texts[number];
        }else if(outer.Contains(type)||type.IsPointer||type.IsFunctionPointer||typeof(Delegate).IsAssignableFrom(type)){
            return Empty(type);
        }else if(type.IsSZArray){
            return CreateArray(type.GetElementType()!,number,outer);
        }else if(type.IsGenericType&&type.GetGenericTypeDefinition() is var definition&&Collections.TryGetValue(definition,out var create)){
            if(number==0){
                return Empty(type);
            }else{
                return Invoke(create,type.GetGenericArguments(),number,outer);
            }
        }else if(outer.Length==0&&!IsSingle(type)||IsOpened(type)||IsTuple(type)||!type.IsValueType&&number!=0&&IsPackable(type)){
            return Fill(type,number,[..outer,type]);
        }else{
            // 決まりが分からない型は、中身を勝手に作らない
            return Empty(type);
        }
    }
    private static object? Empty(Type type){
        if(type.IsValueType){
            return RuntimeHelpers.GetUninitializedObject(type);
        }else{
            return null;
        }
    }
    private static object Fill(Type type,int number,Type[] outer){
        // 値の決まりを調べるコンストラクターは通さない。保存の形だけを調べるので、値の意味は問わない
        var value=RuntimeHelpers.GetUninitializedObject(type);
        foreach(var field in Fields(type)){
            field.SetValue(value,Create(field.FieldType,number,outer),BindingFlags.DoNotWrapExceptions,null,CultureInfo.InvariantCulture);
        }
        return value;
    }
    private static Array? CreateArray(Type element,int number,Type[] outer){
        if(number==0){
            return null;
        }else{
        }
        var items=Array.CreateInstance(element,Lengths[number]);
        for(var i=0;i<items.Length;i++){
            // null を断る集合があるので、番号 0 の値は使わない
            items.SetValue(Create(element,i+1,outer),i);
        }
        return items;
    }
    /// <summary>中身から作り直す集合。</summary>
    private static readonly global::System.Collections.Generic.Dictionary<Type,string> Collections=new(){
        [typeof(FieldSet<>)]=nameof(CreateFieldSet),
        [typeof(FieldSet<,>)]=nameof(CreateKeyedFieldSet),
        [typeof(List<>)]=nameof(CreateList),
        [typeof(global::System.Collections.Generic.HashSet<>)]=nameof(CreateHashSet),
        [typeof(global::System.Collections.Generic.Dictionary<,>)]=nameof(CreateDictionary)
    };
    private static object Invoke(string create,Type[] types,int number,Type[] outer)=>
        typeof(RowSamples).GetMethod(create,BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(types).Invoke(null,BindingFlags.DoNotWrapExceptions,null,[number,outer],CultureInfo.InvariantCulture)!;
    private static object CreateFieldSet<T>(int number,Type[] outer)=>FieldSet.Create<T>((T[])CreateArray(typeof(T),number,outer)!);
    private static object CreateKeyedFieldSet<TKey,T>(int number,Type[] outer) where T:IRecord<TKey>{
        var items=(T[])CreateArray(typeof(T),number,outer)!;
        // 真偽値のように値の少ないキーは重なる。同じキーの行は、初めの1つだけを入れる
        return FieldSet.Create<TKey,T>([..items.DistinctBy(static item=>item.Key)]);
    }
    private static object CreateList<T>(int number,Type[] outer)=>new List<T>((T[])CreateArray(typeof(T),number,outer)!);
    private static object CreateHashSet<T>(int number,Type[] outer)=>new global::System.Collections.Generic.HashSet<T>((T[])CreateArray(typeof(T),number,outer)!);
    private static object CreateDictionary<TKey,TValue>(int number,Type[] outer) where TKey:notnull{
        var keys=(TKey[])CreateArray(typeof(TKey),number,outer)!;
        var values=(TValue[])CreateArray(typeof(TValue),number,outer)!;
        var made=new global::System.Collections.Generic.Dictionary<TKey,TValue>();
        for(var i=0;i<keys.Length;i++){
            made.TryAdd(keys[i],values[i]);
        }
        return made;
    }
    // ---- 型の見分け ----
    /// <summary>中を開かずに、全体で1つの列になる型。</summary>
    internal static bool IsSingle(Type type)=>type.IsPrimitive||type.IsEnum||type==typeof(string)||type.IsArray||type.IsPointer||type.IsInterface||type.IsAbstract||FieldTypes.IsSystem(type)||IsCollection(type);
    /// <summary>中の列を開く、利用者の構造体。参照を含むものは、MemoryPack が列ごとに書く型だけを開く。</summary>
    internal static bool IsOpened(Type type)=>type.IsValueType&&!IsSingle(type)&&(!Padding.ContainsReferences(type)||IsPackable(type));
    private static bool IsCollection(Type type)=>type.IsGenericType&&Collections.ContainsKey(type.GetGenericTypeDefinition());
    internal static bool IsTuple(Type type)=>type.IsValueType&&(typeof(ITuple).IsAssignableFrom(type)||type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(KeyValuePair<,>));
    private static bool IsPackable(Type type)=>!type.IsAbstract&&MemoryPackShape.IsPacked(type);
    /// <summary>全部のフィールド。継承元の列が先で、同じ型の中は宣言した順。</summary>
    internal static IEnumerable<FieldInfo> Fields(Type type){
        if(!type.IsValueType&&type.BaseType is {} parent&&parent!=typeof(object)){
            foreach(var field in Fields(parent)){
                yield return field;
            }
        }else{
        }
        foreach(var field in type.GetFields(Declared).OrderBy(static field=>field.MetadataToken)){
            yield return field;
        }
    }
    internal static string ColumnName(FieldInfo field){
        if(field.Name.StartsWith('<')&&field.Name.IndexOf('>') is >1 and var end){
            return field.Name[1..end];
        }else{
            return field.Name;
        }
    }
    /// <summary>中の列の名前を、配列の要素や型引数の中まで開いて、書く順に並べたもの。</summary>
    internal static string[] ColumnNames(Type type){
        var names=new List<string>();
        AddNames(names,"",type,[]);
        return [..names];
    }
    private static void AddNames(List<string> names,string outerName,Type type,Type[] outer){
        if(type.IsArray){
            AddNames(names,outerName+"[]",type.GetElementType()!,outer);
        }else if(type.IsGenericType&&(FieldTypes.IsSystem(type)||IsCollection(type))){
            var arguments=type.GetGenericArguments();
            for(var i=0;i<arguments.Length;i++){
                AddNames(names,outerName+"<"+i+">",arguments[i],outer);
            }
        }else if(IsSingle(type)||outer.Contains(type)){
        }else{
            foreach(var field in Fields(type)){
                var name=outerName+"."+ColumnName(field);
                names.Add(name);
                AddNames(names,name,field.FieldType,[..outer,type]);
            }
        }
    }
    /// <summary>型の名前。利用者の型は名前でなく中身で書くので、型の名前だけを変えても同じになる。</summary>
    internal static string NameOf(Type type)=>NameOf(type,[]);
    private static string NameOf(Type type,Type[] outer){
        if(type.IsArray){
            return NameOf(type.GetElementType()!,outer)+"["+new string(',',type.GetArrayRank()-1)+"]";
        }else if(type.IsEnum){
            return "enum:"+NameOf(Enum.GetUnderlyingType(type),outer);
        }else if(type.IsGenericType&&(FieldTypes.IsSystem(type)||IsCollection(type))){
            var name=type.GetGenericTypeDefinition().FullName!;
            return name[..name.IndexOf('`')]+"<"+string.Join(",",type.GetGenericArguments().Select(argument=>NameOf(argument,outer)))+">";
        }else if(outer.Contains(type)){
            return "self";
        }else if(IsSingle(type)){
            return type.FullName??type.Name;
        }else{
            return "{"+string.Join(",",Fields(type).Select(field=>NameOf(field.FieldType,[..outer,type])))+"}";
        }
    }
    // ---- 値の比べ方 ----
    /// <summary>中身が同じか。<c>DateTimeOffset</c> の <c>Equals</c> は時差の違いを見ないので、値型は中のフィールドまで比べる。</summary>
    internal static bool Same(object? first,object? second)=>Same(first,second,0);
    private static bool Same(object? first,object? second,int depth){
        if(first is null||second is null){
            return first is null&&second is null;
        }else{
        }
        var type=first.GetType();
        if(type!=second.GetType()){
            return false;
        }else if(type.IsPrimitive||type.IsEnum||type==typeof(string)){
            return first.Equals(second);
        }else if(depth>MaximumDepth){
            return false;
        }else if(type.IsDefined(typeof(InlineArrayAttribute),false)){
            // 1つ目の要素しか見えないので、同じとは言えない
            return false;
        }else if(!type.IsValueType&&first is IEnumerable items){
            var left=items.Cast<object?>().ToArray();
            var right=((IEnumerable)second).Cast<object?>().ToArray();
            return left.Length==right.Length&&left.Zip(right).All(pair=>Same(pair.First,pair.Second,depth+1));
        }else if(!type.IsValueType&&FieldTypes.IsSystem(type)){
            return first.Equals(second);
        }else{
            return Fields(type).All(field=>Same(field.GetValue(first),field.GetValue(second),depth+1));
        }
    }
}
