using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// T-SQL 翻訳器の段階4。本物の SQL Server のサンプルDBを、ビューを訳す指定で取り込み、
/// 訳した C# のビューの結果(重複を除いた行の集合)が本物のビューの結果と一致することを確かめる。
/// 訳せなかったビューは取り込まれず、回避策つきで報告されることも確かめる。
/// 対象のDBは SEAMLESS_SAMPLE_DATABASES(カンマ区切り)で絞れる。既定はサンプルDBすべて。
/// </summary>
public sealed class TranslatedViewImport(ITestOutputHelper output){
    private static readonly string[] sampleDatabases=[
        "AdventureWorks2016","AdventureWorks2017","AdventureWorks2019","AdventureWorks2022","AdventureWorks2025",
        "AdventureWorksDW2016","AdventureWorksDW2017","AdventureWorksDW2019","AdventureWorksDW2022","AdventureWorksDW2025",
        "Northwind","pubs","WideWorldImporters","WideWorldImportersDW",
    ];

    [Fact]
    public void PhysicalJoinPairsPreserveDistinctMatchesAndExcludeNullKeys(){
        var left=global::Seamless.Linq.Set.Union(
            global::Seamless.Linq.Set.Of((Key:(int?)7,Id:1)),
            global::Seamless.Linq.Set.Of((Key:(int?)null,Id:2)));
        var right=global::Seamless.Linq.Set.Union(
            global::Seamless.Linq.Set.Union(
                global::Seamless.Linq.Set.Of((Key:(int?)7,Id:3)),
                global::Seamless.Linq.Set.Of((Key:(int?)7,Id:4))),
            global::Seamless.Linq.Set.Of((Key:(int?)null,Id:5)));
        var pairs=global::Seamless.Linq.Set.JoinPairs(left,right,row=>row.Key,row=>row.Key);
        Assert.Equal(2,pairs.GetLongCount());
        Assert.Contains(pairs,pair=>pair.Item1.Id==1&&pair.Item2.Id==3);
        Assert.Contains(pairs,pair=>pair.Item1.Id==1&&pair.Item2.Id==4);
        Assert.Single(global::Seamless.Linq.Set.Select(pairs,pair=>pair.Item1.Id));

        var leftPairs=global::Seamless.Linq.Set.LeftJoinPairs(left,right,row=>row.Key,row=>row.Key);
        Assert.Equal(3,leftPairs.GetLongCount());
        Assert.Contains(leftPairs,pair=>pair.Item1.Id==1&&pair.Item2.HasValue&&pair.Item2.Value.Id==3);
        Assert.Contains(leftPairs,pair=>pair.Item1.Id==1&&pair.Item2.HasValue&&pair.Item2.Value.Id==4);
        Assert.Contains(leftPairs,pair=>pair.Item1.Id==2&&!pair.Item2.HasValue);
    }

    [Fact]
    public void XmlProjectionUsesSqlMultiplicityAndKeepsCSharpSet(){
        var rows=global::Seamless.Linq.Set.Union(global::Seamless.Linq.Set.Of(1),global::Seamless.Linq.Set.Of(2));
        var projected=global::Seamless.Database.SqlServer.Functions.XmlFunctions.ProjectRows(rows,static _=>"same");
        Assert.Single(projected);
        var sqlRows=global::Seamless.Database.SqlServer.Functions.SqlProjection.ReadSqlRows(projected);
        Assert.Equal(new[]{"same","same"},sqlRows.Cast<string>().ToArray());
    }

    [Fact]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public void TranslatedSqlProjectionKeepsDuplicatesOnlyForNonDistinctSqlReads(){
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var value=new ColumnCatalog(2,"Value",integer,false);
        var table=new TableCatalog("Inputs",[new(1,"Id",integer,false),value],new("PK_Inputs",[new("Id",false)]));
        var catalog=new DatabaseCatalog("ProjectionMultiplicity",[new SchemaCatalog("dbo",[table],[
            new("Projected",[value with{Ordinal=1}],null,"CREATE VIEW dbo.Projected AS SELECT Value FROM dbo.Inputs WHERE Id>0"),
            new("DistinctValues",[value with{Ordinal=1}],null,"CREATE VIEW dbo.DistinctValues AS SELECT DISTINCT Value FROM dbo.Inputs WHERE Id>0"),
        ])],DefaultCollation:"Latin1_General_100_BIN2");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){
            PreserveDuplicateRows=true,
        });
        Assert.Equal(new[]{"DistinctValues","Projected"},generated.Views.Select(static view=>view.SourceName).Order(StringComparer.Ordinal).ToArray());
        var context=new AssemblyLoadContext(nameof(TranslatedSqlProjectionKeepsDuplicatesOnlyForNonDistinctSqlReads),isCollectible:true);
        try{
            var assembly=Compile(context,generated,OptimizationLevel.Release);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            _=GeneratedDatabaseLoader.Load(database,generated.Tables,new ProjectionInput());
            using var read=(IDisposable)CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false)
                .Invoke(database,[CancellationToken.None])!;
            foreach(var view in generated.Views){
                var schema=read.GetType().GetProperty(view.SchemaPropertyName)!.GetValue(read)!;
                var declaring=assembly.GetType(view.DeclaringTypeName,true)!;
                var getter=declaring.GetMethods(BindingFlags.Public|BindingFlags.Static)
                    .Single(method=>method.Name=="get_"+view.PropertyName&&method.GetParameters().Length==1);
                var rows=(System.Collections.IEnumerable)CompiledFixtureCall.Bind(getter,wrapTargetExceptions:false).Invoke(null,[schema])!;
                var values=global::Seamless.Database.SqlServer.Functions.SqlProjection.ReadSqlRows(rows).Cast<object>();
                var expected=view.SourceName=="Projected"?new[]{7,7}:new[]{7};
                var collection=view.SourceName=="Projected"?typeof(IEnumerable<>):typeof(global::Seamless.Collections.ISet<>);
                Assert.Equal(collection,getter.ReturnType.GetGenericTypeDefinition());
                // 重なりうるビューは、C# でも重なる行を残す。
                Assert.Equal(expected.Length,rows.Cast<object>().Count());
                Assert.Equal(expected,values.Select(row=>(int)row.GetType().GetProperty("Value")!.GetValue(row)!).ToArray());
            }
        }finally{context.Unload();}
    }

    private sealed class ProjectionInput:IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
            var shape=Assert.IsType<GeneratedRecordShape>(GeneratedRecordShape.TryCreate(typeof(TRecord)));
            yield return (TRecord)shape.Create(static column=>column=="Id"?1:7);
            yield return (TRecord)shape.Create(static column=>column=="Id"?2:7);
        }
    }

    private sealed class NativeQueryPerformanceFactAttribute:FactAttribute{
        public NativeQueryPerformanceFactAttribute(){
            if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_DATABASE"))
                ||string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"))){
                this.Skip="ネイティブ性能測定の対象 DB または SQL Server 接続が設定されていません。";
            }
        }
    }

    [NativeQueryPerformanceFact,Trait("Category","NativeQueryPerformance")]
    [global::Seamless.FLinq.LinqIntercept(false)]
    public async Task MeasureNativeQueryPerformance(){
        var selection=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_DATABASE")!;
        string[] databases=[selection];
        if(selection.Equals("all",StringComparison.OrdinalIgnoreCase)){databases=sampleDatabases;}
        var failures=new List<string>();
        foreach(var name in databases){
            try{await this.MeasureNativeDatabase(name);}
            catch(Exception error){failures.Add($"{name}: {error}");}
        }
        Assert.True(failures.Count==0,string.Join("\n",failures));
    }

    [global::Seamless.FLinq.LinqIntercept(false)]
    private async Task MeasureNativeDatabase(string name){
        var spillScan=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_SPILL_SCAN")=="1";
        var profileMemory=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_PROFILE_MEMORY")=="1";
        var profileAllocations=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_PROFILE_ALLOCATIONS")=="1";
        var verifyOnly=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_VERIFY_ONLY")=="1";
        var phaseSelection=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_PROFILE_PHASES");
        var namedView=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_NAMED_VIEW");
        var allNamedViews=namedView=="*";
        var steadyTrials=allNamedViews?6:5;
        var phaseTargets=phaseSelection is null?null:new System.Collections.Generic.HashSet<string>(
            global::System.Text.Json.JsonSerializer.Deserialize<string[]>(phaseSelection)!,StringComparer.Ordinal);
        var phaseMeasurements=new Dictionary<string,(int Fields,long Rows)>(StringComparer.Ordinal);
        var root=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")
            ??throw new InvalidOperationException("SEAMLESS_TEST_DATA_ROOT must point to the comparison workspace.");
        var source=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog=name,ApplicationName="Seamless Native Query Performance",
        }.ConnectionString;
        var directory=Path.Combine(root,"native-query-performance-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storeDirectory=Path.Combine(directory,"store");
        if(Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_STORE_ROOT") is{} storeRoot){
            storeDirectory=Path.Combine(Path.GetFullPath(storeRoot),Path.GetFileName(directory));
        }
        var report=Path.Combine(directory,"measurements.txt");
        void Record(string message)=>File.AppendAllText(report,$"{DateTimeOffset.UtcNow:O} {message}\n");
        Record($"database name={name}");
        Record($"store directory={storeDirectory}");
        if(verifyOnly){Record("verification-only");}
        using var process=Process.GetCurrentProcess();
        var started=Stopwatch.GetTimestamp();
        var catalog=await new SqlServerCatalogReader(source).ReadForTransferAsync();
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){
            PreserveDuplicateRows=true,
        });
        Record($"catalog-and-translation ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3}");
        var context=new AssemblyLoadContext("NativeQueryPerformance",isCollectible:true);
        try{
            started=Stopwatch.GetTimestamp();
            var assembly=namedView is null?Compile(context,generated,OptimizationLevel.Release):CompileNative(context,generated);
            Record($"compile ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3}");
            var type=assembly.GetType(generated.TypeFullName,true)!;
            var sizing=await SqlServerImportSizer.MeasureTablesAsync(source,generated.Tables);
            var scans=await SelectScanTables(source,name,generated.Tables,Record);
            var storage=sizing.ToDictionary(static pair=>pair.Key,static pair=>ComparisonStorage(pair.Value),StringComparer.Ordinal);
            var fixedScanBuffers=new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            var warmScanBuffer=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_WARM_SCAN_BUFFER_BYTES");
            var managedLimit=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_MANAGED_LIMIT_BYTES");
            if(!string.IsNullOrEmpty(warmScanBuffer)){
                if(spillScan||string.IsNullOrEmpty(managedLimit)){throw new InvalidOperationException("A warm scan buffer requires warm mode and a managed memory budget.");}
                var bytes=long.Parse(warmScanBuffer,CultureInfo.InvariantCulture);
                if(!BitOperations.IsPow2(bytes)){throw new ArgumentOutOfRangeException(nameof(warmScanBuffer));}
                foreach(var scan in scans){
                    var scanStorage=storage[scan.ObjectName];
                    if(bytes<sizing[scan.ObjectName].MemorySize){throw new InvalidOperationException($"The warm scan buffer is below the minimum for {scan.ObjectName}.");}
                    storage[scan.ObjectName]=scanStorage with{MemorySize=bytes};
                    fixedScanBuffers.Add(scan.ObjectName);
                }
            }else if(spillScan){
                foreach(var scan in scans){
                    var scanStorage=storage[scan.ObjectName];
                    storage[scan.ObjectName]=scanStorage with{MemorySize=scanStorage.PageSize*32};
                    fixedScanBuffers.Add(scan.ObjectName);
                }
            }
            var options=ComparisonOptions(name,storeDirectory,generated.Tables,sizing,storage,managedLimit,fixedScanBuffers);
            foreach(var (table,settings) in storage){
                Record($"storage table={table} log-buffer-bytes={settings.MemorySize} index-buckets={settings.IndexSize} page-bytes={settings.PageSize}");
            }
            Record($"storage managed-limit-bytes={options.ManagedMemoryLimitBytes} logical-processors={Environment.ProcessorCount} spill-scan={spillScan}");
            started=Stopwatch.GetTimestamp();
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            Record($"open ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3}");
            started=Stopwatch.GetTimestamp();
            using(var rows=new SqlServerImportSource(source,generated.Tables)){
                var counts=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);
                Assert.Equal(rows.RowsReadByTable.OrderBy(static pair=>pair.Key),counts.OrderBy(static pair=>pair.Key));
            }
            Record($"import ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3}");
            var beginRead=CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false);
            var selectedQuery=namedView is null||allNamedViews?null:
                Assert.Single(database.Queries,query=>query.Name.Equals(namedView,StringComparison.OrdinalIgnoreCase));
            await using var connection=new SqlConnection(source);
            await connection.OpenAsync();
            connection.StatisticsEnabled=true;
            var sqlStatistics=new List<string>();
            connection.InfoMessage+=(_,args)=>sqlStatistics.Add(args.Message.ReplaceLineEndings(" "));
            using(var statistics=connection.CreateCommand()){
                statistics.CommandText="SET STATISTICS IO ON; SET STATISTICS TIME ON;";
                await statistics.ExecuteNonQueryAsync();
            }
            var failures=new List<string>();
            await RunWorkloads(diagnosticOnly:false);
            Assert.True(failures.Count==0,string.Join("\n",failures));
            if(phaseMeasurements.Count!=0){
                await RunWorkloads(diagnosticOnly:true);
                Assert.True(failures.Count==0,string.Join("\n",failures));
            }

            async Task RunWorkloads(bool diagnosticOnly){
                foreach(var scan in selectedQuery is null?scans:[]){
                    var workload=$"{scan.SourceSchema}.{scan.SourceTable}";
                    if(diagnosticOnly&&!phaseMeasurements.ContainsKey(workload)){continue;}
                    var columnNames=scan.Columns.Where(static column=>!column.IsSynthetic).ToArray();
                    var sqlColumns=string.Join(",",columnNames.Select(static column=>QuoteSql(column.SourceName)));
                    var nativeColumns=columnNames.Select(static column=>column.PropertyName).ToArray();
                    await Attempt(workload,scan.SourceSchema,scan.SourceTable,sqlColumns,nativeColumns,
                        reader=>ReadNativeTable(reader,scan.ObjectName),diagnosticOnly,profileMemory);
                }
                if(!spillScan){
                    foreach(var view in generated.Views){
                        var workload=$"{view.SourceSchema}.{view.SourceName}";
                        if(diagnosticOnly&&!phaseMeasurements.ContainsKey(workload)){continue;}
                        var nativeName=$"{view.SchemaPropertyName}.{view.PropertyName}";
                        if(selectedQuery is not null&&nativeName!=selectedQuery.Name){continue;}
                        var query=allNamedViews?Assert.Single(database.Queries,item=>item.Name==nativeName):selectedQuery;
                        if(query is not null){
                            var optimizedSource=query.OptimizedCSharp;
                            var hasGeneratedCode=!string.IsNullOrWhiteSpace(optimizedSource);
                            if(!allNamedViews){Assert.True(hasGeneratedCode,$"{workload} has no FLinq implementation.");}
                            if(hasGeneratedCode){File.WriteAllText(Path.Combine(directory,workload+".flinq.cs"),optimizedSource!);}
                            Record($"{workload} execution=DatabaseQuery.Execute generated={(hasGeneratedCode?"FLinq":"none")} native-name={nativeName}");
                            await Attempt(workload,view.SourceSchema,view.SourceName,"*",null,
                                result=>global::Seamless.Database.SqlServer.Functions.SqlProjection.ReadSqlRows(
                                    (System.Collections.IEnumerable)((DatabaseQueryResult)result).Value!),diagnosticOnly,profileMemory,query);
                            continue;
                        }
                        var declaring=assembly.GetType(view.DeclaringTypeName,true)!;
                        var getter=declaring.GetMethods(BindingFlags.Public|BindingFlags.Static)
                            .Single(method=>method.Name=="get_"+view.PropertyName&&method.GetParameters().Length==1);
                        var call=CompiledFixtureCall.Bind(getter,wrapTargetExceptions:false);
                        await Attempt(workload,view.SourceSchema,view.SourceName,"*",null,reader=>{
                            var schema=reader.GetType().GetProperty(view.SchemaPropertyName)!.GetValue(reader)!;
                            var rows=(System.Collections.IEnumerable)call.Invoke(null,[schema])!;
                            return global::Seamless.Database.SqlServer.Functions.SqlProjection.ReadSqlRows(rows);
                        },diagnosticOnly);
                    }
                }
            }

            async Task Attempt(string workload,string schema,string table,string sqlColumns,string[]? nativeColumns,
                Func<object,System.Collections.IEnumerable> enumerate,bool diagnosticOnly,bool sampleMemory=false,DatabaseQuery? query=null){
                try{await Run(workload,schema,table,sqlColumns,nativeColumns,enumerate,diagnosticOnly,sampleMemory,query);}
                catch(Exception error){
                    Record($"{workload} failed type={error.GetType().Name} message={error.Message.ReplaceLineEndings(" ")}");
                    failures.Add($"{workload}: {error}");
                }
            }

            async Task Run(string workload,string schema,string table,string sqlColumns,string[]? nativeColumns,
                Func<object,System.Collections.IEnumerable> enumerate,bool diagnosticOnly,bool sampleMemory,DatabaseQuery? query){
                IDisposable OpenReader(CancellationToken cancellationToken)=>
                    query is null?(IDisposable)beginRead.Invoke(database,[cancellationToken])!:query.Execute(database);
                var fields=0;
                if(diagnosticOnly){
                    var measurement=phaseMeasurements[workload];
                    fields=measurement.Fields;
                    ProfileNativePhases(measurement.Rows);
                    return;
                }
                using var command=connection.CreateCommand();
                command.CommandText=$"SELECT {sqlColumns} FROM {QuoteSql(schema)}.{QuoteSql(table)} OPTION (MAXDOP {Environment.ProcessorCount})";
                command.CommandTimeout=120;
                var sampleAllocations=profileAllocations||sampleMemory;
                var rowCountsMatch=true;
                long lastSqlRows=0;
                for(var iteration=0;!verifyOnly&&iteration<=steadyTrials;iteration++){
                    // 最初にSQL Serverで列情報を取得する。定常試行は先行する側を交互にする。
                    var sqlFirst=(iteration&1)==0;
                    if(sqlFirst){
                        lastSqlRows=MeasureSql(iteration);
                    }
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    var allocatedBefore=sampleAllocations?GC.GetTotalAllocatedBytes(precise:true):0;
                    process.Refresh();
                    var cpu=process.TotalProcessorTime;
                    var start=Stopwatch.GetTimestamp();
                    long nativeRows=0;
                    try{
                        using var read=OpenReader(timeout.Token);
                        ConsumeNativeRows(read,timeout.Token,ref nativeRows);
                    }catch(OperationCanceledException) when(timeout.IsCancellationRequested){
                        var failedElapsed=Stopwatch.GetElapsedTime(start);
                        process.Refresh();
                        Record($"{workload} native-timeout iteration={iteration} ms={failedElapsed.TotalMilliseconds:F3} cpu-ms={(process.TotalProcessorTime-cpu).TotalMilliseconds:F3} rows={nativeRows}");
                        RecordSqlPlan();
                        if(sampleMemory){await Profile(lastSqlRows);}
                        throw;
                    }
                    var elapsed=Stopwatch.GetElapsedTime(start);
                    process.Refresh();
                    var elapsedCpu=process.TotalProcessorTime-cpu;
                    var allocated=sampleAllocations?GC.GetTotalAllocatedBytes(precise:true)-allocatedBefore:0;
                    var allocationMetric=sampleAllocations?$" allocated-bytes={allocated}":string.Empty;
                    Record($"{workload} native iteration={iteration} ms={elapsed.TotalMilliseconds:F3} cpu-ms={elapsedCpu.TotalMilliseconds:F3} rows={nativeRows} private-bytes={process.PrivateMemorySize64} working-set-bytes={process.WorkingSet64}{allocationMetric}");
                    if(!sqlFirst){
                        lastSqlRows=MeasureSql(iteration);
                    }
                    rowCountsMatch&=lastSqlRows==nativeRows;
                }
                if(!verifyOnly){
                    RecordSqlPlan();
                    if(sampleMemory){await Profile(lastSqlRows);}
                }
                // 表全件の外部ソートは独立した照合工程。表の照合は試験プロセスの実行上限で管理する。
                using var comparisonTimeout=nativeColumns is null?new CancellationTokenSource(TimeSpan.FromSeconds(120)):null;
                var comparisonToken=comparisonTimeout?.Token??CancellationToken.None;
                var comparisonStarted=Stopwatch.GetTimestamp();
                var comparison=await new global::Database.Verification.RowBagVerifier().CompareAsync(
                    SqlValues().ToAsyncEnumerable(),NativeValues().ToAsyncEnumerable(),directory,
                    cancellationToken:comparisonToken);
                Record($"{workload} comparison ms={Stopwatch.GetElapsedTime(comparisonStarted).TotalMilliseconds:F3} equal={comparison.Equal} sql-rows={comparison.ExpectedRows} native-rows={comparison.ActualRows}");
                Assert.True(rowCountsMatch,"The SQL Server and native row counts differ in at least one measured iteration.");
                Assert.True(comparison.Equal,comparison.Reason);
                if(!verifyOnly&&phaseTargets?.Contains(workload)==true){
                    phaseMeasurements.Add(workload,(fields,comparison.ActualRows));
                }

                long MeasureSql(int iteration){
                    sqlStatistics.Clear();
                    connection.ResetStatistics();
                    var start=Stopwatch.GetTimestamp();
                    long sqlRows=0;
                    using(var reader=command.ExecuteReader()){
                        fields=reader.FieldCount;
                        var udts=SqlUdtColumns(reader);
                        var values=new object[fields];
                        var hasUdt=Array.IndexOf(udts,true)>=0;
                        while(reader.Read()){
                            if(hasUdt){
                                for(var column=0;column<fields;column++){ReadSqlValue(reader,column,udts[column]);}
                            }else{reader.GetValues(values);}
                            sqlRows++;
                        }
                        Assert.False(reader.NextResult());
                    }
                    var sqlElapsed=Stopwatch.GetElapsedTime(start);
                    var received=connection.RetrieveStatistics()["BytesReceived"];
                    Record($"{workload} sql iteration={iteration} ms={sqlElapsed.TotalMilliseconds:F3} rows={sqlRows} columns={fields} received-bytes={received}");
                    foreach(var message in sqlStatistics){Record($"{workload} sql iteration={iteration} {message}");}
                    return sqlRows;
                }

                void ConsumeNativeRows(object read,CancellationToken token,ref long nativeRows){
                    PropertyInfo[]? properties=null;
                    foreach(var row in enumerate(read)){
                        token.ThrowIfCancellationRequested();
                        Assert.NotNull(row);
                        properties??=NativeColumns(row.GetType(),nativeColumns,fields);
                        foreach(var property in properties){property.GetValue(row);}
                        nativeRows++;
                    }
                }

                void ProfileNativePhases(long expectedRows){
                    for(var iteration=1;iteration<=steadyTrials;iteration++){
                        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
                        long rows=0,enumerated;
                        var start=Stopwatch.GetTimestamp();
                        var read=OpenReader(timeout.Token);
                        var opened=Stopwatch.GetTimestamp();
                        try{
                            ConsumeNativeRows(read,timeout.Token,ref rows);
                            enumerated=Stopwatch.GetTimestamp();
                        }finally{read.Dispose();}
                        var closed=Stopwatch.GetTimestamp();
                        Assert.Equal(expectedRows,rows);
                        Record($"{workload} native-phase iteration={iteration} rows={rows} open-ms={Stopwatch.GetElapsedTime(start,opened).TotalMilliseconds:F3} enumeration-ms={Stopwatch.GetElapsedTime(opened,enumerated).TotalMilliseconds:F3} close-ms={Stopwatch.GetElapsedTime(enumerated,closed).TotalMilliseconds:F3}");
                    }
                }

                async Task Profile(long expectedRows){
                    try{await ProfileSql();}
                    catch(Exception diagnosticError){
                        Record($"{workload} sql-diagnostic error-type={diagnosticError.GetType().Name} message={diagnosticError.Message.ReplaceLineEndings(" ")}");
                    }
                    try{await ProfileNative(expectedRows);}
                    catch(Exception diagnosticError){
                        Record($"{workload} native-diagnostic error-type={diagnosticError.GetType().Name} message={diagnosticError.Message.ReplaceLineEndings(" ")}");
                    }
                }

                async Task ProfileSql(){
                    await using var observer=new SqlConnection(source);
                    await observer.OpenAsync();
                    using var sqlProcess=await ReadSqlServerProcess(observer);
                    await RecordSqlServerMemory(observer,workload,"before",Record);
                    await SampleProcessMemory(sqlProcess,workload,"sql",Record,()=>{
                        using var reader=command.ExecuteReader();
                        var udts=SqlUdtColumns(reader);
                        while(reader.Read()){
                            for(var column=0;column<udts.Length;column++){ReadSqlValue(reader,column,udts[column]);}
                        }
                    });
                    await RecordSqlServerMemory(observer,workload,"after",Record);
                }

                async Task ProfileNative(long expectedRows){
                    long pageReads=0,pageReadBytes=0,frameWaitTicks=0,scanIterators=0,sequentialIterators=0;
                    using var ioListener=new ActivityListener{
                        ShouldListenTo=static source=>source.Name is "Tsavorite.ScanPageIo" or "Tsavorite.SequentialLogScan",
                        Sample=static (ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData,
                        ActivityStopped=activity=>{
                            if(activity.Source.Name=="Tsavorite.SequentialLogScan"){
                                Interlocked.Increment(ref sequentialIterators);
                                return;
                            }
                            Interlocked.Increment(ref scanIterators);
                            Interlocked.Add(ref pageReads,(long)activity.GetTagItem("page.reads")!);
                            Interlocked.Add(ref pageReadBytes,(long)activity.GetTagItem("page.read.bytes")!);
                            Interlocked.Add(ref frameWaitTicks,(long)activity.GetTagItem("frame.wait.ticks")!);
                        },
                    };
                    ActivitySource.AddActivityListener(ioListener);
                    long enumerationTicks=0,valueReadTicks=0,diagnosticRows=0,enumerationAllocatedBytes=0;
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    var completed=true;
                    try{
                        await SampleProcessMemory(process,workload,"native",Record,ReadNative);
                    }catch(OperationCanceledException) when(timeout.IsCancellationRequested){
                        completed=false;
                    }
                    Record($"{workload} native-scan-io iterators={scanIterators} device-page-reads={pageReads} device-page-read-bytes={pageReadBytes} frame-wait-ms={Stopwatch.GetElapsedTime(0,frameWaitTicks).TotalMilliseconds:F3} sequential-iterators={sequentialIterators}");
                    Record($"{workload} native-scan-cost rows={diagnosticRows} enumeration-ms={Stopwatch.GetElapsedTime(0,enumerationTicks).TotalMilliseconds:F3} value-read-ms={Stopwatch.GetElapsedTime(0,valueReadTicks).TotalMilliseconds:F3} allocated-bytes={enumerationAllocatedBytes} completed={completed}");
                    if(completed){Assert.Equal(expectedRows,diagnosticRows);}
                    ioListener.Dispose();
                    if(nativeColumns is not null){
                        using var directTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
                        using var directRead=OpenReader(directTimeout.Token);
                        MeasureDirectTableRead(enumerate(directRead),nativeColumns,fields,expectedRows,
                            directTimeout.Token,workload,Record);
                    }

                    void ReadNative(){
                        using var read=OpenReader(timeout.Token);
                        PropertyInfo[]? properties=null;
                        var timestamp=Stopwatch.GetTimestamp();
                        var allocatedBefore=GC.GetAllocatedBytesForCurrentThread();
                        var iterator=enumerate(read).GetEnumerator();
                        enumerationTicks+=Stopwatch.GetTimestamp()-timestamp;
                        try{
                            while(true){
                                timestamp=Stopwatch.GetTimestamp();
                                if(!iterator.MoveNext()){
                                    enumerationTicks+=Stopwatch.GetTimestamp()-timestamp;
                                    break;
                                }
                                var row=iterator.Current;
                                enumerationTicks+=Stopwatch.GetTimestamp()-timestamp;
                                timeout.Token.ThrowIfCancellationRequested();
                                timestamp=Stopwatch.GetTimestamp();
                                properties??=NativeColumns(row!.GetType(),nativeColumns,fields);
                                foreach(var property in properties){property.GetValue(row);}
                                valueReadTicks+=Stopwatch.GetTimestamp()-timestamp;
                                diagnosticRows++;
                            }
                        }finally{
                            (iterator as IDisposable)?.Dispose();
                            enumerationAllocatedBytes=GC.GetAllocatedBytesForCurrentThread()-allocatedBefore;
                        }
                    }
                }
                void RecordSqlPlan(){
                    try{SaveSqlPlan();}
                    catch(Exception diagnosticError){
                        Record($"{workload} sql-plan-diagnostic error-type={diagnosticError.GetType().Name} message={diagnosticError.Message.ReplaceLineEndings(" ")}");
                    }
                }

                void SaveSqlPlan(){
                    using var diagnostics=connection.CreateCommand();
                    diagnostics.CommandTimeout=command.CommandTimeout;
                    diagnostics.CommandText="SET STATISTICS XML ON;";
                    diagnostics.ExecuteNonQuery();
                    try{
                        using var reader=command.ExecuteReader();
                        while(reader.Read()){}
                        Assert.True(reader.NextResult(),"SQL Server did not return an actual execution plan.");
                        Assert.True(reader.Read(),"SQL Server returned an empty execution plan.");
                        File.WriteAllText(Path.Combine(directory,$"{schema}.{table}.sqlplan"),reader.GetString(0));
                    }finally{
                        diagnostics.CommandText="SET STATISTICS XML OFF;";
                        diagnostics.ExecuteNonQuery();
                    }
                }

                IEnumerable<object?[]> SqlValues(){
                    using var reader=command.ExecuteReader();
                    fields=reader.FieldCount;
                    var udts=SqlUdtColumns(reader);
                    while(reader.Read()){
                        comparisonToken.ThrowIfCancellationRequested();
                        var values=new object?[reader.FieldCount];
                        for(var column=0;column<values.Length;column++){
                            values[column]=NormalizeComparisonValue(ReadSqlValue(reader,column,udts[column]));
                        }
                        yield return values;
                    }
                }

                IEnumerable<object?[]> NativeValues(){
                    using var read=OpenReader(comparisonToken);
                    PropertyInfo[]? properties=null;
                    foreach(var row in enumerate(read)){
                        comparisonToken.ThrowIfCancellationRequested();
                        properties??=NativeColumns(row!.GetType(),nativeColumns,fields);
                        yield return properties.Select(property=>NormalizeComparisonValue(property.GetValue(row))).ToArray();
                    }
                }
            }
        }finally{
            context.Unload();
            if(Directory.Exists(storeDirectory)){Directory.Delete(storeDirectory,true);}
            output.WriteLine(report);
        }
    }

    private static void MeasureDirectTableRead(object source,string[] columns,int fields,long expectedRows,
        CancellationToken cancellationToken,string workload,Action<string> record){
        var type=source.GetType();
        if(!type.IsGenericType
            ||type.GetGenericTypeDefinition()!=typeof(global::Seamless.Transactions.Collections.ReadOnlyTransactionCollection<,>)){
            record($"{workload} native-direct-scan unavailable source={type.Name}");
            return;
        }
        var method=typeof(TranslatedViewImport).GetMethod(nameof(ReadDirectTable),BindingFlags.NonPublic|BindingFlags.Static)!
            .MakeGenericMethod(type.GetGenericArguments());
        var result=((long Rows,double Milliseconds,long AllocatedBytes,bool Completed))CompiledFixtureCall.Bind(method,wrapTargetExceptions:false)
            .Invoke(null,[source,columns,fields,cancellationToken])!;
        record($"{workload} native-direct-scan rows={result.Rows} ms={result.Milliseconds:F3} allocated-bytes={result.AllocatedBytes} completed={result.Completed}");
        if(result.Completed){Assert.Equal(expectedRows,result.Rows);}
    }

    private static (long Rows,double Milliseconds,long AllocatedBytes,bool Completed) ReadDirectTable<TKey,TRow>(
        global::Seamless.Transactions.Collections.ReadOnlyTransactionCollection<TKey,TRow> source,
        string[] columns,int fields,CancellationToken cancellationToken) where TKey:notnull{
        var strategy=new DirectScanConsumption<TRow>(NativeColumns(typeof(TRow),columns,fields),cancellationToken);
        var started=Stopwatch.GetTimestamp();
        var before=GC.GetAllocatedBytesForCurrentThread();
        var completed=true;
        try{source.Rows.Iterate(ref strategy);}
        catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested){completed=false;}
        return (strategy.Rows,Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            GC.GetAllocatedBytesForCurrentThread()-before,completed);
    }

    private struct DirectScanConsumption<TRow>(PropertyInfo[] properties,CancellationToken cancellationToken)
        :global::Seamless.Collections.Iteration.IStrategy<DirectScanConsumption<TRow>,TRow>{
        private readonly PropertyInfo[] rowProperties=properties;
        private readonly CancellationToken cancellation=cancellationToken;
        internal long Rows;
        public static bool Invoke(ref DirectScanConsumption<TRow> strategy,TRow row){
            strategy.cancellation.ThrowIfCancellationRequested();
            object boxed=row!;
            foreach(var property in strategy.rowProperties){property.GetValue(boxed);}
            strategy.Rows++;
            return true;
        }
    }

    private static async Task<Process> ReadSqlServerProcess(SqlConnection connection){
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS')),
                   CONVERT(int,SERVERPROPERTY('ProcessID'));
            """;
        await using var reader=await command.ExecuteReaderAsync();
        if(!await reader.ReadAsync()||reader.IsDBNull(0)||reader.IsDBNull(1)
            ||!reader.GetString(0).Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase)){
            throw new InvalidOperationException("Process memory sampling requires a local SQL Server instance.");
        }
        return Process.GetProcessById(reader.GetInt32(1));
    }

    private static async Task RecordSqlServerMemory(SqlConnection connection,string workload,string phase,Action<string> record){
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT CONVERT(bigint,value_in_use),
                   (SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id=DB_ID())
            FROM sys.configurations WHERE name='max server memory (MB)';
            """;
        await using var reader=await command.ExecuteReaderAsync();
        if(!await reader.ReadAsync()){throw new InvalidOperationException("SQL Server memory configuration is unavailable.");}
        record($"{workload} sql-cache phase={phase} configured-max-mib={reader.GetInt64(0)} database-cache-bytes={checked(reader.GetInt64(1)*8192)}");
    }

    private static async Task SampleProcessMemory(Process process,string workload,string engine,Action<string> record,Action execute){
        (long WorkingSet,long PrivateBytes) Read(){
            process.Refresh();
            return (process.WorkingSet64,process.PrivateMemorySize64);
        }
        var before=Read();
        var peak=before;
        var samples=1;
        using var stop=new CancellationTokenSource();
        var sampler=Task.Run(async ()=>{
            using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while(await timer.WaitForNextTickAsync(stop.Token)){
                var current=Read();
                peak=(Math.Max(peak.WorkingSet,current.WorkingSet),Math.Max(peak.PrivateBytes,current.PrivateBytes));
                samples++;
            }
        });
        try{execute();}
        finally{
            stop.Cancel();
            try{await sampler;}
            catch(OperationCanceledException) when(stop.IsCancellationRequested){}
            var after=Read();
            peak=(Math.Max(peak.WorkingSet,after.WorkingSet),Math.Max(peak.PrivateBytes,after.PrivateBytes));
            record($"{workload} memory engine={engine} samples={samples+1} interval-ms=100 "
                +$"before-working-set-bytes={before.WorkingSet} peak-working-set-bytes={peak.WorkingSet} after-working-set-bytes={after.WorkingSet} "
                +$"before-private-bytes={before.PrivateBytes} peak-private-bytes={peak.PrivateBytes} after-private-bytes={after.PrivateBytes}");
        }
    }

    [global::Seamless.FLinq.LinqIntercept(false)]
    private static async Task<GeneratedTableBinding[]> SelectScanTables(
        string source,string database,IReadOnlyList<GeneratedTableBinding> tables,Action<string> record){
        await using var connection=new SqlConnection(source);
        await connection.OpenAsync();
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT TOP (1) SCHEMA_NAME(t.schema_id),t.name,SUM(p.used_page_count)
            FROM sys.tables AS t
            INNER JOIN sys.dm_db_partition_stats AS p ON p.object_id=t.object_id
            WHERE t.is_ms_shipped=0 AND p.index_id IN (0,1)
            GROUP BY t.schema_id,t.name
            ORDER BY SUM(p.used_page_count) DESC,SCHEMA_NAME(t.schema_id),t.name;
            """;
        await using var reader=await command.ExecuteReaderAsync();
        if(!await reader.ReadAsync()){throw new InvalidOperationException($"No user table found in {database}.");}
        var schema=reader.GetString(0);
        var name=reader.GetString(1);
        var largest=tables.Single(table=>table.SourceSchema==schema&&table.SourceTable==name);
        record($"scan-selection schema={schema} table={name} basis=heap-or-clustered-used-pages pages={reader.GetInt64(2)}");
        if(database.Equals("AdventureWorksDW2016",StringComparison.OrdinalIgnoreCase)
            &&(schema!="dbo"||name!="FactInternetSales")){
            var fact=tables.Single(table=>table.SourceSchema=="dbo"&&table.SourceTable=="FactInternetSales");
            record("scan-selection schema=dbo table=FactInternetSales basis=required-workload");
            return [largest,fact];
        }
        return [largest];
    }

    private static string QuoteSql(string name)=>"["+name.Replace("]","]]")+"]";

    private static bool[] SqlUdtColumns(SqlDataReader reader){
        var udts=new bool[reader.FieldCount];
        for(var column=0;column<udts.Length;column++){udts[column]=reader.GetDataTypeName(column).Contains('.');}
        return udts;
    }

    private static object? ReadSqlValue(SqlDataReader reader,int column,bool udt){
        if(reader.IsDBNull(column)){return null;}
        if(udt){return reader.GetSqlBytes(column).Value;}
        return reader.GetValue(column);
    }

    private static object? NormalizeComparisonValue(object? value)=>value switch{
        DateOnly date=>date.ToDateTime(TimeOnly.MinValue),
        DateTime date=>DateTime.SpecifyKind(date,DateTimeKind.Unspecified),
        TimeOnly time=>time.ToTimeSpan(),
        global::Seamless.Database.SqlServer.Types.Bit bit=>(bool)bit,
        _=>value,
    };

    private static PropertyInfo[] NativeColumns(Type row,string[]? names,int expectedCount){
        var properties=names is null
            ?row.GetProperties(BindingFlags.Instance|BindingFlags.Public)
            :names.Select(name=>row.GetProperty(name,BindingFlags.Instance|BindingFlags.Public)
                ??throw new MissingMemberException(row.FullName,name)).ToArray();
        Assert.Equal(expectedCount,properties.Length);
        return properties;
    }

    private static System.Collections.IEnumerable ReadNativeTable(object reader,string path){
        foreach(var name in path.Split('.')){
            reader=reader.GetType().GetProperty(name,BindingFlags.Instance|BindingFlags.Public)?.GetValue(reader)
                ??throw new MissingMemberException(reader.GetType().FullName,name);
        }
        return (System.Collections.IEnumerable)reader;
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]public async Task ImportedViewsMatchSqlServer(){
        var connectionString=Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")!;
        var only=Environment.GetEnvironmentVariable("SEAMLESS_SAMPLE_DATABASES");
        var root=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath();
        var report=new StringBuilder();
        var progressPath=Path.Combine(AppContext.BaseDirectory,"translated-view-import-progress.txt");
        File.WriteAllText(progressPath,"");
        void Progress(string message)=>File.AppendAllText(progressPath,$"{DateTimeOffset.UtcNow:O} {message}\n");
        var mismatched=new List<string>();
        var timedOut=new List<string>();
        var matched=0;
        var reported=0;
        var requireResults=Environment.GetEnvironmentVariable("SEAMLESS_SAMPLE_VIEWS_REQUIRE_RESULTS")=="1";
        foreach(var name in sampleDatabases){
            if(only is not null&&!only.Split(',',StringSplitOptions.TrimEntries).Contains(name,StringComparer.OrdinalIgnoreCase)){continue;}
            var source=new SqlConnectionStringBuilder(connectionString){InitialCatalog=name}.ConnectionString;
            Progress($"{name} 定義の読込");
            var catalog=await new SqlServerCatalogReader(source).ReadForTransferAsync();
            var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()){
                PreserveDuplicateRows=true,
            });
            // 訳せなかったビューは取り込まず(行の束縛にも入らない)、回避策つきで報告される。
            var failedViews=generated.Compatibility.Where(static issue=>issue.Kind==CompatibilityObjectKind.View&&issue.Workarounds.Count>0).ToArray();
            Assert.DoesNotContain(generated.Tables,table=>catalog.Schemas.Any(schema=>schema.Name==table.SourceSchema&&schema.Views.Any(view=>view.Name==table.SourceTable)));
            Assert.All(failedViews,static issue=>Assert.Contains(issue.Workarounds,static workaround=>workaround.Code=="ManualCSharp"));
            reported+=failedViews.Length;
            report.Append($"{name}: 訳した {generated.Views.Count} / 取り込まない {failedViews.Length}\n");
            foreach(var issue in failedViews){
                report.Append($"  取り込まない: {issue.Schema}.{issue.Name} [{issue.Code}] {issue.Difference} 回避策: {string.Join("・",issue.Workarounds.Select(static workaround=>workaround.Code))}\n");
            }
            if(generated.Views.Count==0){continue;}
            var directory=Path.Combine(root,"TranslatedViewImport",Guid.NewGuid().ToString("N"));
            var context=new AssemblyLoadContext("TranslatedViewImport_"+name,isCollectible:true);
            try{
                var assembly=Compile(context,generated);
                var type=assembly.GetType(generated.TypeFullName,true)!;
                Progress($"{name} 表の容量見積り");
                var sizing=await SqlServerImportSizer.MeasureTablesAsync(source,generated.Tables);
                var storage=sizing.ToDictionary(static pair=>pair.Key,static pair=>ComparisonStorage(pair.Value),StringComparer.Ordinal);
                var managedLimit=Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_MANAGED_LIMIT_BYTES");
                var options=ComparisonOptions(name,directory,generated.Tables,sizing,storage,managedLimit);
                Progress($"{name} メモリ予算 {options.ManagedMemoryLimitBytes} B、表ログバッファ計 {storage.Values.Sum(static table=>table.MemorySize)} B");
                using var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
                Progress($"{name} 行の取り込み");
                using(var rows=new SqlServerImportSource(source,generated.Tables)){
                    var counts=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);
                    Assert.Equal(rows.RowsReadByTable.OrderBy(static pair=>pair.Key),counts.OrderBy(static pair=>pair.Key));
                }
                var beginRead=CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false);
                await using var connection=new SqlConnection(source);
                await connection.OpenAsync();
                foreach(var view in generated.Views){
                    var viewName=$"{name}.{view.SourceSchema}.{view.SourceName}";
                    Progress($"{viewName} SQL Serverから取得");
                    var phaseStarted=Stopwatch.GetTimestamp();
                    var expected=SqlRowSet.Query(connection,$"SELECT * FROM [{view.SourceSchema.Replace("]","]]")}].[{view.SourceName.Replace("]","]]")}]");
                    var sqlTime=Stopwatch.GetElapsedTime(phaseStarted);
                    Progress($"{viewName} SQL Serverから{expected.Count}行を取得 ({sqlTime.TotalMilliseconds:F1} ms)、Seamlessを列挙");
                    var declaring=assembly.GetType(view.DeclaringTypeName,true)!;
                    phaseStarted=Stopwatch.GetTimestamp();
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    SortedSet<string> actual;
                    try{
                        actual=await Task.Run(()=>{
                            using var reader=(IDisposable)beginRead.Invoke(database,[timeout.Token])!;
                            var schemaReader=reader.GetType().GetProperty(view.SchemaPropertyName)!.GetValue(reader)!;
                            return QueryView(declaring,schemaReader,view.PropertyName,timeout.Token);
                        },timeout.Token);
                    }
                    catch(OperationCanceledException) when(timeout.IsCancellationRequested){
                        timedOut.Add(viewName);
                        Progress($"{viewName} 時間切れ (列挙開始から{Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds:F1} ms)");
                        continue;
                    }
                    var enumerationTime=Stopwatch.GetElapsedTime(phaseStarted);
                    phaseStarted=Stopwatch.GetTimestamp();
                    var equal=expected.SetEquals(actual);
                    var comparisonTime=Stopwatch.GetElapsedTime(phaseStarted);
                    Progress($"{viewName} Seamless列挙 {enumerationTime.TotalMilliseconds:F1} ms、集合比較 {comparisonTime.TotalMilliseconds:F1} ms");
                    if(equal){
                        matched++;
                        var result=$"{viewName} {actual.Count}行";
                        report.AppendLine($"  一致: {result}");
                        Progress($"{result} 一致");
                    }else{
                        mismatched.Add($"{name}.{view.SourceSchema}.{view.SourceName}: 本物 {expected.Count}行 / 取り込み後 {actual.Count}行\n    本物だけ: {string.Join(" | ",expected.Except(actual).Take(2))}\n    取り込み後だけ: {string.Join(" | ",actual.Except(expected).Take(2))}");
                    }
                }
            }finally{
                context.Unload();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if(Directory.Exists(directory)){Directory.Delete(directory,true);}
            }
        }
        report.Insert(0,$"一致 {matched} / 不一致 {mismatched.Count} / 時間切れ {timedOut.Count} / 取り込まない {reported}\n");
        foreach(var item in mismatched){report.Append("不一致: ").Append(item).Append('\n');}
        foreach(var item in timedOut){report.Append("時間切れ: ").Append(item).Append('\n');}
        output.WriteLine(report.ToString());
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"translated-view-import-report.txt"),report.ToString());
        Assert.True(mismatched.Count==0,report.ToString());
        if(requireResults){
            Assert.True(timedOut.Count==0&&reported==0,report.ToString());
        }
    }

    private static DatabaseContainerOptions ComparisonOptions(string database,string directory,IReadOnlyList<GeneratedTableBinding> tables,
        IReadOnlyDictionary<string,SqlServerImportSizing> sizing,Dictionary<string,DatabaseTableStorageOptions> storage,
        string? managedLimit,IReadOnlySet<string>? fixedScanBuffers=null){
        var options=GeneratedDatabaseLoader.Options(directory,tables,storage);
        if(string.IsNullOrEmpty(managedLimit)){return options;}

        var budget=long.Parse(managedLimit,CultureInfo.InvariantCulture);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        while(options.ManagedMemoryLimitBytes>budget){
            var reducible=storage.Where(pair=>fixedScanBuffers?.Contains(pair.Key)!=true&&pair.Value.MemorySize/2>=sizing[pair.Key].MemorySize)
                .OrderByDescending(static pair=>pair.Value.MemorySize)
                .ThenBy(static pair=>pair.Key,StringComparer.Ordinal)
                .FirstOrDefault();
            if(reducible.Key is null){
                throw new InvalidOperationException(
                    $"The {budget} byte budget is below the {options.ManagedMemoryLimitBytes} byte comparison minimum for {database}.");
            }
            storage[reducible.Key]=reducible.Value with{MemorySize=reducible.Value.MemorySize/2};
            options=GeneratedDatabaseLoader.Options(directory,tables,storage);
        }
        return options with{ManagedMemoryLimitBytes=budget};
    }

    private static DatabaseTableStorageOptions ComparisonStorage(SqlServerImportSizing sizing){
        const long maximumComparisonMemory=128L<<20;
        // ビューの結合で同じ表を繰り返し読む。行の上限からログ領域を見積もり、大きな表は上限を設けてディスクも使う。
        var estimatedLogBytes=(decimal)sizing.MaximumRowBytes*sizing.MaximumTableRows*2;
        var bufferBytes=Math.Max(sizing.MemorySize,(long)Math.Min(estimatedLogBytes,maximumComparisonMemory));
        return new DatabaseTableStorageOptions{
            IndexSize=sizing.IndexSize,
            PageSize=sizing.PageSize,
            SegmentSize=sizing.SegmentSize,
            MemorySize=(long)BitOperations.RoundUpToPowerOf2((ulong)bufferBytes),
        };
    }

    // 生成物を DB の生成器と一緒にコンパイルし、回収できる読み込み領域へ読む。
    internal static Assembly Compile(AssemblyLoadContext context,GeneratedDatabase generated,OptimizationLevel optimization=OptimizationLevel.Debug){
        var compilation=global::Test.SourceGenerator.GeneratorTestHelpers.CreateCompilation(generated.Files.Select(static file=>(file.RelativePath,file.Content)));
        compilation=compilation.WithOptions(compilation.Options.WithOptimizationLevel(optimization));
        global::Test.SourceGenerator.GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(compilation,out var compiled,out _);
        using var stream=new MemoryStream();
        var sources=generated.Files.Select(f=>new global::Seamless.Database.Compilation.NativeSourceFile(f.RelativePath,f.Content)).ToArray();
        var published=new global::Seamless.Database.Compilation.PublishedSqlObjects(sources,[]);
        var result=compiled.Emit(stream,manifestResources:[published.AsResource()]);
        Assert.True(result.Success,string.Join("\n",result.Diagnostics.Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error).Take(20)));
        stream.Position=0;
        return context.LoadFromStream(stream);
    }

    private static Assembly CompileNative(AssemblyLoadContext context,GeneratedDatabase generated){
        var sources=generated.Files.Select(static file=>new global::Seamless.Database.Compilation.NativeSourceFile(file.RelativePath,file.Content));
        var snapshot=global::Seamless.Database.Compilation.NativeCompilationSnapshot.Create("native-query-performance",sources);
        var artifact=new global::Seamless.Database.Compilation.NativeDatabaseCompiler().Emit(snapshot);
        Assert.True(!artifact.AssemblyBytes.IsEmpty,string.Join("\n",artifact.Diagnostics));
        using var image=new MemoryStream(artifact.AssemblyBytes.ToArray());
        return context.LoadFromStream(image);
    }


    internal static SortedSet<string> QueryView(Type views,object schemaReader,string name,CancellationToken cancellationToken=default){
        var getter=views.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(method=>method.Name=="get_"+name&&method.GetParameters().Length==1);
        var rows=new SortedSet<string>(StringComparer.Ordinal);
        cancellationToken.ThrowIfCancellationRequested();
        foreach(var row in (System.Collections.IEnumerable)CompiledFixtureCall.Bind(getter,wrapTargetExceptions:false).Invoke(null,[schemaReader])!){
            cancellationToken.ThrowIfCancellationRequested();
            var values=row!.GetType().GetProperties().Where(static property=>property.Name!="EqualityContract").Select(property=>property.GetValue(row)).ToArray();
            rows.Add(SqlRowSet.Key(values));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return rows;
    }
}
