using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Tests;

public sealed class NativeRoutineExistenceTests{
    [Fact]
    public void DirectExistsUsesExistenceReaderAndKeepsFilteredAndAggregateSemantics(){
        var catalog=new RoutineCatalog();
        var engine=new SqlQueryEngine(catalog);
        Assert.Equal(1,Read("SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.CheckRow(7)) THEN 1 ELSE 0 END"));
        Assert.Equal(0,Read("SELECT CASE WHEN EXISTS(SELECT * FROM dbo.CheckRow(3)) THEN 1 ELSE 0 END"));
        Assert.Equal(2,catalog.Probes);
        Assert.Equal(0,catalog.Reads);
        Assert.Equal(0,Read("SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.CheckRow(7) WHERE Id=3) THEN 1 ELSE 0 END"));
        Assert.Equal(1,Read("SELECT CASE WHEN EXISTS(SELECT COUNT(*) FROM dbo.CheckRow(3)) THEN 1 ELSE 0 END"));
        Assert.Equal(2,catalog.Probes);
        Assert.Equal(2,catalog.Reads);

        int Read(string sql)=>Convert.ToInt32(Assert.Single(Assert.Single(engine.Prepare(sql,"db").Execute().Rows)),
            global::System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void CorrelatedExistsFiltersBothScanAndEqualityIndexRows(){
        var catalog=new RoutineCatalog();
        var engine=new SqlQueryEngine(catalog);
        var scan=engine.Prepare("""
            SELECT r.Id FROM dbo.RowsToCheck AS r
            WHERE EXISTS(SELECT 1 FROM dbo.CheckRow(r.TerritoryId))
            ""","db").Execute();
        Assert.Equal(1,Assert.IsType<int>(Assert.Single(Assert.Single(scan.Rows))));
        Assert.Equal(1,catalog.Scans);
        Assert.Equal(0,catalog.IndexReads);
        Assert.Equal(2,catalog.Probes);

        var indexed=engine.Prepare("""
            SELECT r.Id
            FROM (SELECT Id,TerritoryId FROM dbo.RowsToCheck WHERE Code=N'candidate') AS r
            WHERE EXISTS(SELECT 1 FROM dbo.CheckRow(r.TerritoryId))
            ""","db").Execute();
        Assert.Equal(1,Assert.IsType<int>(Assert.Single(Assert.Single(indexed.Rows))));
        Assert.Equal(1,catalog.Scans);
        Assert.Equal(1,catalog.IndexReads);
        Assert.Equal(4,catalog.Probes);
        Assert.Equal(0,catalog.Reads);
    }

    private sealed class RoutineCatalog:ISqlCatalog{
        internal int Probes{get;private set;}
        internal int Reads{get;private set;}
        internal int Scans{get;private set;}
        internal int IndexReads{get;private set;}
        public long Generation=>1;
        public long GetGeneration(string database)=>1;
        public SqlTable? FindTable(SqlObjectName name){
            if(name.Schema!="dbo"||name.Name!="RowsToCheck"){return null;}
            const string collation="Latin1_General_BIN2";
            return new(name,[new("Id",SqlType.Int,false,name,0),new("TerritoryId",SqlType.Int,false,name,1),
                new("Code",SqlType.String with{Collation=collation},false,name,2)],_=>{
                this.Scans++;
                return Rows();
            }){
                FindEqualityIndex=ordinal=>ordinal==2?new(collation,(key,_)=>{
                    this.IndexReads++;
                    return key=="candidate"?Rows():[];
                }):null
            };

            static object?[][] Rows()=>[[1,7,"candidate"],[2,3,"candidate"]];
        }
        SqlNativeTableRoutine? ISqlCatalog.FindTableRoutine(SqlObjectName name){
            if(name.Schema!="dbo"||name.Name!="CheckRow"){return null;}
            return new([new("@input",SqlType.Int,false)],[new("Id",SqlType.Int,false)],(arguments,_)=>{
                this.Reads++;
                return arguments[0] is 7?[[7]]:[];
            }){
                HasRows=(arguments,_)=>{
                    this.Probes++;
                    return arguments[0] is 7;
                }
            };
        }
    }
}
