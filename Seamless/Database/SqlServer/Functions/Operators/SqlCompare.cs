using System.Data.SqlTypes;
namespace Seamless.Database.SqlServer.Functions;
/// <summary>
/// 比較演算子(= &lt;&gt; &lt; &lt;= &gt; &gt;=)と IN。どちらかが NULL なら NULL(不明)を返す SQL の三値論理。
/// 文字列は照合順序で比べる。SQL Server の照合順序では、末尾の空白を無視する。
/// 型をそろえる変換は翻訳器が先に済ませ、ここには同じ型の2つの値が来る。
/// </summary>
public static class SqlCompare{
    /// <summary>値型の大小(NULL なら NULL)。</summary>
    public static int? Compare<T>(T? left,T? right)where T:struct,IComparable<T>{
        if(left is not{} a||right is not{} b){
            return null;
        }
        return a.CompareTo(b);
    }
    /// <summary>文字列の大小(NULL なら NULL)。照合順序で比べる。</summary>
    public static int? Compare(string? left,string? right,SqlCollation collation){
        if(left is null||right is null){
            return null;
        }
        return collation.Compare(collation.Significant(left),collation.Significant(right));
    }
    /// <summary>取り込んだ CHECK の文字列を比較する。照合を再現できない文字は診断する。</summary>
    public static int? CompareCheckText(string? left,string? right,SqlCollation collation,bool upperLeft,bool upperRight){
        if(left is null||right is null){return null;}
        // SQL Server と CLR の言語依存の Unicode 比較では、同一視する文字が異なる。MySQL の照合順序に合わせた物(_NOPAD)は、ビューと同じ比べ方で足りる。
        if((!collation.IsBinary&&!collation.SeparatesQuotes||upperLeft||upperRight)&&(!IsPrintableAscii(left)||!IsPrintableAscii(right))){
            throw new NotSupportedException($"{collation.Name} の文字列 CHECK は ASCII 表示文字以外の照合に未対応です。");
        }
        if(upperLeft){left=StringFunctions.Upper(left,collation);}
        if(upperRight){right=StringFunctions.Upper(right,collation);}
        return Compare(left,right,collation);
    }
    /// <summary>コードページに依存せず SQL の非 Unicode リテラルへ戻せる文字列。</summary>
    public static string CheckAsciiLiteral(string value){
        if(!IsPrintableAscii(value)){throw new NotSupportedException("文字列 CHECK の非 Unicode リテラルは ASCII 表示文字に限定されます。");}
        return value;
    }
    internal static bool IsPrintableAscii(string value)=>value.All(static character=>character is >= ' ' and <= '~');
    /// <summary>SQL の Unicode 値と sql_variant の等価比較。NULL は不明を返す。</summary>
    public static bool? VariantUnicodeEquals(object? variant,string? text,string collation){
        if(variant is null||text is null){return null;}
        if(variant is Query.SqlVariantText stored){
            if(stored.BaseType is "char" or "varchar" or "nchar" or "nvarchar"){
                var storedCollation=stored.Collation??SqlCollation.Default.Name;
                if(Query.SqlValues.IsSupportedCollation(storedCollation)&&Query.SqlValues.IsSupportedCollation(collation)){
                    return string.Equals(storedCollation,collation,StringComparison.OrdinalIgnoreCase)
                        &&Compare(stored.Value,text,SqlCollation.Get(collation))==0;
                }
            }
        }else if(variant is bool or byte or short or int or long or decimal or SqlDecimal or float or double
            or DateOnly or TimeOnly or TimeSpan or DateTime or DateTimeOffset or byte[] or Guid){
            return false;
        }
        throw new Query.SqlQueryException("The sql_variant base type or collation is not supported for this comparison.",40515);
    }
    /// <summary>バイト列の大小(NULL なら NULL)。末尾の 0x00 の違いは無視する(SQL Server と同じ)。</summary>
    public static int? Compare(byte[]? left,byte[]? right){
        if(left is null||right is null){
            return null;
        }
        return new SqlBinary(left).CompareTo(new SqlBinary(right));
    }
    /// <summary>uniqueidentifier の大小。SQL Server の並び(後ろのバイトから比べる)に従う。</summary>
    public static int? Compare(Guid? left,Guid? right){
        if(left is not{} a||right is not{} b){
            return null;
        }
        return new SqlGuid(a).CompareTo(new SqlGuid(b));
    }
    /// <summary>bit の大小。</summary>
    public static int? Compare(bool? left,bool? right){
        if(left is not{} a||right is not{} b){
            return null;
        }
        return a.CompareTo(b);
    }
    /// <summary>= 。</summary>
    public static bool? Equal(int? comparison)=>Test(comparison,static value=>value==0);
    /// <summary>&lt;&gt; 。</summary>
    public static bool? NotEqual(int? comparison)=>Test(comparison,static value=>value!=0);
    /// <summary>&lt; 。</summary>
    public static bool? Less(int? comparison)=>Test(comparison,static value=>value<0);
    /// <summary>&lt;= 。</summary>
    public static bool? LessOrEqual(int? comparison)=>Test(comparison,static value=>value<=0);
    /// <summary>&gt; 。</summary>
    public static bool? Greater(int? comparison)=>Test(comparison,static value=>value>0);
    /// <summary>&gt;= 。</summary>
    public static bool? GreaterOrEqual(int? comparison)=>Test(comparison,static value=>value>=0);
    private static bool? Test(int? comparison,Func<int,bool> test){
        if(comparison is{} value){
            return test(value);
        }
        return null;
    }
    /// <summary>
    /// IN。どれかと等しければ true。等しいものが無く、比べた中に NULL(不明)があれば NULL、無ければ false。
    /// 比べた結果(<see cref="Equal"/> の値)の並びを受け取る。
    /// </summary>
    public static bool? In(IEnumerable<bool?> comparisons){
        var unknown=false;
        foreach(var comparison in comparisons){
            if(comparison is true){
                return true;
            }
            if(comparison is null){
                unknown=true;
            }
        }
        if(unknown){
            return null;
        }
        return false;
    }
}
