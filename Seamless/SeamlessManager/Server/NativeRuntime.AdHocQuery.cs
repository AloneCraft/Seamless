using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    internal async Task<AdHocQueryResult> ExecuteAdHocQueryAsync(AdHocQueryRequest request,string id,Action authorize,
        Func<(Definition Definition,CompiledSource Artifact)?> captureDraft,CancellationToken cancellation){
        using var queryActivity=this.store.前景クエリの活動状態.前景クエリを始める();
        if(string.IsNullOrWhiteSpace(request.Code)||request.Code.Length>64*1024){
            throw new ManagementException("InvalidRequest",request.IsRelational?"64 Ki文字以内のRELクエリを入力してください。":"64 Ki文字以内のC#クエリを入力してください。");
        }
        if(request.IsRelational&&(request.DraftObject is not null||request.OptimizationStages is not null||request.MeasureStages)){
            throw new ManagementException("InvalidRequest","RELクエリは読み取り式を1つ指定してください。");
        }
        if(request.DraftObject is not null&&request.Draft is null){throw new ManagementException("InvalidRequest","対象の下書きを指定してください。");}
        if(request.DraftObject is not null&&request.MeasureStages&&request.OptimizationStages is null){
            throw new ManagementException("InvalidRequest","下書きの問い合わせの計測には実行する段階を指定してください。");
        }
        if(request.CaptureStageReplay&&request.OptimizationStages is null){throw new ManagementException("InvalidRequest","詳細記録には実行する段階を指定してください。");}
        var detailed=request.CaptureStageReplay&&(request.DraftObject?.IncludeOptimizationCode??true);
        ValidateWhereSample(request.WhereSample,request.OptimizationStages,detailed);
        ValidateJoinSample(request.JoinSample,request.WhereSample,request.OptimizationStages,detailed);
        ValidateOperatorSample(request.OperatorSample,request.WhereSample is not null||request.JoinSample is not null,request.OptimizationStages,detailed);
        if(request.OptimizationStages is {} stages&&(request.ValidateOnly
            ||stages.Length is <1 or >4||stages.Distinct().Count()!=stages.Length||stages.Any(stage=>!Enum.IsDefined(stage)))){
            throw new ManagementException("InvalidRequest","実行する最適化段階を一つ以上指定してください。");
        }
        var gate=this.Gate("db:"+id);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try{
            authorize();
            if(captureDraft() is{} captured){
                using var draft=captured.Artifact;
                var basis=request.ExpectedVersion==0?null:this.RowEditingVersion(request.Database,request.ExpectedVersion,id);
                return this.ExecuteDraftAdHocQuery(request,basis,captured.Definition,draft,authorize,cancellation);
            }
            var version=this.RowEditingVersion(request.Database,request.ExpectedVersion,id);
            if(request.ValidateOnly){
                using var artifact=this.ReadArtifact(version);
                var context=new ManagedLoadContext(imported:artifact.ImportedBuild);
                try{
                    using var image=new MemoryStream(artifact.AssemblyBytes,false);
                    var schema=context.LoadFromStream(image);
                    return this.RunAdHocQuery(request,version.Version,version.Definition,schema,artifact,
                        _=>throw new InvalidOperationException("Validation must not open a reader."),authorize,cancellation);
                }finally{context.Unload();}
            }
            var database=this.Open(version);
            return this.RunAdHocQuery(request,version.Version,version.Definition,database.Assembly,database.Compiled,OpenReader,authorize,cancellation);

            (object Reader,IDisposable? Scope) OpenReader(Type _){
                var begin=database.Database.GetType().GetMethod("BeginRead",[typeof(CancellationToken)])
                    ??throw new ManagementException("Unsupported","型付きの読み取り口がありません。");
                var scope=(IDisposable)InvokeAdHoc(begin,database.Database,[cancellation])!;
                return(scope,scope);
            }
        }finally{gate.Release();}
    }

    private AdHocQueryResult RunAdHocQuery(AdHocQueryRequest request,long version,Definition definition,Assembly database,CompiledSource artifact,
        Func<Type,(object Reader,IDisposable? Scope)> openReader,Action authorize,CancellationToken cancellation,string? readerAdapter=null,
        Func<object,object?>? invokeObject=null,bool scalarObject=false,Func<object,QueryOptimizationComparison>? compareObject=null){
        const string path="Query.cs";
        var entry=database.GetType(definition.EntryType,true)!;
        var reader=entry.GetNestedType("IReader",BindingFlags.Public)
            ??throw new ManagementException("Unsupported","型付きの読み取り口がありません。");
        var dependencies=new List<byte[]>{artifact.AssemblyBytes};
        if(artifact.ImportedBuild is{} imported){
            dependencies.AddRange(imported.Build.Dependencies.Where(item=>!item.Shared).Select(item=>imported.Bytes(item.Path)));
        }
        var inputCode=request.Code;
        SourceFile? relationalSource=null;
        ExecutionPlanDocument? relationalPlan=null;
        if(request.IsRelational){
            var lowered=BuildRelationalAdHoc(inputCode,definition,entry,dependencies,request.IncludePlan);
            if(lowered.Diagnostics.Length!=0){return new(lowered.Diagnostics,null);}
            inputCode=lowered.Code;
            relationalSource=lowered.Generated;
            relationalPlan=lowered.Plan;
        }
        var (expressionOnly,expressionStatement,syntaxDiagnostics)=ParseAdHocSyntax(inputCode);
        if(syntaxDiagnostics.Length!=0){return new(syntaxDiagnostics,null);}
        var prefix=AdHocPrefix(entry,request.IsRelational);
        var parameters=AdHocParameters(reader);
        string suffix;
        var stageEntry=request.OptimizationStages is not null||(!request.IsRelational&&request.DraftObject is null);
        if(stageEntry){
            prefix+=$"public sealed class Entry{{public static object? Run({parameters})=>CompareQuery(q,cancellation);\n"
                +"[global::Seamless.FLinq.LinqIntercept(true, EmitOptimizationStages=true)]\n";
            prefix+=$"private static object? CompareQuery({parameters})";
            prefix+=expressionOnly||expressionStatement?"=>\n":"{\n";
            suffix=expressionOnly?"\n;}}":expressionStatement?"\n}}":"\n}}}";
        }else{
            prefix+=$"public static class Entry{{public static object? Run({parameters}){{\n";
            if(expressionOnly||expressionStatement){prefix+="return ";}
            suffix=expressionOnly?"\n;\n}}}":"\n}}}";
        }
        var code=prefix+inputCode+suffix;
        var source=new SourceSnapshot("",[new(path,code)],[]);
        if(relationalSource is not null){source=source with{Files=[..source.Files,relationalSource]};}
        if(readerAdapter is not null){source=source with{Files=[..source.Files,new("Reader.g.cs",readerAdapter)]};}
        CSharpCompilation? planCompilation=null;
        using var compiled=this.compiler.CompileAdHoc(source,dependencies,this.store.InstanceId,model=>{
            if(request.IncludePlan){planCompilation=(CSharpCompilation)model.Compilation;}
            if(request.IsRelational){return [];}
            return CheckAdHocSymbols(model,prefix.Length,inputCode.Length,database.GetName().Name!);
        });
        var result=compiled.Result.Diagnostics.Select(item=>!request.IsRelational&&item.Path==path?MapAdHocDiagnostic(item,path,prefix.Length,inputCode.Length):item).ToArray();
        if(result.Any(item=>item.Severity=="Error")||compiled.AssemblyBytes.Length==0){return new(result,null);}
        QueryPlanResult? plan=null;
        if(request.IncludePlan){
            var plans=compiled.Result.Plans;
            var selection=new QueryPlanSelection(request.IsRelational?"RELクエリ":"C#クエリ",[],plans);
            var displaySource=source;
            if(relationalPlan is not null){
                if(planCompilation is not null&&plans.Length>0){
                    var query=new Definition(definition.Id,definition.Database,DefinitionKind.Query,"SeamlessAdHoc.Entry",stageEntry?"CompareQuery":"Run",source);
                    selection=DatabaseDesigner.SelectQueryPlans(query,query.Id,plans,planCompilation,null);
                }
                selection=selection with{UnexpandedSourcePlan=relationalPlan};
                selection=DatabaseDesigner.ExpandFinalQueryDisplay(selection,selection.Plans,artifact.Result.Plans);
                var paths=relationalPlan.Nodes.Select(node=>node.SourcePath).ToHashSet(StringComparer.Ordinal);
                displaySource=source with{Files=[..source.Files,new("Query.rel",request.Code),
                    ..definition.Source.Files.Where(file=>paths.Contains(file.Path)&&file.Path!="Query.rel")]};
            }else if(planCompilation is not null){
                var query=new Definition(definition.Id,definition.Database,DefinitionKind.Query,"SeamlessAdHoc.Entry",stageEntry?"CompareQuery":"Run",source);
                var sourcePlan=DatabaseDesigner.ReadUnexpandedQueryPlan(query,query.Id,planCompilation);
                selection=selection with{UnexpandedSourcePlan=sourcePlan};
                if(!request.IsRelational&&readerAdapter is null){
                    var schema=this.compiler.CompileSchemaForEditing(definition.Source,relationalOptimization:false);
                    selection=DatabaseDesigner.ExpandQueryDisplay(definition,query,query.Id,planCompilation,schema,
                        database.GetName().Name!,artifact.Result.Plans,selection,request.Code,includeFinalCode:true);
                }
            }
            plan=new(definition.Id,version,compiled.Result.ArtifactHash,displaySource.Hash(),request.Draft is not null,
                selection,request.Draft?.Revision){SnapshotSource=displaySource};
        }
        if(request.ValidateOnly){return new(result,null){Plan=plan};}
        cancellation.ThrowIfCancellationRequested();
        authorize();
        var context=new ManagedLoadContext(database,artifact.ImportedBuild);
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes,false);
            var assembly=context.LoadFromStream(image);
            var run=assembly.GetType("SeamlessAdHoc.Entry",true)!.GetMethod("Run")!;
            var (input,scope)=openReader(assembly.GetType("SeamlessAdHoc.Reader")??reader);
            using(scope){
                if(compareObject is not null){return new(result,null){Plan=plan,OptimizationComparison=compareObject(input)};}
                if(request.OptimizationStages is {} stages){
                    var comparison=this.CompareAdHocOptimizationStages(assembly,version,stages,input,authorize,cancellation,
                        request,compiled.Result.Plans,
                        request.CaptureStageReplay?StageReplayCapture.JoinSourceKey(artifact.Result.ArtifactHash,source.Hash()):null)
                        with{ArtifactHash=compiled.Result.ArtifactHash};
                    return new(result,null){Plan=plan,OptimizationComparison=comparison};
                }
                if(request.MeasureStages){
                    run=MeasuredFinal(AdHocStageEntries(assembly),this.StageProfile(true,compiled.Result.Plans))
                        ??throw new ManagementException("Unsupported","このクエリ形状では最終コードの計測実行入口を生成できませんでした。");
                }
                using var profiler=request.DraftObject is null?QueryProfiler.Begin(this.store.ResourceBudget,maximumRegions:8):null;
                object? value;
                if(invokeObject is null){value=InvokeAdHoc(run,null,[input,cancellation]);}
                else{value=invokeObject(input);}
                var response=ReadAdHocValue(version,value,cancellation,scalarObject);
                authorize();
                return new(result,response){Plan=plan,OptimizationDecisions=profiler?.Complete().OptimizationDecisions};
            }
        }finally{context.Unload();}
    }

    private static Type? AdHocStageEntries(Assembly assembly)=>
        assembly.GetType("Intercept.SeamlessAdHoc.Entry")?.GetNestedTypes(BindingFlags.NonPublic)
            .SingleOrDefault(type=>type.Name.StartsWith("OptimizedLinq_CompareQuery_",StringComparison.Ordinal)
                &&type.Name.EndsWith("_Steps",StringComparison.Ordinal));

    private static MethodInfo? MeasuredFinal(Type? entries,(ResourceBudget Budget,ExecutionPlanDocument[] Plans)? profile){
        const BindingFlags flags=BindingFlags.Public|BindingFlags.Static;
        // 最終本体に計測版が組み込まれた場合は Final が QueryProfiler.Current で計測版を選ぶ。
        return entries?.GetMethod("MeasureFinal",flags)??(profile is null?null:entries?.GetMethod("Final",flags));
    }

    private QueryOptimizationComparison CompareAdHocOptimizationStages(Assembly assembly,long version,
        QueryOptimizationStage[] stages,object input,Action authorize,CancellationToken cancellation,AdHocQueryRequest request,
        ExecutionPlanDocument[] plans,string? joinSourceKey){
        var measure=request.MeasureStages||request.CaptureStageReplay;
        var original=assembly.GetType("SeamlessAdHoc.Entry",throwOnError:true)!
            .GetMethod("CompareQuery",BindingFlags.NonPublic|BindingFlags.Static)!;
        var entries=AdHocStageEntries(assembly);
        JsonElement? trace=null;
        if(entries?.GetField("OptimizationTraceJson",BindingFlags.Public|BindingFlags.Static)?.GetRawConstantValue() is string json
            &&Encoding.UTF8.GetByteCount(json)<=MaximumRowResponseBytes/4){
            using var document=JsonDocument.Parse(json);
            trace=document.RootElement.Clone();
        }
        var finalProfile=this.StageProfile(measure,plans);
        return ExecuteOptimizationStages(stages,authorize,cancellation,(request.CaptureStageReplay,request.MeasureStages),Resolve,
            (value,bytes,observed)=>ReadAdHocValue(version,value,cancellation,scalarObject:false,responseBytes:bytes,observed:observed),
            ProfileForStage,request.WhereSample,joinSourceKey is not null&&trace is {} history
                ?StageReplayCapture.JoinSourceKey(joinSourceKey,history.GetRawText()):joinSourceKey,request.JoinSample,plans,request.OperatorSample) with{Trace=trace};

        (ResourceBudget Budget,ExecutionPlanDocument[] Plans)? ProfileForStage(QueryOptimizationStage stage){
            if(!measure){return null;}
            if(stage==QueryOptimizationStage.Final){return finalProfile;}
            var flags=BindingFlags.NonPublic|BindingFlags.Static;
            if(entries?.GetField("Measure"+stage+"PlanJson",flags)?.GetRawConstantValue() is not string planJson
                ||Encoding.UTF8.GetByteCount(planJson)>StageReplayCapture.MaximumResponseBytes){return null;}
            var plan=JsonSerializer.Deserialize<ExecutionPlanDocument>(planJson,ManagementJson.Options);
            return plan is null?null:(this.store.ResourceBudget,[plan]);
        }

        Func<object?>? Resolve(QueryOptimizationStage stage,StageEntry entry){
            const BindingFlags flags=BindingFlags.Public|BindingFlags.Static;
            var method=(entry,stage) switch{
                (StageEntry.Measured,QueryOptimizationStage.Final)=>MeasuredFinal(entries,finalProfile),
                (StageEntry.Measured,_)=>entries?.GetMethod("Measure"+stage,flags),
                (_,QueryOptimizationStage.Original)=>original,
                _=>entries?.GetMethod(stage.ToString(),flags)
            };
            return method is null?null:()=>InvokeAdHoc(method,null,[input,cancellation]);
        }
    }

    private (ResourceBudget Budget,ExecutionPlanDocument[] Plans)? StageProfile(bool capture,ExecutionPlanDocument[] plans){
        if(!capture||!plans.Any(plan=>plan.ProfiledGeneratedCode is not null)){return null;}
        return (this.store.ResourceBudget,plans);
    }

    private enum StageEntry{Normal,Measured}
    private static QueryOptimizationComparison ExecuteOptimizationStages(QueryOptimizationStage[] stages,Action authorize,
        CancellationToken cancellation,(bool CaptureStageReplay,bool MeasureStages) options,
        Func<QueryOptimizationStage,StageEntry,Func<object?>?> resolve,Func<object?,int,Action,ObjectExecutionResult> read,
        Func<QueryOptimizationStage,(ResourceBudget Budget,ExecutionPlanDocument[] Plans)?>? profileForStage=null,QueryStageWhereSampleRequest? whereSample=null,
        string? joinSourceKey=null,QueryStageJoinSampleRequest? joinSample=null,ExecutionPlanDocument[]? scanPlans=null,QueryStageOperatorSampleRequest? operatorSample=null){
        var executions=new List<QueryOptimizationExecution>(stages.Length);
        var responseBytes=(MaximumRowResponseBytes/4*3)/stages.Length;
        if(options.CaptureStageReplay){responseBytes-=StageReplayCapture.MaximumResponseBytes;}
        foreach(var stage in stages){
            cancellation.ThrowIfCancellationRequested();
            authorize();
            var execute=options.MeasureStages||options.CaptureStageReplay?resolve(stage,StageEntry.Measured):null;
            if(execute is null){
                // 計測必須の場合も通常入口の有無は確認する。利用者の指定を変えて実行しない。
                execute=resolve(stage,StageEntry.Normal);
                if(execute is null||options.MeasureStages){
                    var reason=execute is null?"この段階はこのクエリでは実行できません。別の段階を選択してください。"
                        :"この段階は計測に対応していません。「計測あり」を外すと実行できます。";
                    executions.Add(new(stage,null,null,null,reason,null));
                    continue;
                }
            }
            var executionId=Guid.NewGuid();
            var joinTarget=joinSample?.Stage==stage&&joinSample.SourceKey==joinSourceKey?joinSample:null;
            using var replay=options.CaptureStageReplay?new StageReplayCapture(joinSourceKey,joinTarget,stage==QueryOptimizationStage.Final?scanPlans:null):null;
            var stageProfile=profileForStage?.Invoke(stage);
            var sample=stageProfile is {} sampleProfile&&whereSample?.Stage==stage
                ?StageWhereSampling.Bind(sampleProfile.Plans,whereSample):null;
            var operatorCapture=stageProfile is{} operatorProfile&&operatorSample?.Stage==stage
                ?StageOperatorSampling.Bind(operatorProfile.Plans,operatorSample):null;
            using var profiler=stageProfile is {} profile
                ?QueryProfiler.Begin(profile.Budget,executionId,ObjectExecutionProfiling.MaximumRegions,sample?.Options,operatorCapture?.Options,stageFlowRecords:options.CaptureStageReplay):null;
            var started=System.Diagnostics.Stopwatch.GetTimestamp();
            ObjectExecutionResult? value=null;
            string? errorType=null;
            var observed=0;
            try{
                value=read(execute(),responseBytes,()=>{
                    observed++;
                    replay?.Output(started);
                });
            }catch(Exception error) when(error is not OutOfMemoryException
                &&(error is not OperationCanceledException||!cancellation.IsCancellationRequested)){
                errorType=error.GetType().FullName;
            }
            var ended=System.Diagnostics.Stopwatch.GetTimestamp();
            var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(started,ended);
            cancellation.ThrowIfCancellationRequested();
            authorize();
            var consumed=value is {HasMore:false}&&errorType is null;
            var recording=replay?.Complete(started,elapsed,observed,consumed);
            if(recording is not null&&profiler is not null&&stageProfile is {} binding){
                recording=ObjectExecutionProfiling.AddStageProfile(recording,profiler.Complete(consumed),binding.Plans,started,ended);
                if(sample is not null){recording=sample.Append(recording,started,ended);}
                if(operatorCapture is not null){recording=operatorCapture.Append(recording,started,ended);}
            }
            executions.Add(new(stage,executionId,value,elapsed.TotalMilliseconds,null,errorType){
                ObservedOutputCount=observed,Replay=recording
            });
        }
        return new(Guid.NewGuid(),executions.ToArray());
    }

    private static void ValidateOperatorSample(QueryStageOperatorSampleRequest? sample,bool other,QueryOptimizationStage[]? stages,bool detailed){
        if(sample is null){return;}
        if(other||!detailed||!Enum.IsDefined(sample.Stage)||stages?.Contains(sample.Stage)!=true
            ||sample.InstanceId is <1 or >ObjectExecutionProfiling.MaximumRegions||string.IsNullOrWhiteSpace(sample.NodeId)||sample.NodeId.Length>32
            ||sample.PlanKey is not {Length:64}||!sample.PlanKey.All(Uri.IsHexDigit)){
            throw new ManagementException("InvalidRequest","値サンプルの採取には詳細実行と、実行する段階の計測済みポートを一つ指定してください。");
        }
    }

    private static void ValidateWhereSample(QueryStageWhereSampleRequest? sample,QueryOptimizationStage[]? stages,bool detailed){
        if(sample is null){return;}
        if(!detailed||stages?.Contains(sample.Stage)!=true||!Enum.IsDefined(sample.Port)
            ||sample.InstanceId is <1 or >ObjectExecutionProfiling.MaximumRegions||string.IsNullOrWhiteSpace(sample.NodeId)||sample.NodeId.Length>32
            ||sample.PlanKey is not {Length:64}||!sample.PlanKey.All(Uri.IsHexDigit)){
            throw new ManagementException("InvalidRequest","値サンプルの採取には詳細実行と、実行する段階の計測済みポートを指定してください。");
        }
    }

    private static void ValidateJoinSample(QueryStageJoinSampleRequest? sample,QueryStageWhereSampleRequest? where,
        QueryOptimizationStage[]? stages,bool detailed){
        if(sample is null){return;}
        if(where is not null||!detailed||stages?.Contains(sample.Stage)!=true||!Enum.IsDefined(sample.Port)
            ||sample.JoinNumber is <1 or >global::Seamless.Linq.JoinStageMeasurement.MaximumJoins
            ||sample.SourceKey is not {Length:64}||!sample.SourceKey.All(Uri.IsHexDigit)||sample.Site is not {Length:>0 and <=128}){
            throw new ManagementException("InvalidRequest","値サンプルの採取には詳細実行と、実行する段階の計測済みポートを一つ指定してください。");
        }
    }

    private static readonly CSharpParseOptions AdHocParseOptions=new(LanguageVersion.CSharp14);

    internal static (bool ExpressionOnly,bool ExpressionStatement,DiagnosticInfo[] Diagnostics) ParseAdHocSyntax(string code){
        const string path="Query.cs";
        var expression=SyntaxFactory.ParseExpression(code,options:AdHocParseOptions);
        // 式の末尾の指示行は ParseExpression の構文木に入らないことがある。
        if(!expression.ContainsDiagnostics&&!code.Contains('#')){return (true,false,[]);}

        var body=SyntaxFactory.ParseStatement("{\n"+code+"\n}",options:AdHocParseOptions);
        if(expression.ContainsDirectives||body.ContainsDirectives){
            return (false,false,[new("QuerySyntax","クエリにはプリプロセッサディレクティブを指定できません。",path)]);
        }
        if(!expression.ContainsDiagnostics){return (true,false,[]);}
        if(body is BlockSyntax block&&!body.ContainsDiagnostics){
            return (false,block.Statements is [ExpressionStatementSyntax],[]);
        }
        var diagnostics=body.GetDiagnostics().Where(item=>item.Severity==DiagnosticSeverity.Error)
            .Select(SourceEditor.ToDiagnostic).Select(item=>MapAdHocDiagnostic(item,path,2,code.Length)).ToArray();
        return (false,false,diagnostics);
    }

    private static DiagnosticInfo MapAdHocDiagnostic(DiagnosticInfo item,string path,int prefix,int length){
        var start=Math.Clamp(item.Start-prefix,0,length);
        return item with{Path=path,Start=start,Length=Math.Clamp(item.Length,0,length-start)};
    }

    private static string AdHocPrefix(Type entry,bool relational){
        var prefix="using System;using System.Linq;using System.Collections.Generic;";
        if(!relational){prefix=string.Concat(QueryNamespaces(entry).Select(static name=>"global using "+EscapeQualifiedName(name)+";"))+prefix;}
        return prefix+"namespace SeamlessAdHoc {";
    }
    private static string AdHocParameters(Type reader)=>SourceTypeName(reader)+" q,global::System.Threading.CancellationToken cancellation";
    private static DiagnosticInfo[] CheckAdHocSymbols(SemanticModel model,int start,int length,string databaseAssembly){
        var diagnostics=new List<DiagnosticInfo>();
        var span=new Microsoft.CodeAnalysis.Text.TextSpan(start,length);
        foreach(var node in model.SyntaxTree.GetRoot().DescendantNodes(node=>node.FullSpan.IntersectsWith(span)).OfType<ExpressionSyntax>()){
            if(!span.Contains(node.Span)){continue;}
            var symbol=model.GetSymbolInfo(node).Symbol;
            var type=symbol as INamedTypeSymbol??symbol?.ContainingType;
            if(type is null||symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or
                IMethodSymbol{MethodKind:MethodKind.LocalFunction or MethodKind.AnonymousFunction}){continue;}
            var ns=type.ContainingNamespace.ToDisplayString();
            var fromDatabase=type.ContainingAssembly.Name==databaseAssembly;
            if(fromDatabase){
                if(type.Name.EndsWith("Transaction",StringComparison.Ordinal)||ns.EndsWith(".Procedures",StringComparison.Ordinal)||
                    type.BaseType?.ToDisplayString()=="Seamless.Database.DatabaseContainer"){
                    diagnostics.Add(new("ManagementCodePolicy","一時クエリは q の読み取り口を使用してください。",model.SyntaxTree.FilePath,node.SpanStart,node.Span.Length));
                }
                continue;
            }
            if(ns=="System"||ns.StartsWith("System.",StringComparison.Ordinal)||ns=="Seamless.Linq"||
                ns=="Seamless.Collections"&&type.Name is "ISet" or "IRecord" or "IUnorderedEnumerable"||
                ns=="Seamless.Database.SqlServer.Types"||type.IsAnonymousType||type.IsTupleType){
                continue;
            }
            diagnostics.Add(new("ManagementCodePolicy","一時クエリで使用できない型またはメンバーです: "+type.ToDisplayString(),model.SyntaxTree.FilePath,node.SpanStart,node.Span.Length));
        }
        return diagnostics.Distinct().ToArray();
    }

    private static object? InvokeAdHoc(MethodInfo method,object? instance,object?[] arguments){
        try{return method.Invoke(instance,arguments);}
        catch(TargetInvocationException error) when(error.InnerException is not null){
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    // DB の名前空間と、読み取り口を受け取るビューや関数が置かれた名前空間。取り込んだ DB は、ビューと関数を別の名前空間に持つ。
    private static IEnumerable<string> QueryNamespaces(Type entry)=>entry.Assembly.GetTypes().Where(type=>type is{IsPublic:true,IsAbstract:true,IsSealed:true}
        &&type.GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly).Any(method=>method.GetParameters() is [var first,..]
            &&first.ParameterType is{IsInterface:true,Name:"IReader"} reader&&reader.Assembly==entry.Assembly))
        .Select(static type=>type.Namespace).Prepend(entry.Namespace).OfType<string>().Distinct(StringComparer.Ordinal);
    private static string EscapeQualifiedName(string name)=>string.Join(".",name.Split('.').Select(part=>"@"+part));
    private static string SourceTypeName(Type type)=>"global::"+EscapeQualifiedName(type.FullName!.Replace('+','.'));

    private static ObjectExecutionResult ReadAdHocValue(long version,object? value,CancellationToken cancellation,bool scalarObject,
        int responseBytes=MaximumRowResponseBytes,int rowLimit=100,DatabaseQuery? query=null,Action? observed=null){
        cancellation.ThrowIfCancellationRequested();
        if(scalarObject||value is not IEnumerable sequence||value is string or byte[]){
            observed?.Invoke();
            var scalar=WriteResult(query,value);
            if(Encoding.UTF8.GetByteCount(scalar.GetRawText())>responseBytes){
                throw new ManagementException("Limit","戻り値が応答上限を超えています。");
            }
            return new(version,false,scalar,[],[],false);
        }
        var type=query?.ResultType??RowType(value);
        CatalogField[] columns=query?.Values is{} known?Fields(known.Columns):type is null?[]:RuntimeValueJson.Columns(type);
        var rows=new List<JsonElement>();var bytes=0;var more=false;
        using(var reader=OpenResult(query,sequence)){
            while(reader.MoveNext()){
                cancellation.ThrowIfCancellationRequested();
                observed?.Invoke();
                if(rows.Count==rowLimit){more=true;break;}
                var row=RuntimeValueJson.Encode(reader.Write);
                var size=Encoding.UTF8.GetByteCount(row.GetRawText())+256;
                if(size>responseBytes-bytes){
                    if(rows.Count==0){throw new ManagementException("Limit","1行の表示データが応答上限を超えています。");}
                    more=true;
                    break;
                }
                rows.Add(row);
                bytes+=size;
            }
        }
        return new(version,true,null,rows.ToArray(),columns,more);
    }
    private static Type? RowType(object rows)=>rows.GetType().GetInterfaces().FirstOrDefault(static item=>item.IsGenericType&&item.GetGenericTypeDefinition()==typeof(IEnumerable<>))?.GenericTypeArguments[0];
    /// <summary>結果の値を1つ書く。生成した書き方があれば、それを使う。</summary>
    private static JsonElement WriteResult(DatabaseQuery? query,object? value){
        if(value is null||query?.Values is not{} known){return RuntimeValueJson.Serialize(value);}
        try{return RuntimeValueJson.Encode(writer=>known.WriteValue(writer,value));}
        catch(RowValueException error){throw new ManagementException("ResultLimit",error.Message);}
    }
    /// <summary>結果の行を書く口を開く。生成した書き方が無いときと、段階の比較で行の型が違うときは、その型の書き方を1回だけ組み立てる。</summary>
    private static QueryRowReader OpenResult(DatabaseQuery? query,IEnumerable sequence)=>query?.Values?.Open(sequence)
        ??(RowType(sequence) is{} type?RuntimeValueWriter.For(type).Open(sequence):null)
        ??RuntimeValueWriter.For(typeof(object)).Open(sequence.Cast<object?>())!;
    private static object?[] ReadArguments(DatabaseQuery query,JsonElement[] arguments)=>query.Parameters.Select((parameter,index)=>parameter.Read is{} read
        ?RuntimeValueJson.Read(parameter.Name,()=>read(arguments[index])):RuntimeValueJson.ReadArgument(parameter.Name,arguments[index],parameter.Type)).ToArray();
}
