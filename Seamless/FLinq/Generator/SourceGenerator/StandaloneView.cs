using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Threading;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator{
    /// <summary>
    /// 1つの問い合わせの入口だけを残した解析用のコンパイル。DB の生成器は、すべての問い合わせの入口を1つの型に書く。
    /// 全部を残すと、書いたコードを確かめるたびに全員分を組み直し、時間が問い合わせの数の2乗で増える。
    /// </summary>
    private static (MethodDeclarationSyntax Declaration,SemanticModel Model) KeepOneQuery(MethodDeclarationSyntax declaration,Compilation compilation,CancellationToken cancellation){
        var tree=declaration.SyntaxTree;
        var name=declaration.Identifier.ValueText;
        if(!name.StartsWith("ReadQuery",StringComparison.Ordinal)||declaration.Parent is not ClassDeclarationSyntax helper){return (declaration,compilation.GetSemanticModel(tree));}
        var suffix=name.Substring("Read".Length);
        // 実行計画は入口の位置を残す。位置が変わらないように、ほかの問い合わせの分は同じ幅の空白にする。
        var text=tree.GetText(cancellation).ToString().ToCharArray();
        foreach(var member in helper.Members.OfType<MethodDeclarationSyntax>()){
            if(member.Identifier.ValueText.EndsWith(suffix,StringComparison.Ordinal)){continue;}
            for(var position=member.SpanStart;position<member.Span.End;position++){
                if(text[position] is not('\r' or '\n')){text[position]=' ';}
            }
        }
        var reduced=CSharpSyntaxTree.ParseText(SourceText.From(new string(text),Encoding.UTF8),(CSharpParseOptions)tree.Options,tree.FilePath,cancellation);
        var kept=reduced.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>().Single(method=>method.SpanStart==declaration.SpanStart);
        return (kept,compilation.ReplaceSyntaxTree(tree,reduced).GetSemanticModel(reduced));
    }

    // DB 生成器の名前付き入口だけに接続し、利用者のメンバーと一般の傍受には手を加えない。
    private static string? BuildStandaloneView(MethodDeclarationSyntax declaration,SemanticModel model,CancellationToken cancellation,
        out 単独クエリ校正ソース? 校正ソース,int level,SourceProductionContext context){
        校正ソース=null;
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
        if(query is null){return null;}
        var analysis=LinqExpressionAnalyzer.Analyze(method,model.Compilation);
        var helper=method.ContainingType;
        var entryName=method.Name.Substring("Read".Length);
        var entry=helper.GetMembers("Final"+entryName).OfType<IMethodSymbol>().SingleOrDefault()
            ??helper.GetMembers(entryName).OfType<IMethodSymbol>().SingleOrDefault();
        var invocation=entry?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax(cancellation).DescendantNodes()
            .OfType<InvocationExpressionSyntax>().SingleOrDefault(call=>call.Expression is IdentifierNameSyntax name&&name.Identifier.ValueText==method.Name);
        if(invocation is null){return null;}
        var parameter=method.Parameters[0];
        var reader=parameter.Type.ToDisplayString(完全修飾形式);
        var navigation=BindNavigation(declaration,model,query,method,helper,entryName,isFunction,cancellation);
        if(navigation is not null){return navigation;}
        if(!analysis.HasEnumerableCall||!LinqRewrite判定(query,model.Compilation)){
            if(level is not (1 or 2)){return null;}
            // 列挙演算のない値関数等には適用する変換がない。指定段階の入口から宣言を直接呼ぶ。
            var ns=helper.ContainingNamespace.IsGlobalNamespace?"":helper.ContainingNamespace.ToDisplayString();
            var stage=level==1?"Logical":"Pipeline";
            var args=string.Concat(method.Parameters.Skip(1).Select((p,i)=>$",({p.Type.ToDisplayString(完全修飾形式)})arguments[{i}]!"));
            var bind=isFunction?$"global::System.Func<object?[],object?>? execute)=>execute=arguments=>{method.Name}(reader{args});":
                $"global::System.Func<object?>? execute)=>execute=()=>{method.Name}(reader);";
            var body=$"internal static partial class {helper.Name}{{static partial void Bind{stage}{entryName}({reader} reader,ref {bind}}}";
            return "#nullable enable\n"+(ns.Length==0?body:$"namespace {ns}{{{body}}}");
        }
        var configuration=LinqConfigurationResolver.Resolve(query,model.Compilation) with{EmitOptimizationTrace=true};
        var parameters=method.Parameters.Select(item=>new InterceptParameterSpec(item.Name,item.Type.ToDisplayString(完全修飾形式))).ToArray();
        var target=new Linq傍受対象型(method.Name,entryName,"",method,method,invocation,helper,model,
            parameters,configuration,analysis,isLocalMethodInterception:true){StandaloneView=query};
        if(!AnonymousTupleRegistry.IsSafeTarget(target,out _))
            return null;
        var 校正対象=単独クエリ校正対象を取得する(method,model.Compilation);
        var 状態=new GenerationState(target){校正判定型=校正対象?.判定型};
        var 断片一覧=new LinqFragmentBuilder(new GenerationPipeline(状態));
        if(!断片一覧.TryBuild(target,out var 補助処理一覧,out var 本体,状態.EmittedUnsafeAccessors)||状態.GeneratedFragments.Count==0){
            foreach(var failure in 状態.InlineFailures){
                context.ReportDiagnostic(Diagnostic.Create(ViewInliningSkipped,Location.None,failure.Member,failure.Reason));
            }
            return null;
        }
        // 生成した補助処理も含め、未展開の例外を含む入口は公開ビューに取り付けない。
        const string 未対応項目="global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(";
        if(本体.IndexOf(未対応項目,StringComparison.Ordinal)>=0||補助処理一覧.IndexOf(未対応項目,StringComparison.Ordinal)>=0)
            return null;
        if(!isFunction){
            if((configuration.Optimizations&LinqOptimizations.Rewrite)!=0
                &&単独クエリの主キー探索を書き出す(query,parameter,model.Compilation,本体,状態.LogicalStageExpression,cancellation,out var 探索処理の本体)){
                本体=探索処理の本体;
                RecordPhysicalChoice("CanonicalPrimaryKeyLookup","Scan one base table with a filter binding all integral primary-key components",
                    "Use the existing primary key lookup in a canonical read-only snapshot; otherwise evaluate the original filter");
            }
            if(configuration.Hoist&&TryReuseStandaloneSnapshotAverage(補助処理一覧,model.Compilation,(CSharpParseOptions)declaration.SyntaxTree.Options,
                cancellation,out var 最適化した補助処理)){
                補助処理一覧=最適化した補助処理;
                RecordPhysicalChoice("ReadOnlySnapshotAverage","AVG evaluated at each predicate evaluation",
                    "AVG evaluated on first demand per enumerator in a read-only snapshot");
            }
        }
        cancellation.ThrowIfCancellationRequested();
        var 印を付けた本体=本体;
        本体=QueryProbeMarkers.Strip(本体);
        // 取り込んだ生成入口のオフセットは利用者ファイルの位置ではない。
        状態.PlanOrigins.Clear();
        var 属性一覧=new StringBuilder();
        var 計画一覧=new List<ExecutionPlanDraft>();
        ExecutionPlanWriter.Append(属性一覧,target,状態,本体,印を付けた本体,補助処理一覧,計画一覧,out var 校正までの参照);
        if(計画一覧.Count==0)
            return null;
        var 解析オプション=(CSharpParseOptions)declaration.SyntaxTree.Options;
        var 判定ソース=校正対象?.校正ソースを生成する(計画一覧[0].Document,解析オプション,cancellation);
        var 構築器=new StringBuilder("#nullable enable annotations\n#nullable disable warnings\nusing global::System.Linq;\nusing global::Seamless.Linq;\n");
        var 名前空間=helper.ContainingNamespace.IsGlobalNamespace?"":helper.ContainingNamespace.ToDisplayString(完全修飾形式).Replace("global::","");
        if(名前空間.Length>0){構築器.AppendLine("namespace "+名前空間+"{");}
        var implementation=helper.Name+"_"+method.Name;
        構築器.AppendLine($"internal static partial class {helper.Name}{{");
        var readArguments=string.Join(",",method.Parameters.Select(item=>item.Name));
        // 展開で宣言本体を通らなくなるときだけ、通常実行が使う入口を REL に結び付ける。
        // 生成 C# の Read 本体や計測用の入口は、それぞれの生成ファイルで追えるように残す。
        string? 宣言行=null;
        if((query.AssociatedSymbol??query).Locations.FirstOrDefault()?.GetMappedLineSpan() is{HasMappedPath:true} 位置
            &&位置.Path.EndsWith(".rel",StringComparison.OrdinalIgnoreCase)){
            宣言行="#line "+(位置.StartLinePosition.Line+1).ToString(global::System.Globalization.CultureInfo.InvariantCulture)+" \""+位置.Path+"\"";
        }
        var 入口宣言="";
        var 入口本体="";
        var 入口末尾="";
        if(isFunction){
            入口宣言=$"    static partial void Optimize{entryName}({target.InterceptorParameterList},ref object? result,ref bool optimized){{";
            入口本体=$"result={implementation}.Read({readArguments});";
            入口末尾="optimized=true;}";
        }else{
            入口宣言=$"    static partial void Optimize{entryName}({reader} reader,ref {target.ReturnTypeName}? rows)=>";
            入口本体=$"rows={implementation}.Read(reader);";
        }
        if(level==3&&宣言行 is not null){
            // 署名や後続のフラグ更新を同じ行に割り当てると、REL の行末を越えた位置で複数回停止する。
            構築器.AppendLine(入口宣言).AppendLine(宣言行).AppendLine(入口本体).AppendLine("#line default");
            if(入口末尾.Length!=0){構築器.AppendLine(入口末尾);}
        }else{
            構築器.AppendLine(入口宣言+入口本体+入口末尾);
        }
        if(helper.GetMembers("Capture"+entryName).Length!=0){
            構築器.AppendLine($"    static partial void Capture{entryName}(ref string? source)=>source={Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(本体,true)};");
        }
        if(判定ソース is not null&&helper.GetMembers("校正箇所を取得する"+entryName).Length!=0){
            var 校正箇所一覧=計画一覧[0].Document.Nodes.Where(node=>
                node.Properties.TryGetValue("OptimizationDecision.Selector",out var selector)&&selector==校正対象!.判定型&&
                ((node.Properties.TryGetValue("OptimizationDecision.TypedCompositeCalibration",out var typed)&&typed=="ReadSnapshot")||
                    (node.Properties.TryGetValue("OptimizationDecision.Calibration",out var general)&&general=="ReadSnapshot"))&&
                node.Properties.ContainsKey("OptimizationDecision.OperatorId")&&node.Properties.ContainsKey("OptimizationDecision.Site"))
                .Select(node=>(Id:int.Parse(node.Properties["OptimizationDecision.OperatorId"],global::System.Globalization.CultureInfo.InvariantCulture),
                    Site:node.Properties["OptimizationDecision.Site"]))
                .GroupBy(static node=>node.Id).Where(static group=>group.Count()==1).Select(static group=>group.Single())
                .OrderBy(static node=>node.Id).Select(static node=>$"({node.Id},{Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(node.Site,true)})")
                .ToArray();
            if(校正箇所一覧.Length!=0){
                構築器.AppendLine($"    static partial void 校正箇所を取得する{entryName}(ref (int OperatorId,string Site)[] 校正箇所)=>校正箇所=[{string.Join(",",校正箇所一覧)}];");
            }
        }
        構築器.AppendLine("}");
        構築器.AppendLine($"file static partial class {implementation}{{");
        構築器.AppendLine(QueryProbeMarkers.Strip(補助処理一覧));
        構築器.Append(属性一覧);
        構築器.AppendLine($"    internal static {target.ReturnTypeName} Read({target.InterceptorParameterList}){{");
        構築器.AppendLine(本体);
        構築器.AppendLine("    }");
        構築器.AppendLine("}");
        if(名前空間.Length>0){構築器.AppendLine("}");}
        var source=構築器.ToString();
        bool Compiles(string code){
            var tree=CSharpSyntaxTree.ParseText(code,解析オプション,
                path:declaration.SyntaxTree.FilePath+"."+method.Name+".FLinq.g.cs",cancellationToken:cancellation);
            var compilation=model.Compilation.AddSyntaxTrees(tree);
            if(判定ソース is not null){compilation=compilation.AddSyntaxTrees(判定ソース);}
            return !compilation.GetSemanticModel(tree).GetDiagnostics(cancellationToken:cancellation)
                .Any(item=>item.Severity==DiagnosticSeverity.Error);
        }
        if(!Compiles(source))
            return null;
        if(判定ソース is not null){
            var diagnosticModel=model.Compilation.AddSyntaxTrees(判定ソース).GetSemanticModel(判定ソース);
            if(diagnosticModel.GetDiagnostics(cancellationToken:cancellation).Any(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error))
                return null;
            校正ソース=new(校正対象!.ソース名,校正対象.判定型,判定ソース.GetText(cancellation));
        }
        var 最終の結合処理=helper.GetMembers("BindMeasureFinal"+entryName).Length!=0;
        var measuredScan=最終の結合処理?InstrumentStageScan(target,印を付けた本体,計画一覧[0].Document):null;
        var boundWhere=false;
        if(最終の結合処理&&QueryProfileSource.InstrumentFinalStage(target,状態,校正までの参照,measuredScan??印を付けた本体,補助処理一覧) is{} measuredWhere){
            var arguments=string.Concat(method.Parameters.Skip(1).Select((parameter,index)=>
                $",({parameter.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            var profiledContainer=implementation+"_MeasuredWhere";
            var binding=$"\ninternal static partial class {helper.Name}{{\n    static partial void BindMeasureFinal{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{profiledContainer}.Read(reader{arguments});\n}}\n"
                +$"file static class {profiledContainer}{{\n{measuredWhere.Helpers}\n    internal static {target.ReturnTypeName} Read({target.InterceptorParameterList}){{\n{measuredWhere.Body}\n    }}\n}}\n";
            var measuredSource=source+(名前空間.Length==0?binding:$"namespace {名前空間}{{{binding}}}\n");
            if(Compiles(measuredSource)){
                source=measuredSource;
                計画一覧[0]=計画一覧[0] with{ProfiledMethodName="Read",ProfiledContainerName=profiledContainer};
                boundWhere=true;
            }
        }
        var measuredCount=最終の結合処理&&!boundWhere
            ?QueryProfileSource.InstrumentFinalCount(target,校正までの参照,measuredScan??印を付けた本体):null;
        var boundMeasured=false;
        if(!boundWhere&&(measuredCount??measuredScan) is{} measuredBody){
            var arguments=string.Concat(method.Parameters.Skip(1).Select((parameter,index)=>
                $",({parameter.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            var binding=$"\ninternal static partial class {helper.Name}{{\n    static partial void BindMeasureFinal{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{implementation}.ReadMeasured(reader{arguments});\n}}\n"
                +$"file static partial class {implementation}{{\n    internal static {target.ReturnTypeName} ReadMeasured({target.InterceptorParameterList}){{\n{QueryProbeMarkers.Strip(measuredBody)}\n    }}\n}}\n";
            var measuredSource=source+(名前空間.Length==0?binding:$"namespace {名前空間}{{{binding}}}\n");
            if(Compiles(measuredSource)){
                source=measuredSource;
                boundMeasured=true;
                if(measuredCount is not null){計画一覧[0]=計画一覧[0] with{ProfiledMethodName="ReadMeasured",ProfiledContainerName=implementation};}
            }
        }
        var profileCode=new StringBuilder();
        if(!boundMeasured&&!boundWhere&&isFunction&&最終の結合処理&&
            QueryProfileSource.Write(profileCode,target,状態,本体,印を付けた本体,"",校正までの参照,out var profiledName,補助処理一覧)){
            var arguments=string.Concat(method.Parameters.Skip(1).Select((item,index)=>
                $",({item.Type.ToDisplayString(完全修飾形式)})arguments[{index}]!"));
            var profiledContainer=implementation+"_Measured";
            var binding=$"\ninternal static partial class {helper.Name}{{\n    static partial void BindMeasureFinal{entryName}({reader} reader,ref global::System.Func<object?[],object?>? execute)=>execute=arguments=>{profiledContainer}.{target.MethodName}(reader{arguments});\n}}\nfile static class {profiledContainer}{{\n{profileCode}}}\n";
            var profiledSource=source+(名前空間.Length==0?binding:$"namespace {名前空間}{{{binding}}}\n");
            if(Compiles(profiledSource)){
                source=profiledSource;
                計画一覧[0]=計画一覧[0] with{ProfiledMethodName=profiledName,ProfiledContainerName=profiledContainer};
            }
        }
        var logical=BuildStandaloneStageExpression(model,declaration,helper,target,状態,entryName,reader,名前空間,isFunction,"Logical",
            状態.LogicalStageExpression,状態.LogicalStageMethods,cancellation,sourceLine:level switch{1=>宣言行,_=>null});
        // 正規化対象がないときだけ、束縛を検証済みの論理式がそのままパイプライン段階の出力になる。
        if(level==2&&logical.Length>0&&状態.PipelineStageExpression is null
            &&!状態.Trace!.CreateDocument().Events.Any(change=>change.Layer==OptimizationLayer.Pipeline&&change.Changed&&change.Phase!="StandaloneView")){
            状態.PipelineStageExpression=状態.LogicalStageExpression;
        }
        var pipeline=BuildStandaloneStageExpression(model,declaration,helper,target,状態,entryName,reader,名前空間,isFunction,"Pipeline",
            状態.PipelineStageExpression,null,cancellation,sourceLine:level switch{2=>宣言行,_=>null});
        var stageProfiles=new Dictionary<string,ExecutionPlanDocument>(StringComparer.Ordinal);
        var measuredOriginal=BuildMeasured("Original","Original",状態.OriginalStageExpression,状態.OriginalStageSelectTypes);
        var measuredLogical=BuildMeasured("Logical","AfterLogicalOptimization",logical.Length==0?null:状態.LogicalStageExpression,状態.LogicalStageSelectTypes);
        var measuredPipeline=BuildMeasured("Pipeline","AfterPipelineOptimization",pipeline.Length==0?null:状態.PipelineStageExpression);
        var stageTrace=string.Empty;
        var hasCaptureStages=helper.GetMembers("CaptureStages"+entryName).Length!=0;
        {
            var trace=状態.Trace!.CreateDocument();
            // 計測の識別子とコード位置は、段階の入口へ実際に出力した式から採番する。
            var original=状態.OriginalStageExpression is{Length:>0} origExpr
                ?$"return {origExpr};"
                :(query.AssociatedSymbol??query).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation).ToString();
            var logicalCode=状態.LogicalStageExpression is{Length:>0} logExpr?$"return {logExpr};":null;
            var pipelineCode=状態.PipelineStageExpression is{Length:>0} pipeExpr?$"return {pipeExpr};":null;
            var plan=計画一覧[0].Document;
            var profiles=stageProfiles.Count==0?null:stageProfiles;
            var json=SerializeStageTrace(trace,original,logicalCode,pipelineCode,本体,plan,stageProfiles:profiles);
            計画一覧[0]=計画一覧[0] with{StageTrace=new(trace,original,logicalCode,pipelineCode,本体,plan,json,profiles)};
            if(hasCaptureStages){
                var traceBuilder=new StringBuilder();
                if(名前空間.Length>0){traceBuilder.AppendLine($"namespace {名前空間}{{");}
                traceBuilder.AppendLine($"internal static partial class {helper.Name}{{");
                traceBuilder.AppendLine($"    static partial void CaptureStages{entryName}(ref string? trace)=>trace={Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(json,true)};");
                traceBuilder.AppendLine("}");
                if(名前空間.Length>0){traceBuilder.AppendLine("}");}
                stageTrace=traceBuilder.ToString();
            }
        }

        return GeneratedControlFlowCapture.Complete(source+logical+pipeline+stageTrace+measuredOriginal+measuredLogical+measuredPipeline,[target],計画一覧.ToArray(),判定ソース);

        void RecordPhysicalChoice(string rule,string before,string after){
            if(状態.Trace is not{} trace){return;}
            var run=trace.BeginRun(OptimizationLayer.Pipeline);
            trace.RecordPipeline(run,"StandaloneView",rule,1,1,1,0,before,after);
            trace.EndRun(run,OptimizationLayer.Pipeline,1,OptimizationTermination.FixedPoint);
        }

        string BuildMeasured(string stage,string stageKey,string? expression,IReadOnlyDictionary<string,string>? selectTypes=null){
            if(expression is null){return string.Empty;}
            var method="Measure"+stage;
            if(InstrumentStageOperators(target,計画一覧[0].Document,stageKey,expression,finishWithStage:true,normalized:stage=="Pipeline",selectTypes:selectTypes) is {} filter){
                var measured=BuildStandaloneStageExpression(model,declaration,helper,target,状態,entryName,reader,名前空間,true,method,
                    filter.Body,null,cancellation,bodyIsStatements:true,resultProbe:filter.ResultProbe);
                if(measured.Length>0){stageProfiles.Add(stageKey,filter.Plan);return measured;}
            }
            return BuildStandaloneStageExpression(model,declaration,helper,target,状態,entryName,reader,名前空間,true,method,
                InstrumentStageJoin(expression,normalized:stage=="Pipeline"),null,cancellation);
        }
    }

    private static string? BindNavigation(MethodDeclarationSyntax declaration,SemanticModel model,IMethodSymbol query,IMethodSymbol method,INamedTypeSymbol helper,string entryName,bool function,CancellationToken cancellation){
        var member=query.AssociatedSymbol??(ISymbol)query;
        var syntax=member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation);
        if(syntax is null){return null;}
        var source=model.Compilation.GetSemanticModel(syntax.SyntaxTree);
        if(!syntax.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(access=>source.GetSymbolInfo(access,cancellation).Symbol is IPropertySymbol property
            &&MemberBodyInlining.NavigationHelper(property) is not null)){return null;}
        var failures=new List<MemberBodyInlining.Failure>();
        if(!MemberBodyInlining.TryInline(declaration,model,failures,out var expanded,out var bound)||expanded.ExpressionBody is null||failures.Count!=0){
            return "#error 外部キーを読み取り元へ結び付けられません。"+string.Join(" ",failures.Select(item=>item.Reason));
        }
        var expression=expanded.ExpressionBody.Expression;
        if(expression.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any(access=>bound.GetSymbolInfo(access,cancellation).Symbol is IPropertySymbol property
            &&MemberBodyInlining.NavigationHelper(property) is not null)){
            return "#error 外部キーの参照を展開できません。";
        }
        var imports=expanded.SyntaxTree.GetCompilationUnitRoot(cancellation).Usings.Select(item=>item.WithoutTrivia().ToString());
        var ns=helper.ContainingNamespace.IsGlobalNamespace?"":"namespace "+helper.ContainingNamespace.ToDisplayString()+";";
        var args=string.Join(",",method.Parameters.Select(parameter=>parameter.Type.ToDisplayString(完全修飾形式)+" "+parameter.Name));
        var code=expression.NormalizeWhitespace().ToFullString();
        var suffix=function?$"ref object? result,ref bool optimized){{result={code};optimized=true;}}":$"ref {method.ReturnType.ToDisplayString(完全修飾形式)}? rows){{rows={code};}}";
        return "#nullable enable\n"+string.Join("\n",imports)+"\n"+ns+"\ninternal static partial class "+helper.Name+"{static partial void Optimize"+entryName+"("+args+","+suffix+"}";
    }
    private static bool TryReuseStandaloneSnapshotAverage(string helpers,Compilation compilation,CSharpParseOptions parseOptions,
        CancellationToken cancellation,out string rewritten){
        const string aggregate="global::Seamless.Database.SqlServer.Functions.AggregateFunctions.Avg";
        const string standard="global::System.Linq.Enumerable.Average";
        const string select="global::System.Linq.Enumerable.Select";
        rewritten=helpers;
        if(!helpers.Contains(aggregate+"(",StringComparison.Ordinal)&&!helpers.Contains(standard+"(",StringComparison.Ordinal)){return false;}
        var tree=CSharpSyntaxTree.ParseText("#nullable enable\nfile static class SnapshotAverageProbe{\n"+helpers+"\n}",parseOptions,
            cancellationToken:cancellation);
        var root=tree.GetRoot(cancellation);
        var calls=root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call=>call.Expression.ToString() is aggregate or standard).Take(2).ToArray();
        if(calls.Length!=1){return false;}
        var average=calls[0];
        var averageArguments=average.ArgumentList.Arguments;
        var plain=average.Expression.ToString()==standard;
        if(averageArguments.Count!=(plain?1:2)||averageArguments[0].Expression is not InvocationExpressionSyntax projection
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
        byte scale=0;
        if(!plain){
            if(semantic.GetConstantValue(averageArguments[1].Expression,cancellation) is not{HasValue:true,Value:byte digits}){return false;}
            scale=digits;
        }
        if(semantic.GetTypeInfo(average,cancellation).Type is not INamedTypeSymbol averageType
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
        var aggregateExpression=plain?average:average.ReplaceNode(averageArguments[1].Expression,
            SyntaxFactory.ParseExpression("(byte)"+scale.ToString(global::System.Globalization.CultureInfo.InvariantCulture)));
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
        if(宣言した表の保存列か(property,compilation)){return true;}
        if(property.ContainingType.TypeKind!=TypeKind.Struct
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
        bool isFunction,string stage,string? expression,string[]? bindings,CancellationToken cancellation,bool bodyIsStatements=false,string? resultProbe=null,string? sourceLine=null){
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
        if(sourceLine is not null){
            source.AppendLine(sourceLine).AppendLine($"return {expression};").AppendLine("#line default");
        }else{
            source.AppendLine(bodyIsStatements?expression:$"        return {expression};");
        }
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
