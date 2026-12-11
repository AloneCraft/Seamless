using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class RelationalConversionPerformance{
#if DEBUG
    private const string HostBuild="Debug";
#else
    private const string HostBuild="Release";
#endif
    private const string View="Person.vStateProvinceCountryRegion";
    private const int Warmup=4,Repetitions=12,ExecutionsPerSample=6;
    private static readonly DateTime FixedDate=new(2001,1,1);
    private static readonly string[] ResultColumns=[
        "StateProvinceID","StateProvinceCode","IsOnlyStateProvinceFlag","StateProvinceName",
        "TerritoryID","CountryRegionCode","CountryRegionName"
    ];

    [RelationalPerformanceFact]
    [Trait("Category","Performance")]
    public void ComparePublishedAdventureWorksViewsUsingSyntheticRows(){
        var generations=Environment.GetEnvironmentVariable("SEAMLESS_REL_PERF_GENERATIONS")!;
        var output=Environment.GetEnvironmentVariable("SEAMLESS_REL_PERF_OUTPUT")!;
        Directory.CreateDirectory(output);
        var results=new List<Comparison>();
        Definition[] definitions=[];
        foreach(var regionCount in new[]{64,4096}){
            var caseRoot=Path.Combine(output,"countries-"+regionCount);
            using var source=new Variant(generations,"AdventureWorks2016",caseRoot);
            using var target=new Variant(generations,"AdventureWorks2016Rel",caseRoot);
            definitions=[source.Info,target.Info];
            source.InsertCountries(regionCount);
            target.InsertCountries(regionCount);
            var previous=0;
            foreach(var matches in new[]{0,128,2048}){
                source.InsertProvinces(regionCount,previous,matches);
                target.InsertProvinces(regionCount,previous,matches);
                previous=matches;
                var oldRows=source.ReadRows();
                var newRows=target.ReadRows();
                Assert.Equal(matches,oldRows.Length);
                Assert.Equal(matches,newRows.Length);
                Assert.Equal(oldRows,newRows);
                Assert.Equal(Enumerable.Range(1,matches),oldRows.Select(row=>row.Id));
                var samples=MeasurePair(source,target,matches);
                results.Add(new(regionCount,matches,samples.Before,samples.After));
            }
        }
        using var process=Process.GetCurrentProcess();
        var affinity=OperatingSystem.IsWindows()||OperatingSystem.IsLinux()?(long?)process.ProcessorAffinity.ToInt64():null;
        var report=new PerformanceReport(HostBuild,RuntimeInformation.FrameworkDescription,RuntimeInformation.OSDescription,Environment.ProcessorCount,
            affinity,Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),Stopwatch.Frequency,View,Warmup,Repetitions,ExecutionsPerSample,definitions,results);
        File.WriteAllText(Path.Combine(output,"comparison.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
    }

    private static (Sample[] Before,Sample[] After) MeasurePair(Variant source,Variant target,int matches){
        for(var i=0;i<Warmup;i++){
            Assert.Equal(matches,source.CountRows());
            Assert.Equal(matches,target.CountRows());
        }
        var before=new Sample[Repetitions];
        var after=new Sample[Repetitions];
        for(var i=0;i<Repetitions;i++){
            if((i&1)==0){
                before[i]=Measure(source,matches);
                after[i]=Measure(target,matches);
            }else{
                after[i]=Measure(target,matches);
                before[i]=Measure(source,matches);
            }
        }
        return (before,after);
    }

    private static Sample Measure(Variant variant,int expected){
        var rows=0;
        var allocated=GC.GetAllocatedBytesForCurrentThread();
        var start=Stopwatch.GetTimestamp();
        for(var i=0;i<ExecutionsPerSample;i++){rows+=variant.CountRows();}
        var elapsed=Stopwatch.GetTimestamp()-start;
        var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
        Assert.Equal(expected*ExecutionsPerSample,rows);
        return new(elapsed,bytes,rows);
    }

    private sealed record Definition(string Name,string EntryType,string BundleSha256,string AssemblySha256,string QueryEntry,bool RelationalDefinition);
    private sealed record Comparison(int Countries,int MatchedRows,Sample[] Before,Sample[] After);
    private sealed record Sample(long Ticks,long AllocatedBytes,int Rows);
    private sealed record PerformanceReport(string HostBuild,string Runtime,string OS,int Processors,long? Affinity,string? TieredCompilation,long TimerFrequency,string View,
        int Warmup,int Repetitions,int ExecutionsPerSample,Definition[] Definitions,List<Comparison> Cases);
    private sealed record ViewRow(int Id,string Code,bool OnlyState,string StateName,int Territory,string CountryCode,string CountryName);

    private sealed class Variant:IDisposable{
        private readonly CapturedSourceBuild build;
        private readonly ManagedLoadContext context;
        private readonly DatabaseContainer database;
        private readonly InProcessDatabaseAdapter adapter;
        private readonly SessionContext session;
        private readonly DatabaseQuery view;
        private readonly PropertyInfo[] columns;
        private readonly Func<object?,int> count;
        internal Definition Info{get;}

        internal Variant(string generations,string name,string tempRoot){
            var directory=Path.Combine(generations,name,"v000001");
            var manifest=JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(Path.Combine(directory,"manifest.json")),ManagementJson.Options)!;
            Assert.Equal(1,manifest.PublishedVersion);
            Assert.Equal(name,manifest.Definition.Database);
            var recorded=Assert.IsType<SourceProjectBuild>(manifest.ImportedBuild);
            Assert.Equal(manifest.Sha256,recorded.BundleHash);
            Assert.Equal(manifest.ReadDefinition(directory).Hash(),recorded.DefinitionHash);
            this.build=SourceBuildArtifactStore.ReadGeneration(recorded,directory,Path.ChangeExtension(manifest.SourceFile,".dll"));
            this.context=new(imported:this.build);
            var entry=manifest.Definition.EntryType;
            var bytes=this.build.AssemblyBytes;
            var sha=Convert.ToHexString(SHA256.HashData(bytes));
            Assert.Equal(recorded.AssemblySha256,sha,ignoreCase:true);
            using var image=new MemoryStream(bytes,false);
            var assembly=this.context.LoadFromStream(image);
            var type=assembly.GetType(entry,throwOnError:true)!;
            var options=DatabaseContainerOptions.OnStorage(Path.Combine(tempRoot,name)) with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=1024,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
                ManagedMemoryLimitBytes=2L<<30,TemporaryDirectory=Path.Combine(tempRoot,"temp",name),MaximumQueryWorkers=1
            };
            this.database=(DatabaseContainer)Activator.CreateInstance(type,options)!;
            this.adapter=new(this.database);
            this.session=new(1,name);
            this.view=Assert.Single(this.database.Queries,query=>query.Name==View);
            Assert.Empty(this.view.Parameters);
            this.columns=ResultColumns.Select(column=>this.view.ResultType.GetProperty(column)??throw new InvalidDataException(column)).ToArray();
            this.count=(Func<object?,int>)typeof(Variant).GetMethod(nameof(EnumerateCount),BindingFlags.NonPublic|BindingFlags.Static)!
                .MakeGenericMethod(this.view.ResultType).CreateDelegate(typeof(Func<object?,int>));
            var relational=Assert.Single(Seamless.Management.Server.NativeCatalog.Read(type,null),item=>item.Details.Object.Id==View).Details.Object.UsesRelation;
            this.Info=new(name,entry,recorded.BundleHash,sha,this.view.Name,relational);
            Assert.Equal(name=="AdventureWorks2016Rel",relational);
            var scalar=Assert.Single(this.database.Queries,query=>query.Name=="dbo.ufnGetAccountingStartDate");
            using var value=scalar.Execute(this.database);
            Assert.Equal(new DateTime(2003,7,1),Assert.IsType<DateTime>(value.Value));
        }

        internal void InsertCountries(int regionCount)=>Write(()=>{
            for(var i=0;i<regionCount;i++){
                Insert("Person","CountryRegion",new(){["CountryRegionCode"]=Code(i),["Name"]="Region "+Code(i),["ModifiedDate"]=FixedDate});
            }
            Insert("Sales","SalesTerritory",new(){
                ["TerritoryID"]=1,["Name"]="Synthetic territory",["CountryRegionCode"]=Code(0),["Group"]="Synthetic",
                ["SalesYTD"]=0m,["SalesLastYear"]=0m,["CostYTD"]=0m,["CostLastYear"]=0m,
                ["rowguid"]=new Guid(1,0,0,new byte[8]),["ModifiedDate"]=FixedDate
            });
        });

        internal void InsertProvinces(int regions,int previous,int count)=>Write(()=>{
            for(var i=previous;i<count;i++){
                Insert("Person","StateProvince",new(){
                    ["StateProvinceID"]=i+1,["StateProvinceCode"]=Code(i),["CountryRegionCode"]=Code(i%regions),
                    ["IsOnlyStateProvinceFlag"]=false,["Name"]="Province "+Code(i),["TerritoryID"]=1,
                    ["rowguid"]=new Guid(i+1,0,0,new byte[8]),["ModifiedDate"]=FixedDate
                });
            }
        });

        private void Write(Action write){
            this.adapter.BeginTransaction(this.session);
            try{write();this.adapter.CommitTransaction(this.session);}
            catch{this.adapter.RollbackTransaction(this.session);throw;}
        }

        private void Insert(string schema,string table,Dictionary<string,object?> values){
            var metadata=this.adapter.FindTable(schema+"."+table)??throw new InvalidDataException(schema+"."+table);
            this.adapter.ExecuteInsert(metadata.IdentifierKey,values,this.session);
        }

        private static string Code(int value){
            const string digits="0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            return string.Concat(digits[value/(36*36)],digits[value/36%36],digits[value%36]);
        }

        internal int CountRows(){
            using var rows=this.view.Execute(this.database);
            return this.count(rows.Value);
        }

        private static int EnumerateCount<TRow>(object? value){
            var result=0;
            foreach(var row in (IEnumerable<TRow>)value!){result++;}
            return result;
        }

        internal ViewRow[] ReadRows(){
            using var result=this.view.Execute(this.database);
            return ((IEnumerable)result.Value!).Cast<object>().Select(row=>new ViewRow(
                (int)this.columns[0].GetValue(row)!,(string)this.columns[1].GetValue(row)!,(bool)this.columns[2].GetValue(row)!,
                (string)this.columns[3].GetValue(row)!,(int)this.columns[4].GetValue(row)!,
                (string)this.columns[5].GetValue(row)!,(string)this.columns[6].GetValue(row)!
            )).OrderBy(row=>row.Id).ToArray();
        }

        public void Dispose(){
            this.session.Dispose();
            this.database.Dispose();
            this.context.Unload();
            this.build.Dispose();
        }
    }
}

internal sealed class RelationalPerformanceFactAttribute:FactAttribute{
    public RelationalPerformanceFactAttribute(){
        if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEAMLESS_REL_PERF_GENERATIONS"))||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEAMLESS_REL_PERF_OUTPUT"))){
            this.Skip="公開 DLL と出力先を SEAMLESS_REL_PERF_GENERATIONS と SEAMLESS_REL_PERF_OUTPUT で指定してください。";
        }
    }
}
