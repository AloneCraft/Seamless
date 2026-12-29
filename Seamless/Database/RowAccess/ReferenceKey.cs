using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;

namespace Seamless.Database;

/// <summary>生成器が外部キーごとに作る、子の行から参照先のキーを作る処理。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class ReferenceKey(string child,string parent,string[] columns,string[] referencedColumns){
    /// <summary>生成したコンテナが持つ一覧の名前。</summary>
    internal const string ListName="__ReferenceKeys";
    internal bool Matches(string childPath,string parentPath,string[] childColumns,string[] parentColumns)=>
        child==childPath&&parent==parentPath&&columns.SequenceEqual(childColumns,StringComparer.Ordinal)&&referencedColumns.SequenceEqual(parentColumns,StringComparer.Ordinal);
    /// <summary>DB の型ごとに1回だけ読む。DB を開かずに、行だけを検査するときにも使う。</summary>
    internal static IReadOnlyList<ReferenceKey> Of(Type database)=>
        database.GetProperty(ListName,BindingFlags.Public|BindingFlags.Static)?.GetValue(null) as IReadOnlyList<ReferenceKey>??[];
    /// <summary>生成したコードが無い DB のための、同じ処理。columns は referencedColumns と同じ順。</summary>
    internal static Func<TChild,TParentKey?> Compile<TChild,TParentKey>(PropertyInfo[] columns,string[] referencedColumns,string parentPath) where TParentKey:struct{
        // 生成したキーのコンストラクターは引数名が value0… のことがあるので、列名は GeneratedRecordConstructorAttribute から読む。
        static IReadOnlyList<string> Members(ConstructorInfo item)=>item.GetCustomAttribute<GeneratedRecordConstructorAttribute>()?.Members
            ??(IReadOnlyList<string>)item.GetParameters().Select(static parameter=>parameter.Name??"").ToArray();
        var constructor=typeof(TParentKey).GetConstructors().SingleOrDefault(item=>item.GetParameters().Length==referencedColumns.Length
            &&Members(item).All(member=>referencedColumns.Contains(member,StringComparer.OrdinalIgnoreCase)))??throw new NotSupportedException("Primary key constructor not found: "+parentPath);
        var row=Expression.Parameter(typeof(TChild));
        Expression present=Expression.Constant(true);
        var arguments=new List<Expression>();
        foreach(var member in Members(constructor)){
            var column=Expression.Property(row,columns[Array.FindIndex(referencedColumns,name=>name.Equals(member,StringComparison.OrdinalIgnoreCase))]);
            var optional=Nullable.GetUnderlyingType(column.Type) is not null;
            if(optional||!column.Type.IsValueType){present=Expression.AndAlso(present,Expression.NotEqual(column,Expression.Constant(null,column.Type)));}
            arguments.Add(optional?Expression.Property(column,"Value"):column);
        }
        return Expression.Lambda<Func<TChild,TParentKey?>>(Expression.Condition(present,Expression.Convert(Expression.New(constructor,arguments),typeof(TParentKey?)),
            Expression.Default(typeof(TParentKey?))),row).Compile();
    }
}
/// <summary>列のどれかが NULL なら、参照先は無いので null を返す。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ReferenceKey<TChild,TParentKey>(string child,string parent,string[] columns,string[] referencedColumns,Func<TChild,TParentKey?> read)
    :ReferenceKey(child,parent,columns,referencedColumns) where TParentKey:struct{
    internal Func<TChild,TParentKey?> Read{get;}=read;
}
