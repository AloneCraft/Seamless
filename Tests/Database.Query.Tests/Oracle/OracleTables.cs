using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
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
        Refused(new("T",[id,Column(1,"Sum",typeof(int)) with{ComputedDefinition="([Id]+(1))"}],key),"計算で決まる列");
        Refused(new("T",[id,Column(1,"Free",typeof(decimal)) with{Type=new(DatabaseTypeKind.Decimal,false,RuntimeType:typeof(decimal),SqlTypeName:"decimal")}],key),"桁の決まっていない小数");
        Refused(new("T",[id,Column(1,"Name",typeof(string))],key,null,[new("FK","dbo","Words",[("Name","Word")],"NO_ACTION","NO_ACTION")]),"文字の列の外部キー");
        Refused(new("T",[id],key,null,[new("FK","dbo","Parent",[("Id","Id")],"NO_ACTION","CASCADE")]),"親のキーを書き換えたとき");
        Refused(new("T",[id],key,null,[new("FK","dbo","Parent",[("Id","Id")],"SET_DEFAULT","NO_ACTION")]),"親の行を消したとき");
        Refused(new("T",[id],key){AdditionalIndexes=[new("IX","条件の付いた索引")]},"この索引は");
        Refused(new("T",[id],key){AdditionalIndexes=[new("IX",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Id",false)],[],options with{IgnoreDuplicateKeys=true}))]},"黙って捨てる索引");
        Refused(new("T",[id,Column(1,"Name",typeof(string)) with{Type=Column(1,"Name",typeof(string)).Type with{Collation="Turkish_CI_AS"}}],key),"同じ比べ方の照合順序");
        Refused(new("T",[id,Column(1,"Name",typeof(string),length:5)],key,null,null,[Check("CK","(upper([Name])=N'ı')")]),"点の無い i");
        Refused(new("T",[id,Column(1,"Name",typeof(string),length:4000)],key,[new("UQ",[new("Name",false)])]),"長い文字");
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
