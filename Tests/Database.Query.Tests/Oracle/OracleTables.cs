using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>目録から作った表が、SQL Server と同じ行を受け入れ、同じ行を断ること。長い文字の比べ方も、表の決まりと合わせて確かめる。</summary>
[Collection(OracleCollection.Name),global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleTables(ITestOutputHelper output){
    private const string ignoresCase="SQL_Latin1_General_CP1_CI_AS",exact="Latin1_General_BIN2";
    private static ColumnCatalog Column(int ordinal,string name,Type type,bool nullable=false,int? length=null,string? defaults=null)=>
        new(ordinal,name,new(type==typeof(string)?DatabaseTypeKind.String:type==typeof(decimal)?DatabaseTypeKind.Decimal:type==typeof(DateTime)?DatabaseTypeKind.DateTime:type==typeof(bool)?DatabaseTypeKind.Boolean:DatabaseTypeKind.Int32,nullable,length,RuntimeType:type,
            Precision:type==typeof(decimal)?(byte)9:null,Scale:type==typeof(decimal)?(byte)2:null,SqlTypeName:type==typeof(string)?"nvarchar":type==typeof(decimal)?"decimal":type==typeof(DateTime)?"datetime2":type==typeof(bool)?"bit":"int",
            Collation:type==typeof(string)?name=="Exact"?exact:ignoresCase:null),false,defaults){DefaultExpression=defaults is null?null:SqlServerConstraintExpression.Parse(defaults,check:false)};
    private static CheckConstraintCatalog Check(string name,string text)=>new(name,text,false){Expression=SqlServerConstraintExpression.Parse(text,check:true)};
    private static readonly SqlIndexOptions options=new(0,false,false,true,true);
    private static readonly TableCatalog parent=new("Parent",[Column(0,"Id",typeof(int)) with{IsIdentity=true,IdentitySeed=5,IdentityIncrement=5},Column(1,"Code",typeof(string),length:10),Column(2,"Price",typeof(decimal),nullable:true,defaults:"((1.5))"),
        Column(3,"Kind",typeof(string),nullable:true,length:5),Column(4,"Note",typeof(string),nullable:true),Column(5,"Name",typeof(string),nullable:false,length:20,defaults:"(N'無題')"),Column(6,"Made",typeof(DateTime),defaults:"(sysdatetime())")],
        new("PK_Parent",[new("Id",false)]),[new("UQ_Parent_Code",[new("Code",false)])],null,[Check("CK_Price","([Price]>(0))"),Check("CK_Kind","([Kind]=N'A' OR [Kind]=N'b')"),Check("CK_Name","([Name]<>N'x')"),Check("CK_Upper","(upper([Kind])=N'A' OR upper([Kind])=N'B')")]){
        SecondaryIndexes=[new("IX_Parent_Note","Note")],
        AdditionalIndexes=[new("IX_Parent_Both",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Kind",false),new("Price",true)],[],options)),new("IX_Parent_Name",null,new(SqlAdditionalIndexKind.Nonclustered,false,[new("Name",true),new("Id",false)],["Note"],options))]};
    private static readonly TableCatalog child=new("Child",[Column(0,"Id",typeof(int)),Column(1,"ParentId",typeof(int),nullable:true),Column(2,"Up",typeof(int),nullable:true)],new("PK_Child",[new("Id",false)]),null,
        [new("FK_Child_Parent","dbo","Parent",[("ParentId","Id")],"CASCADE","NO_ACTION"),new("FK_Child_Up","dbo","Child",[("Up","Id")],"NO_ACTION","NO_ACTION")]);
    private static readonly TableCatalog words=new("Words",[Column(0,"Word",typeof(string),length:20),Column(1,"Other",typeof(string),nullable:true,length:20)],new("PK_Words",[new("Word",false)]),[new("UQ_Words_Other",[new("Other",false)])]);
    private static readonly TableCatalog texts=new("Long",[Column(0,"Id",typeof(int)),Column(1,"Name",typeof(string),nullable:true),Column(2,"Exact",typeof(string),nullable:true)],new("PK_Long",[new("Id",false)]));
    private static OracleWriter Writer(params TableCatalog[] others)=>new(new(new DatabaseCatalog("Tables",[new("dbo",[parent,child,words,texts,..others])]),new("","",[],[])));

    [Fact,Trait("Category","Unit")]
    public void FormsThatOracleCannotKeepAreRefused(){
        void Refused(TableCatalog table,string message){
            var error=Assert.Throws<NotSupportedException>(()=>{_=Writer(table).Table("dbo",table);_=Writer(table).ForeignKeys("dbo",table);});
            output.WriteLine(error.Message);
            Assert.Contains(message,error.Message,StringComparison.Ordinal);
        }
        var id=Column(0,"Id",typeof(int));
        PrimaryKeyCatalog key=new("PK",[new("Id",false)]);
        Refused(new("T",[id,Computed(1,"Now",new(DatabaseTypeKind.DateTime,false,Scale:7,SqlTypeName:"datetime2"),"(sysdatetime())")],key),"読むたびに値の変わる式");
        Refused(new("T",[id,Column(1,"Name",typeof(string),length:5),Computed(2,"Named",new(DatabaseTypeKind.String,true,5,SqlTypeName:"nvarchar",Collation:ignoresCase),"(case when [Id]>(0) then [Name] else NULL end)")],key),"空の文字列にも NULL にもなる値");
        Refused(new("T",[id,Column(1,"Name",typeof(string),length:5),Computed(2,"Upper",new(DatabaseTypeKind.String,false,5,SqlTypeName:"nvarchar",Collation:ignoresCase),"(upper([Name]))")],key,[new("UQ",[new("Upper",false)])]),"一意の決まりのある計算列");
        Refused(new("T",[id,Column(1,"Made",typeof(DateTime)),Computed(2,"Next",new(DatabaseTypeKind.DateTime,false,Scale:7,SqlTypeName:"datetime2"),"([dbo].[NextOf]([Made]))")],key),"計算列のこの式");
        Refused(new("T",[id,Column(1,"Free",typeof(decimal)) with{Type=new(DatabaseTypeKind.Decimal,false,RuntimeType:typeof(decimal),SqlTypeName:"decimal")}],key),"桁の決まっていない小数");
        Refused(new("T",[id,Column(1,"Name",typeof(string))],key,null,[new("FK","dbo","Words",[("Name","Word")],"NO_ACTION","NO_ACTION")]),"文字の列の外部キー");
        Refused(new("T",[id],key,null,[new("FK","dbo","Parent",[("Id","Id")],"NO_ACTION","CASCADE")]),"親のキーを書き換えたとき");
        Refused(new("T",[id],key,null,[new("FK","dbo","Parent",[("Id","Id")],"SET_DEFAULT","NO_ACTION")]),"親の行を消したとき");
        foreach(var pattern in new[]{"like N'[0-9]%'","like N'_[0-9]'","like N'[^0-9]'","like N'[a-9]'","like N'[0-9'"}){Refused(new("T",[id,Column(1,"Name",typeof(string),length:5)],key,null,null,[Check("CK","([Name] "+pattern+")")]),"LIKE の [ ] の指定は");}
        Refused(new("T",[id,Column(1,"Name",typeof(string),length:5)],key,null,null,[Check("CK","([Name] not like N'[0-9]')")]),"NOT LIKE の [ ]");
        Refused(new("T",[id],key){AdditionalIndexes=[new("IX","条件の付いた索引")]},"この索引は");
        Refused(new("T",[id],key){AdditionalIndexes=[new("IX",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Id",false)],[],options with{IgnoreDuplicateKeys=true}))]},"黙って捨てる索引");
        Refused(new("T",[id,Column(1,"Name",typeof(string)) with{Type=Column(1,"Name",typeof(string)).Type with{Collation="Turkish_CI_AS"}}],key),"同じ比べ方の照合順序");
        Refused(new("T",[id,Column(1,"Name",typeof(string),length:5)],key,null,null,[Check("CK","(upper([Name])=N'ı')")]),"点の無い i");
        Refused(new("T",[id,Column(1,"Name",typeof(string),length:4000)],key,[new("UQ",[new("Name",false)])]),"長い文字");
    }
    private static ColumnCatalog Computed(int ordinal,string name,DatabaseType type,string formula)=>new(ordinal,name,type,false){ComputedDefinition=formula,ComputedExpression=SqlServerConstraintExpression.ParseComputed(formula)};
    /// <summary>計算列は、行を入れるときも変えるときも、SQL Server と同じ値になる。範囲を超える行は断る。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task ComputedColumnsFollowTheRow(){
        DatabaseType number=new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),money=new(DatabaseTypeKind.Decimal,false,SqlTypeName:"money");
        var orders=new TableCatalog("Orders",[Column(0,"Id",typeof(int)),new(1,"Price",money,false),new(2,"Rate",money,false),new(3,"Fee",money with{IsNullable=true},false),
            Column(4,"Quantity",typeof(int)),Column(5,"Name",typeof(string),length:10),new(6,"Count",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),
            // 上の3つと番号は、AdventureWorks の計算列と同じ形。
            Computed(7,"Total",new(DatabaseTypeKind.Decimal,false,Precision:38,Scale:6,SqlTypeName:"decimal"),"(isnull(([Price]*((1.0)-[Rate]))*[Count],(0.0)))"),
            Computed(8,"Due",money,"(isnull([Price]+[Fee],(0)))"),Computed(9,"Rest",number,"(isnull([Id]-[Quantity],(0)))"),
            Computed(10,"Number",new(DatabaseTypeKind.String,false,25,SqlTypeName:"nvarchar",Collation:ignoresCase),"(isnull(N'SO'+CONVERT([nvarchar](23),[Id]),N'*** ERROR ***'))"),
            Computed(11,"Label",new(DatabaseTypeKind.String,false,20,SqlTypeName:"nvarchar",Collation:ignoresCase),"(case when [Fee] IS NULL then N'#'+upper([Name]) else concat([Name],N'-',[Fee]) end)")
            ],new("PK_Orders",[new("Id",false)]),[new("UQ_Orders_Label",[new("Label",false)])],null,[Check("CK_Due","([Due]<>(7))")]){
            AdditionalIndexes=[new("IX_Orders_Due",null,new(SqlAdditionalIndexKind.Nonclustered,false,[new("Due",true),new("Number",false)],[],options)),new("UQ_Orders_Rest",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Rest",false),new("Id",false)],[],options))]
        };
        var statements=Writer(orders).Table("dbo",orders);
        foreach(var statement in statements){output.WriteLine(statement);}
        await using var server=await OracleServer.CreateAsync(statements,[],[],[]);
        var different=new List<string>();
        const string insert="INSERT INTO \"dbo\".\"Orders\"(\"Id\",\"Price\",\"Rate\",\"Fee\",\"Quantity\",\"Name\",\"Count\") VALUES(";
        foreach(var (statement,expected) in new[]{
            (insert+"3,2.0001,0.1234,NULL,1,N'abc',3)",null),(insert+"4,0,0,1.5,1,N'abc',3)",null),(insert+"5,0,0,NULL,1,N'ABC ',3)","duplicate"),
            (insert+"5,3,0,4,1,N'x',3)","check"),(insert+"-2147483648,0,0,0,1,N'x',3)","divideByZero"),(insert+"-2147483648,0,0,0,0,N'x',3)",null),
            (insert+"6,922337203685477.5807,0,0.0001,1,N'y',3)","divideByZero"),("UPDATE \"dbo\".\"Orders\" SET \"Quantity\"=10 WHERE \"Id\"=4",null)
        }){
            var actual=await server.TryAsync(statement);
            if(actual!=expected){different.Add($"{statement}\n  SQL Server {expected??"入る"}\n  Oracle {actual??"入る"}");}
        }
        var rows=await server.ColumnAsync("SELECT \"Id\"||'|'||TO_CHAR(\"Total\",'FM990.000000')||'|'||\"Due\"||'|'||\"Rest\"||'|'||\"Number\"||'|'||\"Label\" AS text FROM \"dbo\".\"Orders\" WHERE \"Id\">0 ORDER BY \"Id\"");
        Assert.Equal((string?[])["3|5.259864|0|2|SO3|#ABC","4|0.000000|1.5|-6|SO4|abc-1.50"],rows);
        Assert.True(different.Count==0,string.Join("\n",different));
    }

    /// <summary>[ ] のある LIKE の決まりは、pubs と同じ形で、同じ行を受け入れ、同じ行を断る。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public async Task CharacterClassesInChecksAcceptTheSameRows(){
        DatabaseType Ansi(int length)=>new(DatabaseTypeKind.String,false,length,SqlTypeName:"varchar",Collation:ignoresCase);
        var codes=new TableCatalog("Codes",[Column(0,"Id",typeof(int)),new(1,"Author",Ansi(11),false,"('172-32-1176')"),new(2,"Zip",Ansi(5) with{IsNullable=true},false),
            new(3,"Employee",Ansi(9),false,"('PMA42628M')"),Column(4,"Wide",typeof(string),length:3,defaults:"(N'a1')"),Column(5,"Exact",typeof(string),length:3,defaults:"(N'b')")],new("PK_Codes",[new("Id",false)]),null,null,[
            Check("CK_Author","([Author] like '[0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9][0-9][0-9]')"),Check("CK_Zip","([Zip] like '[0-9][0-9][0-9][0-9][0-9]')"),
            Check("CK_Employee","([Employee] like '[A-Z][A-Z][A-Z][1-9][0-9][0-9][0-9][0-9][FM]' OR [Employee] like '[A-Z]-[A-Z][1-9][0-9][0-9][0-9][0-9][FM]')"),
            Check("CK_Wide","([Wide] like N'[a-c][0-9]')"),Check("CK_Exact","([Exact] like N'[a-c]')")]);
        codes=codes with{Columns=[..codes.Columns.Select(static column=>column.DefaultDefinition is{} text?column with{DefaultExpression=SqlServerConstraintExpression.Parse(text,check:false)}:column)]};
        // 1文字の全部を、2つの比べ方で確かめる。
        (string Column,string Pattern)[] patterns=[("Name","[0-9]"),("Name","[a-c]"),("Name","[A-Z]"),("Name","[FM]"),("Name","-"),("Exact","[0-9]"),("Exact","[a-c]"),("Exact","[A-Z]")];
        var letters=new TableCatalog("Letters",[Column(0,"Id",typeof(int)),Column(1,"Name",typeof(string),nullable:true,length:1),Column(2,"Exact",typeof(string),nullable:true,length:1)],new("PK_Letters",[new("Id",false)]));
        string[] conditions=[..patterns.Select(item=>{
            var text=Writer(letters).Table("dbo",letters with{CheckConstraints=[Check("CK",$"([{item.Column}] like N'[x]' OR [{item.Column}] like N'{item.Pattern}')")]})[0];
            var start=text.IndexOf("CONSTRAINT \"CK\" CHECK ",StringComparison.Ordinal)+22;
            // 後ろに、答えの決まらない値を断る制約が続くことがある。
            var end=text.IndexOf(",CHECK (",start,StringComparison.Ordinal);
            return text[start..(end<0?^1:end)];
        })];
        string[] statements=[..Writer(codes).Table("dbo",codes),..Writer(letters).Table("dbo",letters)];
        output.WriteLine(statements[0]);
        await using var server=await OracleServer.CreateAsync(statements,["INSERT INTO \"dbo\".\"Letters\" SELECT n,UNISTR('\\'||TO_CHAR(n,'FM0XXX')),UNISTR('\\'||TO_CHAR(n,'FM0XXX')) FROM (SELECT LEVEL AS n FROM dual CONNECT BY LEVEL<=65535) WHERE n NOT BETWEEN 55296 AND 57343"],[],[]);
        var different=new List<string>();
        const string insert="INSERT INTO \"dbo\".\"Codes\"";
        foreach(var (statement,expected) in new[]{
            (insert+"(\"Id\",\"Zip\") VALUES(1,'12345')",null),(insert+"(\"Id\",\"Zip\") VALUES(2,NULL)",null),(insert+"(\"Id\",\"Zip\") VALUES(3,'1234')","check"),(insert+"(\"Id\",\"Zip\") VALUES(3,'1234 ')","check"),
            (insert+"(\"Id\",\"Zip\") VALUES(3,'1234a')","check"),(insert+"(\"Id\",\"Author\") VALUES(3,'172-32-117')","check"),(insert+"(\"Id\",\"Author\") VALUES(3,'172_32-1176')","check"),
            (insert+"(\"Id\",\"Employee\") VALUES(3,'a-b12345f')",null),(insert+"(\"Id\",\"Employee\") VALUES(4,'A-B02345F')","check"),(insert+"(\"Id\",\"Employee\") VALUES(4,'AB112345F')","check"),
            (insert+"(\"Id\",\"Wide\") VALUES(4,N'C9')",null),(insert+"(\"Id\",\"Wide\") VALUES(5,N'c9 ')","check"),(insert+"(\"Id\",\"Wide\") VALUES(5,NULL)","check"),(insert+"(\"Id\",\"Exact\") VALUES(5,N'B')","check"),(insert+"(\"Id\",\"Exact\") VALUES(5,N'c')",null)
        }){
            var actual=await server.TryAsync(statement);
            if(actual!=expected){different.Add($"{statement}\n  SQL Server {expected??"入る"}\n  Oracle {actual??"入る"}");}
        }
        for(var index=0;index<patterns.Length;index++){
            var (column,pattern)=patterns[index];
            var collation=SqlCollation.Get(column=="Exact"?exact:ignoresCase);
            var expected=Enumerable.Range(1,65535).Where(static n=>n is <55296 or >57343).Where(n=>SqlLike.IsUnicodeMatch(((char)n).ToString(),pattern,collation)==true||SqlLike.IsUnicodeMatch(((char)n).ToString(),"[x]",collation)==true).ToHashSet();
            var actual=(await server.ColumnAsync("SELECT TO_CHAR(\"Id\") AS text FROM \"dbo\".\"Letters\" WHERE "+conditions[index])).Select(static text=>int.Parse(text!,global::System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
            output.WriteLine($"{column} {pattern}: 合う文字 {expected.Count}、Oracle だけ {Shown(actual.Except(expected))}、SQL Server だけ {Shown(expected.Except(actual))}");
            // 通貨の記号の2つは、並びの表の決め方が .NET と違う。残りは、Oracle の並びの表(12.1)より後に決まった文字。どちらも [ ] ではなく、比べ方の表の違い。
            int[] known=[0x20A7,0x20A8,0x1ABF,0x1AC0,0x1ACC,0x1ACD,0x1ACE,0xAB68,0xAB69,..Enumerable.Range(0xA7C0,0xA7F7-0xA7C0)];
            actual.ExceptWith(known);
            expected.ExceptWith(known);
            if(!actual.SetEquals(expected)){different.Add(column+" "+pattern+" の合う文字が違います。");}
        }
        Assert.True(different.Count==0,string.Join("\n",different));

        static string Shown(IEnumerable<int> values){
            int[] all=[..values.Order()];
            return all.Length+"件 "+string.Join(" ",all.Take(60).Select(static value=>value.ToString("X4",global::System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    [OracleFact,Trait("Category","LiveOracle")]
    public async Task WrittenTablesKeepTheSameRows(){
        TableCatalog[] tables=[parent,child,words,texts];
        string[] statements=[..tables.SelectMany(static table=>Writer().Table("dbo",table)),..tables.SelectMany(static table=>Writer().ForeignKeys("dbo",table))];
        foreach(var statement in statements){output.WriteLine(statement);}
        (string Select,string[] Expected)[] answers=[
            ("SELECT \"Id\" FROM \"dbo\".\"Parent\" WHERE \"Code\"=N'abc' AND \"Price\"=1.5 AND \"Name\"=N'無題' AND \"Made\">TIMESTAMP '2020-01-01 00:00:00'",["5"]),
            ("SELECT COUNT(*) FROM \"dbo\".\"Parent\"",["5"]),
            // 長い文字の、最後の1文字の違い。
            (Query("Long",new NativeFilter(new NativeBinaryExpression("==",new NativeColumnExpression("Name"),Repeated("a",400)){UsesSqlNullSemantics=true}),Id),["1"]),
            (Query("Long",new NativeFilter(new NativeBinaryExpression("==",new NativeColumnExpression("Exact"),Repeated("a",2000)){UsesSqlNullSemantics=true}),Id),["1"]),
            (Query("Long",new NativeGroup([new NativeColumnExpression("Name")]),new NativeSelect([new("Id",new NativeGroupedAggregate("COUNT",null,false))])),["1","1","1","1"]),
            (Query("Long",new NativeGroup([new NativeColumnExpression("Exact")]),new NativeSelect([new("Id",new NativeGroupedAggregate("COUNT",null,false))])),["1","1","2"])
        ];
        // つないで長くなった文字どうしを比べるときは、違う答えを返さずに止める。
        var joined=new NativeSqlOperator("Concat",[new NativeColumnExpression("Name"),new NativeColumnExpression("Name")]);
        string[] refused=[Query("Long",new NativeGroup([joined]),new NativeSelect([new("Id",new NativeGroupedAggregate("COUNT",null,false))])),
            Query("Long",new NativeFilter(new NativeBinaryExpression("==",joined,new NativeSqlOperator("Concat",[new NativeColumnExpression("Name"),new NativeColumnExpression("Exact")])){UsesSqlNullSemantics=true}),Id)];
        await using var server=await OracleServer.CreateAsync(statements,[],[],[..answers.Select(static item=>item.Select),..refused]);
        var different=new List<string>();
        const string insert="INSERT INTO \"dbo\".";
        // SQL Server が受け入れる行と、断る行。
        foreach(var (statement,expected) in new[]{
            (insert+"\"Parent\"(\"Code\") VALUES(N'abc')",null),
            (insert+"\"Parent\"(\"Code\",\"Price\") VALUES(N'ABC ',2)","duplicate"),
            (insert+"\"Parent\"(\"Code\",\"Kind\") VALUES(N'ábc',N'a')",null),
            (insert+"\"Parent\"(\"Code\",\"Kind\") VALUES(N'k2',N'A ')","duplicate"),
            (insert+"\"Parent\"(\"Code\",\"Kind\",\"Price\") VALUES(N'k2',N'A ',7)",null),
            (insert+"\"Parent\"(\"Code\",\"Kind\") VALUES(N'k3',N'c')","check"),
            (insert+"\"Parent\"(\"Code\",\"Kind\") VALUES(N'k3',N' ')","check"),
            (insert+"\"Parent\"(\"Code\",\"Price\") VALUES(N'k3',0)","check"),
            (insert+"\"Parent\"(\"Code\",\"Price\") VALUES(N'k3',NULL)",null),
            (insert+"\"Parent\"(\"Code\",\"Price\",\"Name\") VALUES(N'k4',4,N'X  ')","check"),
            (insert+"\"Parent\"(\"Code\",\"Price\",\"Name\") VALUES(N'k4',4,NULL)",null),
            (insert+"\"Parent\"(\"Code\",\"Price\") VALUES(NULL,5)","notNull"),
            (insert+"\"Parent\"(\"Code\",\"Price\") VALUES(N'12345678901',5)","tooLong"),
            (insert+"\"Child\" VALUES(1,5,NULL)",null),(insert+"\"Child\" VALUES(2,NULL,1)",null),(insert+"\"Child\" VALUES(3,6,NULL)","foreignKey"),(insert+"\"Child\" VALUES(1,NULL,NULL)","duplicate"),
            ("DELETE FROM \"dbo\".\"Child\" WHERE \"Id\"=1","foreignKey"),
            (insert+"\"Words\" VALUES(N'a',NULL)",null),(insert+"\"Words\" VALUES(N'A',N'x')","duplicate"),(insert+"\"Words\" VALUES(N'b',NULL)","duplicate"),(insert+"\"Words\" VALUES(N'b',N' ')",null),
            (insert+"\"Words\" VALUES(N'c',N'  ')","duplicate"),(insert+"\"Words\" VALUES(N' ',N'c')",null),(insert+"\"Words\" VALUES(N'  ',N'd')","duplicate"),
            // 比べる値が途中で切られる長さの行は、入れるときに止める。区別する比べ方の列には、上限まで入る。
            (insert+"\"Long\" VALUES(1,RPAD(N'a',400,N'a'),RPAD(N'a',2000,N'a'))",null),(insert+"\"Long\" VALUES(2,RPAD(N'a',399,N'a')||N'b',RPAD(N'a',1999,N'a')||N'b')",null),
            (insert+"\"Long\" VALUES(3,RPAD(N'a',600,N'a'),NULL)","check"),(insert+"\"Long\" VALUES(3,RPAD(N'あ',900,N'あ'),NULL)",null),(insert+"\"Long\" VALUES(4,RPAD(N'あ',899,N'あ')||N'い',NULL)",null)
        }){
            var actual=await server.TryAsync(statement);
            if(actual!=expected){different.Add($"{statement}\n  SQL Server {expected??"入る"}\n  Oracle {actual??"入る"}");}
        }
        foreach(var (select,expected) in answers){
            var actual=(await server.ColumnAsync(select)).Order(StringComparer.Ordinal).ToArray();
            if(!actual.SequenceEqual(expected)){different.Add(select+"\n  期待 "+CrossValue.Row(expected)+"\n  Oracle "+CrossValue.Row(actual));}
        }
        foreach(var select in refused){
            var actual=await server.TryAsync("DECLARE n NUMBER; BEGIN SELECT COUNT(*) INTO n FROM ("+select+"); END;");
            if(actual!="refused"){different.Add(select+"\n  期待 refused\n  Oracle "+actual);}
        }
        Assert.True(different.Count==0,$"{different.Count} 件が違います。\n"+string.Join("\n",different));
    }
    private static NativeSelect Id=>new([new("Id",new NativeColumnExpression("Id"))]);
    private static NativeSqlOperator Repeated(string text,int count)=>new("Function",[new NativeConstantExpression("REPLICATE"),new NativeConstantExpression(text),new NativeConstantExpression(count)]);
    private static string Query(string table,params NativeQueryStage[] stages)=>Writer().SelectOf(new(table,"dbo",[],new(new("dbo",table,"",[..texts.Columns.Select(static column=>new NativeColumn(column.Name,column.Type.RuntimeType!.FullName!,column.Type.IsNullable))],["Id"]),[..stages]),new("",0,0,0,0)));
}
