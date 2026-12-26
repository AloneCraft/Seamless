using System.Globalization;
using Seamless.Database;
using Seamless.Database.Oracle;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>濁点を別の文字で書いた値などで、Oracle の LIKE の答えが、C# の <see cref="SqlLike"/> と同じになること。</summary>
[Collection(OracleCollection.Name),global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleLikes(ITestOutputHelper output){
    private const string plain="SQL_Latin1_General_CP1_CI_AS",split="Latin1_General_100_CI_AS",pairs="Latin1_General_100_CI_AS_SC";
    private static readonly string[] collations=[plain,split,pairs,"Latin1_General_100_CI_AI","Latin1_General_100_CS_AS_KS_WS","Japanese_CI_AS"];
    // 1文字に数える並びの決まりを、1つずつ通る文字。
    private static readonly string[] letters=["か","\u3099","\u309A","が","e","E","\u0301","é","a","A"," ","ｶ","\uFF9E","😀","👍","🏽","❤","\uFE0F","\u200D","\u1100","\u1161","\u11A8","가","각","क","\u093E","\u0600","\r","\n","葛","\U000E0100","🇯","🇵","本"];
    private static readonly string[] forms=["_","__","か","か%","が","が%","%か","%か%","%が%","e%","E%","e%%","%e%","%E%","é%","_e%","e_%","%_","%e_","か\u3099","か\u3099%","%か\u3099%","\u3099","%\u3099","%\u3099%","\u3099%","\uFF9E%","ｶ%","_本","%本","😀","%😀%","本%","ae%","AE%","aE%","[%]%","%[_]%","か[%]","[e]%","%[か]%","[\\]%[%]"];

    private static string[] Values(){
        var random=new Random(20261225);
        var values=new global::System.Collections.Generic.HashSet<string>(letters.Concat(letters.SelectMany(static a=>letters.Select(b=>a+b))),StringComparer.Ordinal);
        // 決まりの変わる文字の無い、ふつうの値。
        while(values.Count<1800){values.Add(string.Concat(Enumerable.Range(0,random.Next(3,7)).Select(_=>"かがeEaA 本%_1"[random.Next(11)])));}
        while(values.Count<2400){values.Add(string.Concat(Enumerable.Range(0,random.Next(3,7)).Select(_=>letters[random.Next(letters.Length)])));}
        return [..values];
    }
    // 値の中の文字を % か _ に変えた形。合う組と合わない組の両方ができる。
    private static string Form(string value,Random random){
        var elements=value.EnumerateRunes().Select(static rune=>rune.ToString()).ToList();
        for(var count=random.Next(0,3);count>=0;count--){
            var place=random.Next(elements.Count);
            if(random.Next(3)==0){elements.Insert(place,"%");}
            else{elements[place]=random.Next(4) switch{0=>"_",1=>"%",2=>letters[random.Next(letters.Length)],_=>elements[place]};}
        }
        return string.Concat(elements)+(random.Next(3)==0?"%":"");
    }
    private static NativeConstantExpression Constant(object? value)=>new(value);
    private static NativeQueryDefinition Matching(string collation,NativeExpression form)=>new("Matching","dbo",[],new(
        new NativeTable("dbo","T","",[new("Id","System.Int32",false),..new[]{"A","B"}.Select(name=>new NativeColumn(name,"System.String",true){LogicalMaximumLength=40,SourceCollation=collation})],["Id"]),
        [new NativeFilter(new NativeSqlOperator("Like",[new NativeColumnExpression("A"),form,Constant(null),Constant(null)])),new NativeSelect([new("Id",new NativeColumnExpression("Id"))])]),new("",0,0,0,0));

    [OracleFact,Trait("Category","LiveOracle")]
    public async Task MatchesAreTheSameAsCSharp(){
        var random=new Random(7);
        var rows=Values().Select((value,index)=>(Id:index,Value:value,Form:Form(value,random))).ToArray();
        var cases=new List<(string Name,string Select,int[] Expected)>();
        void Add(string name,string collation,NativeExpression form,Func<(int Id,string Value,string Form),string> pattern)=>cases.Add((collation+" "+name,new OracleWriter(new(null,new("","",[],[]))).SelectOf(Matching(collation,form)),
            [..rows.Where(row=>SqlLike.IsUnicodeMatch(row.Value,pattern(row),SqlCollation.Get(collation))==true).Select(static row=>row.Id)]));
        foreach(var collation in collations){Add("列の形",collation,new NativeColumnExpression("B"),static row=>row.Form);}
        foreach(var collation in collations[..3]){
            foreach(var form in forms){Add(form,collation,Constant(form),_=>form);}
        }
        await using var server=await OracleServer.CreateAsync(["CREATE TABLE \"dbo\".\"T\"(\"Id\" NUMBER(10) PRIMARY KEY,\"A\" NVARCHAR2(40),\"B\" NVARCHAR2(40))"],
            [..rows.Chunk(200).Select(static part=>"INSERT ALL "+string.Concat(part.Select(static row=>FormattableString.Invariant($"INTO \"dbo\".\"T\" VALUES({row.Id},{OracleServer.Literal(row.Value,"string")},{OracleServer.Literal(row.Form,"string")}) ")))+"SELECT 1 FROM dual")],
            [],[..cases.Select(static item=>item.Select)]);
        var different=new List<string>();
        foreach(var (name,select,expected) in cases){
            var actual=(await server.ColumnAsync(select)).Select(static text=>int.Parse(text!,CultureInfo.InvariantCulture)).ToHashSet();
            // 肌の色の印は、アクセントを区別しない比べ方で、C# では無いのと同じ、Oracle では1つの文字になる。= でも同じなので、LIKE の違いには数えない。
            bool Known(int id)=>name.StartsWith("Latin1_General_100_CI_AI",StringComparison.Ordinal)&&(rows[id].Value+rows[id].Form).Contains("🏽",StringComparison.Ordinal);
            var (missing,extra)=(expected.Where(id=>!actual.Contains(id)&&!Known(id)).ToArray(),actual.Except(expected).Where(id=>!Known(id)).ToArray());
            if(missing.Length+extra.Length>0){
                output.WriteLine(select);
                different.Add($"{name} — C# だけ {missing.Length} {Shown(missing)} Oracle だけ {extra.Length} {Shown(extra)}");
            }
        }
        output.WriteLine($"値 {rows.Length}|比べ方と形 {cases.Count}|合う組 {cases.Sum(static item=>item.Expected.Length)}|違う {different.Count}");
        // 決まりの変わる文字は、どれも見分けの条件に当たる。
        var joining=OracleLetters.Joining().ToArray();
        foreach(var part in joining.Chunk(60)){
            foreach(var keepsPairs in new[]{false,true}){
                var missed=await server.ColumnAsync("SELECT c AS text FROM ("+string.Join(" UNION ALL ",part.Select(static text=>"SELECT "+OracleServer.Literal("a"+text+"b","string")+" AS c FROM dual"))+") WHERE NOT "+OracleLetters.Special("c",keepsPairs));
                different.AddRange(missed.Select(static text=>"見分けられない文字 "+Codes(text!)));
            }
        }
        output.WriteLine($"見分けた文字 {joining.Length}");
        Assert.True(different.Count==0,$"{different.Count} 件が違います。\n"+string.Join("\n",different));

        string Shown(int[] ids)=>string.Join(" ",ids.Take(4).Select(id=>$"[{Codes(rows[id].Value)} ~ {Codes(rows[id].Form)}]"));
    }
    private static string Codes(string text)=>string.Join(".",text.EnumerateRunes().Select(static rune=>rune.IsAscii&&rune.Value>32&&!char.IsAsciiHexDigit((char)rune.Value)?rune.ToString():rune.Value.ToString("X",CultureInfo.InvariantCulture)));

    /// <summary>表の決まりの LIKE は、C# が断る行を入れない。入るはずの行を断るのは、1文字の形にまとめられない文字があるときだけ。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task ChecksNeverAcceptWhatCSharpRefuses(){
        string[] patterns=["e%","%e%","か%","%か","が_%","%本%"];
        string[] values=[..Values().Where(static value=>value.Length<=4).Take(260),"e\u0301x","E\u0301","か\u3099本","か\u309A本","本か\u3099","ｶ\uFF9E本","本😀"];
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var text=new ColumnCatalog(1,"A",new(DatabaseTypeKind.String,true,20,SqlTypeName:"nvarchar",Collation:split),false);
        TableCatalog[] tables=[..patterns.SelectMany((pattern,index)=>new[]{"like","not like"}.Select((operation,other)=>new TableCatalog(FormattableString.Invariant($"C{index}{other}"),[id,text],new(FormattableString.Invariant($"PK_{index}{other}"),[new("Id",false)]),null,null,
            [new(FormattableString.Invariant($"CK_{index}{other}"),$"([A] {operation} N'{pattern}')",false){Expression=SqlServerConstraintExpression.Parse($"([A] {operation} N'{pattern}')",check:true)}])))];
        var writer=new OracleWriter(new(new DatabaseCatalog("Checks",[new("dbo",tables)]),new("","",[],[])));
        string[] statements=[..tables.SelectMany(table=>writer.Table("dbo",table))];
        output.WriteLine(statements[0]);
        await using var server=await OracleServer.CreateAsync(statements,["CREATE TABLE \"dbo\".\"Bad\"(t VARCHAR2(9),n NUMBER)",
            "CREATE PROCEDURE \"dbo\".try_all(n NUMBER,v NVARCHAR2) IS BEGIN\n"+string.Concat(tables.Select(static table=>$"BEGIN INSERT INTO \"dbo\".\"{table.Name}\" VALUES(n,v); EXCEPTION WHEN OTHERS THEN IF SQLCODE<>-2290 THEN RAISE; END IF; INSERT INTO \"dbo\".\"Bad\" VALUES('{table.Name}',n); END;\n"))+"END;",
            ..values.Chunk(50).Select((part,chunk)=>"BEGIN "+string.Concat(part.Select((value,index)=>FormattableString.Invariant($"\"dbo\".try_all({chunk*50+index},{OracleServer.Literal(value,"string")}); ")))+"END;")],[]);
        var refused=(await server.ColumnAsync("SELECT t||':'||n AS text FROM \"dbo\".\"Bad\"")).ToHashSet();
        var (different,cautious)=(new List<string>(),0);
        // まとめた後も残ると、答えが決まらない文字。前か後ろの文字に付くか、付くことのある種類の文字。
        int[] unsettled=[0x3099,0x309A,0x301,0xFF9E,0x1F3FD,0xFE0F,0x200D,0x1100,0x1161,0x11A8,0x915,0x93E,0x600,0xE0100,0x1F1EF,0x1F1F5];
        for(var table=0;table<tables.Length;table++){
            for(var index=0;index<values.Length;index++){
                var expected=SqlLike.IsUnicodeMatch(values[index],patterns[table/2],SqlCollation.Get(split))==(table%2==0);
                var accepted=!refused.Contains(FormattableString.Invariant($"{tables[table].Name}:{index}"));
                if(accepted==expected){continue;}
                var name=$"{patterns[table/2]} {(table%2==0?"LIKE":"NOT LIKE")} {Codes(values[index])}";
                if(accepted){different.Add("入ってはいけない行が入った "+name);}
                else if(values[index].Normalize().EnumerateRunes().Any(rune=>unsettled.Contains(rune.Value))||patterns[table/2] is "e%" or "か%"&&OracleLetters.Joins(values[index])){cautious++;}
                else{different.Add("入るはずの行を断った "+name);}
            }
        }
        output.WriteLine($"比べた組 {tables.Length*values.Length}|用心のために断った {cautious}|違う {different.Count}");
        Assert.True(different.Count==0,string.Join("\n",different.Take(40)));
    }
}
