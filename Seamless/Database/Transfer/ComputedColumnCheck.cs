using System.Reflection;
using Seamless.Collections;
namespace Seamless.Database.Transfer;
/// <summary>保存した計算列1つを、この版で計算し直した結果。</summary>
/// <param name="Rows">比べた行の数。</param>
/// <param name="Different">保存した値と違った行の数。</param>
/// <param name="Example">最初に違った行の、保存した値と、計算し直した値か誤り。違いがなければ null。</param>
/// <param name="Unchecked">計算し直せなかった理由。計算し直せたら null。</param>
internal sealed record ComputedColumnResult(string Table,string Column,long Rows,long Different,string? Example,string? Unchecked);
/// <summary>
/// 計算して保存した列を、この版で計算し直して比べる。文字の並べ方や数の書式は、.NET と OS の版で変わることがある。
/// 値を書き直しはしない。
/// </summary>
internal static class ComputedColumnCheck{
    /// <summary>計算して保存した列を持つ行の型か。</summary>
    internal static bool Applies(RowTransferDeclaration table)=>Columns(table.Row).Length!=0;
    private static PropertyInfo[] Columns(Type row)=>
        [..row.GetProperties(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Where(static property=>property.IsDefined(typeof(ComputedColumnAttribute)))];
    /// <summary>行の型の評価器を外す。</summary>
    internal static void Clear(RowTransferDeclaration table)=>
        typeof(GeneratedRowExpression<>).MakeGenericType(table.Row).GetProperty(nameof(GeneratedRowExpression<int>.Evaluate))!.SetValue(null,null);
    /// <summary>計算し直せない表の結果。黙って違いなしにしないで、列ごとに理由を付ける。</summary>
    internal static ComputedColumnResult[] Skip(RowTransferTable table,Type row,string reason)=>
        Array.ConvertAll(Columns(row),column=>new ComputedColumnResult(table.Name,column.Name,table.Rows,0,null,reason));
    internal static bool IsConfigured(RowTransferDeclaration table)=>
        typeof(GeneratedRowExpression<>).MakeGenericType(table.Row).GetProperty(nameof(GeneratedRowExpression<int>.Evaluate))!.GetValue(null) is not null;
    internal static ComputedColumnResult[] Compare(RowTransferDeclaration table,RowFileReader reader,CancellationToken cancellation)=>
        (ComputedColumnResult[])typeof(ComputedColumnCheck).GetMethod(nameof(CompareRows),BindingFlags.Static|BindingFlags.NonPublic)!
            .MakeGenericMethod(table.Row).Invoke(null,BindingFlags.DoNotWrapExceptions,null,[table.Name,reader,cancellation],null)!;
    private static ComputedColumnResult[] CompareRows<TRecord>(string table,RowFileReader reader,CancellationToken cancellation) where TRecord:struct{
        var evaluate=GeneratedRowExpression<TRecord>.Evaluate??throw new InvalidOperationException($"表 {table} の計算式が設定されていません。");
        var columns=Array.ConvertAll(Columns(typeof(TRecord)),static property=>new Column<TRecord>(property));
        // 評価器があると、生成したプロパティは計算し直した値を返す。保存した値を読むために、比べる間は外す
        GeneratedRowExpression<TRecord>.Evaluate=null;
        try{
            while(RowTransferPart<TRecord>.Read(table,reader,cancellation,out var row)){
                foreach(var column in columns){
                    column.Compare(row,evaluate);
                }
            }
        }finally{
            GeneratedRowExpression<TRecord>.Evaluate=evaluate;
        }
        return Array.ConvertAll(columns,column=>new ComputedColumnResult(table,column.Name,reader.Rows,column.Different,column.Example,null));
    }
    private sealed class Column<TRecord>(PropertyInfo property){
        private readonly Func<object?,object?> normalize=typeof(ComputedColumnCheck).GetMethod(nameof(Normalize),BindingFlags.Static|BindingFlags.NonPublic)!
            .MakeGenericMethod(property.PropertyType).CreateDelegate<Func<object?,object?>>();
        private readonly Func<TRecord,object?> read=RowGetters<TRecord>.Of(property.Name);
        private readonly int ordinal=property.GetCustomAttribute<ComputedColumnAttribute>()!.Ordinal;
        internal string Name=>property.Name;
        internal long Different{get;private set;}
        internal string? Example{get;private set;}
        internal void Compare(TRecord row,Func<TRecord,int,object?> evaluate){
            var saved=this.read(row);
            string result;
            try{
                var computed=evaluate(row,this.ordinal);
                if(RowSamples.Same(this.normalize(saved),this.normalize(computed))){
                    return;
                }else{
                    result=Text(computed);
                }
            }catch(Query.SqlQueryException error){
                result="計算の誤り "+error.Message;
            }
            this.Different++;
            this.Example??=$"保存した値 {Text(saved)}、計算し直した値 {result}";
        }
        private static string Text(object? value)=>value switch{
            null=>"NULL",
            byte[] bytes=>Convert.ToHexString(bytes),
            IFormattable number=>number.ToString(null,global::System.Globalization.CultureInfo.InvariantCulture),
            _=>value.ToString()??""
        };
    }
    /// <summary>表に入れるときと同じ形にそろえる。小数の後ろの 0 のように、同じ値でも書き方が違う物を違いに数えない。</summary>
    private static object? Normalize<TValue>(object? value){
        if(value is null){
            return null;
        }else{
            return StoredValue<TValue>.NormalizeStruct((TValue)value);
        }
    }
}
