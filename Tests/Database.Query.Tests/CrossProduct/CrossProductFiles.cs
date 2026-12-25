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
    private static CrossTables Declared()=>JsonSerializer.Deserialize<CrossTables>(File.ReadAllText(Path.Combine(Folder(),"tables.json")),json)!;
    /// <summary>試験用の表と行。</summary>
    /// <param name="set">表の組の名前。無ければ、元の組。</param>
    internal static CrossTable[] Tables(string? set=null){
        var declared=Declared();
        if(set is null){return declared.Tables;}
        var change=declared.Sets.Single(item=>item.Name==set);
        return [..declared.Tables.Select(table=>table.Name!=change.Table?table:table with{
            Columns=[..table.Columns.Select(column=>change.Required?.Contains(column.Name)==true?column with{Nullable=false}:column)],
            Rows=[..table.Rows.Where(row=>!change.Without.Contains(row[0]))]
        })];
    }
    /// <summary>元の組のほかに用意した、表の組。</summary>
    internal static CrossSet[] Sets()=>Declared().Sets;
    /// <summary>表の形の引数と変数に使う、表の型。行は持たない。</summary>
    internal static CrossTable[] TableTypes()=>Declared().TableTypes??[];
    /// <summary>期待する答え。元の組でない組には、変えた表を読む定義の答えだけがある。</summary>
    internal static CrossAnswers Answers(string? set=null)=>JsonSerializer.Deserialize<CrossAnswers>(File.ReadAllText(AnswersPath(set)),json)!;
    private static string AnswersPath(string? set)=>Path.Combine(Folder(),set is null?"answers.json":$"answers.{set}.json");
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
        // 行の順番を問うかは、答えの側の印で決める。
        if(expected.Results is{} sets&&actual.Results is{} read){
            actual=actual with{Results=[..read.Select((set,index)=>index<sets.Length&&!sets[index].Ordered?set with{Ordered=false}:set)]};
        }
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
    internal static (string Path,string Content)[] CSharp(string? set=null)=>[..Directory.EnumerateFiles(CSharpFolder(set),"*.cs.txt").Order(StringComparer.Ordinal)
        .Select(static path=>(Path.GetFileName(path)[..^4],File.ReadAllText(path).ReplaceLineEndings("\n")))];
    // 行だけを変えた組は、表の形が元と同じなので、C# も元と同じ。
    private static string CSharpFolder(string? set)=>Path.Combine(Folder(),"CSharp",HasOwnCSharp(set)?set!:"");
    internal static bool HasOwnCSharp(string? set)=>set is not null&&Sets().Single(item=>item.Name==set).Required is not null;
    internal static void Write(string? set,string answers,(string Path,string Content)[] files){
        File.WriteAllText(AnswersPath(set),answers);
        if(set is not null&&!HasOwnCSharp(set)){return;}
        var folder=Directory.CreateDirectory(CSharpFolder(set));
        foreach(var old in folder.EnumerateFiles("*.cs.txt")){old.Delete();}
        foreach(var (path,content) in files){File.WriteAllText(Path.Combine(folder.FullName,path+".txt"),content);}
    }
    /// <summary>その組で答えを作る定義。元の組は全部。ほかの組は、変えた表を直接か、別の定義を通して読む物だけ。</summary>
    internal static CrossSource[] Sources(string? set){
        var sources=Sources();
        if(set is null){return sources;}
        var names=new System.Collections.Generic.HashSet<string>{Sets().Single(item=>item.Name==set).Table};
        // 別の定義を通して読む物が増えなくなるまで繰り返す。
        int before;
        do{
            before=names.Count;
            names.UnionWith(sources.Where(source=>Regex.Matches(source.Sql,@"\bdbo\.(\w+)").Any(match=>names.Contains(match.Groups[1].Value))).Select(static source=>source.Name).ToArray());
        }while(names.Count>before);
        return [..sources.Where(source=>names.Contains(source.Name))];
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
internal sealed record CrossTables(CrossTable[] Tables,CrossSet[] Sets,CrossTable[]? TableTypes=null);
/// <summary>元の表のうち1つだけを変えた組。</summary>
/// <param name="Without">除く行の Id。</param><param name="Required">NULL を許さない列へ変える列。</param>
internal sealed record CrossSet(string Name,string Note,string Table,string[] Without,string[]? Required=null);
internal sealed record CrossTable(string Name,string[] PrimaryKey,CrossColumn[] Columns,string?[][] Rows,string[][]? Unique=null,string[]? Checks=null,CrossForeignKey[]? ForeignKeys=null);
/// <param name="Type">byte・short・int・long・bool・decimal・float・double・string・date・datetime・guid・bytes。答えの列には time もある。</param>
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
        TimeOnly clock=>Text(clock.ToTimeSpan(),type),
        TimeSpan clock=>clock.ToString("hh\\:mm\\:ss\\.fffffff",CultureInfo.InvariantCulture),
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
