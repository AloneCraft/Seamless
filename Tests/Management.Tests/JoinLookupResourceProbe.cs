using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Execution;
using Seamless.Management;
using TestSeamless;

namespace Test.Management;

/// <summary>同じ公開成果物の通常入口で、全行取得の時間・CPU・メモリを方式別に観測する。</summary>
internal static class JoinLookupResourceProbe{
    private const int WarmupQueries=24;
    private const int QueriesPerWindow=256;
    private static readonly ImportedJoinComparisonMode[] modes=[ImportedJoinComparisonMode.Hash,ImportedJoinComparisonMode.ReservedHash,
        ImportedJoinComparisonMode.ReservedHashInt32,ImportedJoinComparisonMode.PrimaryKey,ImportedJoinComparisonMode.ResidentModel];

    internal static async Task<int> Run(string[] arguments){
        if(!OperatingSystem.IsWindows()){throw new PlatformNotSupportedException("The resource probe uses the Windows process counters.");}
        var composite=arguments is ["composite-prepare" or "composite-matrix" or "composite-sample",..];
        if(arguments is ["prepare" or "composite-prepare",var output]&&Path.IsPathFullyQualified(output)){
            var generated=GenerateFixture();
            var sources=generated.Files.Select(file=>new NativeSourceFile(file.RelativePath,file.Content));
            var artifact=new NativeDatabaseCompiler().Emit(NativeCompilationSnapshot.Create("resident-join-resources",sources));
            if(artifact.AssemblyBytes.IsEmpty){throw new InvalidDataException(string.Join(Environment.NewLine,artifact.Diagnostics));}
            var bytes=artifact.AssemblyBytes.ToArray();
            if(composite){
                WriteNew(output,bytes);
                Console.WriteLine(JsonSerializer.Serialize(new{ArtifactSha256=Convert.ToHexString(SHA256.HashData(bytes))}));
                return 0;
            }
            var basis=await ResidentJoinKernelBenchmark.MeasureAsync(CancellationToken.None).ConfigureAwait(false);
            var basisBytes=JsonSerializer.SerializeToUtf8Bytes(basis);
            WriteNew(output,bytes);
            WriteNew(BasisPath(output),basisBytes);
            Console.WriteLine(JsonSerializer.Serialize(new{
                ArtifactSha256=Convert.ToHexString(SHA256.HashData(bytes)),
                BasisSha256=Convert.ToHexString(SHA256.HashData(basisBytes)),BasisId=basis.ComparisonId
            }));
            return 0;
        }
        var paired=arguments is ["paired",_,_,_];
        var matrix=arguments is ["matrix" or "composite-matrix",_,_,_];
        var compositeSample=arguments is ["composite-sample",_,_,_,_];
        if(paired||matrix){arguments=[..arguments,nameof(ImportedJoinComparisonMode.Hash)];}
        if(arguments is not ["sample" or "paired" or "matrix" or "composite-matrix" or "composite-sample",var path,var seedText,var hitsText,var modeText]
            ||!Path.IsPathFullyQualified(path)||!int.TryParse(seedText,out var seed)||!int.TryParse(hitsText,out var hits)||hits is <1 or >8){
            throw new ArgumentException("Use prepare/composite-prepare <assembly>, sample/composite-sample <assembly> <seed> <hits-per-eight> <mode>, or paired/matrix/composite-matrix <assembly> <seed> <hits-per-eight>.");
        }
        var typedSample=compositeSample&&modeText.EndsWith("Typed",StringComparison.Ordinal);
        var fixedMode=typedSample?modeText[..^"Typed".Length]:modeText;
        if(!Enum.TryParse<ImportedJoinComparisonMode>(fixedMode,out var mode)||!modes.Contains(mode)){
            throw new ArgumentException("The comparison mode is unknown.");
        }
        var definition=GenerateFixture();
        var bytesRead=File.ReadAllBytes(path);
        var basisRead=composite?null:File.ReadAllBytes(BasisPath(path));
        ResidentJoinKernelProfile? residentBasis=null;
        if(basisRead is not null){
            residentBasis=JsonSerializer.Deserialize<ResidentJoinKernelProfile>(basisRead)
                ??throw new InvalidDataException("The calibration basis is missing.");
        }
        using var image=new MemoryStream(bytesRead);
        var targetProperty=composite?"OptimizationDecision.ReservedHash":"OptimizationDecision.ResidentReservedHashInt32";
        var target=ExecutionPlanDocument.Read(image).SelectMany(plan=>plan.Nodes)
            .Single(node=>node.Properties.GetValueOrDefault(targetProperty)=="ReadSnapshot");
        var site=target.Properties["OptimizationDecision.Site"];
        image.Position=0;
        var context=new AssemblyLoadContext(nameof(JoinLookupResourceProbe),true);
        try{
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(definition.TypeNamespace+"."+definition.DatabaseName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1
            }])!;
            IDatabaseImportSource data=composite?new OptimizationDecisionContracts.CompositeJoinSeed(seed,hits):
                new OptimizationDecisionContracts.ResidentModelSeed(seed,hits);
            GeneratedDatabaseLoader.Load(database,definition.Tables,data);
            var query=database.Queries.Single(item=>item.Name=="dbo.Matches");
            var open=query.OpenStageSession!;
            using var session=(DatabaseQueryStageSession)CompiledFixtureCall.Invoke(open.Method,open.Target,[database,CancellationToken.None])!;
            var reference=Read(ImportedJoinComparisonMode.Hash,verify:true);
            ProbeMeasurementMode[] variants=composite?[
                new(ImportedJoinComparisonMode.Hash),new(ImportedJoinComparisonMode.ReservedHash),new(ImportedJoinComparisonMode.ReservedHash,true),
                new(ImportedJoinComparisonMode.PrimaryKey),new(ImportedJoinComparisonMode.PrimaryKey,true)
            ]:modes.Select(candidate=>new ProbeMeasurementMode(candidate)).ToArray();
            var sampleVariant=new ProbeMeasurementMode(mode,typedSample);
            if(!variants.Contains(sampleVariant)){throw new ArgumentException("The comparison mode is unavailable for this fixture.");}
            long warmup=0;
            // 一つの方式のプロセスピークを撮るとき、他方式を何度も実行してヒープを拡張しない。
            ProbeMeasurementMode[] warmVariants=compositeSample?[sampleVariant]:variants;
            foreach(var warmMode in warmVariants){
                for(var repeat=0;repeat<WarmupQueries;repeat++){
                    var reading=Read(warmMode.Mode,verify:false,typed:warmMode.Typed);
                    if(reading.Rows!=reference.Rows||reading.TypedCompositeProbe!=warmMode.Typed){
                        throw new InvalidDataException("The query returned a different count or key path during warmup.");
                    }
                    warmup+=reading.Rows;
                }
            }
            var expected=Read(mode,verify:true,measureBuild:compositeSample,typed:typedSample);
            if(expected.Rows!=512*hits||reference.Rows!=expected.Rows||reference.Digest!=expected.Digest){
                throw new InvalidDataException("The public view output did not match the ordinary hash lookup.");
            }
            if(compositeSample&&(!IsFixedRoute(mode,expected.Route)||expected.TypedCompositeProbe!=typedSample)){
                throw new InvalidDataException("The requested key or fixed route did not take effect.");
            }
            using var process=Process.GetCurrentProcess();
            var created=process.StartTime.ToUniversalTime();
            if(matrix){
                var verified=variants.ToDictionary(candidate=>candidate,candidate=>Read(candidate.Mode,verify:true,measureBuild:true,typed:candidate.Typed));
                foreach(var (candidate, reading) in verified){
                    if(reading.Rows!=reference.Rows||reading.Digest!=reference.Digest||
                        reading.TypedCompositeProbe!=candidate.Typed||
                        candidate.Mode!=ImportedJoinComparisonMode.ResidentModel&&!IsFixedRoute(candidate.Mode,reading.Route)){
                        throw new InvalidDataException($"The fixed route or its result was not verified for {candidate}.");
                    }
                }
                var trials=new List<MatrixTrial>();
                for(var round=0;round<=6;round++){
                    var shift=Math.Max(0,round-1)%variants.Length;
                    var order=variants.Skip(shift).Concat(variants.Take(shift));
                    if(round%2==0){order=order.Reverse();}
                    foreach(var candidate in order){trials.Add(new(round,candidate.Name,MeasureCpu(candidate.Mode,verified[candidate],candidate.Typed)));}
                }
                foreach(var (candidate, reading) in verified){
                    if(Read(candidate.Mode,verify:true,measureBuild:true,typed:candidate.Typed)!=reading){throw new InvalidDataException("The matrix query result changed.");}
                }
                var fastest=trials.Where(trial=>trial.Round>0&&trial.Mode!=nameof(ImportedJoinComparisonMode.ResidentModel))
                    .GroupBy(trial=>trial.Mode).Select(group=>new{Mode=group.Key,Milliseconds=Median(group.Select(TrialMilliseconds))})
                    .OrderBy(item=>item.Milliseconds).First();
                var budget=database.ExecutionResources.Budget;
                Console.WriteLine(JsonSerializer.Serialize(new{
                    ArtifactSha256=Convert.ToHexString(SHA256.HashData(bytesRead)),BasisSha256=basisRead is null?null:Convert.ToHexString(SHA256.HashData(basisRead)),
                    InputSeed=seed,HitsPerEight=hits,OuterRows=4096,InnerRows=64,OperatorId=target.OptimizationOperatorId,
                    LogicalProcessors=Environment.ProcessorCount,Affinity="0x"+process.ProcessorAffinity.ToInt64().ToString("X"),
                    budget.MemoryLimitBytes,budget.TemporaryStorageLimitBytes,FastestFixed=fastest,
                    Modes=verified.Select(pair=>new{
                        Mode=pair.Key.Name,Observation=pair.Value,
                        RelativeDelayPercent=100*(Median(trials.Where(trial=>trial.Round>0&&trial.Mode==pair.Key.Name)
                            .Select(TrialMilliseconds))/fastest.Milliseconds-1)
                    }),Trials=trials
                }));
                return 0;
            }
            if(paired){
                var otherMode=ImportedJoinComparisonMode.ReservedHashInt32;
                var other=Read(otherMode,verify:true);
                if(other.Digest!=reference.Digest||other.Rows!=reference.Rows){throw new InvalidDataException("The paired routes returned different results.");}
                var initialHash=MeasureCpu(ImportedJoinComparisonMode.Hash,reference);
                var initialInt32=MeasureCpu(otherMode,other);
                var pairs=new List<CpuPair>(6);
                for(var round=1;round<=6;round++){
                    if(round%2!=0){
                        var normal=MeasureCpu(ImportedJoinComparisonMode.Hash,reference);
                        var integer=MeasureCpu(otherMode,other);
                        pairs.Add(new(round,"HashFirst",normal,integer));
                    }else{
                        var integer=MeasureCpu(otherMode,other);
                        var normal=MeasureCpu(ImportedJoinComparisonMode.Hash,reference);
                        pairs.Add(new(round,"Int32First",normal,integer));
                    }
                }
                if(Read(ImportedJoinComparisonMode.Hash,verify:true)!=reference||Read(otherMode,verify:true)!=other){
                    throw new InvalidDataException("The paired query output changed.");
                }
                Console.WriteLine(JsonSerializer.Serialize(new{
                    ArtifactSha256=Convert.ToHexString(SHA256.HashData(bytesRead)),BasisSha256=Convert.ToHexString(SHA256.HashData(basisRead!)),
                    InputSeed=seed,HitsPerEight=hits,OperatorId=target.OptimizationOperatorId,Expected=reference,Int32=other,
                    WarmupQueriesPerMode=WarmupQueries,InitialPair=new CpuPair(0,"HashFirst",initialHash,initialInt32),
                    Pairs=pairs,ProcessId=process.Id,LogicalProcessors=Environment.ProcessorCount,
                    Affinity="0x"+process.ProcessorAffinity.ToInt64().ToString("X")
                }));
                return 0;
            }
            var cpu=MeasureCpu(mode,expected,typedSample);
            process.Refresh();
            var workingBefore=process.WorkingSet64;
            var privateBefore=process.PrivateMemorySize64;
            var memoryExecutionId=Guid.NewGuid();
            await using var sampler=new ProcessMetrics(process.Id,created);
            var countedMemoryRows=Consume(mode,expected,QueriesPerWindow,typedSample);
            var memory=await sampler.FinishAsync().ConfigureAwait(false);
            var finalRows=Read(mode,verify:true,measureBuild:compositeSample,typed:typedSample);
            if(finalRows!=expected||cpu.ConsumedRows!=countedMemoryRows||memory.Status!="Available"){
                throw new InvalidDataException("Resource observations or the repeated result could not be verified: "+memory.Reason);
            }
            process.Refresh();
            Console.WriteLine(JsonSerializer.Serialize(new{
                ArtifactSha256=Convert.ToHexString(SHA256.HashData(bytesRead)),BasisSha256=basisRead is null?null:Convert.ToHexString(SHA256.HashData(basisRead)),
                target.OptimizationOperatorId,InputSeed=seed,HitsPerEight=hits,
                OuterRows=4096,InnerRows=64,Expected=expected,Mode=sampleVariant.Name,WarmupQueriesPerMode=WarmupQueries,WarmupRows=warmup,
                database.ExecutionResources.Budget.MemoryLimitBytes,database.ExecutionResources.Budget.TemporaryStorageLimitBytes,
                Cpu=cpu,
                Memory=new{ExecutionId=memoryExecutionId,Executions=QueriesPerWindow,ConsumedRows=countedMemoryRows,WorkingSetBeforeBytes=workingBefore,
                    PrivateBytesBefore=privateBefore,memory.WorkingSetObservedPeak,memory.PrivateBytesObservedPeak,
                    ProcessLifetimePeakWorkingSetBytes=process.PeakWorkingSet64,Boundary="SampledProcessDuringFullEnumerationWithoutDigest"},
                ProcessId=process.Id,ProcessCreatedUtc=created,LogicalProcessors=Environment.ProcessorCount,
                Affinity="0x"+process.ProcessorAffinity.ToInt64().ToString("X"),ResidentBasisId=residentBasis?.ComparisonId
            }));
            return 0;

            CpuWindow MeasureCpu(ImportedJoinComparisonMode comparisonMode,Reading verified,bool typed=false){
                process.Refresh();
                var execution=Guid.NewGuid();
                var cpuBefore=process.TotalProcessorTime;
                var window=Stopwatch.GetTimestamp();
                var allocationBefore=GC.GetAllocatedBytesForCurrentThread();
                var cpuRows=Consume(comparisonMode,verified,QueriesPerWindow,typed);
                var allocated=GC.GetAllocatedBytesForCurrentThread()-allocationBefore;
                var elapsed=Stopwatch.GetElapsedTime(window).TotalMilliseconds;
                var cpuMilliseconds=(process.TotalProcessorTime-cpuBefore).TotalMilliseconds;
                return new(execution,QueriesPerWindow,elapsed,cpuMilliseconds,cpuMilliseconds/QueriesPerWindow,allocated,cpuRows);
            }

            long Consume(ImportedJoinComparisonMode comparisonMode,Reading verified,int executions,bool typed=false){
                long rows=0;
                for(var index=0;index<executions;index++){
                    var actual=Read(comparisonMode,verify:false,typed:typed);
                    if(actual.Rows!=verified.Rows||actual.Route!=verified.Route||actual.OperatorId!=verified.OperatorId||
                        actual.ReservedBytes!=verified.ReservedBytes||actual.TypedCompositeProbe!=verified.TypedCompositeProbe){
                        throw new InvalidDataException("The selected route, reservation or row count changed inside the measurement window.");
                    }
                    rows+=actual.Rows;
                }
                return rows;
            }

            Reading Read(ImportedJoinComparisonMode comparisonMode,bool verify,bool measureBuild=false,bool typed=false){
                using var comparison=ImportedJoinComparison.Begin(site,comparisonMode,measureCalibrationInput:false,
                    residentKernelProfile:comparisonMode==ImportedJoinComparisonMode.ResidentModel?residentBasis:null,measureLookupBuild:measureBuild,
                    useTypedCompositeProbe:typed);
                using var digest=verify?IncrementalHash.CreateHash(HashAlgorithmName.SHA256):null;
                long rows=0;
                Span<byte> length=stackalloc byte[sizeof(int)];
                if(session.ExecuteFinal([]) is not IEnumerable result){throw new InvalidDataException("The view result is not enumerable.");}
                foreach(var row in SqlProjection.ReadSqlRows(result)){
                    if(digest is not null){
                        var encoded=JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType());
                        BinaryPrimitives.WriteInt32LittleEndian(length,encoded.Length);
                        digest.AppendData(length);
                        digest.AppendData(encoded);
                    }
                    rows++;
                }
                if(comparison.ActualRoute is not{} route||comparison.ActualOperatorId!=target.OptimizationOperatorId){
                    throw new InvalidDataException("The sampled query did not execute the selected operator.");
                }
                return new(rows,route.ToString(),comparison.ActualOperatorId,comparison.ReservedHashBytes,
                    digest is null?null:Convert.ToHexString(digest.GetHashAndReset())){
                    LookupArrayPayloadBytes=comparison.LookupArrayPayloadBytes,
                    SelectedRoute=comparison.ResidentDecision?.SelectedRoute,
                    TypedCompositeProbe=comparison.UsedTypedCompositeProbe
                };
            }
        }finally{
            context.Unload();
        }

        GeneratedDatabase GenerateFixture()=>composite?OptimizationDecisionContracts.GenerateCompositeJoinView():
            OptimizationDecisionContracts.GenerateTwoJoinView();
    }

    private static string BasisPath(string path)=>path+".profile.json";
    private static void WriteNew(string path,byte[] bytes){
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        stream.Write(bytes);
    }

    private static bool IsFixedRoute(ImportedJoinComparisonMode mode,string route)=>mode switch{
        ImportedJoinComparisonMode.Hash=>route==nameof(ImportedJoinLookupRoute.HashComparison),
        ImportedJoinComparisonMode.ReservedHash=>route==nameof(ImportedJoinLookupRoute.HashReserved),
        ImportedJoinComparisonMode.ReservedHashInt32=>route==nameof(ImportedJoinLookupRoute.HashReservedInt32),
        ImportedJoinComparisonMode.PrimaryKey=>route==nameof(ImportedJoinLookupRoute.PrimaryKey),
        _=>false
    };

    private static double TrialMilliseconds(MatrixTrial trial)=>trial.Window.ElapsedMilliseconds/trial.Window.Executions;

    private static double Median(IEnumerable<double> samples){
        var sorted=samples.Order().ToArray();
        return (sorted[(sorted.Length-1)/2]+sorted[sorted.Length/2])/2;
    }

    private readonly record struct Reading(long Rows,string Route,int? OperatorId,long? ReservedBytes,string? Digest){
        public long? LookupArrayPayloadBytes{get;init;}
        public string? SelectedRoute{get;init;}
        public bool TypedCompositeProbe{get;init;}
    }
    private sealed record CpuWindow(Guid ExecutionId,int Executions,double ElapsedMilliseconds,double TotalCpuMilliseconds,
        double ProcessCpuMillisecondsPerExecution,long ThreadAllocatedBytes,long ConsumedRows){
        public string Boundary=>"FullEnumerationWithoutDigest";
    }
    private sealed record CpuPair(int Round,string Order,CpuWindow Hash,CpuWindow ReservedInt32);
    private sealed record MatrixTrial(int Round,string Mode,CpuWindow Window);
    private readonly record struct ProbeMeasurementMode(ImportedJoinComparisonMode Mode,bool Typed=false){
        public string Name=>this.Typed?this.Mode+"Typed":this.Mode.ToString();
    }
}
