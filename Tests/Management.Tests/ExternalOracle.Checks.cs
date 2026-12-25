using Seamless.Database.Oracle;

namespace Management.Tests;

public sealed partial class ExternalOracle{
    // 列 v と w の型、条件、v と w に入れてみる値。NULL を空の文字列として取り込む列は、型の前に印を付ける。
    private static readonly (string V,string W,string Check,string[] Values)[] checks=[
        // 数
        ("NUMBER(9)","NUMBER(9)","v>0",["1,0","0,0","-1,0","NULL,0"]),
        ("NUMBER(9)","NUMBER(9)","v IN(1,2,NULL)",["1,0","3,0","NULL,0"]),
        ("NUMBER(9)","NUMBER(9)","v NOT IN(1,2,NULL)",["1,0","3,0","NULL,0"]),
        ("NUMBER(9)","NUMBER(9)","v NOT BETWEEN 1 AND 5 OR w=v",["0,0","1,0","3,3","5,0","6,0","NULL,1"]),
        ("NUMBER(9)","NUMBER(9)","NOT(v BETWEEN 1 AND w AND NOT v=3)",["0,5","2,5","3,5","2,NULL","6,NULL","0,NULL"]),
        ("NUMBER(9,2)","NUMBER(4)","v>=0.05 AND v<1e3 AND v<>'7.5' AND w!=-2",["0.05,1","0.04,1","999.99,1","1000,1","7.5,1","1,-2","NULL,-2","1,NULL"]),
        ("NUMBER(28,10)","NUMBER(18)","w<=v",["1.0000000001,1","0.9999999999,1","NULL,1","123456789012345678.5,123456789012345678"]),
        ("NUMBER(9)","NUMBER(9) NOT NULL","(v IS NULL OR v>w) AND w IS NOT NULL",["1,0","0,0","NULL,0"]),
        ("NUMBER(9)","NUMBER(9)","v IS NULL AND w IS NOT NULL OR v IS NOT NULL AND w IS NULL",["1,1","1,NULL","NULL,1","NULL,NULL"]),
        // 日時。列どうしだけを比べられる。
        ("DATE","DATE","w>=v",["'2024-01-02','2024-01-02'","'2024-01-02','2024-01-01'","NULL,'2024-01-01'"]),
        ("DATE","TIMESTAMP(3)","NOT w>v",["'2024-01-02','2024-01-02'","'2024-01-02','2024-01-03'","'2024-01-02',NULL"]),
        // 文字。VARCHAR2 は後ろの空白も区別し、CHAR は区別しない。
        ("VARCHAR2(9 CHAR)","VARCHAR2(9 CHAR)","v IN('new','it''s','済み')",["'new',NULL","'NEW',NULL","'new ',NULL","'it''s',NULL","'済み',NULL","'未',NULL","NULL,NULL"]),
        ("VARCHAR2(9 CHAR)","VARCHAR2(9 CHAR)","v<>w OR v='-'",["'a','a'","'a','A'","'a','a '","'-','-'","'a',NULL"]),
        ("CHAR(5)","CHAR(5)","v='x' OR v=w",["'x',NULL","'X',NULL","'y','y'","'y','z'","NULL,NULL"]),
        ("CHAR(1)","NUMBER(1)","v IN('Y','N')",["'Y',1","'y',1","NULL,1"]),
        ("VARCHAR2(9 CHAR)","VARCHAR2(9 CHAR)","v=UPPER(v)",["'AB1',NULL","'aB',NULL","'日本É',NULL","'é',NULL","NULL,NULL"]),
        ("NVARCHAR2(9)","CHAR(5)","UPPER(v) IN('AB','CD') AND UPPER(w)<>'X'",["'ab','y'","'aB','x'","'abc','y'","'cd',NULL"]),
        ("VARCHAR2(9 CHAR)","VARCHAR2(9 CHAR)","v<>'' AND v<>'a' OR w IS NULL",["'a','b'","'b','b'","'a',NULL","NULL,'b'"]),
        ("VARCHAR2(9 CHAR)","CHAR(5)","(v COLLATE BINARY='a' OR v='') AND w COLLATE BINARY='x'",["'a','x'","'b','x'","'a','y'","NULL,NULL"]),
        // LIKE
        ("VARCHAR2(9 CHAR)","VARCHAR2(9 CHAR)","v LIKE 'a%' AND v NOT LIKE '%[z]'",["'ab',NULL","'Ab',NULL","'a',NULL","'a[z]',NULL","'az',NULL","NULL,NULL"]),
        ("VARCHAR2(9 CHAR)","VARCHAR2(9 CHAR)","v LIKE '__-_'",["'ab-c',NULL","'日本-c',NULL","'😀b-c',NULL","'ab-cd',NULL","'ab-',NULL"]),
        ("VARCHAR2(9 CHAR)","VARCHAR2(9 CHAR)","v LIKE '%!_!%%' ESCAPE '!'",["'a_%b',NULL","'a%b',NULL","NULL,NULL"]),
        ("CLOB","VARCHAR2(9 CHAR)","v NOT LIKE ' %'",["'ab',NULL","' b',NULL","NULL,NULL"]),
        // 空の文字列として取り込む NULL は、元の DB では、比べても行を断らない。
        ("印 VARCHAR2(9 CHAR)","印 VARCHAR2(9 CHAR)","v IN('a','b')",["'a',''","'c',''","'',''"]),
        ("印 VARCHAR2(9 CHAR)","印 VARCHAR2(9 CHAR)","v<>'a' AND v=w",["'a','a'","'b','b'","'b','c'","'b',''","'','c'"]),
        ("印 VARCHAR2(9 CHAR)","印 NVARCHAR2(9)","v IS NOT NULL OR w IS NULL",["'a','a'","'','a'","'',''","' ','a'"]),
        ("印 VARCHAR2(9 CHAR)","印 VARCHAR2(9 CHAR)","NOT v LIKE 'a%' AND UPPER(w)='X'",["'b','x'","'a','x'","'','x'","'b','y'","'b',''"])
    ];
    private static readonly (string Type,string Check,string Reason)[] refusedChecks=[
        ("DATE","v>=DATE'2000-01-01'","決まった日付"),
        ("DATE","v>TO_DATE('2000-01-01','YYYY-MM-DD')","決まった日付"),
        ("VARCHAR2(9 CHAR)","LENGTH(v)>2","LENGTH"),
        ("VARCHAR2(9 CHAR)","REGEXP_LIKE(v,'^a')","正規表現"),
        ("VARCHAR2(9 CHAR)","v>='a'","大小"),
        ("VARCHAR2(9 CHAR)","v LIKE '済%'","確かめられない"),
        ("VARCHAR2(9 CHAR)","v IS JSON","NULL だけ"),
        ("NVARCHAR2(9)","v LIKE '_'","絵文字"),
        ("CHAR(5)","v LIKE 'a%'","VARCHAR2 か NVARCHAR2 の列"),
        ("NUMBER(9)","MOD(v,2)=0","MOD"),
        ("NUMBER(9)","v*2>0","列と定数のほか"),
        ("NUMBER(9)","v='x'","数に直せない"),
        ("BINARY_DOUBLE","v>0","同じにできません"),
        ("BOOLEAN","v","ほかの条件"),
        ("印 CHAR(5)","v='x'","空の文字列として取り込む列")
    ];
    /// <summary>表の検査の制約が、元の Oracle と、取り込んだ C# と、もう一度書き出した Oracle で、同じ行を断ること。</summary>
    [ExternalOracleFact]public Task ImportedNumberChecksRefuseTheSameRows()=>this.CompareChecks(checks[..(checks.Length/2)]);
    [ExternalOracleFact]public Task ImportedTextChecksRefuseTheSameRows()=>this.CompareChecks(checks[(checks.Length/2)..]);
    private async Task CompareChecks((string V,string W,string Check,string[] Values)[] chosen){
        const string mark="印 ";
        IEnumerable<string> Marks(string table,params (string Name,string Type)[] columns)=>columns.Where(static column=>column.Type.StartsWith(mark,StringComparison.Ordinal)).Select(column=>$"COMMENT ON COLUMN {table}.{column.Name} IS '{OracleCatalogReader.EmptyMark}'");
        await using var server=await Origin.CreateAsync([
            ..chosen.SelectMany((item,index)=>Marks("c"+index,("v",item.V),("w",item.W)).Prepend($"CREATE TABLE c{index}(id NUMBER(9) PRIMARY KEY,v {item.V.Replace(mark,"",StringComparison.Ordinal)},w {item.W.Replace(mark,"",StringComparison.Ordinal)},CONSTRAINT check{index} CHECK({item.Check}))")),
            $"CREATE TABLE refused(id NUMBER(9) PRIMARY KEY,{string.Join(",",refusedChecks.Select((item,index)=>$"v{index} {item.Type.Replace(mark,"",StringComparison.Ordinal)},CONSTRAINT refused{index} CHECK({Named(item.Check,index)})"))})",
            ..Marks("refused",[..refusedChecks.Select(static (item,index)=>("v"+index,item.Type))]),
            // 止めてある決まりと、今ある行を確かめていない決まり。
            "CREATE TABLE stopped(id NUMBER(9) PRIMARY KEY,v NUMBER(9),CONSTRAINT stopped_rule CHECK(v>0) DISABLE)","INSERT INTO stopped VALUES(1,-1)",
            "CREATE TABLE loose(id NUMBER(9) PRIMARY KEY,v NUMBER(9))","INSERT INTO loose VALUES(1,-1)","ALTER TABLE loose ADD CONSTRAINT loose_rule CHECK(v>0) ENABLE NOVALIDATE"]);
        using var imported=await Imported.CreateAsync(server);
        var problems=new List<string>();
        var inserts=chosen.SelectMany(static (item,index)=>item.Values.Select((value,id)=>(Table:"C"+index,Title:$"{item.V}, {item.W} CHECK({item.Check}) に {value}",Rule:"CHECK"+index,Values:$"{id},{value}")))
            .Append(("STOPPED","止めてある決まり","STOPPED_RULE","2,-1")).Append(("LOOSE","確かめていない決まり","LOOSE_RULE","2,-1")).Append(("LOOSE","確かめていない決まり","LOOSE_RULE","3,1")).ToArray();
        var refusals=0;
        var expected=new List<bool>();
        foreach(var (table,title,rule,values) in inserts){
            expected.Add(Accepted(await server.RunAsync($"INSERT INTO {table} VALUES({Dated(values)})"),rule,title));
            if(!expected[^1]){refusals++;}
            // C# の側は、NULL を許さない列に、空の文字列を入れる。
            if(Accepted(imported.Run($"INSERT INTO dbo.{table} VALUES({values.Replace(",'",",N'",StringComparison.Ordinal)})"),rule,title)!=expected[^1]){
                problems.Add($"{title}: Oracle は{(expected[^1]?"入れた":"断った")}が、C# は逆です。 {string.Join(" / ",imported.Issues.Where(issue=>issue.Name==rule).Select(static issue=>issue.Difference))}");
            }
        }
        foreach(var (index,(_,check,reason)) in refusedChecks.Index()){
            var issue=imported.Issues.FirstOrDefault(issue=>issue.Name=="REFUSED"+index&&issue.Code=="ORACLE_CONSTRAINT");
            if(issue?.Difference.Contains(reason,StringComparison.Ordinal)!=true||!issue.Difference.Contains("元の条件: "+Named(check,index),StringComparison.Ordinal)){problems.Add($"CHECK({check}) を断る理由が違います: {issue?.Difference}");}
        }
        var (_,different)=await imported.GoesOutAgain(async user=>{
            foreach(var (index,(table,title,rule,values)) in inserts.Index()){
                // 入っている行と、番号が重ならないようにする。
                if(Accepted(await server.RunAsync($"INSERT INTO \"{user}\".\"{table}\" VALUES(1{Dated(values)})"),rule,title)!=expected[index]){problems.Add($"{title}: もう一度書き出した Oracle は逆です。");}
            }
        });
        problems.AddRange(different);
        output.WriteLine($"入れてみた行 {inserts.Length}、断られた行 {refusals}、取り込まない条件 {refusedChecks.Length}、違い {problems.Count}");
        Assert.True(refusals>=chosen.Length);
        Assert.True(problems.Count==0,string.Join("\n",problems));

        static string Named(string check,int index)=>global::System.Text.RegularExpressions.Regex.Replace(check,@"\bv\b","v"+index);
        static string Dated(string values)=>global::System.Text.RegularExpressions.Regex.Replace(values,"'([0-9]{4}-[0-9]{2}-[0-9]{2})'","DATE'$1'");
        bool Accepted(string answer,string rule,string title){
            if(!answer.StartsWith("エラー",StringComparison.Ordinal)){return true;}
            if(!answer.Contains(rule,StringComparison.OrdinalIgnoreCase)){problems.Add($"{title}: 制約のほかの理由で断られました。 {answer}");}
            return false;
        }
    }
}
