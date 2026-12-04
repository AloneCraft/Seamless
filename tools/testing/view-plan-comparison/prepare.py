"""Prepare an isolated run using the same frozen DLLs and launcher as the one-CPU DW comparison."""
import argparse
import csv
import json
import re
from pathlib import Path

repo = Path(__file__).resolve().parents[3]
scripts = Path(__file__).resolve().parent
matrix = repo / "bin/native-query-matrix-flinq-v1/sql2025-matrix-v1"
prior = repo / "bin/dw2016-sql-remeasure-20261203"
frozen = Path("F:/Seamless/calibration11-query-20261202-v1/app")
template = matrix / "constrained-matrix-v1"
lookup_view_filters = {
    "calibration-lookup": '"PrimaryKeyLookupSmall" or "PrimaryKeyLookupBoundary" or "PrimaryKeyLookupAll"',
    "calibration-inner-lookup": '"InnerLookupSmall" or "InnerLookupBoundary" or "InnerLookupAll"',
    "calibration-physical-lookup": '"InnerPointSmallInput" or "InnerPointBoundaryInput" or "InnerLookupAll"',
    "calibration-automatic-lookup": '"InnerPointSmallInput" or "InnerPointBoundaryInput" or "InnerLookupAll" or "InnerLookupRight32" or "InnerLookupRight1024" or "InnerLookupRight32768"',
    "calibration-hash-check": '"InnerLookupRight32" or "InnerLookupRight1024"',
    "calibration-suppliers": '"Suppliers"',
    "calibration-right-lookup": '"RightOuterPrimaryKey" or "LeftOuterPrimaryKeyMirror"',
    "calibration-binary-placement": '"HashPlacementSparseProbes" or "HashPlacementRepeatedProbes"',
}

def replace(text, old, new):
    if text.count(old) != 1:
        raise ValueError(f"Source template has changed: {old!r}")
    return text.replace(old, new)

def main(stage, run):
    if not re.fullmatch(r"[a-z0-9-]+", run):
        raise ValueError("Use a new lowercase run name")
    work = repo / "bin" / run
    work.mkdir(exist_ok=False)
    with (matrix / "acceptance-integrated-v2/accepted-versus-baseline.csv").open(encoding="utf-8-sig") as src:
        records = list(csv.DictReader(src))
        if len({r["database"] for r in records}) != 14:
            raise ValueError("Incomplete database inventory")
        views = [[r["database"], *r["query"].split(".", 1)] for r in records if r["workload"] == "view"]
    if len(views) != 145 or len(set(map(tuple, views))) != 145:
        raise ValueError("Incomplete view inventory")
    (work / "views.json").write_text(json.dumps(views), encoding="utf-8")
    if stage == "calibration-standard-regression":
        scans = [[r["database"], *r["query"].split(".", 1)] for r in records if r["workload"] == "base-table"]
        if len(scans) != 15 or len(set(map(tuple, scans))) != len(scans) or len({r[0] for r in scans + views}) != 14:
            raise ValueError("Incomplete standard regression inventory")
        (work / "standard-scans.json").write_text(json.dumps(scans), encoding="utf-8")
    rsp = (template / "compiler.rsp").read_text(encoding="utf-8-sig").splitlines()
    refs = []
    for line in rsp:
        if not line.startswith("-reference:"):
            continue
        path = Path(line[len("-reference:"):].strip('"'))
        if "Microsoft.NETCore.App.Ref" not in path.parts:
            path = frozen / path.name
        if not path.is_file():
            raise FileNotFoundError(path)
        refs.append(f'-reference:"{path}"')
    if stage == "sql":
        inputs = [scripts / "SqlPlans.cs"]
    else:
        cs = (template / "ConstrainedMatrix.cs").read_text(encoding="utf-8-sig")
        cs = replace(cs, "Environment.ProcessorCount!=4", "Environment.ProcessorCount!=1")
        cs = replace(cs, "result.GetInt32(1)!=4||result.GetInt32(2)!=4", "result.GetInt32(1)!=1||result.GetInt32(2)!=1")
        if stage == "calibration-standard-regression":
            anchor = "            var failures=new List<string>();"
            cs = replace(cs, anchor, """            var requiredScans=ReadRoster("standard-scans.json");
            var requiredViews=ReadRoster("views.json");
            if(requiredScans.Count+requiredViews.Count==0||
                !requiredScans.IsSubsetOf(scans.Select(scan=>(scan.SourceSchema,scan.SourceTable)))||
                !requiredViews.IsSubsetOf(generated.Views.Select(view=>(view.SourceSchema,view.SourceName)))){
                throw new InvalidDataException($"Missing standard regression workloads for {name}.");
            }
            Record($"standard-regression scans={requiredScans.Count} views={requiredViews.Count}");
            HashSet<(string Schema,string Name)> ReadRoster(string file)=>global::System.Text.Json.JsonSerializer
                .Deserialize<string[][]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,file)))!
                .Where(entry=>entry[0]==name).Select(entry=>(entry[1],entry[2])).ToHashSet();
""" + anchor)
            cs = replace(cs, "foreach(var scan in namedQuery is null?scans:[])",
                         "foreach(var scan in scans.Where(scan=>requiredScans.Contains((scan.SourceSchema,scan.SourceTable))))")
            cs = replace(cs, "foreach(var view in generated.Views)",
                         "foreach(var view in generated.Views.Where(view=>requiredViews.Contains((view.SourceSchema,view.SourceName))))")
        else:
            cs = replace(cs, "foreach(var scan in namedQuery is null?scans:[])", "foreach(var scan in scans.Take(0))")
        if stage in ("calibration-fixture", "calibration-product", "calibration-expanded-predicate", "calibration-correlated-count", *lookup_view_filters):
            anchor = "        await new TranslatedViewImport().MeasureNativeDatabase(selected);"
            cs = replace(cs, anchor, r'''
        if (selected != "校正確認用") throw new InvalidOperationException("Unexpected calibration fixture.");
        AppContext.SetSwitch("Seamless.SqlTranslation.CompareEarlyIntegerJoinPredicate",
            Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_PREDICATE")=="enabled");
        AppContext.SetSwitch("Seamless.FLinq.CompareImportedJoinPrimaryKey",
            Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_LOOKUP")=="enabled");
        options.InitialCatalog="master";
        using (var setup=new SqlConnection(options.ConnectionString)){
            await setup.OpenAsync();
            var script=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"calibration-database.sql"));
            foreach(var batch in global::System.Text.RegularExpressions.Regex.Split(script,@"(?m)^GO[ \t]*\r?$")){
                if(string.IsNullOrWhiteSpace(batch))continue;
                using var command=setup.CreateCommand();
                command.CommandTimeout=120;
                command.CommandText=batch;
                await command.ExecuteNonQueryAsync();
            }
        }
''' + anchor)
            if stage == "calibration-binary-placement":
                cs = replace(cs, anchor, anchor + r'''
        options.InitialCatalog=selected;
        var placement=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"binary-placement");
        Directory.CreateDirectory(placement);
        BinaryLookupPlacementMeasurements.Run(options.ConnectionString,placement);
''')
            if stage == "calibration-suppliers":
                cs=replace(cs,'selected != "校正確認用"','selected != "WideWorldImporters"')
                start=cs.index('        options.InitialCatalog="master";',cs.index("Unexpected calibration fixture"))
                end=cs.index(anchor,start)
                cs=cs[:start]+'        AppContext.SetSwitch("Seamless.SqlTranslation.CompareImportedLeftPrimaryKey",true);'+chr(10)+cs[end:]
            cs = replace(cs, "!verifyOnly&&iteration<=6", "!verifyOnly&&iteration<=8")
            catalog_anchor = "        var generated=CSharpDatabaseGenerator.Generate(catalog,import);"
            cs = replace(cs, catalog_anchor, catalog_anchor + '''
        File.WriteAllText(Path.Combine(directory,"compatibility.json"),
            global::System.Text.Json.JsonSerializer.Serialize(generated.Compatibility));''')
            cs = replace(cs, "foreach(var view in generated.Views){",
                         '''foreach(var view in generated.Views){
                        var include=Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_VIEWS");
                        if(include is not null&&!include.Split(',',StringSplitOptions.TrimEntries).Contains(view.SourceName,StringComparer.Ordinal)){continue;}''')
            if stage in ("calibration-product","calibration-expanded-predicate"):
                cs = replace(cs, "foreach(var view in generated.Views){",
                             'foreach(var view in generated.Views.Where(v=>v.SourceName is "EarlyPredicateSelective" or "EarlyPredicateBoundary" or "EarlyPredicateAll")){')
                anchor = "        var generated=CSharpDatabaseGenerator.Generate(catalog,import);"
                cs = replace(cs, anchor, anchor + r'''
        File.WriteAllLines(Path.Combine(directory,"predicate-input.cs"),generated.Files.SelectMany(f=>f.Content.Split('\n'))
            .Where(line=>line.Contains("EarlyPredicate",StringComparison.Ordinal)&&line.Contains("=>",StringComparison.Ordinal)));''')
            if stage in lookup_view_filters:
                filter_expression=f"v.SourceName is {lookup_view_filters[stage]}"
                if stage=="calibration-right-lookup":
                    filter_expression=f'''({filter_expression})||
                        (Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_LOOKUP")=="disabled"
                         &&v.SourceName is ("FullOuterPrimaryKeyEquivalent" or "CompositePrimaryKeyFull" or "CompositePrimaryKeyPrefixOnly"))'''
                cs = replace(cs, "foreach(var view in generated.Views){",
                             f"foreach(var view in generated.Views.Where(v=>{filter_expression})){{")
                if stage in ("calibration-automatic-lookup","calibration-suppliers","calibration-hash-check","calibration-right-lookup"):
                    anchor = "                long lastSqlRows=0;"
                    cs = replace(cs, anchor, anchor + r"""
                if(Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_LOOKUP")=="automatic"){
                    string[] sites;
                    using(var routeProfile=global::Seamless.Execution.QueryProfiler.Begin()){
                        var viewName=workload;
                        workload=viewName+".calibration-probe";
                        var expectedProbeRows=MeasureSql(0);
                        Assert.Equal(expectedProbeRows,await MeasureNative(0,null));
                        workload=viewName;
                        sites=routeProfile.Complete().OptimizationDecisions!.Decisions.Where(d=>d.Kind=="JoinLookup").Select(d=>d.Site!).ToArray();
                        if(sites.Length==0){throw new InvalidOperationException("The normal query did not expose a lookup site.");}
                    }
                    var calibrate=typeof(DatabaseQuery).Assembly.GetType("Seamless.Database.DatabaseJoinBenchmark",true)!.GetMethod("Calibrate")!;
                    Func<object?,ReadOnlyMemory<byte>> encode=row=>global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType());
                    var calibrateCall=CompiledFixtureCall.Bind(calibrate,wrapTargetExceptions:false);
                    var calibration=sites.ToDictionary(site=>site,site=>calibrateCall.Invoke(null,[query!,database,site,encode,CancellationToken.None]));
                    File.WriteAllText(Path.Combine(directory,workload+".calibration-trials.json"),
                        global::System.Text.Json.JsonSerializer.Serialize(calibration));
                }""")
                anchor = "                Assert.True(comparison.Equal,comparison.Reason);"
                cs = replace(cs, anchor, anchor + '''
                using(var profile=global::Seamless.Execution.QueryProfiler.Begin()){
                    Assert.Equal(lastSqlRows,await MeasureNative(9,null));
                    var decisions=profile.Complete().OptimizationDecisions;
                    File.WriteAllText(Path.Combine(directory,workload+".lookup-routes.json"),
                        global::System.Text.Json.JsonSerializer.Serialize(decisions));
                }
                await ProfileNative(lastSqlRows);''')
                if stage == "calibration-hash-check":
                    anchor = "                await ProfileNative(lastSqlRows);"
                    extra = (scripts / "HashCalibrationProbe.template").read_text(encoding="utf-8")
                    cs = replace(cs, anchor, anchor + "\n" + extra)
            if stage == "calibration-correlated-count":
                cs=replace(cs,"Seamless.SqlTranslation.CompareEarlyIntegerJoinPredicate",
                           "Seamless.SqlTranslation.CompareCorrelatedIntegerCount")
                cs=replace(cs,"foreach(var view in generated.Views){",
                           'foreach(var view in generated.Views.Where(v=>v.SourceName=="CorrelatedAggregate")){')
                anchor="                Assert.True(comparison.Equal,comparison.Reason);"
                cs=replace(cs,anchor,anchor+"""
                using(var profile=global::Seamless.Execution.QueryProfiler.Begin()){
                    Assert.Equal(lastSqlRows,await MeasureNative(9,null));
                    File.WriteAllText(Path.Combine(directory,workload+".lookup-routes.json"),
                        global::System.Text.Json.JsonSerializer.Serialize(profile.Complete().OptimizationDecisions));
                }
                await ProfileNative(lastSqlRows);""")
            if stage == "calibration-expanded-predicate":
                cs=cs.replace("EarlyPredicate","ExpandedPredicate")
                cs=replace(cs,"Seamless.SqlTranslation.CompareEarlyIntegerJoinPredicate",
                           "Seamless.SqlTranslation.CompareExpandedViewPredicate")
                anchor = "                Assert.True(comparison.Equal,comparison.Reason);"
                cs = replace(cs,anchor,anchor+"\n                await ProfileNative(lastSqlRows);")
        if stage in ("calibration-standard-regression","calibration-standard-measure"):
            anchor = "                Assert.True(comparison.Equal,comparison.Reason);"
            cs = replace(cs,anchor,anchor+"""
                if(query is not null){
                    using var profile=global::Seamless.Execution.QueryProfiler.Begin();
                    Assert.Equal(comparison.ActualRows,await MeasureNative(0,null));
                    File.WriteAllText(Path.Combine(directory,workload+".lookup-routes.json"),
                        global::System.Text.Json.JsonSerializer.Serialize(profile.Complete().OptimizationDecisions));
                }
""")
        if stage == "calibration-standard-measure":
            cs=replace(cs,"!verifyOnly&&iteration<=6","!verifyOnly&&iteration<=8")
            cs=replace(cs,"Assert.Equal(comparison.ActualRows,await MeasureNative(0,null));",
                          "Assert.Equal(comparison.ActualRows,await MeasureNative(9,null));")
            anchor='        Record($"database name={name}");'
            initialization=(scripts/"StandardCalibrationRoster.template").read_text(encoding="utf-8")
            cs=replace(cs,anchor,anchor+"\n"+initialization)
            anchor="                    foreach(var view in generated.Views){"
            cs=replace(cs,anchor,anchor+'''
                        if(!standardViews.Contains((view.SourceSchema,view.SourceName))){continue;}''')
            anchor="                long lastSqlRows=0;"
            calibration=(scripts/"StandardCalibrationTrials.template").read_text(encoding="utf-8")
            cs=replace(cs,anchor,anchor+"\n"+calibration)
            anchor="                if(!spillScan){"
            cs=replace(cs,anchor,anchor+'''
                    if(!standardViews.IsSubsetOf(generated.Views.Select(view=>(view.SourceSchema,view.SourceName)))){
                        throw new InvalidOperationException("The generated project lacks a standard view.");
                    }''')
            anchor="global::System.Text.Json.JsonSerializer.Serialize(profile.Complete().OptimizationDecisions));\n                }"
            cs=replace(cs,anchor,anchor+"\n                await ProfileNative(comparison.ActualRows);")
        if stage == "calibration-dw-predicate":
            cs = replace(cs,"                var rowCountsMatch=true;",'''                if(Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_PREDICATE")=="automatic"){
                    var calibration=ExpandedViewPredicateCalibration.Calibrate(query!,database,row=>
                        global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row,row!.GetType()));
                    File.WriteAllText(Path.Combine(directory,workload+".calibration-trials.json"),
                        global::System.Text.Json.JsonSerializer.Serialize(calibration));
                }
                var rowCountsMatch=true;''')
            cs = replace(cs,"        await new TranslatedViewImport().MeasureNativeDatabase(selected);", '''        AppContext.SetSwitch("Seamless.SqlTranslation.CompareExpandedViewPredicate",
            Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_PREDICATE")=="enabled");
        await new TranslatedViewImport().MeasureNativeDatabase(selected);''')
            cs = replace(cs,"foreach(var view in generated.Views){",
                'foreach(var view in generated.Views.Where(view=>view.SourceSchema=="dbo"&&view.SourceName=="vAssocSeqLineItems")){')
            cs = replace(cs,"!verifyOnly&&iteration<=6","!verifyOnly&&iteration<=8")
            cs = replace(cs,'                Assert.True(comparison.Equal,comparison.Reason);', '''                Assert.True(comparison.Equal,comparison.Reason);
                using(var profile=global::Seamless.Execution.QueryProfiler.Begin()){
                    Assert.Equal(comparison.ExpectedRows,await MeasureNative(9,null));
                    File.WriteAllText(Path.Combine(directory,workload+".lookup-routes.json"),
                        global::System.Text.Json.JsonSerializer.Serialize(profile.Complete().OptimizationDecisions));
                }''')
        if stage == "calibration-dw-eligibility":
            anchor = "        var generated=CSharpDatabaseGenerator.Generate(catalog,import);"
            cs = replace(cs, anchor, r"""
        const string predicateSwitch="Seamless.SqlTranslation.CompareExpandedViewPredicate";
        AppContext.TryGetSwitch(predicateSwitch,out var originalPredicateSwitch);
        AppContext.SetSwitch(predicateSwitch,false);
        var generated=CSharpDatabaseGenerator.Generate(catalog,import);
        try{
            AppContext.SetSwitch(predicateSwitch,true);
            var candidate=CSharpDatabaseGenerator.Generate(catalog,import);
            const string marker="> vAssocSeqLineItems=>";
            string Body(GeneratedDatabase source)=>source.Files.SelectMany(file=>file.Content.Split((char)10))
                .Single(line=>line.Contains(marker,StringComparison.Ordinal));
            var originalBody=Body(generated);
            var candidateBody=Body(candidate);
            File.WriteAllText(Path.Combine(directory,"fiscal-disabled.cs"),originalBody);
            File.WriteAllText(Path.Combine(directory,"fiscal-enabled.cs"),candidateBody);
            File.WriteAllText(Path.Combine(directory,"eligibility.json"),global::System.Text.Json.JsonSerializer.Serialize(new{
                database=name,changed=originalBody!=candidateBody,nativeView=marker,
                clockGuard=candidateBody.Contains("CanUseDefaultDateTimeForPredicatePushdown",StringComparison.Ordinal),
                calendarInputFiltered=candidateBody.Contains(".DimDate.Where(",StringComparison.Ordinal),
                automaticCondition=originalBody.Contains(".__ChooseExpandedPredicate(",StringComparison.Ordinal),
                generatedAssembly=typeof(DatabaseQuery).Assembly.ManifestModule.ModuleVersionId
            }));
        }finally{AppContext.SetSwitch(predicateSwitch,originalPredicateSwitch);}
        _=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new FiscalPredicateEvidence(directory)));
        if(Environment.GetEnvironmentVariable("SEAMLESS_DW_PREDICATE_ELIGIBILITY")=="1"){return;}
""")
        if stage in ("io","calibrated-all","sites","aligned"):
            if stage=="io":
                cs=replace(cs,"!verifyOnly&&iteration<=6","!verifyOnly&&iteration==0")
            previous=(matrix/"adventureworks-join-stages-v1/JoinDiagnostics.cs").read_text(encoding="utf-8-sig")
            first=previous.index("                async Task ProfileGeneratedJoins(")
            last=previous.index("                void ProfileNativePhases(",first)
            anchor="                void ProfileNativePhases("
            cs=replace(cs,anchor,previous[first:last]+anchor)
            anchor="if(sampleMemory){await Profile(lastSqlRows);}"
            cs=replace(cs,anchor,anchor+"\n                    await ProfileGeneratedJoins(lastSqlRows);")
        if stage == "plans":
            anchor = "var assembly=CompileNative(context,generated);"
            cs = replace(cs, anchor, anchor + """
            PlanEvidence.Save(assembly,directory);
            File.WriteAllText(Path.Combine(directory,"catalog.json"),global::System.Text.Json.JsonSerializer.Serialize(
                catalog.Schemas.Select(schema=>new{schema.Name,tables=schema.Tables.Select(t=>new{
                    t.Name,t.PrimaryKey,t.UniqueKeys}),views=schema.Views.Select(v=>new{v.Name,v.Definition})})));
            foreach(var file in generated.Files){
                var path=Path.Combine(directory,"sources",file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path,file.Content);
            }
            if(Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_PERFORMANCE_NAMED_VIEW")=="*")return;""")
        if stage in ("calibrated-all","sites"):
            anchor="var assembly=CompileNative(context,generated);"
            cs=replace(cs,anchor,"generated=CostedLineItems.Select(generated,directory,allViews:true);\n            "+anchor)
        if stage in ("sites","aligned"):
            from sites import instrument
            cs=instrument(cs,replace)
            if stage=="aligned":
                cs=replace(cs,'!v.SourceName.StartsWith("PlanCompare",StringComparison.Ordinal)','v.SourceSchema=="dbo"&&v.SourceName=="vDMPrep"')
                cs=replace(cs,"if(differs){",'if(differs||baseName=="dbo.vDMPrep"){')
                anchor='Assert.True(check.Equal,check.Reason);'
                cs=replace(cs,anchor,anchor+'''
                            workload=baseName+".diagnostic."+mode;
                            await ProfileNative(lastSqlRows);''')
                anchor='var select=assembly.GetType("ViewPointExperiment.PhysicalJoin",true)!;'
                cs=replace(cs,anchor,anchor+'\n                    select.GetMethod("ObserveBudget")!.CreateDelegate<Action<Func<long>>>()(()=>database.ResourceUsage.MemoryBytes);')
                anchor='File.WriteAllText(Path.Combine(directory,targetName+".probe-count.json"),evidence());'
                cs=replace(cs,anchor,anchor+'''
                            configure("observePoint",inputRows);workload=baseName+".point-count";
                            Assert.Equal(lastSqlRows,await MeasureNative(0,null));
                            File.WriteAllText(Path.Combine(directory,targetName+".lookup-count.json"),evidence());''')
        if stage in ("direct", "paired", "costed", "dw-graph","sales","fiscal-predicate"):
            cs = replace(cs, "var assembly=CompileNative(context,generated);",
                         "generated=LineItemsCandidate.Apply(generated,directory);\n            var assembly=CompileNative(context,generated);")
            cs = replace(cs, "foreach(var view in generated.Views){",
                         'foreach(var view in generated.Views.Where(v=>v.SourceSchema=="dbo"&&v.SourceName=="vAssocSeqLineItems")){')
        if stage in ("paired", "costed", "dw-graph","sales","fiscal-predicate"):
            from paired import prepare_pair
            cs = prepare_pair(cs, replace)
        if stage == "fiscal-predicate":
            cs=replace(cs,"LineItemsCandidate.Apply(generated,directory,paired:true)",
                       "LineItemsCandidate.Apply(generated,directory,paired:true,predicateOnly:true)")
            cs=replace(cs,"iteration<=12","iteration<=8")
            start=cs.index("                using(var trainingRead=")
            end=cs.index("                if(!verifyOnly&&phaseTargets",start)
            cs=cs[:start]+"""                workload=viewName+".current";
                query=original;
                await Profile(lastSqlRows);
                workload=viewName+".fixed";
                query=alternate;
                await ProfileNative(lastSqlRows);
                workload=viewName;
                query=original;
"""+cs[end:]
        if stage == "dw-graph":
            cs=cs.replace("LineItemsCandidate.","DwGraph.").replace('v.SourceName=="vAssocSeqLineItems"','v.SourceName=="vDMPrep"')
            cs=replace(cs,"DwGraph.Apply(generated,directory,paired:true)","DwGraph.Apply(generated,directory)")
            start=cs.index("                using(var trainingRead=")
            end=cs.index("                if(!verifyOnly&&phaseTargets",start)
            cs=cs[:start]+cs[end:]
            # Some valid named views run the generated C# property and lack a standalone FLinq excerpt.
            start=cs.index("                if(string.IsNullOrWhiteSpace(alternateCode)")
            end=cs.index("                var viewName=workload;",start)
            cs=cs[:start]+cs[end:]
        if stage == "costed":
            from costed import validation
            cs = validation(cs, replace)
        if stage == "sales":
            from sales import validation
            cs=validation(cs,replace)
        sql_profile = """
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
"""
        if sql_profile in cs:
            cs=replace(cs,sql_profile,"""
                    await RecordSqlServerMemory(observer,workload,"before",Record);
                    using var sessionIdQuery=connection.CreateCommand();
                    sessionIdQuery.CommandText="SELECT CONVERT(smallint,@@SPID);";
                    var sessionId=(short)(await sessionIdQuery.ExecuteScalarAsync())!;
                    var waitsBefore=await ReadWaits(sessionId);
                    try{
                        Process? localProcess=null;
                        try{localProcess=await ReadSqlServerProcess(observer);}
                        catch(ArgumentException error){
                            Record($"{workload} sql-process-memory-unavailable reason={error.GetType().Name}");
                        }
                        using var sqlProcess=localProcess;
                        if(sqlProcess is null){ConsumeSqlRows();}
                        else{await SampleProcessMemory(sqlProcess,workload,"sql",Record,ConsumeSqlRows);}
                    }finally{
                        var waitsAfter=await ReadWaits(sessionId);
                        foreach(var (type,after) in waitsAfter){
                            var before=waitsBefore.GetValueOrDefault(type);
                            var waits=after.Count-before.Count;
                            var waitMs=after.WaitMs-before.WaitMs;
                            var signalMs=after.SignalMs-before.SignalMs;
                            if(waits>0&&waitMs>=0&&signalMs>=0){
                                Record($"{workload} sql-wait type={type} waiting-tasks={waits} wait-ms={waitMs} signal-wait-ms={signalMs}");
                            }
                        }
                        await RecordSqlServerMemory(observer,workload,"after",Record);
                    }

                    async Task<Dictionary<string,(long Count,long WaitMs,long SignalMs)>> ReadWaits(short id){
                        using var waits=observer.CreateCommand();
                        waits.CommandText="SELECT wait_type,waiting_tasks_count,wait_time_ms,signal_wait_time_ms FROM sys.dm_exec_session_wait_stats WHERE session_id=@id;";
                        waits.Parameters.Add("@id",global::System.Data.SqlDbType.SmallInt).Value=id;
                        await using var reader=await waits.ExecuteReaderAsync();
                        var result=new Dictionary<string,(long,long,long)>(StringComparer.Ordinal);
                        while(await reader.ReadAsync()){
                            result.Add(reader.GetString(0),(reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3)));
                        }
                        return result;
                    }

                    void ConsumeSqlRows(){
                        using var reader=command.ExecuteReader();
                        var udts=SqlUdtColumns(reader);
                        while(reader.Read()){
                            for(var column=0;column<udts.Length;column++){ReadSqlValue(reader,column,udts[column]);}
                        }
                    }
""")
        (work / "Native.cs").write_text(cs, encoding="utf-8")
        inputs = [work / "Native.cs", template / "CompiledFixtureCall.cs"]
        if stage == "calibration-dw-eligibility":
            inputs.append(scripts / "FiscalPredicateEvidence.cs")
        if stage == "calibration-binary-placement":
            inputs.extend([scripts / "BinaryLookupPlacement.cs",scripts / "BinaryLookupPlacementMeasurements.cs"])
        if stage in ("direct", "paired", "costed", "calibrated-all", "sites","fiscal-predicate"):
            inputs.append(scripts / "LineItemsCandidate.cs")
        if stage == "paired":
            inputs.append(scripts / "JoinCalibration.cs")
        if stage in ("costed","calibrated-all","sites"):
            inputs.append(scripts / "CostedLineItems.cs")
        if stage in ("sites","aligned"):
            inputs.append(scripts / "ViewSitePlans.cs")
        if stage == "dw-graph":
            inputs.append(scripts / "DwGraph.cs")
        if stage == "sales":
            inputs.append(scripts / "SalesPlan.cs")
        if stage == "plans":
            inputs.append(scripts / "PlanEvidence.cs")
    lines = ["-nologo", "-optimize+", "-nullable:enable", "-target:exe", f'-out:"{work / "Compare.dll"}"', *refs, *[f'"{s}"' for s in inputs]]
    (work / "compile.rsp").write_text("\n".join(lines), encoding="utf-8")
    wsl = "/mnt/g/GitHub/Seamless/bin/" + run
    sh = (prior / "RunDW.sh").read_text(encoding="utf-8")
    sh = replace(sh, "for t in $(seq 1 180); do", """for t in $(seq 1 420); do
    if ! kill -0 "$sql_pid" 2>/dev/null; then
        printf '専用SQL Serverが復旧完了前に終了しました。\\n' >&2
        exit 1
    fi""")
    if stage in ("io","calibrated-all","sites","aligned","calibration-dw-predicate",
                 "calibration-standard-measure","calibration-correlated-count","calibration-right-lookup"):
        sh=replace(sh,"export SEAMLESS_NATIVE_PERFORMANCE_PROFILE_MEMORY=0","export SEAMLESS_NATIVE_PERFORMANCE_PROFILE_MEMORY=1")
    sh = sh.replace("calibration11-query-20261203-dw2016-1cpu", run).replace("dw2016-sql-remeasure-20261203", run)
    if stage=="calibration-standard-measure":
        sh=replace(sh, 'cp -a "/mnt/f/Seamless/calibration11-query-20261202-v1/app/." "$target/app/"',
                   f'cp -a "{wsl}/test-app/." "$target/app/"')
        sh=sh.replace("/mnt/f/Seamless/calibration11-query-20261202-v1/frozen.sha256",f"{wsl}/frozen-tests.sha256")
    copy = f'install -m 644 "{wsl}/Compare.dll" "$target/app/Compare.dll"\ninstall -m 644 "{wsl}/views.json" "$target/app/views.json"'
    if stage in ("direct", "paired", "costed", "calibrated-all","sites","fiscal-predicate"):
        copy += '\ninstall -m 644 "$repo/bin/flinq-lookup-reuse/fiscal-push/db-views.cs" "$target/app/reference-views.cs"'
    if stage in ("costed","calibrated-all","sites"):
        copy += '\ninstall -m 644 "' + wsl + '/join-training.json" "$target/app/join-training.json"'
    if stage == "costed":
        copy += '\ninstall -m 644 "' + wsl + '/validation-scope.txt" "$target/app/validation-scope.txt"'
    if stage == "dw-graph":
        copy += '\ninstall -m 644 "' + wsl + '/dw-graphs.json" "$target/app/dw-graphs.json"'
    if stage == "sales":
        copy += '\ninstall -m 644 "'+wsl+'/sales-graph.json" "$target/app/sales-graph.json"'
        copy += '\ninstall -m 644 "$repo/tools/testing/view-plan-comparison/PrefixIndex.template" "$target/app/PrefixIndex.template"'
    if stage in ("calibration-fixture", "calibration-product", "calibration-expanded-predicate", "calibration-correlated-count", *lookup_view_filters):
        (work / "calibration-database.sql").write_bytes((scripts / "calibration-database.sql").read_bytes())
        copy += '\ninstall -m 644 "' + wsl + '/calibration-database.sql" "$target/app/calibration-database.sql"'
    if stage in ("sites","aligned"):
        copy += '\ninstall -m 644 "'+wsl+'/point-sites.json" "$target/app/point-sites.json"'
        copy += '\ninstall -m 644 "$repo/tools/testing/view-plan-comparison/PointChoice.template" "$target/app/PointChoice.template"'
    sh = replace(sh, "check_file(){", copy + "\ncheck_file(){")
    command = 'chroot "$root" "$DOTNET_ROOT/dotnet" exec --runtimeconfig "$target/app/Database.Query.Tests.runtimeconfig.json" --depsfile "$target/app/Database.Query.Tests.deps.json" "$target/app/Compare.dll"'
    if stage == "sql":
        run_body = command + ' "$target/app/views.json" "$target/run"'
    elif stage == "calibration-dw-predicate":
        databases = sorted({db for db,_,_ in views if db.startswith("AdventureWorksDW")})
        run_body = f'''
for file in Database.dll Runtime.dll Seamless.FLinq.Generator.dll Garnet.common.dll Tsavorite.core.dll Tsavorite.devices.AzureStorageDevice.dll; do
  install -m 644 "{wsl}/product/$file" "$target/app/$file"
done
(cd "$target/app" && sha256sum -c <(sed 's/\\r$//' "{wsl}/product.sha256"))
failures=0
for db in {" ".join(databases)}; do
  for arm in disabled enabled automatic automatic-repeat enabled-repeat disabled-repeat; do
    mkdir -p "$target/run/$db/$arm"
    env SEAMLESS_CALIBRATION_PREDICATE="${{arm%-repeat}}" SEAMLESS_TEST_DATA_ROOT="$target/run/$db/$arm" SEAMLESS_NATIVE_PERFORMANCE_DATABASE="$db" {command} > "$target/run/$db/$arm/driver.log" 2>&1 || failures=$((failures+1))
  done
done
exit "$failures"
'''
    elif stage in ("calibration-dw-eligibility","calibration-standard-regression","calibration-standard-measure"):
        if stage == "calibration-dw-eligibility":
            databases = sorted({v[0] for v in views if v[0].startswith("AdventureWorksDW")})
            option = "SEAMLESS_DW_PREDICATE_ELIGIBILITY=1"
        elif stage == "calibration-standard-regression":
            databases = sorted({row[0] for row in scans + views})
            option = "SEAMLESS_NATIVE_PERFORMANCE_VERIFY_ONLY=1"
        else:
            databases = sorted({v[0] for v in views})
            option = "SEAMLESS_NATIVE_PERFORMANCE_VERIFY_ONLY=1"
        run_body = f"""
for file in Database.dll Runtime.dll Seamless.FLinq.Generator.dll Garnet.common.dll Tsavorite.core.dll Tsavorite.devices.AzureStorageDevice.dll; do
  install -m 644 "{wsl}/product/$file" "$target/app/$file"
done
(cd "$target/app" && sha256sum -c <(sed 's/\\r$//' "{wsl}/product.sha256"))
failures=0
for db in {" ".join(databases)}; do
  mkdir "$target/run/$db"
  {option} SEAMLESS_TEST_DATA_ROOT="$target/run/$db" SEAMLESS_NATIVE_PERFORMANCE_DATABASE="$db" {command} > "$target/run/$db/driver.log" 2>&1 || failures=$((failures+1))
done
exit "$failures"
"""
        if stage == "calibration-standard-regression":
            run_body = f'install -m 644 "{wsl}/standard-scans.json" "$target/app/standard-scans.json"\n' + run_body
        if stage=="calibration-standard-measure":
            copy_manifest=f'install -m 644 "{wsl}/adopted-calibrations.json" "$target/app/adopted-calibrations.json"'
            copy_product_manifest=f'install -m 644 "{wsl}/product.sha256" "$target/app/product.sha256"'
            first=run_body.index("failures=0")
            run_body=run_body[:first]+f"""
{copy_manifest}
{copy_product_manifest}
failures=0
index=0
for db in {" ".join(databases)}; do
  index=$((index+1))
  if ((index%2)); then arms="baseline selected"; else arms="selected baseline"; fi
  for arm in $arms; do
    mkdir -p "$target/run/$arm/$db"
    SEAMLESS_STANDARD_CALIBRATION_ARM="$arm" SEAMLESS_TEST_DATA_ROOT="$target/run/$arm/$db" SEAMLESS_NATIVE_PERFORMANCE_DATABASE="$db" {command} > "$target/run/$arm/$db/driver.log" 2>&1 || failures=$((failures+1))
  done
done
mkdir -p "$target/run/query-tests" "$root$repo"
if [ -f "{wsl}/regression-backups.tsv" ]; then
    if ! /bin/bash "$repo/tools/testing/view-plan-comparison/restore-regression-sources.sh" \\
        "{wsl}/regression-backups.tsv" "{wsl}/supplemental-restore/RestoreRegressionSource.dll" \\
        "$root" "$target" "$DOTNET_ROOT" >"$target/run/query-tests/restore-sources.log" 2>&1; then
        failures=$((failures+1))
    fi
fi
mount --bind "$repo" "$root$repo"
mount -o remount,bind,ro "$root$repo"
printf '%s\\n' '<RunSettings><xUnit><ParallelizeTestCollections>false</ParallelizeTestCollections><MaxParallelThreads>1</MaxParallelThreads></xUnit></RunSettings>' > "$target/serial.runsettings"
test -f "$root/var/opt/mssql/data/AdventureWorks2025.mdf"
if ! SEAMLESS_TEST_REPOSITORY="$repo" SEAMLESS_TEST_DATA_ROOT="$target/run/query-tests" \\
    SEAMLESS_TEST_SQLSERVER_LINUX_DATA_DIRECTORY=/var/opt/mssql/data \\
    SEAMLESS_REQUIRE_SQLSERVER_TESTS=1 SEAMLESS_SAMPLE_VIEWS_REQUIRE_RESULTS=1 SEAMLESS_NATIVE_PERFORMANCE=0 \\
    chroot "$root" "$DOTNET_ROOT/dotnet" vstest "$target/app/Database.Query.Tests.dll" \\
    "/Settings:$target/serial.runsettings" "/ResultsDirectory:$target/run/query-tests" '/Logger:trx;LogFileName=regression.trx' \\
    >"$target/run/query-tests/driver.log" 2>&1; then
  failures=$((failures+1))
fi
exit "$failures"
"""
    elif stage in ("calibration-product", "calibration-expanded-predicate", "calibration-correlated-count", *lookup_view_filters):
        variable = "SEAMLESS_CALIBRATION_PREDICATE" if stage in ("calibration-product","calibration-expanded-predicate","calibration-correlated-count") else "SEAMLESS_CALIBRATION_LOOKUP"
        arms = "disabled enabled automatic automatic-repeat enabled-repeat disabled-repeat" if stage in (
            "calibration-automatic-lookup","calibration-suppliers","calibration-right-lookup"
        ) else "disabled enabled enabled-repeat disabled-repeat"
        if stage == "calibration-hash-check":
            arms = "automatic"

        if stage == "calibration-binary-placement":
            arms = "baseline"
        run_body = '''
for file in Database.dll Runtime.dll Seamless.FLinq.Generator.dll Garnet.common.dll Tsavorite.core.dll Tsavorite.devices.AzureStorageDevice.dll; do
  install -m 644 "''' + wsl + '''/product/$file" "$target/app/$file"
done
(
  cd "$target/app"
  sha256sum -c <(sed 's/\\r$//' "''' + wsl + '''/product.sha256")
)
failures=0
for arm in ''' + arms + '''; do
  mkdir "$target/run/$arm"
  ''' + variable + '''="${arm%-repeat}" SEAMLESS_TEST_DATA_ROOT="$target/run/$arm" \
  SEAMLESS_NATIVE_PERFORMANCE_DATABASE="''' + ('WideWorldImporters' if stage == 'calibration-suppliers' else '校正確認用') + '''" ''' + command + ''' > "$target/run/$arm/driver.log" 2>&1 || failures=$((failures+1))
done
exit "$failures"
'''
    else:
        dbs = sorted({v[0] for v in views}, key=lambda d: (d not in ("pubs", "Northwind", "AdventureWorksDW2016"), d))
        if stage in ("direct", "paired", "costed","aligned"):
            dbs = ["AdventureWorksDW2016"]
        if stage in ("dw-graph","fiscal-predicate"):
            dbs = [db for db in dbs if db.startswith("AdventureWorksDW")]
        if stage == "sales":
            dbs=["AdventureWorks2017"]
        if stage == "calibration-fixture":
            dbs=["校正確認用"]
        run_body = 'failures=0\nfor db in ' + " ".join(dbs) + '; do\n  mkdir "$target/run/$db"\n  SEAMLESS_TEST_DATA_ROOT="$target/run/$db" SEAMLESS_NATIVE_PERFORMANCE_DATABASE="$db" ' + command + ' > "$target/run/$db/driver.log" 2>&1 || failures=$((failures+1))\ndone\nexit "$failures"'
        if stage == "calibration-fixture":
            run_body = 'if [ -r "' + wsl + '/selected-views.txt" ]; then\n  export SEAMLESS_CALIBRATION_VIEWS="$(cat "' + wsl + '/selected-views.txt")"\nfi\n' + run_body
    sh = sh[:sh.index('    case "$mode" in', sh.index('    export LD_LIBRARY_PATH='))] + run_body + "\n)\n"
    (work / "RunDW.sh").write_text(sh, encoding="utf-8", newline="\n")
    ps = (prior / "Run.ps1").read_text(encoding="utf-8-sig").replace("dw2016-sql-remeasure-20261203", run).replace("-TimeoutSeconds 2400", "-TimeoutSeconds 43200")
    (work / "Run.ps1").write_text(ps, encoding="utf-8-sig")

if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("stage", choices=("sql", "native", "direct", "paired", "plans", "costed", "dw-graph","fiscal-predicate","io","calibrated-all","sales","sites","aligned","calibration-fixture","calibration-product","calibration-expanded-predicate","calibration-correlated-count","calibration-dw-eligibility","calibration-dw-predicate","calibration-standard-regression","calibration-standard-measure",*lookup_view_filters))
    cli.add_argument("run")
    options = cli.parse_args()
    main(options.stage, options.run)
