using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Database.Verification.Tests;

/// <summary>
/// 製品をまたぐ試験のファイル(表・元の定義・答え・C#)を読む。SQL Server は要らない。使い方は README.md。
/// 値はすべて文字で書く。null は NULL。形は列の Type で決まる(<see cref="CrossValue"/>)。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal static class CrossProductFiles{
    private static readonly JsonSerializerOptions json=new(JsonSerializerDefaults.Web){
        WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull,NewLine="\n"
    };
    internal const string DatabaseName="CrossProduct";
    internal static string Folder([CallerFilePath]string path="")=>Path.GetDirectoryName(path)!;
    internal static CrossTable[] Tables()=>JsonSerializer.Deserialize<CrossTables>(File.ReadAllText(Path.Combine(Folder(),"tables.json")),json)!.Tables;
    /// <summary>表の形の引数と変数に使う、表の型。行は持たない。</summary>
    internal static CrossTable[] TableTypes()=>JsonSerializer.Deserialize<CrossTables>(File.ReadAllText(Path.Combine(Folder(),"tables.json")),json)!.TableTypes??[];
    internal static CrossAnswers Answers()=>JsonSerializer.Deserialize<CrossAnswers>(File.ReadAllText(AnswersPath),json)!;
    internal static string AnswersPath=>Path.Combine(Folder(),"answers.json");
    // 1行分の値の並びは、読みやすいように1行へまとめる。
    internal static string Serialize(object answers)=>Regex.Replace(JsonSerializer.Serialize(answers,json),@"\[\s*((?:null|""(?:[^""\\]|\\.)*"")(?:,\s*(?:null|""(?:[^""\\]|\\.)*""))*)\s*\]",
        static match=>"["+Regex.Replace(match.Groups[1].Value,@"(null|""(?:[^""\\]|\\.)*"")(,?)\s*","$1$2")+"]")+"\n";
    /// <summary>2つの答えが、書き方まで同じか。</summary>
    internal static bool Same(object left,object right)=>JsonSerializer.Serialize(left,json)==JsonSerializer.Serialize(right,json);
    /// <summary>
    /// 答えの違いを返す。同じなら null。列の名前と種類、値、行の順番(決まっているとき)、エラーの種類を比べる。
    /// 型の桁、エラーの番号、NULL を許す印は製品ごとに決まり方が違うので比べない。
    /// </summary>
    internal static string? Difference(CrossAnswer expected,CrossAnswer actual){
        // 手続きの中で失敗があったときの戻り値(-4、-6 など)は、SQL Server が決める番号なので問わない。
        if(expected.Error is not null||expected.Returned?[0]=='-'){(expected,actual)=(expected with{Returned=null},actual with{Returned=null});}
        var (left,right)=(Lines(expected),Lines(actual));
        if(left.SequenceEqual(right)){return null;}
        return "答え   "+string.Join("\n         ",left.Except(right).DefaultIfEmpty("(行の順番か数だけが違う)").Take(5))+"\n  C#・別の製品 "+string.Join("\n         ",right.Except(left).DefaultIfEmpty("(行の順番か数だけが違う)").Take(5));
    }
    private static List<string> Lines(CrossAnswer answer){
        var result=new List<string>();
        // 失敗したときは、それまでに返した行を問わない。
        if(answer.Error is{} error){result.Add("エラー "+error.Kind);}
        else{
            foreach(var set in answer.Results??[]){
                result.Add("列 "+string.Join(",",set.Columns.Select(static column=>column.Name+":"+column.Type)));
                var rows=set.Rows.Select(static row=>CrossValue.Row(row));
                result.AddRange(set.Ordered?rows:rows.Order(StringComparer.Ordinal));
            }
        }
        if(answer.HasValue&&answer.Error is null){result.Add(answer.ValueType+" "+CrossValue.Row([answer.Value]));}
        if(answer.Outputs is not null){result.AddRange(answer.Outputs.Select(static item=>"出力 "+item.Key+"="+CrossValue.Row([item.Value])));}
        if(answer.Returned is not null){result.Add("戻り値 "+answer.Returned);}
        if(answer.OpenTransactions is not null){result.Add("開いた取引 "+answer.OpenTransactions);}
        foreach(var (table,rows) in answer.Tables??[]){
            result.Add("表 "+table);
            result.AddRange(rows.Select(static row=>CrossValue.Row(row)));
        }
        return result;
    }
    /// <summary>生成した C# の全文。表・ビュー・関数・手続きを持つ、1つの DB になる。</summary>
    internal static (string Path,string Content)[] CSharp()=>[..Directory.EnumerateFiles(Path.Combine(Folder(),"CSharp"),"*.cs.txt").Order(StringComparer.Ordinal)
        .Select(static path=>(Path.GetFileName(path)[..^4],File.ReadAllText(path).ReplaceLineEndings("\n")))];
    internal static void Write(string answers,(string Path,string Content)[] files){
        File.WriteAllText(AnswersPath,answers);
        var folder=Directory.CreateDirectory(Path.Combine(Folder(),"CSharp"));
        foreach(var old in folder.EnumerateFiles("*.cs.txt")){old.Delete();}
        foreach(var (path,content) in files){File.WriteAllText(Path.Combine(folder.FullName,path+".txt"),content);}
    }
    /// <summary>元の定義(SQL Server)を、名前・説明・呼び方に分けて読む。</summary>
    internal static CrossSource[] Sources(){
        var result=new List<CrossSource>();
        foreach(var part in Regex.Split(File.ReadAllText(Path.Combine(Folder(),"objects.sql")).ReplaceLineEndings("\n"),@"^GO$",RegexOptions.Multiline).Skip(1)){
            var text=part.Trim();
            if(text.Length==0){continue;}
            var lines=text.Split('\n');
            var title=Regex.Match(lines[0],@"\A-- @(\w+) (.+)\z");
            if(!title.Success){throw new InvalidDataException("名前の行がありません: "+lines[0]);}
            var comments=lines.Skip(1).TakeWhile(static line=>line.StartsWith("-- ",StringComparison.Ordinal)).Select(static line=>line[3..]).ToArray();
            string? Value(string name)=>comments.SingleOrDefault(line=>line.StartsWith(name+": ",StringComparison.Ordinal))?[(name.Length+2)..];
            var sql=string.Join("\n",lines.Skip(1+comments.Length));
            var kind=Regex.Match(sql,@"\ACREATE (VIEW|FUNCTION|PROCEDURE) dbo\.(\w+)");
            if(kind.Groups[2].Value!=title.Groups[1].Value){throw new InvalidDataException("名前が定義と違います: "+lines[0]);}
            result.Add(new(title.Groups[1].Value,title.Groups[2].Value,kind.Groups[1].Value switch{"VIEW"=>"view","FUNCTION"=>"function",_=>"procedure"},comments[0],sql,
                comments.Contains("ordered"),Value("differs"),Value("calls") is{} calls?JsonSerializer.Deserialize<Dictionary<string,string?>[]>(calls)!:[[]]));
        }
        return [..result];
    }
}
internal sealed record CrossTables(CrossTable[] Tables,CrossTable[]? TableTypes=null);
internal sealed record CrossTable(string Name,string[] PrimaryKey,CrossColumn[] Columns,string?[][] Rows,string[][]? Unique=null,string[]? Checks=null,CrossForeignKey[]? ForeignKeys=null);
/// <param name="Type">byte・short・int・long・bool・decimal・float・double・string・date・datetime・guid・bytes。</param>
internal sealed record CrossColumn(string Name,string Type,string SqlServer,bool Nullable=false,string? Collation=null,string? Compare=null);
internal sealed record CrossForeignKey(string[] Columns,string Table);
internal sealed record CrossSource(string Name,string Group,string Kind,string Note,string Sql,bool Ordered,string? Differs,Dictionary<string,string?>[] Calls);
internal sealed record CrossAnswers(CrossEnvironment MadeBy,CrossCase[] Cases);
internal sealed record CrossEnvironment(string Product,string Version,string Edition,string Platform,string ServerCollation,string DatabaseCollation,int CompatibilityLevel);
/// <param name="Differs">SQL Server と C# で答えが違うと分かっている理由。あれば、合否の比較に入れない。</param>
/// <param name="Refused">C# に変換できない理由。</param>
internal sealed record CrossCase(string Name,string Group,string Kind,string Note,CrossCall[] Calls,string? Differs=null,string? Refused=null);
/// <param name="Stopped">エラーの後も次の文へ進んだ手続きを、最初のエラーで止めたときの答え。C# はこちらに合わせる。</param>
internal sealed record CrossCall(Dictionary<string,string?>? Arguments,CrossAnswer Answer,CrossAnswer? Stopped=null);
/// <param name="Value">関数の戻り値。NULL のときも書く(<see cref="HasValue"/>)。</param>
internal sealed record CrossAnswer(CrossResult[]? Results=null,string? ValueType=null,string? ValueSqlServer=null,string? Value=null,Dictionary<string,string?>? Outputs=null,string? Returned=null,
    CrossError? Error=null,string? OpenTransactions=null,Dictionary<string,string?[][]>? Tables=null){
    [JsonIgnore]internal bool HasValue=>this.ValueType is not null;
}
internal sealed record CrossResult(CrossResultColumn[] Columns,bool Ordered,string?[][] Rows);
internal sealed record CrossResultColumn(string Name,string Type,string SqlServer,bool Nullable);
/// <param name="Kind">製品に依らない種類。</param><param name="Number">SQL Server の番号。</param>
internal sealed record CrossError(string Kind,int Number);

/// <summary>値と文字の行き来。</summary>
internal static class CrossValue{
    internal static string? Text(object? value,string type)=>value switch{
        null or DBNull=>null,
        bool flag=>flag?"true":"false",
        string text=>text,
        Guid id=>id.ToString("D"),
        byte[] bytes=>Convert.ToHexString(bytes),
        DateOnly day=>type=="date"?day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture):Text(day.ToDateTime(TimeOnly.MinValue),type),
        DateTime moment=>moment.ToString(type=="date"&&moment.TimeOfDay==TimeSpan.Zero?"yyyy-MM-dd":"yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture),
        float number=>number.ToString("R",CultureInfo.InvariantCulture),
        double number=>number.ToString("R",CultureInfo.InvariantCulture),
        // 小数の後ろの0は、型の桁(列の情報)で分かるので落とす。
        decimal or global::System.Data.SqlTypes.SqlDecimal=>Number(string.Create(CultureInfo.InvariantCulture,$"{value}")),
        IFormattable number=>number.ToString(null,CultureInfo.InvariantCulture),
        _=>throw new NotSupportedException("値を文字にできません: "+value.GetType())
    };
    private static string Number(string text){
        if(text.Contains('.')){text=text.TrimEnd('0').TrimEnd('.');}
        return text=="-0"?"0":text;
    }
    internal static object? Parse(string? text,string type)=>text is null?null:type switch{
        "byte"=>byte.Parse(text,CultureInfo.InvariantCulture),
        "short"=>short.Parse(text,CultureInfo.InvariantCulture),
        "int"=>int.Parse(text,CultureInfo.InvariantCulture),
        "long"=>long.Parse(text,CultureInfo.InvariantCulture),
        "bool"=>bool.Parse(text),
        "decimal"=>decimal.Parse(text,CultureInfo.InvariantCulture),
        "float"=>float.Parse(text,CultureInfo.InvariantCulture),
        "double"=>double.Parse(text,CultureInfo.InvariantCulture),
        "string"=>text,
        "date" or "datetime"=>DateTime.Parse(text,CultureInfo.InvariantCulture),
        "guid"=>Guid.Parse(text),
        "bytes"=>Convert.FromHexString(text),
        _=>throw new NotSupportedException("知らない型: "+type)
    };
    /// <summary>行を比べるための1つの文字。NULL と空の文字を区別する。</summary>
    internal static string Row(IEnumerable<string?> values)=>string.Join("|",values.Select(static value=>value is null?"NULL":"'"+value.Replace("'","''",StringComparison.Ordinal)+"'"));
}
