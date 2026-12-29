using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Seamless.Database.SqlServer;

namespace Seamless.Database;

/// <summary>
/// 生成器が行とキーの型に実装する、列の番号で読み書きするコード。列ごとの型の変換は、生成したコードが直接行う。
/// SQL の処理系と外の DB は値を object で受け渡すので、行の型との境目だけに使う。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRowMembers<TRow>{
    /// <summary>行を作るのに要る列(宣言した順)。後ろに、値を計算するだけのプロパティが続く。</summary>
    static abstract string[] Names{get;}
    /// <summary>行を作るのに要る列の数。</summary>
    static abstract int Count{get;}
    static abstract object? Get(in TRow row,int column);
    /// <summary>保存した値。計算列を計算し直さない。</summary>
    static abstract object? Stored(in TRow row,int column);
    /// <summary>列の値から行を作る。column は変換している列の番号で、失敗した列を呼んだ側が知るために使う。</summary>
    static abstract TRow Create(object?[] values,ref int column);
}

/// <summary>行の型の列の読み書き。型ごとに1回だけ用意する。</summary>
internal abstract class RowMembers{
    private static readonly ConditionalWeakTable<Type,RowMembers> Known=new();
    private readonly Dictionary<string,int> ordinals;

    private protected RowMembers(string[] names,int count){
        this.Names=names;
        this.Count=count;
        this.ordinals=names.Select(static (name,index)=>(name,index)).ToDictionary(static item=>item.name,static item=>item.index,StringComparer.Ordinal);
    }

    /// <summary>行の型を実行時に知ったとき、型付きの入口を1回だけ探す。</summary>
    internal static RowMembers Of(Type row)=>Known.GetValue(row,static type=>
        (RowMembers)typeof(RowMembers<>).MakeGenericType(type).GetProperty(nameof(RowMembers<int>.Current),BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!);

    internal string[] Names{get;}
    internal int Count{get;}
    internal int IndexOf(string name)=>this.ordinals.TryGetValue(name,out var index)?index:-1;
    internal int Require(string name)=>this.ordinals.TryGetValue(name,out var index)?index
        :throw new InvalidOperationException($"行の型 {this.RowType} に列 {name} がありません。");
    internal abstract Type RowType{get;}
    internal abstract object? Get(object row,int column);
    internal abstract object? Stored(object row,int column);
    internal abstract object Create(object?[] values);
    /// <summary>計算列を読むたびに計算し直す式を登録する。</summary>
    internal virtual void RegisterComputed(Func<object,int,object?> evaluate)=>throw new InvalidDataException("A computed column requires a generated record.");
    internal abstract TResult Accept<TResult>(IRowTypeVisitor<TResult> visitor);
}

/// <summary>行の型だけが要る処理。</summary>
internal interface IRowTypeVisitor<TResult>{
    TResult Row<TRow>(RowMembers<TRow> members);
}

internal abstract class RowMembers<TRow>:RowMembers{
    private protected RowMembers(string[] names,int count):base(names,count){}

    internal static RowMembers<TRow> Current{get;}=typeof(IRowMembers<TRow>).IsAssignableFrom(typeof(TRow))
        ?(RowMembers<TRow>)Activator.CreateInstance(typeof(GeneratedRowMembers<>).MakeGenericType(typeof(TRow)))!:WrittenRowMembers<TRow>.Build();

    internal override Type RowType=>typeof(TRow);
    internal abstract object? Get(in TRow row,int column);
    internal abstract object? Stored(in TRow row,int column);
    internal abstract TRow Create(object?[] values,ref int column);
    internal sealed override object? Get(object row,int column)=>this.Get((TRow)row,column);
    internal sealed override object? Stored(object row,int column)=>this.Stored((TRow)row,column);
    internal sealed override object Create(object?[] values){var column=0;return this.Create(values,ref column)!;}
    internal sealed override TResult Accept<TResult>(IRowTypeVisitor<TResult> visitor)=>visitor.Row(this);
}

internal sealed class GeneratedRowMembers<TRow>():RowMembers<TRow>(TRow.Names,TRow.Count) where TRow:struct,IRowMembers<TRow>{
    internal override object? Get(in TRow row,int column)=>TRow.Get(in row,column);
    internal override object? Stored(in TRow row,int column)=>TRow.Stored(in row,column);
    internal override TRow Create(object?[] values,ref int column)=>TRow.Create(values,ref column);
    internal override void RegisterComputed(Func<object,int,object?> evaluate)=>GeneratedRowExpression<TRow>.Evaluate=(row,ordinal)=>evaluate(row,ordinal);
}

/// <summary>利用者が手で書いた行。生成したコードがないので、型ごとに1回だけ式を組み立てる。</summary>
internal sealed class WrittenRowMembers<TRow>:RowMembers<TRow>{
    private readonly Func<TRow,object?>[] getters;
    private readonly Func<object?[],StrongBox<int>,TRow>? create;

    private WrittenRowMembers(string[] names,int count,Func<TRow,object?>[] getters,Func<object?[],StrongBox<int>,TRow>? create):base(names,count){
        this.getters=getters;
        this.create=create;
    }

    internal static WrittenRowMembers<TRow> Build(){
        var properties=typeof(TRow).GetProperties(BindingFlags.Public|BindingFlags.Instance)
            .Where(static property=>property.GetMethod?.IsPublic==true&&property.GetIndexParameters().Length==0).ToArray();
        // 主コンストラクターなど、引数の名前が全部プロパティと合う物で作る。無ければ、書き込めるプロパティへ入れる。
        var constructor=typeof(TRow).GetConstructors(BindingFlags.Public|BindingFlags.Instance).OrderByDescending(static item=>item.GetParameters().Length)
            .FirstOrDefault(item=>item.GetParameters() is{Length:>0} parameters&&parameters.All(parameter=>Find(parameter)?.PropertyType==parameter.ParameterType));
        PropertyInfo? Find(ParameterInfo parameter)=>properties.FirstOrDefault(property=>string.Equals(property.Name,parameter.Name,StringComparison.OrdinalIgnoreCase));
        var given=constructor?.GetParameters().Select(static parameter=>parameter).Select(parameter=>Find(parameter)!).ToArray()??[];
        var written=properties.Where(property=>property.SetMethod?.IsPublic==true&&!given.Contains(property)).ToArray();
        PropertyInfo[] inputs=[..given,..written];
        PropertyInfo[] members=[..inputs,..properties.Except(inputs)];
        var row=Expression.Parameter(typeof(TRow));
        var getters=members.Select(property=>Expression.Lambda<Func<TRow,object?>>(Expression.Convert(Expression.Property(row,property),typeof(object)),row).Compile()).ToArray();
        return new([..members.Select(static property=>property.Name)],inputs.Length,getters,constructor is null&&!typeof(TRow).IsValueType?null:Creator(constructor,given,written));
    }

    private static Func<object?[],StrongBox<int>,TRow> Creator(ConstructorInfo? constructor,PropertyInfo[] given,PropertyInfo[] written){
        var values=Expression.Parameter(typeof(object?[]));
        var at=Expression.Parameter(typeof(StrongBox<int>));
        Expression Value(PropertyInfo property,int index)=>Expression.Block(
            Expression.Assign(Expression.Field(at,nameof(StrongBox<int>.Value)),Expression.Constant(index)),
            Expression.Call(typeof(SqlRowValues),nameof(SqlRowValues.Convert),[property.PropertyType],Expression.ArrayIndex(values,Expression.Constant(index))));
        Expression body=constructor is null?Expression.Default(typeof(TRow)):Expression.New(constructor,given.Select(Value));
        if(written.Length!=0){body=Expression.MemberInit((NewExpression)(constructor is null?Expression.New(typeof(TRow)):body),written.Select((property,index)=>Expression.Bind(property,Value(property,given.Length+index))));}
        return Expression.Lambda<Func<object?[],StrongBox<int>,TRow>>(body,values,at).Compile();
    }

    internal override object? Get(in TRow row,int column)=>this.getters[column](row);
    internal override object? Stored(in TRow row,int column)=>this.getters[column](row);
    internal override TRow Create(object?[] values,ref int column){
        var at=new StrongBox<int>();
        try{return (this.create??throw new InvalidOperationException($"Constructor not found on {typeof(TRow).Name}"))(values,at);}
        finally{column=at.Value;}
    }
}
