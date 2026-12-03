using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Threading;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator{
    // DB 生成器の名前付き入口だけに接続し、利用者のメンバーと一般の傍受には手を加えない。
    private static string? BuildStandaloneView(MethodDeclarationSyntax declaration,SemanticModel model,CancellationToken cancellation){
        if(!declaration.Identifier.ValueText.StartsWith("ReadQuery",StringComparison.Ordinal)||
            declaration.ExpressionBody?.Expression is not {} readExpression||
            model.GetDeclaredSymbol(declaration,cancellation) is not{Parameters.Length:>0} method){return null;}
        var referenced=model.GetSymbolInfo(readExpression,cancellation).Symbol;
        var isFunction=readExpression is InvocationExpressionSyntax;
        var query=referenced switch{
            IPropertySymbol{GetMethod:{} getter} when !isFunction=>getter,
            IMethodSymbol function when isFunction=>function.ReducedFrom??function,
            _=>null
        };
        if(query is null||!LinqRewrite判定(query,model.Compilation)){return null;}
        var analysis=LinqExpressionAnalyzer.Analyze(method,model.Compilation);
        if(!analysis.HasEnumerableCall){return null;}
        var helper=method.ContainingType;
        var entryName=method.Name.Substring("Read".Length);
        var entry=helper.GetMembers("Final"+entryName).OfType<IMethodSymbol>().SingleOrDefault()
            ??helper.GetMembers(entryName).OfType<IMethodSymbol>().SingleOrDefault();
        var invocation=entry?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax(cancellation).DescendantNodes()
            .OfType<InvocationExpressionSyntax>().SingleOrDefault(call=>call.Expression is IdentifierNameSyntax name&&name.Identifier.ValueText==method.Name);
        if(invocation is null){return null;}
        var parameter=method.Parameters[0];
        var reader=parameter.Type.ToDisplayString(完全修飾形式);
        var configuration=LinqConfigurationResolver.Resolve(query,model.Compilation) with{EmitOptimizationTrace=true};
        var importedView=!isFunction&&query.AssociatedSymbol?.GetAttributes().Any(static attribute=>
            attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ImportedDatabaseViewAttribute")==true;
        var parameters=method.Parameters.Select(item=>new InterceptParameterSpec(item.Name,item.Type.ToDisplayString(完全修飾形式))).ToArray();
        var target=new Linq傍受対象型(method.Name,entryName,"",method,method,invocation,helper,model,
            parameters,configuration,analysis,isLocalMethodInterception:true){StandaloneView=query,ImportedStandaloneView=importedView};
        if(!AnonymousTupleRegistry.IsSafeTarget(target,out _)){return null;}
        var state=new GenerationState(target);
        var fragments=new LinqFragmentBuilder(new GenerationPipeline(state));
        if(!fragments.TryBuild(target,out var helpers,out var body,state.EmittedUnsafeAccessors)||state.GeneratedFragments.Count==0){return null;}
        // 生成した補助処理も含め、未展開の例外を含む入口は公開ビューに取り付けない。
        const string unsupported="global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(";
        if(body.IndexOf(unsupported,StringComparison.Ordinal)>=0||helpers.IndexOf(unsupported,StringComparison.Ordinal)>=0){return null;}
        if(importedView){
            if((configuration.Optimizations&LinqOptimizations.Rewrite)!=0
                &&TryUseStandalonePrimaryKey(query,parameter,model.Compilation,body,cancellation,out var lookupBody)){
                body=lookupBody;
                RecordPhysicalChoice("CanonicalPrimaryKeyLookup","Scan one base table with a filter binding all integral primary-key components",
                    "Use the existing primary key lookup in a canonical read-only snapshot; otherwise evaluate the original filter");
            }
            if(configuration.Hoist&&TryReuseStandaloneSnapshotAverage(helpers,model.Compilation,(CSharpParseOptions)declaration.SyntaxTree.Options,
                cancellation,out var optimizedHelpers)){
                helpers=optimizedHelpers;
                RecordPhysicalChoice("ReadOnlySnapshotAverage","AVG evaluated at each predicate evaluation",
                    "AVG evaluated on first demand per enumerator in a read-only snapshot");
            }
        }
        cancellation.ThrowIfCancellationRequested();
        var markedBody=body;
        body=QueryProbeMarkers.Strip(body);
        // 取り込んだ生成入口のオフセットは利用者ファイルの位置ではない。
        state.PlanOrigins.Clear();
        var attributes=new StringBuilder();
        var plans=new List<ExecutionPlanDraft>();
        ExecutionPlanWriter.Append(attributes,target,state,body,markedBody,helpers,plans,out var profileBinding);
        if(plans.Count==0){return null;}
        var builder=new StringBuilder("#nullable enable annotations\n#nullable disable warnings\nusing global::System.Linq;\nusing global::Seamless.Linq;\n");
        var ns=helper.ContainingNamespace.IsGlobalNamespace?"":helper.ContainingNamespace.ToDisplayString(完全修飾形式).Replace("global::","");
        if(ns.Length>0){builder.AppendLine("namespace "+ns+"{");}
        var implementation=helper.Name+"_"+method.Name;
        builder.AppendLine($"internal static partial class {helper.Name}{{");
        var readArguments=string.Join(",",method.Parameters.Select(item=>item.Name));
        if(isFunction){
            builder.AppendLine($"    static partial void Optimize{entryName}({target.InterceptorParameterList},ref object? result,ref bool optimized){{result={implementation}.Read({readArguments});optimized=true;}}");
        }else{
            builder.AppendLine($"    static partial void Optimize{entryName}({reader} reader,ref {target.ReturnTypeName}? rows)=>rows={implementation}.Read(reader);");
        }
        if(helper.GetMembers("Capture"+entryName).Length!=0){
            builder.AppendLine($"    static partial void Capture{entryName}(ref string? source)=>source={Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(body,true)};");
        }
        builder.AppendLine("}");
        builder.AppendLine($"file static partial class {implementation}{{");
        builder.AppendLine(QueryProbeMarkers.Strip(helpers));
        builder.Append(attributes);
        builder.AppendLine($"    internal static {target.ReturnTypeName} Read({target.InterceptorParameterList}){{");
        builder.AppendLine(body);
        builder.AppendLine("    }");
        builder.AppendLine("}");
        if(ns.Length>0){builder.AppendLine("}");}
        var source=builder.ToString();
        bool Compiles(string code){
            var tree=CSharpSyntaxTree.ParseText(code,(CSharpParseOptions)declaration.SyntaxTree.Options,
                path:declaration.SyntaxTree.FilePath+"."+method.Name+".FLinq.g.cs",cancellationToken:cancellation);
            return !model.Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree).GetDiagnostics(cancellationToken:cancellation)
                .Any(item=>item.Severity==DiagnosticSeverity.Error);
        }
        if(!Compiles(source)){return null;}
        var bindFinal=helper.GetMembers("BindMeasureFinal"+entryName).Length!=0;
        var measuredScan=bindFinal?InstrumentStageScan(target,markedBody,plans[0].Document):null;
        var boundWhere=false;
        if(bindFinal&&QueryProfileSource.InstrumentFinalStage(target,state,profileBinding,measuredScan??markedBody,helpers) is{} measuredWhere){
            var arguments=string.Concat(method.Parameters.Skip(1).Select((parameter,index)=>
                $",({parameter.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            var profiledContainer=implementation+"_MeasuredWhere";
            var binding=$"\ninternal static partial class {helper.Name}{{\n    static partial void BindMeasureFinal{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{profiledContainer}.Read(reader{arguments});\n}}\n"
                +$"file static class {profiledContainer}{{\n{measuredWhere.Helpers}\n    internal static {target.ReturnTypeName} Read({target.InterceptorParameterList}){{\n{measuredWhere.Body}\n    }}\n}}\n";
            var measuredSource=source+(ns.Length==0?binding:$"namespace {ns}{{{binding}}}\n");
            if(Compiles(measuredSource)){
                source=measuredSource;
                plans[0]=plans[0] with{ProfiledMethodName="Read",ProfiledContainerName=profiledContainer};
                boundWhere=true;
            }
        }
        var measuredCount=bindFinal&&!boundWhere
            ?QueryProfileSource.InstrumentFinalCount(target,profileBinding,measuredScan??markedBody):null;
        var boundMeasured=false;
        if(!boundWhere&&(measuredCount??measuredScan) is{} measuredBody){
            var arguments=string.Concat(method.Parameters.Skip(1).Select((parameter,index)=>
                $",({parameter.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            var binding=$"\ninternal static partial class {helper.Name}{{\n    static partial void BindMeasureFinal{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{implementation}.ReadMeasured(reader{arguments});\n}}\n"
                +$"file static partial class {implementation}{{\n    internal static {target.ReturnTypeName} ReadMeasured({target.InterceptorParameterList}){{\n{QueryProbeMarkers.Strip(measuredBody)}\n    }}\n}}\n";
            var measuredSource=source+(ns.Length==0?binding:$"namespace {ns}{{{binding}}}\n");
            if(Compiles(measuredSource)){
                source=measuredSource;
                boundMeasured=true;
                if(measuredCount is not null){plans[0]=plans[0] with{ProfiledMethodName="ReadMeasured",ProfiledContainerName=implementation};}
            }
        }
        var profileCode=new StringBuilder();
        if(!boundMeasured&&!boundWhere&&isFunction&&bindFinal&&
            QueryProfileSource.Write(profileCode,target,state,body,markedBody,"",profileBinding,out var profiledName,helpers)){
            var arguments=string.Concat(method.Parameters.Skip(1).Select((item,index)=>
                $",({item.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            var profiledContainer=implementation+"_Measured";
            var binding=$"\ninternal static partial class {helper.Name}{{\n    static partial void BindMeasureFinal{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{profiledContainer}.{target.MethodName}(reader{arguments});\n}}\nfile static class {profiledContainer}{{\n{profileCode}}}\n";
            var profiledSource=source+(ns.Length==0?binding:$"namespace {ns}{{{binding}}}\n");
            if(Compiles(profiledSource)){
                source=profiledSource;
                plans[0]=plans[0] with{ProfiledMethodName=profiledName,ProfiledContainerName=profiledContainer};
            }
        }
        var logical=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,isFunction,"Logical",
            state.LogicalStageExpression,state.LogicalStageMethods,cancellation);
        var pipeline=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,isFunction,"Pipeline",
            state.PipelineStageExpression,null,cancellation);
        var stageProfiles=new Dictionary<string,ExecutionPlanDocument>(StringComparer.Ordinal);
        var measuredOriginal=BuildMeasured("Original","Original",state.OriginalStageExpression,state.OriginalStageSelectTypes);
        var measuredLogical=BuildMeasured("Logical","AfterLogicalOptimization",logical.Length==0?null:state.LogicalStageExpression,state.LogicalStageSelectTypes);
        var measuredPipeline=BuildMeasured("Pipeline","AfterPipelineOptimization",pipeline.Length==0?null:state.PipelineStageExpression);
        var stageTrace=string.Empty;
        if(helper.GetMembers("CaptureStages"+entryName).Length!=0){
            var trace=state.Trace!.CreateDocument();
            // 計測の識別子とコード位置は、段階の入口へ実際に出力した式から採番する。
            var original=stageProfiles.ContainsKey("Original")
                ?$"return {state.OriginalStageExpression};"
                :(query.AssociatedSymbol??query).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation).ToString();
            var logicalCode=logical.Length==0?null:$"return {state.LogicalStageExpression};";
            var pipelineCode=pipeline.Length==0?null:$"return {state.PipelineStageExpression};";
            var plan=plans[0].Document;
            var profiles=stageProfiles.Count==0?null:stageProfiles;
            var json=SerializeStageTrace(trace,original,logicalCode,pipelineCode,body,plan,stageProfiles:profiles);
            plans[0]=plans[0] with{StageTrace=new(trace,original,logicalCode,pipelineCode,body,plan,json,profiles)};
            var traceBuilder=new StringBuilder();
            if(ns.Length>0){traceBuilder.AppendLine($"namespace {ns}{{");}
            traceBuilder.AppendLine($"internal static partial class {helper.Name}{{");
            traceBuilder.AppendLine($"    static partial void CaptureStages{entryName}(ref string? trace)=>trace={Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(json,true)};");
            traceBuilder.AppendLine("}");
            if(ns.Length>0){traceBuilder.AppendLine("}");}
            stageTrace=traceBuilder.ToString();
        }

        return GeneratedControlFlowCapture.Complete(source+logical+pipeline+stageTrace+measuredOriginal+measuredLogical+measuredPipeline,[target],plans.ToArray());

        void RecordPhysicalChoice(string rule,string before,string after){
            if(state.Trace is not{} trace){return;}
            var run=trace.BeginRun(OptimizationLayer.Pipeline);
            trace.RecordPipeline(run,"StandaloneView",rule,1,1,1,0,before,after);
            trace.EndRun(run,OptimizationLayer.Pipeline,1,OptimizationTermination.FixedPoint);
        }

        string BuildMeasured(string stage,string stageKey,string? expression,IReadOnlyDictionary<string,string>? selectTypes=null){
            if(expression is null){return string.Empty;}
            var method="Measure"+stage;
            if(InstrumentStageOperators(target,plans[0].Document,stageKey,expression,finishWithStage:true,normalized:stage=="Pipeline",selectTypes:selectTypes) is {} filter){
                var measured=BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,true,method,
                    filter.Body,null,cancellation,bodyIsStatements:true,resultProbe:filter.ResultProbe);
                if(measured.Length>0){stageProfiles.Add(stageKey,filter.Plan);return measured;}
            }
            return BuildStandaloneStageExpression(model,declaration,helper,target,state,entryName,reader,ns,true,method,
                InstrumentStageJoin(expression,normalized:stage=="Pipeline"),null,cancellation);
        }
    }

    private static bool TryReuseStandaloneSnapshotAverage(string helpers,Compilation compilation,CSharpParseOptions parseOptions,
        CancellationToken cancellation,out string rewritten){
        const string aggregate="global::Seamless.Database.SqlServer.Functions.AggregateFunctions.Avg";
        const string select="global::System.Linq.Enumerable.Select";
        rewritten=helpers;
        if(!helpers.Contains(aggregate+"(",StringComparison.Ordinal)){return false;}
        var tree=CSharpSyntaxTree.ParseText("#nullable enable\nfile static class SnapshotAverageProbe{\n"+helpers+"\n}",parseOptions,
            cancellationToken:cancellation);
        var root=tree.GetRoot(cancellation);
        var calls=root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call=>call.Expression.ToString()==aggregate).Take(2).ToArray();
        if(calls.Length!=1){return false;}
        var average=calls[0];
        var averageArguments=average.ArgumentList.Arguments;
        if(averageArguments.Count!=2||averageArguments[0].Expression is not InvocationExpressionSyntax projection
            ||projection.Expression.ToString()!=select){return false;}
        var projectionArguments=projection.ArgumentList.Arguments;
        if(projectionArguments.Count!=2
            ||projectionArguments[1].Expression is not SimpleLambdaExpressionSyntax{Body:ExpressionSyntax columnExpression} lambda
            ||projectionArguments[0].Expression is not MemberAccessExpressionSyntax table
            ||average.FirstAncestorOrSelf<MethodDeclarationSyntax>() is not{} method||method.Identifier.ValueText!="TryGetNext"
            ||method.Parent is not StructDeclarationSyntax enumerator
            ||!average.Ancestors().OfType<IfStatementSyntax>().Any(branch=>branch.Condition.Span.Contains(average.Span))){
            return false;
        }
        var semantic=compilation.AddSyntaxTrees(tree).GetSemanticModel(tree);
        if(semantic.GetConstantValue(averageArguments[1].Expression,cancellation) is not{HasValue:true,Value:byte scale}
            ||semantic.GetTypeInfo(average,cancellation).Type is not INamedTypeSymbol averageType
            ||averageType.TypeArguments.Length!=1||averageType.TypeArguments[0].SpecialType!=SpecialType.System_Decimal
            ||averageType.OriginalDefinition.SpecialType!=SpecialType.System_Nullable_T
            ||semantic.GetSymbolInfo(projection,cancellation).Symbol is not IMethodSymbol projectionMethod
            ||projectionMethod.ContainingType.ToDisplayString()!="System.Linq.Enumerable"){
            return false;
        }
        // 読み取りのたびに利用者コードを呼ぶ計算列を除外し、保存フィールドの読み出しだけを許可する。
        var column=semantic.GetOperation(columnExpression,cancellation);
        while(true){
            if(column is Microsoft.CodeAnalysis.Operations.IConversionOperation{OperatorMethod:null} conversion){column=conversion.Operand;}
            else if(column is Microsoft.CodeAnalysis.Operations.IParenthesizedOperation parentheses){column=parentheses.Operand;}
            else{break;}
        }
        if(column is not Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation{
                Instance:Microsoft.CodeAnalysis.Operations.IParameterReferenceOperation parameter} property
            ||!SymbolEqualityComparer.Default.Equals(parameter.Parameter,semantic.GetDeclaredSymbol(lambda.Parameter,cancellation))
            ||!IsStoredImportedColumn(property.Property,compilation,cancellation)){
            return false;
        }
        if(semantic.GetSymbolInfo(table,cancellation).Symbol is not IPropertySymbol{ContainingType.TypeKind:TypeKind.Interface}){
            return false;
        }
        MemberAccessExpressionSyntax? database=null;
        for(ExpressionSyntax receiver=table.Expression;receiver is MemberAccessExpressionSyntax member;receiver=member.Expression){
            if(member.Name.Identifier.ValueText=="Database"&&member.Expression is MemberAccessExpressionSyntax{Expression:ThisExpressionSyntax}){
                database=member;
                break;
            }
            if(semantic.GetSymbolInfo(member,cancellation).Symbol is not IPropertySymbol{ContainingType.TypeKind:TypeKind.Interface}){
                return false;
            }
        }
        if(database is null
            ||semantic.GetSymbolInfo(database,cancellation).Symbol is not IPropertySymbol{Type:INamedTypeSymbol{Name:"IReader",ContainingType:{} container}}
            ||container.GetTypeMembers("__IReadOnlyQueryReader").SingleOrDefault() is not{TypeKind:TypeKind.Interface} readerType){
            return false;
        }
        var guardedReader=readerType.ToDisplayString(完全修飾形式);
        var scaleLiteral=SyntaxFactory.ParseExpression("(byte)"+scale.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
        var aggregateExpression=average.ReplaceNode(averageArguments[1].Expression,scaleLiteral);
        var evaluation=SyntaxFactory.ParseMemberDeclaration($$"""
            private decimal? __ReadSnapshotAverage(){
                if(this.__snapshotAverageReady){return this.__snapshotAverage;}
                var value={{aggregateExpression}};
                if({{database.Expression}} is {{guardedReader}}{HasReadOnlySnapshot:true}){
                    this.__snapshotAverage=value;
                    this.__snapshotAverageReady=true;
                }
                return value;
            }
            """)!;
        var changed=enumerator.ReplaceNode(average,SyntaxFactory.ParseExpression("this.__ReadSnapshotAverage()").WithTriviaFrom(average))
            .AddMembers(SyntaxFactory.ParseMemberDeclaration("private bool __snapshotAverageReady;")!,
                SyntaxFactory.ParseMemberDeclaration("private decimal? __snapshotAverage;")!,evaluation);
        var wrapper=(ClassDeclarationSyntax)root.DescendantNodes().First(node=>node is ClassDeclarationSyntax);
        rewritten=string.Join("\n",wrapper.ReplaceNode(enumerator,changed).Members.Select(static member=>member.ToFullString()));
        return true;
    }

    private static bool IsStoredImportedColumn(IPropertySymbol property,Compilation compilation,CancellationToken cancellation){
        if(property.ContainingType.TypeKind!=TypeKind.Struct
            ||!property.GetAttributes().Any(static attribute=>
                attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ImportedDatabaseColumnAttribute")
            ||property.GetAttributes().Any(static attribute=>
                attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ComputedColumnAttribute")){
            return false;
        }
        return IsFieldRead(GetStandalonePropertyRead(property,compilation,cancellation));
    }

    private static Microsoft.CodeAnalysis.IOperation? GetStandalonePropertyRead(IPropertySymbol property,Compilation compilation,CancellationToken cancellation){
        var implementation=property.PartialImplementationPart??property;
        var declaration=implementation.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax(cancellation) as PropertyDeclarationSyntax;
        var value=declaration?.AccessorList?.Accessors.SingleOrDefault(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
            ?.ExpressionBody?.Expression;
        return value is null?null:compilation.GetSemanticModel(value.SyntaxTree).GetOperation(value,cancellation);
    }

    private static bool IsFieldRead(Microsoft.CodeAnalysis.IOperation? operation){
        if(operation is not Microsoft.CodeAnalysis.Operations.IFieldReferenceOperation){return false;}
        while(operation is Microsoft.CodeAnalysis.Operations.IFieldReferenceOperation field){operation=field.Instance;}
        return operation is Microsoft.CodeAnalysis.Operations.IInstanceReferenceOperation;
    }

    private static string BuildStandaloneStageExpression(SemanticModel model,MethodDeclarationSyntax declaration,
        INamedTypeSymbol helper,Linq傍受対象型 target,GenerationState state,string entryName,string reader,string ns,
        bool isFunction,string stage,string? expression,string[]? bindings,CancellationToken cancellation,bool bodyIsStatements=false,string? resultProbe=null){
        if(expression is null||helper.GetMembers("Bind"+stage+entryName).Length==0){return string.Empty;}
        var source=new StringBuilder();
        if(ns.Length>0){source.AppendLine($"namespace {ns}{{");}
        source.AppendLine($"internal static partial class {helper.Name}{{");
        var stageName=stage+entryName;
        if(isFunction){
            var arguments=string.Concat(target.Method.Parameters.Skip(1).Select((parameter,index)=>
                $",({parameter.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            source.AppendLine($"    static partial void Bind{stage}{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{stageName}(reader{arguments});");
        }else{
            source.AppendLine($"    static partial void Bind{stage}{entryName}({reader} reader,ref global::System.Func<object?>? execute)=>execute=()=>{stageName}(reader);");
        }
        source.AppendLine($"    internal static {target.ReturnTypeName} {stageName}({target.InterceptorParameterList}){{");
        foreach(var change in state.Trace!.CreateDocument().Events){
            if(stage=="MeasureOriginal"||(stage is "Logical" or "MeasureLogical")&&change.Layer!=OptimizationLayer.Syntax){continue;}
            source.AppendLine($"        // {change.RuleId}");
            source.AppendLine("        // 前 "+GeneratedExecutionAnnotations.Clean(change.Before));
            source.AppendLine("        // 後 "+GeneratedExecutionAnnotations.Clean(change.After));
        }
        source.AppendLine(bodyIsStatements?expression:$"        return {expression};");
        source.AppendLine("    }");
        source.AppendLine("}");
        if(ns.Length>0){source.AppendLine("}");}

        var tree=CSharpSyntaxTree.ParseText("#nullable enable\nusing global::System.Linq;\nusing global::Seamless.Linq;\n"+source,
            (CSharpParseOptions)declaration.SyntaxTree.Options,cancellationToken:cancellation);
        var generated=model.Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree);
        if(generated.GetDiagnostics(cancellationToken:cancellation).Any(item=>item.Severity==DiagnosticSeverity.Error)){return string.Empty;}
        var body=tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method=>method.Identifier.ValueText==stageName).Body!;
        if(bodyIsStatements){
            var returns=body.DescendantNodes(node=>node is not(AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<ReturnStatementSyntax>().Take(3).ToArray();
            if(returns.Length!=2||returns[0].Expression is not {} ordinary||returns[1].Expression is not {} observed){return string.Empty;}
            // 同期の計測入口では、結果をローカルへ受け取ってから計測を閉じる。
            if(observed is IdentifierNameSyntax&&generated.GetSymbolInfo(observed,cancellation).Symbol is ILocalSymbol result
                &&result.DeclaringSyntaxReferences.Length==1
                &&result.DeclaringSyntaxReferences[0].GetSyntax(cancellation) is VariableDeclaratorSyntax{Initializer.Value:{} initializer}){
                observed=initializer;
            }
            if(!GetStandaloneStageMethodBindings(ordinary,generated).SequenceEqual(
                GetStandaloneStageMethodBindings(observed,generated,omitProbeCalls:true,resultProbe:resultProbe),StringComparer.Ordinal)){return string.Empty;}
        }
        return (bindings is null||bindings.SequenceEqual(GetStandaloneStageMethodBindings(body,generated),StringComparer.Ordinal))
            ?"\n"+source.ToString():string.Empty;
    }

    private static string[] GetStandaloneStageMethodBindings(SyntaxNode node,SemanticModel model,bool omitProbeCalls=false,string? resultProbe=null)=>
        node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Select(invocation=>model.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
            .Where(method=>!omitProbeCalls||method?.ContainingType.ToDisplayString()!="Seamless.Execution.RegionProbe")
            .Where(method=>resultProbe is null||method is not{MethodKind:MethodKind.LocalFunction}||method.Name!=resultProbe)
            .Select(method=>(method?.ReducedFrom??method)?.OriginalDefinition.ToDisplayString(完全修飾形式)??string.Empty)
            .ToArray();
}
