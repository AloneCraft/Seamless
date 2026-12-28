using System.Data.Common;
using System.Globalization;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Database.Verification.Tests.MySql;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.MySql;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// 本物の SQL Server の DB を行ごと取り込み、別の製品の新しい DB へ書き出して、表の全行とビューの結果を元と比べる。
/// 対象は SEAMLESS_EXPORT_DATABASES(カンマ区切り、既定は Northwind と pubs)。元の DB は読むだけ。書き出した DB は最後に消す。
/// </summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class ExternalProductRoundTrip(ITestOutputHelper output){
    private sealed class PostgreSqlProductFactAttribute:FactAttribute{
        public PostgreSqlProductFactAttribute()=>this.Skip=new SqlServerFactAttribute().Skip??new PostgreSqlFactAttribute().Skip;
    }
    private sealed class MySqlProductFactAttribute:FactAttribute{
        public MySqlProductFactAttribute()=>this.Skip=new SqlServerFactAttribute().Skip??new MySqlFactAttribute().Skip;
    }
    /// <summary>書き出し先の製品ごとに違う所。</summary>
    /// <param name="Open">書き出した(これから書き出す)DB を読む口。閉じるときに DB を消す。</param>
    /// <param name="Select">元のスキーマ・表・列の名前から、書き出し先で全行を読む文を作る。</param>
    private sealed record Product(string Name,DatabaseExporter Exporter,string Administrator,Func<string,Task<Target>> Open,Func<string,string,string[],string> Select);
    private sealed class Target(DbConnection connection,Func<ValueTask> drop):IAsyncDisposable{
        internal DbConnection Connection=>connection;
        public async ValueTask DisposeAsync(){
            await connection.DisposeAsync();
            await drop();
        }
    }
    private static Product PostgreSql()=>new("PostgreSQL",new PostgreSqlExporter(),PostgreSqlServer.Administrator,
        static name=>{
            var server=PostgreSqlServer.Open(name);
            return Task.FromResult(new Target(server.Connect(),server.DisposeAsync));
        },
        static (schema,name,columns)=>"SELECT "+string.Join(",",columns.Select(Double))+" FROM "+Double(schema)+"."+Double(name));
    private static string Double(string name)=>"\""+name.Replace("\"","\"\"")+"\"";
    // MySQL には DB の下のスキーマが無い。dbo の表は同じ名前、ほかのスキーマの表は スキーマ__名前 になる。
    private static Product MySql()=>new("MySQL",new MySqlDatabaseExporter(static async (_,token)=>{
            var connection=MySqlServer.Administer();
            await connection.OpenAsync(token);
            return connection;
        }),Environment.GetEnvironmentVariable(MySqlFactAttribute.Variable)!,
        static name=>{
            var connection=MySqlServer.Administer();
            // DB は書き出しが作るので、接続は書き出しの後に開く。失敗した書き出しの DB は、書き出しが消している。
            return Task.FromResult(new Target(connection,async ()=>{
                await using var other=MySqlServer.Administer();
                await other.OpenAsync();
                await using var command=other.CreateCommand();
                command.CommandText="DROP DATABASE IF EXISTS "+Back(name);
                command.CommandTimeout=0;
                await command.ExecuteNonQueryAsync();
            }));
        },
        static (schema,name,columns)=>"SELECT "+string.Join(",",columns.Select(Back))+" FROM "+Back(schema=="dbo"?name:schema+"__"+name));
    private static string Back(string name)=>"`"+name.Replace("`","``")+"`";

    // SDB010 は利用者のコードが DB を外部の処理へ渡すのを止める規則。書き出しの部品は DB を受け取る製品の口なので、ここだけ止める。
#pragma warning disable SDB010
    private static DatabaseExportPlan Prepare(Product product,SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures)=>
        product.Exporter.Prepare(catalog,options,database,failures,default);
    private static Task<IReadOnlyDictionary<string,long>> ExportAsync(Product product,DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options)=>
        product.Exporter.ExportAsync(database,catalog,options,null,null,default);
#pragma warning restore SDB010

    [PostgreSqlProductFact,Trait("Category","LiveSqlServer")]
    public Task RowsAndViewsAreTheSameInPostgreSql()=>this.Compare(PostgreSql());
    [MySqlProductFact,Trait("Category","LiveSqlServer")]
    public Task RowsAndViewsAreTheSameInMySql()=>this.Compare(MySql());

    /// <summary>行ごとの守りの付いた DB も書き出せる。守りは、どの製品へも持っていかない。</summary>
    [MySqlProductFact,Trait("Category","LiveSqlServer")]
    public async Task DatabasesWithRowSecurityAreExportedToMySql(){
        var name="seamless_row_security_"+Guid.NewGuid().ToString("N");
        var master=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false}.ConnectionString;
        await Execute(master,"CREATE DATABASE "+name);
        try{
            var origin=new SqlConnectionStringBuilder(master){InitialCatalog=name}.ConnectionString;
            await Execute(origin,"CREATE TABLE dbo.Items(Id int PRIMARY KEY,Owner int NOT NULL); INSERT dbo.Items VALUES(1,1),(2,2)");
            await Execute(origin,"CREATE FUNCTION dbo.Seen(@Owner int) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @Owner>0");
            await Execute(origin,"CREATE SECURITY POLICY dbo.OnItems ADD FILTER PREDICATE dbo.Seen(Owner) ON dbo.Items WITH (STATE=ON)");
            var different=new List<string>();
            await this.Verify(MySql(),name,different);
            Assert.True(different.Count==0,string.Join("\n",different));
        }finally{await Execute(master,"ALTER DATABASE "+name+" SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE "+name);}

        static async Task Execute(string connectionString,string sql){
            await using var connection=new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task Compare(Product product){
        var different=new List<string>();
        foreach(var name in (Environment.GetEnvironmentVariable("SEAMLESS_EXPORT_DATABASES")??"Northwind,pubs").Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)){
            // 1つの DB で止まっても、残りの DB を比べる。
            try{await this.Verify(product,name,different);}
            catch(Exception error){
                different.Add($"{name}: 途中で止まった {error}");
                this.Say(different[^1]);
            }
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }

    private void Say(string text){
        output.WriteLine(text);
        // 大きな DB は時間がかかるので、途中の様子も見えるようにする。
        Console.WriteLine(DateTime.Now.ToString("HH:mm:ss ",CultureInfo.InvariantCulture)+text);
    }
    private async Task Verify(Product product,string name,List<string> different){
        var origin=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog=name,ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        }.ConnectionString;
        var catalog=await new SqlServerCatalogReader(origin).ReadForTransferAsync();
        // 管理画面の取り込みと同じ作り方。
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true});
        var context=new AssemblyLoadContext(nameof(ExternalProductRoundTrip),isCollectible:true);
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath(),"product-"+Guid.NewGuid().ToString("N"));
        try{
            var type=TranslatedViewImport.Compile(context,generated).GetType(generated.TypeFullName,true)!;
            var storage=(await SqlServerImportSizer.MeasureTablesAsync(origin,generated.Tables)).ToDictionary(static pair=>pair.Key,
                static pair=>new DatabaseTableStorageOptions{IndexSize=pair.Value.IndexSize,PageSize=pair.Value.PageSize,SegmentSize=pair.Value.SegmentSize,MemorySize=pair.Value.MemorySize},StringComparer.Ordinal);
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[GeneratedDatabaseLoader.Options(directory,generated.Tables,storage)])!;
            using(var rows=new SqlServerImportSource(origin,generated.Tables,consistentRead:true)){_=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);}
            this.Say($"{name}: 取り込んだ");
            var published=SeamlessCatalogReader.Read(database);
            var (options,refused)=Accept(product,published,database);
            foreach(var failure in refused){this.Say($"{name}: 断った {failure.Object} — {failure.Reason}");}
            await using var target=await product.Open(options.DatabaseName);
            IReadOnlyDictionary<string,long> written;
            while(true){
                try{
                    written=await ExportAsync(product,database,published,options);
                    break;
                }catch(InvalidDataException error){
                    // 下見で断らずに途中で止まるのは誤り。記録し、その物を外して、残りを最後まで比べる。
                    var stopped=error.Message.Split(" — ")[0];
                    var isTable=published.Tables.Any(table=>table.Schema+"."+table.Name==stopped);
                    if(!isTable&&!published.Views.Any(view=>view.Schema+"."+view.Name==stopped)||options.ExcludedTables.Contains(stopped)||options.ExcludedViews.Contains(stopped)){throw;}
                    different.Add($"{name}.{stopped}: 書き出しの途中で止まった {error.Message}");
                    this.Say(different[^1]);
                    options=isTable?options with{ExcludedTables=[..options.ExcludedTables,stopped]}:options with{ExcludedViews=[..options.ExcludedViews,stopped]};
                    (options,var more)=Accept(product,published,database,options);
                    refused.AddRange(more);
                }
            }
            this.Say($"{name}: 書き出した {written.Count} 表 {written.Values.Sum()} 行");
            await using var before=new SqlConnection(origin);
            var after=target.Connection;
            await before.OpenAsync();
            await after.OpenAsync();
            if(product.Name=="MySQL"){await after.ChangeDatabaseAsync(options.DatabaseName);}
            var same=0;
            foreach(var schema in catalog.Schemas){
                foreach(var (item,columns) in schema.Tables.Select(static table=>(table.Name,table.Columns)).Concat(schema.Views.Select(static view=>(view.Name,view.Columns)))){
                    var full=schema.Name+"."+item;
                    if(options.ExcludedTables.Contains(full)||options.ExcludedViews.Contains(full)){continue;}
                    var problem=await Difference(product,before,after,schema.Name,item,[..columns.OrderBy(static column=>column.Ordinal).Select(static column=>column.Name)]);
                    if(problem is null){same++;}
                    else{
                        different.Add($"{name}.{full}: {problem}");
                        this.Say(different[^1]);
                    }
                }
            }
            this.Say($"{name}: 同じ {same}、断った {refused.Count}");
        }finally{
            context.Unload();
            if(Directory.Exists(directory)){Directory.Delete(directory,true);}
        }
    }
    /// <summary>断られた物を外しながら、書き出せる物だけの指定を作る。</summary>
    private static (DatabaseExportOptions Options,List<ExportFailure> Refused) Accept(Product product,SeamlessCatalog catalog,DatabaseContainer database,DatabaseExportOptions? start=null){
        var refused=new List<ExportFailure>();
        var options=start??new DatabaseExportOptions(product.Administrator,"seamless_export_"+Guid.NewGuid().ToString("N"));
        while(true){
            var failures=new List<ExportFailure>();
            _=Prepare(product,catalog,options,database,failures);
            if(failures.Count==0){return (options,refused);}
            var names=failures.Select(static failure=>failure.Object??"").ToHashSet();
            // 名前の無い失敗や、外しても残る失敗は、外せない。
            Assert.True(!names.Contains("")&&!names.Overlaps(options.ExcludedTables)&&!names.Overlaps(options.ExcludedViews),string.Join("\n",failures.Select(static failure=>failure.Object+" — "+failure.Reason)));
            refused.AddRange(failures);
            var tables=catalog.Tables.Select(static table=>table.Schema+"."+table.Name).ToHashSet();
            options=options with{ExcludedTables=[..options.ExcludedTables,..names.Where(tables.Contains)],ExcludedViews=[..options.ExcludedViews,..names.Where(name=>!tables.Contains(name))]};
        }
    }

    // ---- 行の比べ方 ----
    /// <summary>順番に依らずに全行を比べる。違うときは、件数か、違う列の名前を返す。</summary>
    private static async Task<string?> Difference(Product product,SqlConnection before,DbConnection after,string schema,string name,string[] columns){
        Bag left,right;
        try{
            left=await Bag.Read(before,"SELECT "+string.Join(",",columns.Select(static column=>"["+column.Replace("]","]]")+"]"))+$" FROM [{schema.Replace("]","]]")}].[{name.Replace("]","]]")}]",columns.Length);
        }catch(SqlException error){return "SQL Server で読めない: "+error.Message;}
        try{
            right=await Bag.Read(after,product.Select(schema,name,columns),columns.Length);
        }catch(DbException error){return product.Name+" で読めない: "+error.Message;}
        if(left.Count!=right.Count){return $"件数が違う {left.Count} と {right.Count}";}
        if(left.Rows==right.Rows){return null;}
        var parts=columns.Where((_,index)=>left.Columns[index]!=right.Columns[index]).ToArray();
        return parts.Length==0?"列ごとには同じだが、行の組み合わせが違う":"違う列 "+string.Join(",",parts)+" 例 "+string.Join(" / ",left.Samples.Zip(right.Samples,(one,two)=>one+" と "+two).Take(3));
    }
    /// <summary>行の集まり。行と列の値のハッシュを足し合わせるので、順番に依らない。</summary>
    private sealed class Bag(int columns){
        internal long Count;
        internal UInt128 Rows;
        internal readonly UInt128[] Columns=new UInt128[columns];
        internal readonly List<string> Samples=[];
        internal static async Task<Bag> Read(DbConnection connection,string sql,int columns){
            var result=new Bag(columns);
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            command.CommandTimeout=0;
            await using var reader=await command.ExecuteReaderAsync();
            var values=new string[columns];
            while(await reader.ReadAsync()){
                for(var index=0;index<columns;index++){
                    values[index]=await reader.IsDBNullAsync(index)?"\0":Text(reader.GetValue(index));
                    result.Columns[index]+=Hash(values[index]);
                }
                var row=string.Join('\u0001',values);
                result.Rows+=Hash(row);
                result.Count++;
                // 並びをそろえずに読むので、例は値の小さい順の3行にする。
                if(result.Samples.Count<3||string.CompareOrdinal(row,result.Samples[^1])<0){
                    result.Samples.Add(row);
                    result.Samples.Sort(StringComparer.Ordinal);
                    if(result.Samples.Count>3){result.Samples.RemoveAt(3);}
                }
            }
            return result;
        }
        private static UInt128 Hash(string text)=>BitConverter.ToUInt128(SHA256.HashData(Encoding.Unicode.GetBytes(text)));
        /// <summary>値を、製品の型の違いに依らない文字にする。</summary>
        private static string Text(object value)=>value switch{
            bool flag=>flag?"1":"0",
            decimal number=>number.ToString("0.#############################",CultureInfo.InvariantCulture),
            // 計算の途中の丸めの違いは、値の違いとして出す。
            float number=>number.ToString("R",CultureInfo.InvariantCulture),
            double number=>number.ToString("R",CultureInfo.InvariantCulture),
            DateTime moment=>moment.ToString("yyyy-MM-dd HH:mm:ss.fffffff",CultureInfo.InvariantCulture),
            DateTimeOffset moment=>moment.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz",CultureInfo.InvariantCulture),
            TimeSpan time=>time.ToString("c",CultureInfo.InvariantCulture),
            DateOnly day=>Text(day.ToDateTime(TimeOnly.MinValue)),
            TimeOnly time=>Text(time.ToTimeSpan()),
            // MySQL の書き出しは、uniqueidentifier を binary(16)(.NET の ToByteArray の並び)にする。
            Guid id=>Convert.ToHexString(id.ToByteArray()),
            byte[] bytes=>Convert.ToHexString(bytes),
            _=>Convert.ToString(value,CultureInfo.InvariantCulture)!
        };
    }
}
