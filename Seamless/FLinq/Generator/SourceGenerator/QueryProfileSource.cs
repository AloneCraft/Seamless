using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

/// <summary>同期終端の消費区間と、生成位置を記録したWhereの入出力件数を計測する。</summary>
internal static class QueryProfileSource{
    internal static bool SupportsOperatorValues(Compilation compilation)=>
        compilation.GetTypeByMetadataName("Seamless.Execution.RegionProbe")?.GetMembers("Flow")
            .OfType<IMethodSymbol>().Any(method=>method.Arity==1&&method.Parameters.Length==4)==true;
    internal static bool SupportsInlineOperatorValues(Compilation compilation)=>
        SupportsOperatorValues(compilation)&&compilation.GetTypeByMetadataName("Seamless.Execution.IQueryProbe")?.GetMembers("Flow")
            .OfType<IMethodSymbol>().Any(method=>method.Arity==1&&method.Parameters.Length==4)==true;
    internal static bool SupportsPredicateCount(Compilation compilation)=>
        SupportsOperatorValues(compilation)&&compilation.GetTypeByMetadataName("Seamless.Execution.QueryProfiler")?.GetMembers("EnterStage").Length is >0;
    private const string Runtime="global::Seamless.Execution.QueryProfiler";
    internal static bool Available(FLinqIncrementalGenerator.Linq傍受対象型 target)=>target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.QueryProfiler") is not null;
    internal static bool Write(StringBuilder output,FLinqIncrementalGenerator.Linq傍受対象型 target,GenerationState state,string body,string markedBody,string attributes,ExecutionProfileBinding? binding,out string? profiledName,string? standaloneHelpers=null){
        profiledName=null;
        var source=target.Method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax;
        if(!Available(target)||binding?.Document.CallSite is null||state.GeneratedFragments.Count!=1||target.Method.IsAsync||target.Method.ReturnsVoid||target.Method.ReturnsByRef||target.Method.ReturnsByRefReadonly||source is null){return false;}
        if(source.ExpressionBody is null&&(source.Body is null||source.Body.Statements.Count!=1||source.Body.Statements[0] is not ReturnStatementSyntax)){return false;}
        var root=state.GeneratedFragments[0];
        if(root is not(Sum or Sum_selector)&&root is not PipelineTerminal{SupportsQueryProfile:true}){return false;}
        var arrayProfile=root is PipelineTerminal{IsArrayTerminal:true};
        var siteMetadata=binding.Document.CallSite;
        if(binding.Document.MethodKey.Length>4096||siteMetadata.Path.Length is 0 or >4096||siteMetadata.Caller.Length is 0 or >4096){return false;}
        // 計測版は目印付きの本体から作る。通常版(下の normal)は目印のない本体をそのまま出す。
        var block=SyntaxFactory.ParseStatement("{"+markedBody+"}") as BlockSyntax;if(block is null||block.ContainsDiagnostics){return false;}
        var parameters=SyntaxFactory.ParseParameterList("("+target.InterceptorParameterList+")");
        var used=new HashSet<string>(block.DescendantTokens().Where(token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(token=>token.ValueText).Concat(parameters.Parameters.Select(parameter=>parameter.Identifier.ValueText)),StringComparer.Ordinal);
        string Name(string prefix){var name=prefix;var index=0;while(!used.Add(name)){name=prefix+(++index);}return name;}
        var normal=Name(target.MethodName+"__Normal");var profiled=Name(target.MethodName+"__Profiled");var profiler=Name("__flinqProfiler");var region=Name("__flinqRegion");var probe=Name("__flinqProbe");var localProbe=Name("__flinqLocalProbe");var result=Name("__flinqResult");var error=Name("__flinqError");
        var helperParameters=parameters.WithParameters(SyntaxFactory.SeparatedList(parameters.Parameters.Select(parameter=>parameter.WithModifiers(SyntaxFactory.TokenList(parameter.Modifiers.Where(token=>!token.IsKind(SyntaxKind.ThisKeyword))))))).ToString();
        var arguments=new List<string>();foreach(var parameter in parameters.Parameters){var modifier="";foreach(var token in parameter.Modifiers){if(token.IsKind(SyntaxKind.RefKeyword)||token.IsKind(SyntaxKind.OutKeyword)||token.IsKind(SyntaxKind.InKeyword)){modifier=token.Text+" ";break;}}arguments.Add(modifier+parameter.Identifier.Text);}
        var calls=string.Join(",",arguments);var profileCalls=calls;if(profileCalls.Length>0){profileCalls+=",";}profileCalls+=profiler;
        string? computeName=null;
        if(root is BufferedScalar){
            // Use the exact name allocated by GeneratedNameRenamer, including collision suffixes.
            var name="__compute"+root.FragmentIndex;if(state.ProfileBodyRenames.TryGetValue(name,out var renamedCompute)){name=renamedCompute;}
            if(block.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Any(function=>function.Identifier.ValueText==name)){computeName=name;}
        }
        // [計測点] 部品が出した目印(QueryProbeMarkers)の位置へだけ記録を差し込む。生成したコードの形から位置を推測しない。
        const string probeType="__TFlinqProbe";
        var doc=binding.Document;var site=doc.CallSite!;
        var supportsWhere=target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.IQueryProbe")?.GetMembers("Where").Length>0;
        var whereNodes=doc.Nodes.Where(node=>supportsWhere&&node.Kind=="PipelineStage"&&node.Label=="Where"&&node.SourcePath is not null)
            .GroupBy(node=>ExecutionPlanWriter.ConditionMarker(node.SourcePath!,node.Start,node.Length),StringComparer.Ordinal)
            .Where(group=>group.Count()==1).ToDictionary(group=>group.Key,group=>group.Single().Id,StringComparer.Ordinal);
        var probeContract=target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.IQueryProbe");
        var supportsWhereValues=probeContract?.GetMembers("Where").OfType<IMethodSymbol>().Any(method=>method.Arity==1)==true;
        var flowEnabled=probeContract?.GetMembers("Flow").Length>0;
        var terminalTransferEnabled=probeContract?.GetMembers("TerminalInput").Length>0;
        if(arrayProfile&&(!supportsWhere||!flowEnabled)){return false;}
        var flowNodes=binding.Stages.Where(item=>flowEnabled&&item.Value.Label is "Where" or "Select"&&doc.Nodes.Any(node=>node.Id==item.Value.Id))
            .ToDictionary(item=>item.Key,item=>item.Value,StringComparer.Ordinal);
        var rewriter=new Rewriter(probe,localProbe,probeType,computeName,whereNodes,flowNodes,doc,binding.NodeId,
            terminalTransferEnabled,arrayProfile,supportsWhereValues,supportsOperatorValues:SupportsInlineOperatorValues(target.SemanticModel.Compilation));
        var rewritten=(BlockSyntax)rewriter.Visit(block)!;
        if(arrayProfile&&(rewriter.MaterializationStores==0||rewriter.WhereTargets.Count==0||rewriter.WhereDecisions.Count!=rewriter.WhereTargets.Count)){return false;}
        var helperProbe=Name("__flinqHelperProbe");
        var previousProbe=Name("__flinqPreviousProbe");
        var probeHelpers=standaloneHelpers is not null;
        if(standaloneHelpers is not null){
            if(SyntaxFactory.ParseMemberDeclaration("class H{"+standaloneHelpers+"}") is not ClassDeclarationSyntax helpers||helpers.ContainsDiagnostics){return false;}
            var rewrittenHelpers=rewriter.RewriteHelpers(helpers,helperProbe);
            if(rewriter.WhereDecisions.Count==0){return false;}
            foreach(var helper in rewrittenHelpers.Members){output.AppendLine(QueryProbeMarkers.Strip(helper.ToFullString()));}
            output.AppendLine($"    [global::System.ThreadStatic] private static global::Seamless.Execution.RegionProbe? {helperProbe};");
        }
        string Literal(string value)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,true);
        var metadata="new global::Seamless.Execution.QueryProfileTarget("+Literal(doc.MethodKey)+","+Literal(doc.SourceHash)+","+Literal(doc.GeneratedBodyHash)+",new global::Seamless.Execution.QueryProfileCallSite("+Literal(site.Path)+","+site.Start+","+site.Length+","+Literal(site.Caller)+"),"+Literal(binding.NodeId)+")";
        var countInputs="false";if(rewriter.CounterLoops>0&&!rewriter.MissingInputBoundary){countInputs="true";}
        // [1本の本体] 本体は計測点を型引数で受け取る1本だけ。通常は中身が空の NoProbe、計測時は RegionProbe で呼ぶ。
        // JIT は値型の型引数ごとに機械語を作るので、NoProbe の版では計測点の呼び出しが消える。
        var typeParameters=target.MethodTypeParameterList.Length==0?"<"+probeType+">":target.MethodTypeParameterList.Substring(0,target.MethodTypeParameterList.Length-1)+","+probeType+">";
        string TypeArguments(string probeArgument)=>target.MethodTypeParameterList.Length==0?"<"+probeArgument+">":target.MethodTypeParameterList.Substring(0,target.MethodTypeParameterList.Length-1)+","+probeArgument+">";
        var bodyCalls=calls;if(bodyCalls.Length>0){bodyCalls+=",";}
        var bodyParameters=helperParameters.Substring(0,helperParameters.Length-1);if(parameters.Parameters.Count>0){bodyParameters+=",";}bodyParameters+=$"ref {probeType} {probe})";
        output.AppendLine("    // [実測選択] Currentの参照は呼出し入口だけ。通常本文とその要素ループへ計測の分岐や時計を挿入しない。");
        output.AppendLine("    "+target.InterceptsLocationAttributeText);
        output.AppendLine($"    public static {target.ReturnTypeName} {target.MethodName}{target.MethodTypeParameterList}({target.InterceptorParameterList}){target.TypeParameterConstraintClause}{{");
        output.AppendLine($"        var {profiler}={Runtime}.Current;");
        output.AppendLine($"        if({profiler} is null){{var {probe}=default(global::Seamless.Execution.NoProbe);return {normal}{TypeArguments("global::Seamless.Execution.NoProbe")}({bodyCalls}ref {probe});}}");
        output.AppendLine($"        return {profiled}{target.MethodTypeParameterList}({profileCalls});");output.AppendLine("    }");
        output.Append(attributes);
        output.AppendLine("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        output.AppendLine($"    private static {target.ReturnTypeName} {normal}{typeParameters}{bodyParameters}{target.TypeParameterConstraintClause} where {probeType}:struct,global::Seamless.Execution.IQueryProbe{{");
        output.AppendLine(rewritten.ToFullString());output.AppendLine("    }");
        var profileParameters=helperParameters.Substring(0,helperParameters.Length-1);if(parameters.Parameters.Count>0){profileParameters+=",";}profileParameters+=$"{Runtime} {profiler})";
        output.AppendLine($"    private static {target.ReturnTypeName} {profiled}{target.MethodTypeParameterList}{profileParameters}{target.TypeParameterConstraintClause}{{");
        var whereArguments="";
        if(rewriter.WhereTargets.Count>0){
            var countOutputs=arrayProfile?"false":"true";
            whereArguments=","+countOutputs+",new string[]{"+string.Join(",",rewriter.WhereTargets.Select(Literal))+"}";
        }
        output.AppendLine($"        using var {region}={profiler}.Enter({metadata},{countInputs}{whereArguments});");
        var reportScalar=arrayProfile?"":$"{region}.Output();";
        // 補助列挙子も同じ同期呼出の計測区間を使う。入れ子の詳細実行から戻るときは外側へ戻す。
        if(probeHelpers){output.AppendLine($"        var {previousProbe}={helperProbe};");}
        var bindHelper=probeHelpers?$"{helperProbe}={probe};":"";
        output.AppendLine($"        try{{var {probe}=new global::Seamless.Execution.RegionProbe({region});{bindHelper}var {result}={normal}{TypeArguments("global::Seamless.Execution.RegionProbe")}({bodyCalls}ref {probe});{reportScalar}{region}.Succeeded();return {result};}}");
        output.AppendLine($"        catch(global::System.Exception {error}){{{region}.Fail({error});throw;}}");
        if(probeHelpers){output.AppendLine($"        finally{{{helperProbe}={previousProbe};}}");}
        output.AppendLine("    }");
        profiledName=profiled;return true;
    }
    internal static string? InstrumentFinalCount(FLinqIncrementalGenerator.Linq傍受対象型 target,
        ExecutionProfileBinding? binding,string body){
        if(binding?.Document.CallSite is not{} site||!Available(target)||target.Method.IsAsync
            ||target.Method.ReturnsByRef||target.Method.ReturnsByRefReadonly){return null;}
        var doc=binding.Document;
        if(doc.Nodes.FirstOrDefault(node=>node.Id==binding.NodeId) is not{Inputs.Length:1} count
            ||!count.Properties.TryGetValue("GeneratedCountInputMarker",out var marker)
            ||!doc.Nodes.Any(node=>node.Id==count.Inputs[0])
            ||doc.MethodKey.Length>4096||site.Path.Length is 0 or >4096||site.Caller.Length is 0 or >4096
            ||SyntaxFactory.ParseStatement("{"+body+"}") is not BlockSyntax block||block.ContainsDiagnostics
            ||block.Statements.LastOrDefault() is not ReturnStatementSyntax{Expression:{}}
            ||block.DescendantNodes(node=>node is not(LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                .OfType<ReturnStatementSyntax>().Take(2).Count()!=1){return null;}
        var source=count.Inputs[0];
        var contract=target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.RegionProbe");
        if(contract?.GetMembers("Flow").OfType<IMethodSymbol>().Any(method=>method.Arity==0&&method.Parameters.Length==3)!=true){return null;}
        var predicate=count.Properties.TryGetValue("GeneratedOperatorValueFlow",out var valueFlow)&&valueFlow=="True";
        if(predicate?!SupportsPredicateCount(target.SemanticModel.Compilation):contract.GetMembers("TerminalInput").Length==0){return null;}
        var comment=QueryProbeMarkers.Comment(marker);
        var names=new HashSet<string>(block.DescendantTokens().Concat(SyntaxFactory.ParseParameterList("("+target.InterceptorParameterList+")").DescendantTokens())
            .Where(token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(token=>token.ValueText),StringComparer.Ordinal);
        string Name(string prefix){
            var name=prefix;
            for(var index=1;!names.Add(name);index++){name=prefix+index;}
            return name;
        }
        static string Literal(string value)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,true);
        var region=Name("__flinqCountRegion");
        var probe=Name("__flinqCountProbe");
        var result=Name("__flinqCountResult");
        var error=Name("__flinqCountError");
        var callSite=$"new global::Seamless.Execution.QueryProfileCallSite({Literal(site.Path)},{site.Start},{site.Length},{Literal(site.Caller)})";
        var metadata=$"new global::Seamless.Execution.QueryProfileTarget({Literal(doc.MethodKey)},{Literal(doc.SourceHash)},{Literal(doc.GeneratedBodyHash)},{callSite},{Literal(binding.NodeId)})";
        var sourceFlow=$"{probe}?.Flow({Literal(source)},true,null);";
        if(predicate){
            if(InstrumentCountPredicateLoop(block,comment,sourceFlow,probe,Literal(count.Id),Literal(source)) is not {} measured){return null;}
            block=measured;
        }else{
            var loops=block.DescendantNodes(node=>node is not(LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                .OfType<WhileStatementSyntax>().Where(loop=>loop.CloseParenToken.TrailingTrivia.Concat(loop.Statement.GetLeadingTrivia())
                    .Any(trivia=>trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)&&trivia.ToString()==comment)).Take(2).ToArray();
            if(loops.Length!=1){return null;}
            var loop=loops[0];
            // 述語のない件数取得は Current を読まず、MoveNext が成功したときだけ数える。
            block=block.ReplaceNode(loop,loop.WithStatement(SyntaxFactory.Block(
                SyntaxFactory.ParseStatement(sourceFlow),SyntaxFactory.ParseStatement($"{probe}?.TerminalInput({Literal(source)});"),loop.Statement)));
        }
        var returned=(ReturnStatementSyntax)block.Statements.Last();
        var statements=QueryProbeMarkers.Strip(string.Concat(block.Statements.Take(block.Statements.Count-1).Select(statement=>statement.ToFullString())));
        var enter=predicate?$"EnterStage({metadata},[])":$"Enter({metadata},countInputs:true)";
        var observeResult=predicate?$"{probe}?.Flow({Literal(count.Id)},true,null,{result});":$"{region}?.Output();";
        return $$"""
            using var {{region}}={{Runtime}}.Current?.{{enter}};
            global::Seamless.Execution.RegionProbe? {{probe}}={{region}} is null?null:new global::Seamless.Execution.RegionProbe({{region}});
            try{
                {{statements}}
                {{target.ReturnTypeName}} {{result}}={{returned.Expression}};
                {{observeResult}}
                {{region}}?.Succeeded();
                return {{result}};
            }catch(global::System.Exception {{error}}){
                {{region}}?.Fail({{error}});
                throw;
            }
            """;
    }

    private static BlockSyntax? InstrumentCountPredicateLoop(BlockSyntax body,string marker,string sourceFlow,string probe,string node,string source){
        var inputs=body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
            .Where(statement=>statement.GetLeadingTrivia().Any(trivia=>trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)&&trivia.ToString()==marker))
            .Take(2).ToArray();
        if(inputs.Length!=1||inputs[0].Parent is not BlockSyntax loopBody
            ||inputs[0].Declaration.Variables.Count!=1||inputs[0].Declaration.Variables[0] is not {Initializer:not null} value
            ||inputs[0].Ancestors().FirstOrDefault(node=>node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
                is not LocalFunctionStatementSyntax function
            ||function.Ancestors().Any(node=>node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)){return null;}
        var statements=loopBody.Statements.InsertRange(loopBody.Statements.IndexOf(inputs[0])+1,
            [SyntaxFactory.ParseStatement(sourceFlow),SyntaxFactory.ParseStatement($"{probe}?.Flow({node},false,{source},{value.Identifier.Text});")]);
        // 計測版のローカル関数だけが計測スコープを捕捉する。通常版の static と列挙子の所有権を維持する。
        var measured=function.ReplaceNode(loopBody,loopBody.WithStatements(statements))
            .WithModifiers(SyntaxFactory.TokenList(function.Modifiers.Where(token=>!token.IsKind(SyntaxKind.StaticKeyword))));
        return body.ReplaceNode(function,measured);
    }

    internal static string? InstrumentSelectManyInnerWhere(FLinqIncrementalGenerator.Linq傍受対象型 target,
        ExecutionProfileBinding? binding,string body){
        if(binding?.Document.CallSite is not{} site||!Available(target)||target.Method.IsAsync
            ||target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.RegionProbe")?.GetMembers("Where")
                .OfType<IMethodSymbol>().Any(method=>method.Arity==1)!=true
            ||target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.QueryProfiler")?.GetMembers("EnterStage").Length is not >0){return null;}
        var doc=binding.Document;
        if(doc.MethodKey.Length>4096||site.Path.Length is 0 or >4096||site.Caller.Length is 0 or >4096){return null;}
        var nodes=doc.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedInnerWhereMarker")).ToArray();
        if(nodes.Length is 0 or >4||SyntaxFactory.ParseStatement("{"+body+"}") is not BlockSyntax block||block.ContainsDiagnostics){return null;}
        var names=new HashSet<string>(block.DescendantTokens().Concat(SyntaxFactory.ParseParameterList("("+target.InterceptorParameterList+")").DescendantTokens())
            .Where(token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(token=>token.ValueText),StringComparer.Ordinal);
        string Name(string prefix){
            var name=prefix;
            for(var index=1;!names.Add(name);index++){name=prefix+index;}
            return name;
        }
        var region=Name("__flinqInnerWhereRegion");
        var probe=Name("__flinqInnerWhereProbe");
        var passed=Name("__flinqInnerWherePassed");
        var outerNodes=doc.Nodes.Where(node=>node is {Kind:"PipelineStage",Label:"Where"}&&node.Properties.ContainsKey("GeneratedPredicateMarker"))
            .GroupBy(node=>node.Properties["GeneratedPredicateMarker"],StringComparer.Ordinal)
            .Where(group=>group.Count()==1).ToDictionary(group=>group.Key,group=>group.Single().Id,StringComparer.Ordinal);
        var outerStages=binding.Stages.Where(item=>item.Value.Label=="Where"&&outerNodes.ContainsValue(item.Value.Id))
            .ToDictionary(item=>item.Key,item=>item.Value,StringComparer.Ordinal);
        var outer=new Rewriter(probe+"?","","",null,outerNodes,outerStages,doc,binding.NodeId,
            terminalTransferEnabled:false,materializationProfile:false,supportsWhereValues:true,captureInLocalFunction:true);
        block=(BlockSyntax)outer.Visit(block)!;
        if(outer.WhereDecisions.Count!=outer.WhereTargets.Count||outer.MissingWhereValue||outer.WhereTargets.Count+nodes.Length>4){return null;}
        var calls=EnumeratedSourcePlan.InnerWhereCalls(block).ToLookup(call=>call.Marker,StringComparer.Ordinal);
        var predicates=new Dictionary<LambdaExpressionSyntax,int>();
        for(var index=0;index<nodes.Length;index++){
            var matches=calls[nodes[index].Properties["GeneratedInnerWhereMarker"]].Take(2).ToArray();
            if(matches.Length!=1||matches[0].Call.Ancestors().Any(ancestor=>ancestor is AnonymousFunctionExpressionSyntax
                    ||ancestor is LocalFunctionStatementSyntax local&&!CanCaptureStageProbe(local))
                ||predicates.ContainsKey(matches[0].Predicate)){return null;}
            predicates.Add(matches[0].Predicate,outer.WhereTargets.Count+index);
        }
        var rewritten=block.ReplaceNodes(predicates.Keys,(original,current)=>MeasureInnerPredicate(current,probe,passed,predicates[original]));
        static string Literal(string value)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,true);
        var callSite=$"new global::Seamless.Execution.QueryProfileCallSite({Literal(site.Path)},{site.Start},{site.Length},{Literal(site.Caller)})";
        var metadata=$"new global::Seamless.Execution.QueryProfileTarget({Literal(doc.MethodKey)},{Literal(doc.SourceHash)},{Literal(doc.GeneratedBodyHash)},{callSite},{Literal(binding.NodeId)})";
        var ids="new string[]{"+string.Join(",",outer.WhereTargets.Concat(nodes.Select(node=>node.Id)).Select(Literal))+"}";
        return $"var {region}={Runtime}.Current?.EnterStage({metadata},{ids});\n"
            +$"global::Seamless.Execution.RegionProbe? {probe}={region} is null?null:new global::Seamless.Execution.RegionProbe({region});\n"
            +QueryProbeMarkers.Strip(string.Concat(rewritten.Statements.Select(statement=>statement.ToFullString())));
    }

    private static LambdaExpressionSyntax MeasureInnerPredicate(LambdaExpressionSyntax predicate,string probe,string passed,int index){
        var parameter=predicate is SimpleLambdaExpressionSyntax simple?simple.Parameter.Identifier.Text
            :((ParenthesizedLambdaExpressionSyntax)predicate).ParameterList.Parameters[0].Identifier.Text;
        return predicate.WithBody(SyntaxFactory.ParseStatement($$"""
            {
                {{probe}}?.WhereInput({{index}});
                bool {{passed}}={{predicate.ExpressionBody}};
                {{probe}}?.Where({{index}},{{passed}},{{parameter}});
                return {{passed}};
            }
            """));
    }

    internal static (string Body,string Helpers)? InstrumentFinalStage(FLinqIncrementalGenerator.Linq傍受対象型 target,
        GenerationState state,ExecutionProfileBinding? binding,string body,string helpers){
        var projection=InstrumentProjectionAny(target,state,binding,body,helpers);
        var filters=InstrumentFinalStageWhere(target,state,binding,body,helpers,projection);
        if(filters is not null||projection is null){return filters;}
        var region=projection.Region;
        var enter=$"using var {region}={Runtime}.Current?.EnterStage({ProfileTarget(binding!)},global::System.Array.Empty<string>());\n";
        var probe=$"{region} is null?null:new global::Seamless.Execution.RegionProbe({region})";
        return (QueryProbeMarkers.Strip(enter+projection.WithScope(projection.Body,region,probe)),QueryProbeMarkers.Strip(projection.Helpers));
    }

    private sealed record ProjectionInstrumentation(BlockSyntax Body,string Helpers,string Field,string Previous,string Region,string Error){
        internal string WithScope(BlockSyntax body,string region,string probe){
            var completed=SyntaxFactory.ParseStatement(region+"?.Succeeded();\n");
            var statements=body.Statements.Insert(body.Statements.Count-1,completed);
            // 同期の詳細実行が終わったら、入れ子の呼出し元の計測先へ戻す。
            return $$"""
                var {{this.Previous}}={{this.Field}};
                {{this.Field}}={{probe}};
                try{
                    {{string.Concat(statements.Select(statement=>statement.ToFullString()))}}
                }catch(global::System.Exception {{this.Error}}){
                    {{region}}?.Fail({{this.Error}});throw;
                }finally{
                    {{this.Field}}={{this.Previous}};
                }
                """;
        }
    }

    private static string ProfileTarget(ExecutionProfileBinding binding){
        var doc=binding.Document;
        var site=doc.CallSite!;
        return $"new global::Seamless.Execution.QueryProfileTarget({Literal(doc.MethodKey)},{Literal(doc.SourceHash)},{Literal(doc.GeneratedBodyHash)},new global::Seamless.Execution.QueryProfileCallSite({Literal(site.Path)},{site.Start},{site.Length},{Literal(site.Caller)}),{Literal(binding.NodeId)})";
    }

    private static string Literal(string text)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text,true);

    private static ProjectionInstrumentation? InstrumentProjectionAny(FLinqIncrementalGenerator.Linq傍受対象型 target,
        GenerationState state,ExecutionProfileBinding? binding,string body,string helpers){
        if(binding?.Document.CallSite is not{} site||target.Method.IsAsync||state.GeneratedFragments.Count!=1
            ||state.GeneratedFragments[0] is not PipelineTerminal{IsArrayTerminal:true}
            ||!SupportsPredicateCount(target.SemanticModel.Compilation)){return null;}
        var doc=binding.Document;
        var branches=doc.Nodes.Where(node=>node.Label=="Any"&&node.Inputs.Length==1
            &&node.Properties.ContainsKey("GeneratedOperatorValueFlow")&&node.Properties.ContainsKey("GeneratedProjectionBranch")).ToArray();
        if(branches.Length==0||doc.MethodKey.Length>4096||site.Path.Length is 0 or >4096||site.Caller.Length is 0 or >4096){return null;}
        if(SyntaxFactory.ParseMemberDeclaration("class H{static void M(){"+body+"}"+helpers+"}")
            is not ClassDeclarationSyntax{ContainsDiagnostics:false} type
            ||type.Members[0] is not MethodDeclarationSyntax{Body:{} unmeasured}
            ||unmeasured.Statements.LastOrDefault() is not ReturnStatementSyntax{Expression:not null}){
            // 戻り値を使う詳細入口は、生成した配列終端が返るところで計測を閉じる。
            return null;
        }
        var names=new HashSet<string>(type.DescendantTokens().Where(token=>token.IsKind(SyntaxKind.IdentifierToken))
            .Select(token=>token.ValueText),StringComparer.Ordinal);
        names.UnionWith(target.Method.Parameters.Select(parameter=>parameter.Name));
        string Name(string prefix){
            var name=prefix;
            for(var suffix=1;!names.Add(name);suffix++){name=prefix+suffix;}
            return name;
        }
        var field=Name("__flinqProjectionAnyProbe");
        var result=Name("__flinqProjectionAnyResult");
        var region=Name("__flinqProjectionAnyRegion");
        var previous=Name("__flinqProjectionAnyPrevious");
        var error=Name("__flinqProjectionAnyError");
        var marks=type.DescendantTrivia().Where(item=>item.IsKind(SyntaxKind.MultiLineCommentTrivia))
            .ToLookup(item=>item.ToString(),StringComparer.Ordinal);
        var inputMarks=new Dictionary<StatementSyntax,(ExecutionPlanNode Node,string Value)>();
        var resultMarks=new Dictionary<ReturnStatementSyntax,ExecutionPlanNode>();
        var retained=new Dictionary<InvocationExpressionSyntax,(ExecutionPlanNode Node,LambdaExpressionSyntax Predicate,string Value)>();
        foreach(var branch in branches){
            if(!branch.Properties.TryGetValue("GeneratedPipelineStageMarker",out var marker)){return null;}
            var begin=marks["/*"+marker+":begin*/"].ToArray();
            if(begin.Length==0){return null;}
            if(branch.Properties.TryGetValue("GeneratedProjectionAnyInputMarker",out var inputMarker)){
                var inputComments=marks[QueryProbeMarkers.Comment(inputMarker)].ToArray();
                foreach(var start in begin){
                    if(start.Token.Parent?.FirstAncestorOrSelf<LocalFunctionStatementSyntax>() is not{} function
                        ||function.Body?.Statements.LastOrDefault() is not ReturnStatementSyntax{Expression:IdentifierNameSyntax} returned){return null;}
                    var matching=function.DescendantNodes().OfType<StatementSyntax>().Where(statement=>statement switch{
                        ForEachStatementSyntax each=>inputComments.Any(item=>each.Expression.Span.End<=item.SpanStart
                            &&item.Span.End<=each.CloseParenToken.SpanStart&&each.Span.Contains(item.Span)),
                        WhileStatementSyntax loop=>inputComments.Any(item=>loop.Condition.Span.End<=item.SpanStart
                            &&item.Span.End<=loop.CloseParenToken.SpanStart&&loop.Span.Contains(item.Span)),
                        _=>false
                    }).Take(2).ToArray();
                    if(matching.Length!=1||inputMarks.ContainsKey(matching[0])||resultMarks.ContainsKey(returned)){return null;}
                    var input=matching[0];
                    // 目印のある走査で取り出した変数を使う。入力式と述語の評価は元のループが行う。
                    var value=input switch{
                        ForEachStatementSyntax{Statement:BlockSyntax} each=>each.Identifier.Text,
                        WhileStatementSyntax{Statement:BlockSyntax,Condition:InvocationExpressionSyntax{ArgumentList.Arguments.Count:1} next}
                            when next.ArgumentList.Arguments[0].Expression is DeclarationExpressionSyntax{Designation:SingleVariableDesignationSyntax item}
                            =>item.Identifier.Text,
                        _=>null
                    };
                    if(value is null){return null;}
                    inputMarks.Add(input,(branch,value));
                    resultMarks.Add(returned,branch);
                }
            }else{
                foreach(var start in begin){
                    var wrap=start.Token.Parent?.AncestorsAndSelf().OfType<ParenthesizedExpressionSyntax>()
                        .FirstOrDefault(item=>item.OpenParenToken.Span.End<=start.SpanStart&&start.Span.End<=item.Expression.SpanStart);
                    if(wrap?.Expression is not InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Any"}} call
                        ||call.ArgumentList.Arguments.Count is <1 or >2||call.ArgumentList.Arguments.Any(argument=>argument.NameColon is not null)
                        ||call.ArgumentList.Arguments.Last().Expression is not LambdaExpressionSyntax{ExpressionBody:not null} predicate
                        ||retained.ContainsKey(call)){return null;}
                    var value=predicate switch{
                        SimpleLambdaExpressionSyntax simple=>simple.Parameter.Identifier.Text,
                        ParenthesizedLambdaExpressionSyntax{ParameterList.Parameters.Count:1} parenthesized=>parenthesized.ParameterList.Parameters[0].Identifier.Text,
                        _=>null
                    };
                    if(value is null){return null;}
                    retained.Add(call,(branch,predicate,value));
                }
            }
        }
        if(inputMarks.Count==0||retained.Count==0){return null;}
        var observed=inputMarks.Keys.Cast<SyntaxNode>().Concat(resultMarks.Keys).Concat(retained.Keys);
        var rewritten=type.ReplaceNodes(observed,(original,current)=>{
            if(original is StatementSyntax input&&inputMarks.TryGetValue(input,out var entry)){
                var prefix=(BlockSyntax)SyntaxFactory.ParseStatement("{"+ObserveInput(entry.Node,entry.Value)+"}");
                BlockSyntax Prepend(StatementSyntax loopBody){
                    var block=(BlockSyntax)loopBody;
                    return block.WithStatements(block.Statements.InsertRange(0,prefix.Statements));
                }
                return current is ForEachStatementSyntax each?each.WithStatement(Prepend(each.Statement))
                    :((WhileStatementSyntax)current).WithStatement(Prepend(((WhileStatementSyntax)current).Statement));
            }
            if(original is ReturnStatementSyntax returned){
                var currentReturn=(ReturnStatementSyntax)current;
                return currentReturn.WithExpression(ObserveResult(resultMarks[returned],currentReturn.Expression!));
            }
            var call=(InvocationExpressionSyntax)current;
            var (node,predicate,parameter)=retained[(InvocationExpressionSyntax)original];
            var predicateBody=predicate.ExpressionBody!;
            var evaluated=predicateBody is ThrowExpressionSyntax thrown?$"throw {thrown.Expression};":$"return {predicateBody};";
            var measured=call.ReplaceNode(predicate,predicate.WithBody(SyntaxFactory.ParseStatement("{"+ObserveInput(node,parameter)+evaluated+"}")));
            return ObserveResult(node,measured);
        });
        var measuredHelpers=$$"""
            {{string.Concat(rewritten.Members.Skip(1).Select(member=>member.ToFullString()))}}
            [global::System.ThreadStatic] private static global::Seamless.Execution.RegionProbe? {{field}};
            private static bool {{result}}(bool value,string node){
                {{field}}?.Flow(node,true,null,value);
                return value;
            }
            """;
        return new(((MethodDeclarationSyntax)rewritten.Members[0]).Body!,measuredHelpers,field,previous,region,error);
        string ObserveInput(ExecutionPlanNode node,string value){
            var source=Literal(node.Inputs[0]);
            return $"{field}?.Flow({source},true,null);{field}?.Flow({Literal(node.Id)},false,{source},{value});";
        }
        ExpressionSyntax ObserveResult(ExecutionPlanNode node,ExpressionSyntax value)=>
            SyntaxFactory.ParseExpression($"{result}({value},{Literal(node.Id)})").WithTriviaFrom(value);
    }

    private static (string Body,string Helpers)? InstrumentFinalStageWhere(FLinqIncrementalGenerator.Linq傍受対象型 target,
        GenerationState state,ExecutionProfileBinding? binding,string body,string helpers,ProjectionInstrumentation? projection){
        var directSpanTopK=body.IndexOf(QueryProbeMarkers.DirectSpanTopK,StringComparison.Ordinal)>=0;
        var hasBlockWhereHelper=helpers.IndexOf(QueryProbeMarkers.WhereEntry,StringComparison.Ordinal)>=0;
        if(binding?.Document.CallSite is not{} site||!Available(target)||target.Method.IsAsync
            ||state.GeneratedFragments.Count!=1
            ||state.GeneratedFragments[0] is not(Enumerable or PipelineTerminal)
            ||(!directSpanTopK&&state.GeneratedFragments[0] is PipelineTerminal{IsArrayTerminal:false})
            ||(projection is null&&!directSpanTopK&&!hasBlockWhereHelper&&state.GeneratedFragments[0] is not(SelectManyBase or PipelineEnumerable)
                &&!binding.Document.Nodes.Any(node=>node.Label=="Join"||node.Properties.ContainsKey("GeneratedInnerWhereMarker")))
            ||target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.IQueryProbe")?.GetMembers("Where")
                .OfType<IMethodSymbol>().Any(method=>method.Arity==1)!=true
            ||target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.QueryProfiler")?.GetMembers("EnterStage").Length is not >0){
            return null;
        }
        var block=projection?.Body??SyntaxFactory.ParseStatement("{"+body+"}") as BlockSyntax;
        if(block is null||block.ContainsDiagnostics
            ||SyntaxFactory.ParseMemberDeclaration("class H{"+(projection?.Helpers??helpers)+"}") is not ClassDeclarationSyntax helperTypes||helperTypes.ContainsDiagnostics){
            return null;
        }
        var doc=binding.Document;
        if(doc.MethodKey.Length>4096||site.Path.Length is 0 or >4096||site.Caller.Length is 0 or >4096){return null;}
        var locations=doc.Nodes.Where(node=>node.Kind=="PipelineStage"&&node.Label=="Where"
                &&node.Properties.ContainsKey("GeneratedPredicateMarker"))
            .GroupBy(node=>node.Properties["GeneratedPredicateMarker"],StringComparer.Ordinal)
            .Where(group=>group.Count()==1).ToDictionary(group=>group.Key,group=>group.Single().Id,StringComparer.Ordinal);
        var innerFilters=doc.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedInnerWhereMarker")).ToArray();
        var topKFlows=directSpanTopK&&target.SemanticModel.Compilation.GetTypeByMetadataName("Seamless.Execution.RegionProbe")
            ?.GetMembers("Flow").Length is >0;
        var filterCount=locations.Count+innerFilters.Length;
        if(filterCount>4||filterCount==0&&!topKFlows){return null;}
        var names=new HashSet<string>(block.DescendantTokens().Concat(helperTypes.DescendantTokens())
            .Concat(SyntaxFactory.ParseParameterList("("+target.InterceptorParameterList+")").DescendantTokens())
            .Where(token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(token=>token.ValueText),StringComparer.Ordinal);
        string Name(string prefix){
            var name=prefix;var index=0;
            while(!names.Add(name)){name=prefix+(++index);}
            return name;
        }
        var field=Name("__flinqJoinWhereProbe");
        var local=Name("__flinqJoinWhereScope");
        var helperNames=new HashSet<string>(StringComparer.Ordinal);
        var helpersByName=helperTypes.Members.OfType<StructDeclarationSyntax>().ToLookup(type=>type.Identifier.ValueText,StringComparer.Ordinal);
        var toVisit=new Queue<string>();
        EnqueueHelpers(block);
        while(toVisit.Count>0){
            foreach(var type in helpersByName[toVisit.Dequeue()]){
                foreach(var method in type.Members.OfType<MethodDeclarationSyntax>().Where(method=>method.Identifier.ValueText=="TryGetNext")){
                    EnqueueHelpers(method);
                }
            }
        }
        var flowNodes=new Dictionary<string,(string,string)>();
        if(directSpanTopK){
            foreach(var stage in binding.Stages){
                if(stage.Value.Label=="Where"&&locations.ContainsValue(stage.Value.Id)
                    ||topKFlows&&stage.Value.Label is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or "Take" or "Select"){
                    flowNodes.Add(stage.Key,stage.Value);
                }
            }
        }
        var rewriter=new Rewriter(local+"?","","",null,locations,flowNodes,doc,binding.NodeId,
            terminalTransferEnabled:false,materializationProfile:topKFlows,supportsWhereValues:true,captureInLocalFunction:true,
            supportsOperatorValues:topKFlows&&SupportsOperatorValues(target.SemanticModel.Compilation));
        block=(BlockSyntax)rewriter.Visit(block)!;
        if(topKFlows&&rewriter.MaterializationStores==0){return null;}
        var instrumented=rewriter.RewriteHelpers(helperTypes,"this."+field,helperNames);
        if(rewriter.WhereTargets.Count!=locations.Count||rewriter.WhereDecisions.Count!=locations.Count||rewriter.MissingWhereValue){return null;}
        if(innerFilters.Length>0){
            var mainCalls=EnumeratedSourcePlan.InnerWhereCalls(block).ToLookup(item=>item.Marker,StringComparer.Ordinal);
            var helperCalls=instrumented.Members.OfType<StructDeclarationSyntax>()
                .Where(type=>helperNames.Contains(type.Identifier.ValueText)).SelectMany(EnumeratedSourcePlan.InnerWhereCalls)
                .ToLookup(item=>item.Marker,StringComparer.Ordinal);
            var mainPredicates=new Dictionary<LambdaExpressionSyntax,int>();
            var helperPredicates=new Dictionary<LambdaExpressionSyntax,int>();
            var owners=new HashSet<MethodDeclarationSyntax>();
            for(var index=0;index<innerFilters.Length;index++){
                var marker=innerFilters[index].Properties["GeneratedInnerWhereMarker"];
                var main=mainCalls[marker].Take(2).ToArray();
                var helpersForFilter=helperCalls[marker].Take(2).ToArray();
                if(main.Length+helpersForFilter.Length!=1){return null;}
                var slot=rewriter.WhereTargets.Count+index;
                if(main.Length==1){
                    var (_,mainCall,mainPredicate)=main[0];
                    if(mainCall.Ancestors().Any(node=>node is AnonymousFunctionExpressionSyntax
                        ||node is LocalFunctionStatementSyntax function&&!CanCaptureStageProbe(function))
                        ||mainPredicates.ContainsKey(mainPredicate)){return null;}
                    mainPredicates.Add(mainPredicate,slot);
                    continue;
                }
                var (_,call,predicate)=helpersForFilter[0];
                if(call.Ancestors().TakeWhile(node=>node is not MethodDeclarationSyntax)
                    .Any(node=>node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    ||call.FirstAncestorOrSelf<MethodDeclarationSyntax>() is not
                        {Identifier.ValueText:"TryGetNext",Body:not null,Parent:StructDeclarationSyntax owner} next
                    ||owner.Parent!=instrumented||helperPredicates.ContainsKey(predicate)){return null;}
                helperPredicates.Add(predicate,slot);
                owners.Add(next);
            }
            var passed=Name("__flinqInnerWherePassed");
            block=block.ReplaceNodes(mainPredicates.Keys,(original,current)=>MeasureInnerPredicate(current,local,passed,mainPredicates[original]));
            if(owners.Count>0){
                // 構造体の this はラムダへ取り込めないので、この列挙子の計測先をローカルへ写す。
                var capturedProbe=Name("__flinqWhereCapturedProbe");
                var copy=SyntaxFactory.ParseStatement($"var {capturedProbe}=this.{field};\n");
                instrumented=instrumented.ReplaceNodes(helperPredicates.Keys.Cast<SyntaxNode>().Concat(owners),(original,rewritten)=>{
                    if(original is LambdaExpressionSyntax lambda){
                        return MeasureInnerPredicate((LambdaExpressionSyntax)rewritten,capturedProbe,passed,helperPredicates[lambda]);
                    }
                    var method=(MethodDeclarationSyntax)rewritten;
                    return method.WithBody(method.Body!.WithStatements(method.Body.Statements.Insert(0,copy)));
                });
            }
        }
        var observed=instrumented.Members.OfType<StructDeclarationSyntax>()
            .Where(type=>type.DescendantNodes().OfType<IdentifierNameSyntax>().Any(name=>name.Identifier.ValueText==field))
            .ToArray();
        // 領域を列挙子の値として持ち、SelectMany が消費中に作る内側列挙子へ引き継ぐ。
        // 生成本体まで戻れる構築経路だけに計測点を付ける。
        var required=new HashSet<string>(observed.Select(type=>type.Identifier.ValueText),StringComparer.Ordinal);
        var pending=new Queue<string>(required);
        var roots=new Dictionary<ObjectCreationExpressionSyntax,string>();
        var children=new Dictionary<ObjectCreationExpressionSyntax,(string Owner,string Created)>();
        var mainCreations=Creations(block).ToLookup(item=>item.Name,item=>item.Syntax,StringComparer.Ordinal);
        var helperCreations=instrumented.Members.OfType<StructDeclarationSyntax>()
            .Where(type=>helperNames.Contains(type.Identifier.ValueText)).SelectMany(Creations)
            .ToLookup(item=>item.Name,item=>item.Syntax,StringComparer.Ordinal);
        while(pending.Count>0){
            var name=pending.Dequeue();
            foreach(var creation in mainCreations[name]){
                if(creation.Initializer is not null||creation.Ancestors().Any(node=>node is AnonymousFunctionExpressionSyntax
                    ||node is LocalFunctionStatementSyntax localFunction&&!CanCaptureStageProbe(localFunction))){return null;}
                roots.Add(creation,name);
            }
            foreach(var creation in helperCreations[name]){
                if(!CanInitialize(creation)
                    ||creation.FirstAncestorOrSelf<MethodDeclarationSyntax>() is not {Identifier.ValueText:"TryGetNext",Parent:StructDeclarationSyntax owner}
                    ||owner.Parent!=instrumented){return null;}
                var ownerName=owner.Identifier.ValueText;
                children.Add(creation,(ownerName,name));
                if(required.Add(ownerName)){pending.Enqueue(ownerName);}
            }
        }
        var reachable=new HashSet<string>(roots.Values,StringComparer.Ordinal);
        var descendants=children.Values.ToLookup(edge=>edge.Owner,edge=>edge.Created,StringComparer.Ordinal);
        foreach(var root in reachable){pending.Enqueue(root);}
        while(pending.Count>0){
            foreach(var child in descendants[pending.Dequeue()]){
                if(reachable.Add(child)){pending.Enqueue(child);}
            }
        }
        if(reachable.Count!=required.Count){return null;}
        var fieldMember=SyntaxFactory.ParseMemberDeclaration("public global::Seamless.Execution.RegionProbe? "+field+";")!;
        instrumented=instrumented.ReplaceNodes(children.Keys,(_,creation)=>AddProbe(creation,"this."+field));
        var marked=instrumented.Members.OfType<StructDeclarationSyntax>().Where(type=>required.Contains(type.Identifier.ValueText)).ToArray();
        if(marked.Length!=required.Count){return null;}
        instrumented=instrumented.ReplaceNodes(marked,(_,type)=>type.AddMembers(fieldMember));
        block=block.ReplaceNodes(roots.Keys,(_,creation)=>AddProbe(creation,local));

        static IEnumerable<(string Name,ObjectCreationExpressionSyntax Syntax)> Creations(SyntaxNode root)=>
            root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Where(creation=>creation.Type is SimpleNameSyntax)
                .Select(creation=>(((SimpleNameSyntax)creation.Type).Identifier.ValueText,creation));
        void EnqueueHelpers(SyntaxNode root){
            foreach(var (name,_) in Creations(root)){
                if(helpersByName.Contains(name)&&helperNames.Add(name)){toVisit.Enqueue(name);}
            }
        }
        static bool CanInitialize(ObjectCreationExpressionSyntax creation)=>creation.Initializer is null
            &&!creation.Ancestors().Any(ancestor=>ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax);
        ObjectCreationExpressionSyntax AddProbe(ObjectCreationExpressionSyntax creation,string value)=>
            creation.WithInitializer(SyntaxFactory.InitializerExpression(SyntaxKind.ObjectInitializerExpression,SyntaxFactory.SingletonSeparatedList<ExpressionSyntax>(
                SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression,SyntaxFactory.IdentifierName(field),SyntaxFactory.ParseExpression(value)))));
        var ids="new string[]{"+string.Join(",",rewriter.WhereTargets.Concat(innerFilters.Select(node=>node.Id)).Select(Literal))+"}";
        var region=Name("__flinqJoinWhereRegion");
        var declaration=projection is null?"var":"using var";
        var prefix=$"{declaration} {region}={Runtime}.Current?.EnterStage({ProfileTarget(binding)},{ids});\n"
            +$"global::Seamless.Execution.RegionProbe? {local}={region} is null?null:new global::Seamless.Execution.RegionProbe({region});\n";
        var measuredBody=projection?.WithScope(block,region,local)??string.Concat(block.Statements.Select(statement=>statement.ToFullString()));
        return (prefix+QueryProbeMarkers.Strip(measuredBody),
            QueryProbeMarkers.Strip(string.Concat(instrumented.Members.Select(member=>member.ToFullString()))));
    }
    private static bool CanCaptureStageProbe(LocalFunctionStatementSyntax local)=>
        !local.Modifiers.Any(modifier=>modifier.IsKind(SyntaxKind.StaticKeyword)||modifier.IsKind(SyntaxKind.AsyncKeyword));

    // 根の局所関数には計測点の口を ref で渡す。専用の詳細入口では同期局所関数から同じ区間を参照できる。
    private sealed class Rewriter:CSharpSyntaxRewriter{
        private readonly string probe,localProbe,probeType;
        private readonly string? computeName;
        private readonly IReadOnlyDictionary<string,string> whereNodes;
        private readonly IReadOnlyDictionary<string,(string Id,string Label)> flowNodes;
        private readonly HashSet<(string From,string To)> edges;
        private readonly HashSet<string> terminalSources;
        private readonly string terminal;
        private readonly bool materializationProfile;
        private readonly bool supportsWhereValues,captureInLocalFunction,supportsOperatorValues;
        private string activeRegion;
        private int localDepth;
        internal Rewriter(string probe,string localProbe,string probeType,string? computeName,IReadOnlyDictionary<string,string> whereNodes,
            IReadOnlyDictionary<string,(string Id,string Label)> flowNodes,ExecutionPlanDocument plan,string terminal,bool terminalTransferEnabled,bool materializationProfile,bool supportsWhereValues,
            bool captureInLocalFunction=false,bool supportsOperatorValues=false){
            this.probe=probe;this.localProbe=localProbe;this.probeType=probeType;this.computeName=computeName;this.activeRegion=probe;this.whereNodes=whereNodes;
            this.flowNodes=flowNodes;this.edges=new(plan.Edges.Where(edge=>edge.Kind=="SelectedReference").Select(edge=>(edge.From,edge.To)));
            this.terminal=terminal;this.materializationProfile=materializationProfile;
            this.supportsWhereValues=supportsWhereValues;this.captureInLocalFunction=captureInLocalFunction;
            this.supportsOperatorValues=supportsOperatorValues;
            this.terminalSources=new(StringComparer.Ordinal);
            if(terminalTransferEnabled||materializationProfile){
                foreach(var edge in this.edges.Where(edge=>edge.To==terminal)){
                    this.terminalSources.Add(edge.From);
                    // PipelineEnumerable はパイプラインの最後の段を終端に渡す。
                    var wrapper=Array.Find(plan.Nodes,node=>node.Id==edge.From&&node is {Kind:"Fragment",Label:"PipelineEnumerable",Inputs.Length:1});
                    if(wrapper is not null&&this.edges.Contains((wrapper.Inputs[0],wrapper.Id))){
                        this.terminalSources.Add(wrapper.Inputs[0]);
                    }
                }
            }
        }
        internal List<string> WhereTargets{get;}=[];
        internal HashSet<int> WhereDecisions{get;}=[];
        internal bool MissingWhereValue{get;private set;}
        internal int CounterLoops{get;private set;}
        internal int MaterializationStores{get;private set;}
        internal bool MissingInputBoundary{get;private set;}
        private bool insideHelpers;
        private ISet<string>? selectedHelpers;
        internal ClassDeclarationSyntax RewriteHelpers(ClassDeclarationSyntax helpers,string helperProbe,ISet<string>? selected=null){
            this.activeRegion=helperProbe+"?";
            this.insideHelpers=true;
            this.selectedHelpers=selected;
            try{return (ClassDeclarationSyntax)this.Visit(helpers)!;}
            finally{this.selectedHelpers=null;this.insideHelpers=false;this.activeRegion=this.probe;}
        }
        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)=>
            this.selectedHelpers is {} selected&&!selected.Contains(node.Identifier.ValueText)?node:base.VisitStructDeclaration(node);
        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)=>node;
        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)=>node;
        public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)=>node;
        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)=>
            this.insideHelpers&&node.Identifier.ValueText!="TryGetNext"?node:base.VisitMethodDeclaration(node);
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node){
            if(node.Identifier.ValueText!=this.computeName){
                return this.captureInLocalFunction&&CanCaptureStageProbe(node)?base.VisitLocalFunctionStatement(node):node;
            }
            var previous=this.activeRegion;this.activeRegion=this.localProbe;this.localDepth++;
            var next=(LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;this.localDepth--;this.activeRegion=previous;
            return next.WithParameterList(next.ParameterList.AddParameters(SyntaxFactory.Parameter(SyntaxFactory.Identifier(this.localProbe)).WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.RefKeyword).WithTrailingTrivia(SyntaxFactory.Space))).WithType(SyntaxFactory.ParseTypeName(this.probeType).WithTrailingTrivia(SyntaxFactory.Space))));
        }
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node){
            var next=(InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if(node.Expression is IdentifierNameSyntax name&&name.Identifier.ValueText==this.computeName){next=next.WithArgumentList(next.ArgumentList.AddArguments(SyntaxFactory.Argument(SyntaxFactory.IdentifierName(this.activeRegion)).WithRefKindKeyword(SyntaxFactory.Token(SyntaxKind.RefKeyword).WithTrailingTrivia(SyntaxFactory.Space))));}
            return next;
        }
        public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node){
            var next=(WhileStatementSyntax)base.VisitWhileStatement(node)!;
            var mark=this.Marker(next.CloseParenToken.TrailingTrivia);
            return next.WithCloseParenToken(next.CloseParenToken.WithTrailingTrivia(StripTrivia(next.CloseParenToken.TrailingTrivia))).WithStatement(this.MarkEmbedded(next.Statement,mark));
        }
        public override SyntaxNode? VisitForStatement(ForStatementSyntax node){
            var next=(ForStatementSyntax)base.VisitForStatement(node)!;
            var mark=this.Marker(next.CloseParenToken.TrailingTrivia);
            return next.WithCloseParenToken(next.CloseParenToken.WithTrailingTrivia(StripTrivia(next.CloseParenToken.TrailingTrivia))).WithStatement(this.MarkEmbedded(next.Statement,mark));
        }
        public override SyntaxNode? VisitBlock(BlockSyntax node){
            var next=(BlockSyntax)base.VisitBlock(node)!;
            if(this.localDepth>1){return next;}
            var statements=new List<StatementSyntax>();
            var startedWhere=new HashSet<int>();
            string? terminalUpstream=null;
            string? whereValue=null;
            foreach(var statement in next.Statements){
                if(Has(statement,QueryProbeMarkers.WhereEntry)){
                    if(this.WhereIndex(statement) is{} start&&startedWhere.Add(start)){statements.Add(this.WhereInput(start));}
                    continue;
                }
                if(Has(statement,QueryProbeMarkers.WhereValue)){
                    whereValue=this.supportsWhereValues&&statement is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{Right:IdentifierNameSyntax value}}
                        ?value.Identifier.Text:null;
                    continue;
                }
                var materializationStore=false;
                var valueMarker=false;
                foreach(var marker in statement.GetLeadingTrivia().Select(trivia=>trivia.ToString()).Where(text=>!this.insideHelpers&&text.StartsWith(QueryProbeMarkers.FlowPrefix,StringComparison.Ordinal))){
                    var fields=marker.Substring(QueryProbeMarkers.FlowPrefix.Length,marker.Length-QueryProbeMarkers.FlowPrefix.Length-2).Split('|');
                    var carriesValue=fields.Length==4&&fields[3]=="value";
                    valueMarker|=carriesValue;
                    if(fields.Length==3&&(fields[0]=="sum"||this.materializationProfile&&fields[0]=="store")){
                        materializationStore=fields[0]=="store";
                        if(this.flowNodes.TryGetValue(fields[2],out var upstream)&&this.terminalSources.Contains(upstream.Id)){terminalUpstream=upstream.Id;}
                    }else if((fields.Length==3||carriesValue)&&this.flowNodes.TryGetValue(fields[1],out var stage)){
                        if(stage.Label=="Where"){
                            if(this.RememberWhere(stage.Id) is{} filterIndex){statements.Add(this.WhereInput(filterIndex));startedWhere.Add(filterIndex);}
                        }else{
                            var source="null";
                            if(this.flowNodes.TryGetValue(fields[2],out var upstream)&&this.edges.Contains((upstream.Id,stage.Id))){source="\""+upstream.Id+"\"";}
                            var value="";
                            if(this.supportsOperatorValues&&carriesValue&&stage.Label=="Select"
                                &&statement is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{Right:IdentifierNameSyntax identifier}}){
                                value=","+identifier.Identifier.Text;
                            }
                            statements.Add(SyntaxFactory.ParseStatement(this.activeRegion+".Flow(\""+stage.Id+"\","+ (fields[0]=="out"?"true":"false")+","+source+value+");"));
                        }
                    }
                }
                if(valueMarker){continue;}
                if(materializationStore){
                    this.MaterializationStores++;
                    statements.Add(this.MaterializationFlowStatement(false,terminalUpstream));
                    statements.Add(Strip(statement));
                    statements.Add(this.MaterializationFlowStatement(true,null));
                    terminalUpstream=null;
                    continue;
                }
                if(!this.insideHelpers&&Has(statement,QueryProbeMarkers.Unknown)){this.MissingInputBoundary=true;}
                if(!this.insideHelpers&&Has(statement,QueryProbeMarkers.Input)){
                    this.CounterLoops++;
                    if(terminalUpstream is null){statements.Add(this.InputStatement());}
                    else{statements.Add(SyntaxFactory.ParseStatement(this.activeRegion+".TerminalInput(\""+terminalUpstream+"\");"));}
                }
                terminalUpstream=null;
                var clean=Strip(statement);
                if(clean is IfStatementSyntax{Else:null,Statement:ContinueStatementSyntax} filter&&this.WhereIndex(filter.Condition) is{} index){
                    this.WhereDecisions.Add(index);
                    if(whereValue is null){this.MissingWhereValue=true;}
                    if(!startedWhere.Remove(index)){statements.Add(this.WhereInput(index));}
                    statements.Add(filter.WithStatement(SyntaxFactory.Block(this.WhereStatement(index,false,whereValue),filter.Statement)));
                    statements.Add(this.WhereStatement(index,true,whereValue));
                    whereValue=null;
                    continue;
                }
                whereValue=null;
                statements.Add(clean);
            }
            return next.WithStatements(SyntaxFactory.List(statements));
        }
        // ループの中の1文(波かっこなし)に付いた目印。宣言ではないので、記録と元の文をブロックにまとめてよい。
        // 同じ行で「)」の後ろに書いた注釈は、文の前ではなく「)」の後置に付くので、両方を見る。
        private StatementSyntax MarkEmbedded(StatementSyntax statement,string? closeParenMarker){
            if(this.insideHelpers||this.localDepth>1||statement is BlockSyntax){return statement;}
            if(closeParenMarker==QueryProbeMarkers.Unknown||Has(statement,QueryProbeMarkers.Unknown)){this.MissingInputBoundary=true;}
            if(closeParenMarker!=QueryProbeMarkers.Input&&!Has(statement,QueryProbeMarkers.Input)){return statement;}
            this.CounterLoops++;
            return SyntaxFactory.Block(this.InputStatement(),Strip(statement));
        }
        private string? Marker(SyntaxTriviaList trivia)=>this.localDepth>1?null:trivia.Where(item=>item.IsKind(SyntaxKind.MultiLineCommentTrivia)).Select(item=>item.ToString()).FirstOrDefault(text=>text==QueryProbeMarkers.Input||text==QueryProbeMarkers.Unknown);
        private static SyntaxTriviaList StripTrivia(SyntaxTriviaList trivia)=>SyntaxFactory.TriviaList(trivia.Where(item=>!(item.IsKind(SyntaxKind.MultiLineCommentTrivia)&&item.ToString().StartsWith(QueryProbeMarkers.Prefix,StringComparison.Ordinal))));
        private int? WhereIndex(SyntaxNode marked){
            foreach(var mark in marked.DescendantTrivia()){
                if(!mark.IsKind(SyntaxKind.MultiLineCommentTrivia)||!this.whereNodes.TryGetValue(mark.ToString(),out var node)){continue;}
                return this.RememberWhere(node);
            }
            return null;
        }
        private int? RememberWhere(string node){
            var index=this.WhereTargets.IndexOf(node);
            if(index>=0){return index;}
            if(this.WhereTargets.Count==4){return null;}
            this.WhereTargets.Add(node);return this.WhereTargets.Count-1;
        }
        private StatementSyntax WhereInput(int index)=>SyntaxFactory.ParseStatement(this.activeRegion+".WhereInput("+index+");");
        private StatementSyntax WhereStatement(int index,bool passed,string? value)=>SyntaxFactory.ParseStatement(
            this.activeRegion+".Where("+index+","+(passed?"true":"false")+(value is null?"":","+value)+");");
        private StatementSyntax MaterializationFlowStatement(bool output,string? upstream){
            var source=upstream is null?"null":Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(upstream,true);
            return SyntaxFactory.ParseStatement(this.activeRegion+".Flow(\""+this.terminal+"\","+(output?"true":"false")+","+source+");");
        }
        private StatementSyntax InputStatement()=>SyntaxFactory.ParseStatement(this.activeRegion+".Input();");
        private static bool Has(StatementSyntax statement,string marker)=>statement.GetLeadingTrivia().Any(trivia=>trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)&&trivia.ToString()==marker);
        private static StatementSyntax Strip(StatementSyntax statement)=>statement.WithLeadingTrivia(statement.GetLeadingTrivia().Where(trivia=>!(trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)&&trivia.ToString().StartsWith(QueryProbeMarkers.Prefix,StringComparison.Ordinal))));
    }
}
