using System.Data.Common;
using System.Globalization;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Npgsql;
using Seamless.Database;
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
    private sealed class BothProductsFactAttribute:FactAttribute{
        public BothProductsFactAttribute()=>this.Skip=new SqlServerFactAttribute().Skip??new PostgreSqlFactAttribute().Skip;
    }
    private static readonly PostgreSqlExporter exporter=new();

    // SDB010 は利用者のコードが DB を外部の処理へ渡すのを止める規則。書き出しの部品は DB を受け取る製品の口なので、ここだけ止める。
#pragma warning disable SDB010
    private static DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures)=>
        exporter.Prepare(catalog,options,database,failures,default);
    private static Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options)=>
        exporter.ExportAsync(database,catalog,options,null,null,default);
#pragma warning restore SDB010

    [BothProductsFact,Trait("Category","LiveSqlServer")]
    public async Task RowsAndViewsAreTheSameInPostgreSql(){
        var different=new List<string>();
        foreach(var name in (Environment.GetEnvironmentVariable("SEAMLESS_EXPORT_DATABASES")??"Northwind,pubs").Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)){
            await this.Verify(name,different);
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }

    private void Say(string text){
        output.WriteLine(text);
        // 大きな DB は時間がかかるので、途中の様子も見えるようにする。
        Console.WriteLine(DateTime.Now.ToString("HH:mm:ss ",CultureInfo.InvariantCulture)+text);
    }
    private async Task Verify(string name,List<string> different){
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
            var (options,refused)=Accept(published,database);
            foreach(var failure in refused){this.Say($"{name}: 断った {failure.Object} — {failure.Reason}");}
            await using var target=PostgreSqlServer.Open(options.DatabaseName);
            IReadOnlyDictionary<string,long> written;
            while(true){
                try{
                    written=await ExportAsync(database,published,options);
                    break;
                }catch(InvalidDataException error){
                    // 下見で断らずに途中で止まるのは誤り。記録し、その物を外して、残りを最後まで比べる。
                    var stopped=error.Message.Split(" — ")[0];
                    var isTable=published.Tables.Any(table=>table.Schema+"."+table.Name==stopped);
                    if(!isTable&&!published.Views.Any(view=>view.Schema+"."+view.Name==stopped)||options.ExcludedTables.Contains(stopped)||options.ExcludedViews.Contains(stopped)){throw;}
                    different.Add($"{name}.{stopped}: 書き出しの途中で止まった {error.Message}");
                    this.Say(different[^1]);
                    options=isTable?options with{ExcludedTables=[..options.ExcludedTables,stopped]}:options with{ExcludedViews=[..options.ExcludedViews,stopped]};
                    (options,var more)=Accept(published,database,options);
                    refused.AddRange(more);
                }
            }
            this.Say($"{name}: 書き出した {written.Count} 表 {written.Values.Sum()} 行");
            await using var before=new SqlConnection(origin);
            await using var after=target.Connect();
            await before.OpenAsync();
            await after.OpenAsync();
            var same=0;
            foreach(var schema in catalog.Schemas){
                foreach(var (item,columns) in schema.Tables.Select(static table=>(table.Name,table.Columns)).Concat(schema.Views.Select(static view=>(view.Name,view.Columns)))){
                    var full=schema.Name+"."+item;
                    if(options.ExcludedTables.Contains(full)||options.ExcludedViews.Contains(full)){continue;}
                    var problem=await Difference(before,after,schema.Name,item,[..columns.OrderBy(static column=>column.Ordinal).Select(static column=>column.Name)]);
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
    private static (DatabaseExportOptions Options,List<ExportFailure> Refused) Accept(SeamlessCatalog catalog,DatabaseContainer database,DatabaseExportOptions? start=null){
        var refused=new List<ExportFailure>();
        var options=start??new DatabaseExportOptions(PostgreSqlServer.Administrator,"seamless_export_"+Guid.NewGuid().ToString("N"));
        while(true){
            var failures=new List<ExportFailure>();
            _=Prepare(catalog,options,database,failures);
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
    private static async Task<string?> Difference(SqlConnection before,NpgsqlConnection after,string schema,string name,string[] columns){
        Bag left,right;
        try{
            left=await Bag.Read(before,"SELECT "+string.Join(",",columns.Select(static column=>"["+column.Replace("]","]]")+"]"))+$" FROM [{schema.Replace("]","]]")}].[{name.Replace("]","]]")}]",columns.Length);
        }catch(SqlException error){return "SQL Server で読めない: "+error.Message;}
        try{
            right=await Bag.Read(after,"SELECT "+string.Join(",",columns.Select(static column=>"\""+column.Replace("\"","\"\"")+"\""))+$" FROM \"{schema.Replace("\"","\"\"")}\".\"{name.Replace("\"","\"\"")}\"",columns.Length);
        }catch(PostgresException error){return "PostgreSQL で読めない: "+error.MessageText;}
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
            byte[] bytes=>Convert.ToHexString(bytes),
            _=>Convert.ToString(value,CultureInfo.InvariantCulture)!
        };
    }
}
