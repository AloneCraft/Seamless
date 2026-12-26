using Seamless.Database.Query;
using Seamless.Database.SqlServer.Functions;
namespace Database.Query.Tests;
public sealed partial class SqlQueryEngine{
    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS","ALFKI","alfki ",true)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS","CAFE","café",false)]
    [InlineData("Latin1_General_CI_AI","CAFE","café ",true)]
    [InlineData("Latin1_General_CI_AI","\"","“",false)]
    [InlineData("Japanese_XJIS_140_CI_AI","'a","’a",false)]
    [InlineData("Latin1_General_BIN2","ALFKI","alfki",false)]
    [InlineData("Latin1_General_BIN2","ALFKI","ALFKI ",true)]
    [InlineData("Latin1_General_BIN2",""," ",true)]
    [InlineData("Latin1_General_BIN2","ALFKI","ALFKI\u0000",false)]
    public void EqualitySortKeyMatchesSqlStringComparison(string name,string left,string right,bool expected){
        var collation=SqlCollation.Get(name);
        Assert.Equal(expected,collation.Compare(left.TrimEnd(' '),right.TrimEnd(' '))==0);
        Assert.Equal(expected,collation.GetEqualitySortKey(left).AsSpan().SequenceEqual(collation.GetEqualitySortKey(right)));
    }
    [Theory,InlineData("SQL_Latin1_General_CP1_CI_AS"),InlineData("Latin1_General_100_CS_AS_KS_WS_SC_UTF8"),InlineData("Japanese_Bushu_Kakusu_140_CI_AI_VSS"),InlineData("Japanese_XJIS_100_BIN2"),InlineData("Latin1_General_100_CI_AS_NOPAD"),InlineData("Ordinal")]
    public void CollationNameDoesNotDependOnHowItWasAskedFor(string name){
        // 使い回すので、先に違うつづりで呼んでも、名前は変わらない。
        Assert.Equal(name,SqlCollation.Get(name.ToUpperInvariant()).Name);
        Assert.Equal(name,SqlCollation.Get(name.ToLowerInvariant()).Name);
        Assert.Equal(name,SqlCollation.Get(name).Name);
    }
    [Fact]public void SingleColumnStringEqualitySelectsTheIndexOnlyWhenCollationsMatch(){
        var catalog=new EqualityIndexCatalog();
        var engine=new Seamless.Database.Query.SqlQueryEngine(catalog);
        var parameters=new[]{new SqlParameter("@id",SqlType.String)};
        var values=new Dictionary<string,object?>{{"@id","ALFKI"}};
        Assert.Equal("alfki",Assert.Single(engine.Prepare("SELECT CustomerID FROM dbo.Orders WHERE @id=CustomerID","a",parameters).Execute(values).Rows)[0]);
        Assert.Equal(1,catalog.Seeks);
        Assert.Equal(0,catalog.Scans);
        values["@id"]=null;
        Assert.Empty(engine.Prepare("SELECT CustomerID FROM dbo.Orders WHERE CustomerID=@id","a",parameters).Execute(values).Rows);
        Assert.Equal(1,catalog.Seeks);
        Assert.Equal(0,catalog.Scans);
        Assert.Single(engine.Prepare("SELECT CustomerID FROM dbo.Orders WHERE CustomerID >= N'ALFKI'","a").Execute().Rows);
        Assert.Equal(1,catalog.Seeks);
        Assert.Equal(1,catalog.Scans);
        var mismatched=new EqualityIndexCatalog("Latin1_General_BIN2");
        Assert.Single(new Seamless.Database.Query.SqlQueryEngine(mismatched).Prepare("SELECT CustomerID FROM dbo.Orders WHERE CustomerID=N'ALFKI'","a").Execute().Rows);
        Assert.Equal(0,mismatched.Seeks);
        Assert.Equal(1,mismatched.Scans);
    }

    private sealed class EqualityIndexCatalog(string indexCollation="SQL_Latin1_General_CP1_CI_AS"):ISqlCatalog{
        private const string Collation="SQL_Latin1_General_CP1_CI_AS";
        internal int Seeks{get;private set;}
        internal int Scans{get;private set;}
        public long Generation=>1;
        public string GetDatabaseCollation(string database)=>Collation;
        public SqlTable FindTable(SqlObjectName name)=>new(name,[new("CustomerID",SqlType.String,true,name)],Scan){
            FindEqualityIndex=ordinal=>ordinal==0?new(indexCollation,Seek):null
        };
        private IEnumerable<object?[]> Scan(CancellationToken token){
            this.Scans++;
            yield return ["alfki"];
        }
        private IEnumerable<object?[]> Seek(string value,CancellationToken token){
            this.Seeks++;
            Assert.Equal("ALFKI",value);
            yield return ["alfki"];
        }
    }
    [Fact]public void BoundColumnValuesPreserveCollationPrecedenceWithoutChangingVariableParameters(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog("Japanese_CI_AS"));var type=new SqlType("varchar",typeof(string),8,Collation:"Latin1_General_100_CI_AS");var values=new Dictionary<string,object?>{{"@text","a "}};const string sql="SELECT CASE WHEN @text='A' THEN 1 ELSE 0 END";
        foreach(var basic in new[]{false,true}){
            SqlQueryPlan Prepare(bool column){var parameter=new SqlParameter("@text",type){IsColumnValue=column};if(basic){return engine.PrepareBasic(sql,"Original DB",SqlDialect.SqlServer,[parameter]);}return engine.Prepare(sql,"Original DB",[parameter]);}
            Assert.Equal(new object?[]{1},Assert.Single(Prepare(true).Execute(values).Rows));Assert.Equal(468,Assert.Throws<SqlQueryException>(()=>Prepare(false)).Number);Assert.Equal(new object?[]{1},Assert.Single(Prepare(true).Execute(values).Rows));
        }
    }
    [Theory]
    [InlineData(2,"1,2,2,NULL",1,0)]
    [InlineData(3,"1,2,2,NULL",-1,-1)]
    [InlineData(null,"1,2,2",-1,-1)]
    [InlineData(3,"1,2,2",0,1)]
    [InlineData(2,"'2',NULL",1,0)]
    public void IntegerInAndNotInPreserveThreeValuedResults(int? value,string items,int positive,int negative){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        var sql=$"SELECT CASE WHEN @v IN ({items}) THEN 1 WHEN @v NOT IN ({items}) THEN 0 ELSE -1 END,CASE WHEN @v NOT IN ({items}) THEN 1 WHEN @v IN ({items}) THEN 0 ELSE -1 END";
        var plan=engine.Prepare(sql,"Original DB",[new("@v",SqlType.Int)]);
        Assert.Equal(new object?[]{positive,negative},Assert.Single(plan.Execute(new Dictionary<string,object?>{{"@v",value}}).Rows));
    }
    [Fact]public void IntegerInConvertsRightExpressionsOnlyAsNeededInTheQueryBinder(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        var plan=engine.Prepare("SELECT Id FROM dbo.Strings WHERE Id IN (@first,'bad')","Original DB",[new("@first",SqlType.Int)]);
        var values=new Dictionary<string,object?>{{"@first",2}};
        Assert.Equal(new object?[]{2},Assert.Single(plan.Execute(values).Rows));
        values["@first"]=1;
        Assert.Equal(245,Assert.Throws<SqlQueryException>(()=>plan.Execute(values).Rows.ToArray()).Number);
    }
    [Fact]public void ComparisonTypeAndCollation(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        foreach(var condition in new[]{"'a'=Ci","@text=Ci","N'あ'=Japanese","'a' IN(Ci)","'a' IN(SELECT Ci FROM dbo.Strings)","'a' BETWEEN Ci AND Ci","'2'=Id","CAST(Ci AS nvarchar(10))='a'","CASE 'a' WHEN Ci THEN 1 ELSE 0 END=1","NULLIF('a',Ci) IS NULL"}){
            var plan=engine.Prepare("SELECT Id FROM dbo.Strings WHERE "+condition,"Original DB",[new("@text",SqlType.String)]);
            Assert.Equal(new object?[]{2},Assert.Single(plan.Execute(new Dictionary<string,object?>{{"@text","a"}}).Rows));
        }
        Assert.Equal(245,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT Id FROM dbo.Strings WHERE 'bad'=Id","Original DB").Execute().Rows.Single()).Number);
        Assert.Empty(engine.Prepare("SELECT Id FROM dbo.Strings WHERE 'a'=Binary","Original DB").Execute().Rows);
        Assert.Empty(engine.Prepare("SELECT Id FROM dbo.Strings WHERE 'a'='A'","Original DB").Execute().Rows);
        Assert.Equal(40515,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT 'a' COLLATE Unknown_CI_AS","Original DB")).Number);
        Assert.Equal(40515,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT CAST('a' AS varchar(10)) COLLATE Unknown_CI_AS","Original DB")).Number);
        var conditional=engine.Prepare("SELECT CASE WHEN Id=2 THEN Ci ELSE 'fallback' END,CAST(Ci AS nvarchar(10)),CAST(Id AS varchar(10)) FROM dbo.Strings","Original DB");
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS",conditional.Columns[0].Type.Collation);
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS",conditional.Columns[1].Type.Collation);
        Assert.Equal("Latin1_General_100_BIN2",conditional.Columns[2].Type.Collation);
        Assert.Equal(new object?[]{"A","A","2"},Assert.Single(conditional.Execute().Rows));
        Assert.Equal(468,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT Id FROM dbo.Strings WHERE Ci=Binary","Original DB")).Number);
        Assert.Equal(40515,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT Id FROM dbo.Strings WHERE Unknown='a'","Original DB").Execute().Rows.Single()).Number);
    }
    [Fact]public void DecimalLiteralPrecision(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        var literal=engine.Prepare("SELECT CAST(1 AS decimal(12,2))/3","Original DB");Assert.Equal((byte)16,literal.Columns[0].Type.Precision);Assert.Equal((byte)6,literal.Columns[0].Type.Scale);Assert.Equal(new object?[]{0.333333m},Assert.Single(literal.Execute().Rows));
        var cast=engine.Prepare("SELECT CAST(1 AS decimal(12,2))/CAST(3 AS int)","Original DB");Assert.Equal((byte)23,cast.Columns[0].Type.Precision);Assert.Equal((byte)13,cast.Columns[0].Type.Scale);Assert.Equal(new object?[]{0.3333333333333m},Assert.Single(cast.Execute().Rows));
        var column=engine.Prepare("SELECT CAST(1 AS decimal(12,2))/Id FROM dbo.Strings","Original DB");Assert.Equal((byte)23,column.Columns[0].Type.Precision);Assert.Equal((byte)13,column.Columns[0].Type.Scale);Assert.Equal(new object?[]{0.5m},Assert.Single(column.Execute().Rows));
        Assert.Equal(new object?[]{0},Assert.Single(engine.Prepare("SELECT 1/3","Original DB").Execute().Rows));
    }
    [Fact]public void UnionCommonTypesAndCollation(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        var literal=engine.Prepare("SELECT 1 AS Value UNION ALL SELECT 2.5","Original DB");Assert.Equal("decimal",literal.Columns[0].Type.Name);Assert.Equal((byte)2,literal.Columns[0].Type.Precision);Assert.Equal((byte)1,literal.Columns[0].Type.Scale);Assert.Equal(new[]{1m,2.5m},literal.Execute().Rows.Select(row=>Assert.IsType<decimal>(row[0])));
        var literalCases=engine.Prepare("SELECT CASE WHEN 1=1 THEN 1 ELSE 2.5 END,COALESCE(1,2.5),CASE WHEN 1=1 THEN CAST(1 AS int) ELSE 2.5 END","Original DB");Assert.Equal(new byte?[]{2,2,11},literalCases.Columns.Select(column=>column.Type.Precision));Assert.Equal(new byte?[]{1,1,1},literalCases.Columns.Select(column=>column.Type.Scale));Assert.Equal(new object?[]{1m,1m,1m},Assert.Single(literalCases.Execute().Rows));
        var column=engine.Prepare("SELECT Id AS Value FROM dbo.Strings UNION ALL SELECT 2.5","Original DB");Assert.Equal((byte)11,column.Columns[0].Type.Precision);Assert.Equal(new[]{2m,2.5m},column.Execute().Rows.Select(row=>Assert.IsType<decimal>(row[0])));
        var derived=engine.Prepare("SELECT Value FROM (SELECT 1 AS Value) d UNION ALL SELECT 2.5","Original DB");Assert.Equal((byte)2,derived.Columns[0].Type.Precision);
        var computed=engine.Prepare("SELECT ABS(1) AS Value UNION ALL SELECT 2.5","Original DB");Assert.Equal((byte)11,computed.Columns[0].Type.Precision);
        var numeric=engine.Prepare("SELECT CAST(1 AS decimal(12,0)) AS Value UNION ALL SELECT 2.5","Original DB");
        Assert.Equal("decimal",numeric.Columns[0].Type.Name);Assert.Equal((byte)13,numeric.Columns[0].Type.Precision);Assert.Equal((byte)1,numeric.Columns[0].Type.Scale);
        Assert.Equal(new[]{1m,2.5m},numeric.Execute().Rows.Select(row=>Assert.IsType<decimal>(row[0])));
        var text=engine.Prepare("SELECT CAST('a' AS varchar(1)) AS Value UNION ALL SELECT CAST('long' AS varchar(10))","Original DB");
        Assert.Equal(10,text.Columns[0].Type.Length);Assert.Equal(new[]{"a","long"},text.Execute().Rows.Select(row=>(string)row[0]!));
        var distinct=engine.Prepare("SELECT Ci AS Value FROM dbo.Strings UNION SELECT 'a'","Original DB");
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS",distinct.Columns[0].Type.Collation);Assert.Single(distinct.Execute().Rows);
        var nullable=engine.Prepare("SELECT Id AS Value FROM dbo.Strings UNION ALL SELECT CAST(NULL AS int)","Original DB");Assert.True(nullable.Columns[0].IsNullable);
    }
    [Fact]public void PivotAggregateTypesAndCollation(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        var pivot=engine.Prepare("SELECT [a] FROM (SELECT Ci,Amount FROM dbo.Strings) d PIVOT(SUM(Amount) FOR Ci IN([a])) p","Original DB");
        Assert.Equal((byte)38,pivot.Columns[0].Type.Precision);Assert.Equal((byte)2,pivot.Columns[0].Type.Scale);Assert.Equal(new object?[]{1.25m},Assert.Single(pivot.Execute().Rows));
        var count=engine.Prepare("SELECT [a] FROM (SELECT Ci,Amount FROM dbo.Strings) d PIVOT(COUNT(Amount) FOR Ci IN([a])) p","Original DB");Assert.Equal("int",count.Columns[0].Type.Name);Assert.Equal(new object?[]{1},Assert.Single(count.Execute().Rows));
        var grouped=engine.Prepare("SELECT GroupName,[1] FROM dbo.PivotRows PIVOT(SUM(Amount) FOR Id IN([1])) p","Original DB");Assert.Equal(new object?[]{"A",3},Assert.Single(grouped.Execute().Rows));
        var empty=engine.Prepare("SELECT [a] FROM (SELECT Ci,Amount FROM dbo.Strings WHERE Id<0) d PIVOT(COUNT(Amount) FOR Ci IN([a])) p","Original DB");Assert.Empty(empty.Execute().Rows);
        var budget=new Seamless.Execution.ResourceBudget(16384,0);var bounded=new Seamless.Database.Query.SqlQueryEngine(new LargeCatalog()).Prepare("SELECT [0],[1] FROM (SELECT Id,Id%2 AS Parity FROM dbo.Data) d PIVOT(COUNT(Id) FOR Parity IN([0],[1])) p","Original DB");Assert.Equal(new object?[]{1000,1000},Assert.Single(bounded.Execute(options:new(){ParentBudget=budget,MemoryLimitBytes=16384,TemporaryStorageLimitBytes=0}).Rows));Assert.Equal(0,budget.PeakTemporaryStorageBytes);Assert.Equal(0,budget.MemoryBytes);
    }
    [Fact]public void UnionCommonTypeBoundaries(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        var query=engine.Prepare("SELECT CAST(0.00000000000000000001 AS decimal(38,30)) AS Value UNION ALL SELECT CAST(10000000000000000000 AS decimal(38,10))","Original DB");Assert.Equal((byte)38,query.Columns[0].Type.Precision);Assert.Equal((byte)10,query.Columns[0].Type.Scale);Assert.Equal(new[]{0m,10000000000000000000m},query.Execute().Rows.Select(row=>Assert.IsType<decimal>(row[0])));
        var nulls=engine.Prepare("SELECT NULL AS Value UNION ALL SELECT 'long'","Original DB");Assert.Equal("varchar",nulls.Columns[0].Type.Name);Assert.Equal(4,nulls.Columns[0].Type.Length);Assert.Equal(new object?[]{null,"long"},nulls.Execute().Rows.Select(row=>row[0]));
        Assert.Equal(new object?[]{2},Assert.Single(engine.Prepare("SELECT Id FROM dbo.Strings WHERE 'a' IN(Ci,NULL)","Original DB").Execute().Rows));
        var binary=engine.Prepare("SELECT CAST(0x01 AS varbinary(1)) AS Value UNION ALL SELECT CAST(0x0203 AS varbinary(2))","Original DB");Assert.Equal(2,binary.Columns[0].Type.Length);var rows=binary.Execute().Rows.ToArray();Assert.Equal(new byte[]{1},rows[0][0]);Assert.Equal(new byte[]{2,3},rows[1][0]);
    }
    [Fact]public void CharacterCasts(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog());
        foreach(var type in new[]{"char(8001)","nchar(4001)","binary(2147483647)","char(MAX)","varchar(0)","decimal(39,1)","decimal(5,6)"}){Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT CAST('x' AS "+type+")","Original DB"));}
        Assert.Equal(new object?[]{"1","0","1","0"},Assert.Single(engine.Prepare("SELECT CAST(CAST(1 AS bit) AS varchar(5)),CAST(CAST(0 AS bit) AS varchar(5)),CAST(CAST(1 AS bit) AS nvarchar(5)),CAST(CAST(0 AS bit) AS nvarchar(5))","Original DB").Execute().Rows));
        Assert.Equal(8000,Assert.IsType<string>(Assert.Single(engine.Prepare("SELECT CAST('x' AS char(8000))","Original DB").Execute().Rows)[0]).Length);
        Assert.Equal(new object?[]{"x   ","x   ","long","é"},Assert.Single(engine.Prepare("SELECT CAST('x' AS char(4)),CAST(N'x' AS nchar(4)),CAST('longer' AS varchar(4)),CAST(N'é' AS varchar(1))","Original DB").Execute().Rows));
        Assert.Equal(new object?[]{"x","x",1,2},Assert.Single(engine.Prepare("SELECT LEFT(CAST('x' AS char(4)),1),RTRIM(CAST('x' AS char(4))),DATALENGTH(CAST('x' AS varchar(4))),DATALENGTH(CAST(N'x' AS nvarchar(4)))","Original DB").Execute().Rows));
        var xml=new Seamless.Database.Query.SqlQueryEngine(new XmlCatalog());Assert.Equal(40515,Assert.Throws<SqlQueryException>(()=>xml.Prepare("SELECT DATALENGTH(Document) FROM dbo.XmlData","Original DB").Execute().Rows.Single()).Number);
        var captured=new Seamless.Database.Query.SqlQueryEngine(new CapturedCatalog());Assert.Equal(new object?[]{"00000007"},Assert.Single(captured.Prepare("SELECT dbo.ufnLeadingZeros(7)","AdventureWorks2016").Execute().Rows));
        Assert.Equal(new object?[]{"*","*  ","*","*","-99"},Assert.Single(engine.Prepare("""
            SELECT CONVERT(varchar(3),1234),CAST(1234 AS char(3)),CAST(CAST(-32768 AS smallint) AS varchar(3)),
                CAST(CAST(255 AS tinyint) AS varchar(2)),CAST(-99 AS varchar(3))
            ""","Original DB").Execute().Rows));
        foreach(var expression in new[]{"CAST(1234 AS nvarchar(3))","CAST(CAST(1234 AS bigint) AS varchar(3))"}){
            Assert.Equal(8115,Assert.Throws<SqlQueryException>(()=>engine.Prepare("SELECT "+expression,"Original DB").Execute().Rows.Single()).Number);
        }
        Assert.Equal(new object?[]{"99999999","0000000*","0000000*",null},Assert.Single(captured.Prepare("""
            SELECT dbo.ufnLeadingZeros(99999999),dbo.ufnLeadingZeros(100000000),dbo.ufnLeadingZeros(-2147483648),dbo.ufnLeadingZeros(NULL)
            ""","AdventureWorks2016").Execute().Rows));
        var binary=Assert.Single(engine.Prepare("SELECT CAST(0x01 AS binary(2)),CAST(0x010203 AS varbinary(2))","Original DB").Execute().Rows);Assert.Equal(new byte[]{1,0},binary[0]);Assert.Equal(new byte[]{1,2},binary[1]);
        var japanese=new Seamless.Database.Query.SqlQueryEngine(new SemanticCatalog("Japanese_CI_AS"));
        var parameter=japanese.Prepare("SELECT @text","Original DB",[new("@text",new("varchar",typeof(string),3))]);
        Assert.Equal(8152,Assert.Throws<SqlQueryException>(()=>parameter.Execute(new Dictionary<string,object?>{{"@text","あい"}})).Number);
        Assert.Equal(new object?[]{"あ","あ ","あ"},Assert.Single(japanese.Prepare("SELECT CAST(N'あい' AS varchar(3)),CAST(N'あ' AS char(3)),CAST(N'あ' AS nvarchar(1))","Original DB").Execute().Rows));
    }
    [Fact]
    public void CommaJoinUsesWhereKeysWithoutDiscardingResidualPredicates(){
        var catalog=new JoinScanCatalog();
        var engine=new Seamless.Database.Query.SqlQueryEngine(catalog);
        var plan=engine.Prepare("""
            SELECT a.Id,COUNT(*) AS Matches
            FROM dbo.Data AS a,dbo.Data AS b,dbo.Data AS c
            WHERE a.Id=b.Id AND b.Id=c.Id AND (a.Value=1 OR a.Value=2) AND c.Value<>0
            GROUP BY a.Id
            ORDER BY a.Id
            ""","Original DB");
        var rows=plan.Execute().Rows.ToArray();
        Assert.Equal(new object?[]{1,12},rows[0]);
        Assert.Equal(new object?[]{2,1},rows[1]);
        Assert.Equal(2,rows.Length);
        Assert.Equal(33,catalog.RowsRead);
    }
    private sealed class JoinScanCatalog:ISqlCatalog{
        public long Generation=>1;
        public int RowsRead{get;private set;}
        public SqlTable FindTable(SqlObjectName name)=>new(name,[new("Id",SqlType.Int,true,name),new("Value",SqlType.Int,false,name)],_=>this.ReadRows());
        private IEnumerable<object?[]>ReadRows(){
            object?[][] rows=[[1,1],[1,2],[1,0],[2,2],[null,1],[3,0],[4,0],[5,0],[6,0],[7,0],[8,0]];
            foreach(var row in rows){
                Assert.True(++this.RowsRead<=33,"The join scanned a table more than once.");
                yield return row;
            }
        }
    }
    private sealed class SemanticCatalog(string collation="Latin1_General_100_BIN2"):ISqlCatalog{
        public long Generation=>1;
        public string?GetDatabaseCollation(string database)=>collation;
        public SqlTable?FindTable(SqlObjectName name){
            if(name.Name=="PivotRows"){return new(name,[new("GroupName",new("varchar",typeof(string),10,null,null,"SQL_Latin1_General_CP1_CI_AS"),false,name),new("Id",SqlType.Int,false,name),new("Amount",SqlType.Int,false,name)],_=>new object?[][]{["A",1,1],["a",1,2]});}
            return new(name,[new("Id",SqlType.Int,false,name),new("Ci",new("varchar",typeof(string),10,null,null,"SQL_Latin1_General_CP1_CI_AS"),false,name),new("Japanese",new("nvarchar",typeof(string),10,null,null,"Japanese_CI_AS"),false,name),new("Binary",new("varchar",typeof(string),10,null,null,"Latin1_General_100_BIN2"),false,name),new("Amount",new("decimal",typeof(decimal),null,12,2),false,name),new("Unknown",new("varchar",typeof(string),10,null,null,"Unknown_BIN2"),false,name)],_=>new object?[][]{[2,"A","ア","A",1.25m,"A"]});
        }
    }
}
