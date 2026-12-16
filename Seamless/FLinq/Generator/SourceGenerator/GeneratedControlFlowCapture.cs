using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Seamless.FLinq.Generator;

/// <summary>説明付与後の実メソッドを束縛し、属性外の本文相対範囲だけを保存する。</summary>
internal static class GeneratedControlFlowCapture{
    private const int BodyLimit=65536,BlockLimit=2048,OperationLimit=8192,RegionLimit=2048,DetailLimit=4096,ByteLimit=2*1024*1024;
    internal static string Complete(string source,ImmutableArray<FLinqIncrementalGenerator.Linq傍受対象型> targets,ExecutionPlanDraft[] drafts,
        SyntaxTree? companion=null){
        if(drafts.Length==0||targets.Length==0){return source;}
        var options=targets[0].Invocation.SyntaxTree.Options as CSharpParseOptions??new CSharpParseOptions(LanguageVersion.Preview);
        var tree=CSharpSyntaxTree.ParseText(source,options,path:targets[0].SourcePath+".FLinq.control.g.cs");
        // 断片の LF と AppendLine の CRLF が混ざると、VS で停止するたびに改行変換を求められる。
        // 実行計画の相対位置を採る前に、文字列リテラルの値を変えず、構文上の改行だけをそろえる。
        var endings=tree.GetRoot().DescendantTrivia(descendIntoTrivia:true)
            .Where(static trivia=>trivia.IsKind(SyntaxKind.EndOfLineTrivia)&&trivia.ToString()!="\r\n")
            .Select(static trivia=>new TextChange(trivia.Span,"\r\n")).ToArray();
        if(endings.Length!=0){tree=tree.WithChangedText(tree.GetText().WithChanges(endings));}
        var root=tree.GetRoot();
        var compilation=targets[0].SemanticModel.Compilation.AddSyntaxTrees(tree);
        if(companion is not null){compilation=compilation.AddSyntaxTrees(companion);}
        var model=compilation.GetSemanticModel(tree);
        var plans=new Dictionary<string,ExecutionPlanDraft>(StringComparer.Ordinal);
        foreach(var draft in drafts){if(!plans.ContainsKey(draft.OriginalJson)){plans.Add(draft.OriginalJson,draft);}}
        var replacements=new Dictionary<SyntaxNode,SyntaxNode>();
        var stages=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>()){
            foreach(var attribute in method.AttributeLists.SelectMany(list=>list.Attributes)){
                if(!attribute.Name.ToString().EndsWith(".ExecutionPlanAttribute",StringComparison.Ordinal)||attribute.ArgumentList?.Arguments.Count!=2||attribute.ArgumentList.Arguments[1].Expression is not LiteralExpressionSyntax literal||!plans.TryGetValue(literal.Token.ValueText,out var draft)){continue;}
                var sourceOperators=draft.Document.Nodes.Where(node=>node.Kind=="SourceOperator"&&node.Label=="Where"&&node.SourcePath is not null)
                    .ToDictionary(node=>ExecutionPlanWriter.ConditionMarker(node.SourcePath!,node.Start,node.Length),node=>node.Id,StringComparer.Ordinal);
                var captured=Capture(method,model,tree,sourceOperators);
                captured=captured with{PlanRanges=PlanRanges(method,model,draft.Document,captured),
                    Expansion=captured.BodyText is null?null:CaptureSourceExpansion(method,model,draft.EntryId)};
                string? stageCodeJson=null;
                if(draft.StageTrace is {} stage&&captured.BodyText is {} bodyText){
                    var stageRanges=captured.PlanRanges.ToList();
                    bodyText=AppendFinalOperatorCode(root,method,model,draft.Document,bodyText,stageRanges);
                    var measuredStages=new Dictionary<string,string>(StringComparer.Ordinal);
                    var stageContainer=(method.Parent as ClassDeclarationSyntax)?.Members.OfType<ClassDeclarationSyntax>()
                        .SingleOrDefault(type=>type.Identifier.ValueText==method.Identifier.ValueText+"_Steps");
                    if(stageContainer is not null){
                        foreach(var entry in stageContainer.Members.OfType<MethodDeclarationSyntax>()){
                            var entryName=entry.Identifier.ValueText;
                            if(entryName is not ("MeasureOriginal" or "MeasureAfterLogicalOptimization" or "MeasureAfterPipelineOptimization" or "MeasureFinal")
                                ||entry.Body is not{} body||body.Span.Length>BodyLimit){continue;}
                            measuredStages.Add(entryName.Substring("Measure".Length),body.ToString());
                        }
                    }
                    stageCodeJson=stages[stage.Json]=FLinqIncrementalGenerator.SerializeStageTrace(stage.Trace,stage.Original,stage.Logical,stage.Pipeline,
                        bodyText,stage.Plan,stageRanges.ToArray(),stage.StageProfiles,measuredStages);
                }
                GeneratedExecutionCode? profiled=null;
                if(draft.ProfiledMethodName is{} name){
                    var candidates=draft.ProfiledContainerName is {} className
                        ?root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(type=>type.Identifier.ValueText==className)
                            .SelectMany(type=>type.Members.OfType<MethodDeclarationSyntax>())
                        :method.Parent?.ChildNodes().OfType<MethodDeclarationSyntax>()??Array.Empty<MethodDeclarationSyntax>();
                    var matches=candidates.Where(candidate=>candidate.Identifier.ValueText==name).Take(2).ToArray();
                    profiled=Empty("Unknown",null,null,null,"GeneratedCode.ProfiledBodyUnavailable");
                    if(matches.Length==1){
                        var profileMethod=matches[0];
                        profiled=Capture(profileMethod,model,tree,sourceOperators);
                        profiled=profiled with{PlanRanges=PlanRanges(profileMethod,model,draft.Document,profiled),
                            Expansion=profiled.BodyText is null?null:CaptureSourceExpansion(profileMethod,model,draft.EntryId)};
                    }
                }
                var json=Serialize(draft.Document with{StageCodeJson=stageCodeJson},captured,profiled);
                var expression=SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,SyntaxFactory.Literal(json));
                var argument=attribute.ArgumentList.Arguments[1].WithExpression(expression);
                replacements.Add(attribute,attribute.WithArgumentList(attribute.ArgumentList.WithArguments(attribute.ArgumentList.Arguments.Replace(attribute.ArgumentList.Arguments[1],argument))));
            }
        }
        if(stages.Count>0){
            foreach(var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>()){
                if(stages.TryGetValue(literal.Token.ValueText,out var json)){
                    replacements.Add(literal,SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,SyntaxFactory.Literal(json)).WithTriviaFrom(literal));
                }
            }
        }
        return root.ReplaceNodes(replacements.Keys,(original,_)=>replacements[original]).ToFullString();
    }

    private static GeneratedSourceExpansion CaptureSourceExpansion(MethodDeclarationSyntax entry,SemanticModel model,string? entryId){
        var pending=new Queue<MemberDeclarationSyntax>();
        var visited=new HashSet<(int Start,int Length)>();
        var declarations=new List<string>();
        var calls=new Dictionary<string,GeneratedSourceCall>(StringComparer.Ordinal);
        var length=0;
        pending.Enqueue(entry);
        while(pending.Count>0){
            var member=pending.Dequeue();
            if(!visited.Add((member.SpanStart,member.Span.Length))){continue;}
            // 計画 JSON を含む属性と段階実行入口を表示用の宣言へ持ち込まない。
            var attributes=member.DescendantNodes().OfType<AttributeListSyntax>()
                .Where(list=>list.Attributes.All(item=>item.Name.ToString().EndsWith(".ExecutionPlanAttribute",StringComparison.Ordinal))).ToArray();
            var text=(attributes.Length==0?member:member.RemoveNodes(attributes,SyntaxRemoveOptions.KeepNoTrivia))!.ToString();
            if(declarations.Count>=64||length+text.Length>BodyLimit*2){return new(entryId,declarations.ToArray(),calls.Values.ToArray(),false);}
            declarations.Add(text);
            length+=text.Length;
            foreach(var name in member.DescendantNodes(node=>node is not AttributeListSyntax).OfType<SimpleNameSyntax>()){
                var symbol=model.GetSymbolInfo(name).Symbol;
                if(symbol is IAliasSymbol alias){symbol=alias.Target;}
                if(symbol is IPropertySymbol property&&MemberBodyInlining.IsDatabaseQueryMember(property)){symbol=property.GetMethod;}
                if(symbol is IMethodSymbol method){
                    var target=(method.ReducedFrom??method).OriginalDefinition;
                    if(MemberBodyInlining.IsDatabaseQueryMember(target)||
                        target.AssociatedSymbol is{} associated&&MemberBodyInlining.IsDatabaseQueryMember(associated)){
                        var methodKey=target.ToDisplayString();
                        var id=(target.AssociatedSymbol??target).GetDocumentationCommentId()??methodKey;
                        if(calls.Count>=128&&!calls.ContainsKey(id)){return new(entryId,declarations.ToArray(),calls.Values.ToArray(),false);}
                        calls[id]=new(id,target.AssociatedSymbol?.Name??target.Name,methodKey);
                    }
                }
                if(symbol is not (INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol)){continue;}
                foreach(var reference in symbol.OriginalDefinition.DeclaringSyntaxReferences){
                    if(reference.SyntaxTree!=entry.SyntaxTree||member.Span.Contains(reference.Span)||reference.Span.Contains(entry.Span)){continue;}
                    var syntax=reference.GetSyntax();
                    var declaration=syntax.AncestorsAndSelf().OfType<MemberDeclarationSyntax>()
                        .FirstOrDefault(node=>node is BaseTypeDeclarationSyntax||node.Parent is TypeDeclarationSyntax);
                    if(declaration is null){continue;}
                    while(declaration.Parent is TypeDeclarationSyntax type&&type.Parent is TypeDeclarationSyntax&&
                        !type.Span.Contains(entry.Span)){declaration=type;}
                    pending.Enqueue(declaration);
                }
            }
        }
        return new(entryId,declarations.ToArray(),calls.Values.ToArray(),true);
    }

    private static string AppendFinalOperatorCode(SyntaxNode root,MethodDeclarationSyntax method,SemanticModel model,ExecutionPlanDocument plan,
        string bodyText,List<GeneratedPlanRange> ranges){
        var mapped=new HashSet<string>(ranges.Select(range=>range.NodeId),StringComparer.Ordinal);
        var needed=plan.Nodes.Where(node=>!mapped.Contains(node.Id)&&node.Properties.ContainsKey("GeneratedPredicateMarker"))
            .ToLookup(node=>node.Properties["GeneratedPredicateMarker"],StringComparer.Ordinal);
        var libraryFilters=InnerWhereNodes(plan);
        var stageMarkers=plan.Nodes.Where(node=>!mapped.Contains(node.Id)&&node.Properties.ContainsKey("GeneratedPipelineStageMarker"))
            .ToLookup(node=>node.Properties["GeneratedPipelineStageMarker"],StringComparer.Ordinal);
        var hoists=new HashSet<string>(plan.Nodes.SelectMany(node=>node.Hoists??[])
            .Select(hoist=>"/*"+hoist.Marker+":begin*/"),StringComparer.Ordinal);
        if((needed.Count==0&&libraryFilters.Count==0&&stageMarkers.Count==0&&hoists.Count==0)||method.Body is not {} body){return bodyText;}
        var nodes=plan.Nodes.ToDictionary(node=>node.Id,StringComparer.Ordinal);

        var queued=new HashSet<string>(StringComparer.Ordinal);
        var pending=new Queue<string>();
        var comparers=new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var comparerBodies=new List<MethodDeclarationSyntax>();
        EnqueueCreations(body);
        var code=new StringBuilder(bodyText);
        Add(body,0,out var hasMainOrderKeys);
        if(hasMainOrderKeys){CollectComparers(body);}
        var scope=method.FirstAncestorOrSelf<TypeDeclarationSyntax>()??root;
        var structs=scope.ChildNodes().OfType<StructDeclarationSyntax>().ToLookup(type=>type.Identifier.ValueText,StringComparer.Ordinal);
        while(pending.Count>0){
            foreach(var type in structs[pending.Dequeue()]){
                foreach(var helper in type.Members.OfType<MethodDeclarationSyntax>().Where(member=>member.Identifier.ValueText=="TryGetNext")){
                    EnqueueCreations(helper);
                    var offset=code.Length+2;
                    if(offset+helper.Span.Length>BodyLimit){continue;}
                    if(Add(helper,offset,out var hasOrderKeys)){
                        code.Append("\n\n").Append(helper.ToString());
                        if(hasOrderKeys){CollectComparers(helper);}
                    }
                }
            }
        }
        foreach(var compare in comparerBodies){
            if(code.Length+2+compare.Span.Length<=BodyLimit){code.Append("\n\n").Append(compare.ToString());}
        }
        return code.ToString();

        void EnqueueCreations(SyntaxNode node){
            foreach(var creation in node.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()){
                if(creation.Type is SimpleNameSyntax name&&queued.Add(name.Identifier.ValueText)){pending.Enqueue(name.Identifier.ValueText);}
            }
        }

        void CollectComparers(SyntaxNode node){
            foreach(var creation in node.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()){
                if(creation.Parent is not ArgumentSyntax{Parent.Parent:InvocationExpressionSyntax sort}
                    ||model.GetSymbolInfo(sort).Symbol is not IMethodSymbol{Name:"SortIndexes" or "PartialSortIndexes",ContainingType:var helperType}
                    ||helperType.ToDisplayString()!="Seamless.Linq.GeneratedCodeHelpers"
                    ||model.GetSymbolInfo(creation).Symbol is not IMethodSymbol constructor){continue;}
                foreach(var compare in constructor.ContainingType.OriginalDefinition.GetMembers("Compare").OfType<IMethodSymbol>()){
                    if(!comparers.Add(compare)){continue;}
                    foreach(var reference in compare.DeclaringSyntaxReferences){
                        if(reference.SyntaxTree==root.SyntaxTree&&reference.GetSyntax() is MethodDeclarationSyntax declaration){
                            comparerBodies.Add(declaration);
                        }
                    }
                }
            }
        }

        bool Add(SyntaxNode node,int offset,out bool hasOrderKeys){
            var added=hoists.Count>0&&node.DescendantTrivia().Any(trivia=>trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)&&hoists.Contains(trivia.ToString()));
            hasOrderKeys=false;
            if(stageMarkers.Count>0){
                foreach(var range in MarkedRanges(node,node.ToString(),stageMarkers,"/*"+PlanSourceLocation.PipelineStageMarkerPrefix,trimToTokens:true)){
                    if(nodes[range.NodeId].Label is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"){hasOrderKeys=true;}
                    if(!mapped.Add(range.NodeId)){continue;}
                    ranges.Add(range with{Start=range.Start+offset});
                    added=true;
                }
            }
            foreach(var (id,syntax) in InnerWhereRanges(node,model,libraryFilters,nodes)){
                if(!mapped.Add(id)){continue;}
                ranges.Add(new(id,offset+syntax.SpanStart-node.SpanStart,syntax.Span.Length));
                added=true;
            }
            foreach(var branch in node.DescendantNodes().OfType<IfStatementSyntax>()){
                foreach(var trivia in branch.Condition.DescendantTrivia().Where(trivia=>trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))){
                    foreach(var match in needed[trivia.ToString()]){
                        if(!mapped.Add(match.Id)){continue;}
                        ranges.Add(new(match.Id,offset+branch.Condition.SpanStart-node.SpanStart,branch.Condition.Span.Length));
                        added=true;
                    }
                }
            }
            return added;
        }
    }
    private static GeneratedPlanRange[] PlanRanges(MethodDeclarationSyntax method,SemanticModel model,ExecutionPlanDocument plan,GeneratedExecutionCode code){
        if(method.Body is not{} body||code.BodyText is null){return [];}
        var nodes=plan.Nodes.ToDictionary(node=>node.Id,StringComparer.Ordinal);
        var markers=plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedSourceMarker")).ToLookup(node=>node.Properties["GeneratedSourceMarker"],StringComparer.Ordinal);
        var mappings=new HashSet<GeneratedPlanRange>();
        var receivers=plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedScanReceiverMarker"))
            .ToLookup(node=>node.Properties["GeneratedScanReceiverMarker"],StringComparer.Ordinal);
        if(receivers.Count>0){
            foreach(var scans in PlanSourceLocation.ScanSites(body).GroupBy(scan=>scan.Marker,StringComparer.Ordinal)){
                var sources=scans.Take(2).ToArray();
                var matches=receivers[scans.Key].Take(2).ToArray();
                if(sources.Length!=1||matches.Length!=1){continue;}
                var source=sources[0].Source;
                var type=source is IdentifierNameSyntax?model.GetTypeInfo(source).Type
                    :(model.GetSymbolInfo(source).Symbol as IMethodSymbol)?.ContainingType;
                if(type is not null&&(type.Name=="DatabaseRows"&&type.ContainingNamespace.ToDisplayString()=="Seamless.Database"
                    ||type.Name=="TransactionRows"&&type.ContainingNamespace.ToDisplayString()=="Seamless.Transactions.Collections")){
                    Add(matches[0].Id,source);
                }
            }
        }
        void Add(string id,SyntaxNode syntax){
            if(body.Span.Contains(syntax.Span)&&syntax.Span.Length>0){mappings.Add(new(id,syntax.SpanStart-body.SpanStart,syntax.Span.Length));}
        }
        var joins=plan.Nodes.Where(node=>node.Properties.ContainsKey("PhysicalJoin.LookupLocal"))
            .ToLookup(node=>node.Properties["PhysicalJoin.LookupLocal"],StringComparer.Ordinal);
        if(joins.Count>0){
            var constructions=body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().ToLookup(creation=>creation.Parent switch{
                EqualsValueClauseSyntax{Parent:VariableDeclaratorSyntax local}=>local.Identifier.ValueText,
                AssignmentExpressionSyntax{Left:IdentifierNameSyntax local}=>local.Identifier.ValueText,
                _=>string.Empty
            },StringComparer.Ordinal);
            foreach(var join in joins){
                var sites=constructions[join.Key].Take(2).ToArray();
                var matches=join.Take(2).ToArray();
                if(sites.Length!=1||matches.Length!=1){continue;}
                var type=model.GetTypeInfo(sites[0]).Type;
                if(type is {Name:"ContiguousLookupBuilder" or "PartitionedLookupBuilder"}
                    &&type.ContainingNamespace.ToDisplayString()=="Seamless.Linq"){
                    Add(matches[0].Id,sites[0]);
                }
            }
        }
        foreach(var wrapped in body.DescendantNodes().OfType<ParenthesizedExpressionSyntax>()){
            foreach(var marker in wrapped.OpenParenToken.TrailingTrivia.Concat(wrapped.Expression.GetLeadingTrivia())){
                if(!marker.IsKind(SyntaxKind.MultiLineCommentTrivia)){continue;}
                foreach(var root in markers[marker.ToString()]){
                    if(root.Inputs.Length!=1||EnumeratedSourcePlan.Capture(wrapped.Expression,model) is not{} emitted){continue;}
                    var pending=new List<(string Id,SyntaxNode Syntax)>();
                    if(!MatchEnumeratedSource(nodes,root.Inputs[0],emitted,pending)){continue;}
                    Add(root.Id,wrapped.Expression);
                    foreach(var item in pending){Add(item.Id,item.Syntax);}
                }
            }
        }
        foreach(var (id,syntax) in InnerWhereRanges(body,model,InnerWhereNodes(plan),nodes)){Add(id,syntax);}
        var fused=plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedFusedMarker")).ToLookup(node=>node.Properties["GeneratedFusedMarker"],StringComparer.Ordinal);
        mappings.UnionWith(MarkedRanges(body,code.BodyText,fused,"/*flinq-fused:"));
        var counts=plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedCountInputMarker")&&node.Properties.ContainsKey("GeneratedPipelineStageMarker"))
            .ToLookup(node=>node.Properties["GeneratedPipelineStageMarker"],StringComparer.Ordinal);
        mappings.UnionWith(MarkedRanges(body,code.BodyText,counts,"/*"+PlanSourceLocation.PipelineStageMarkerPrefix,trimToTokens:true));
        foreach(var block in code.Blocks){
            if(block.BranchValue is not{Start:>=0,Length:>0} branch){continue;}
            foreach(var id in block.SourceOperatorIds){
                foreach(var edge in plan.Edges.Where(edge=>edge.Kind=="SourceMapping"&&edge.From==id)){
                    if(nodes.TryGetValue(edge.To,out var node)&&node.Label=="Where"){mappings.Add(new(node.Id,branch.Start,branch.Length));}
                }
            }
        }
        return mappings.OrderBy(range=>range.Start).ThenBy(range=>range.Length).ThenBy(range=>range.NodeId,StringComparer.Ordinal).Take(OperationLimit).ToArray();
    }

    private static IEnumerable<GeneratedPlanRange> MarkedRanges(SyntaxNode scope,string text,ILookup<string,ExecutionPlanNode> nodes,string prefix,
        bool trimToTokens=false){
        if(nodes.Count==0){yield break;}
        var begins=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var trivia in scope.DescendantTrivia().Where(value=>value.IsKind(SyntaxKind.MultiLineCommentTrivia))){
            var marker=trivia.ToString();
            if(!marker.StartsWith(prefix,StringComparison.Ordinal)){continue;}
            if(marker.EndsWith(":begin*/",StringComparison.Ordinal)){
                begins[marker.Substring(2,marker.Length-10)]=trivia.Span.End-scope.SpanStart;
            }else if(marker.EndsWith(":end*/",StringComparison.Ordinal)){
                var key=marker.Substring(2,marker.Length-8);
                if(!begins.TryGetValue(key,out var start)){continue;}
                begins.Remove(key);
                var end=trivia.SpanStart-scope.SpanStart;
                if(start<0||end>text.Length){continue;}
                while(start<end&&char.IsWhiteSpace(text[start])){start++;}
                while(end>start&&char.IsWhiteSpace(text[end-1])){end--;}
                if(trimToTokens&&end>start){
                    // 生成コードの説明コメントが次の処理から範囲に入っても、その文を選択しない。
                    var bounds=TextSpan.FromBounds(scope.SpanStart+start,scope.SpanStart+end);
                    var tokens=scope.DescendantTokens(bounds).Where(token=>token.Span.Length>0&&bounds.Contains(token.Span)).ToArray();
                    if(tokens.Length==0){continue;}
                    start=tokens[0].SpanStart-scope.SpanStart;
                    end=tokens[tokens.Length-1].Span.End-scope.SpanStart;
                }
                if(end>start){foreach(var node in nodes[key]){yield return new(node.Id,start,end-start);}}
            }
        }
    }

    private static ILookup<string,ExecutionPlanNode> InnerWhereNodes(ExecutionPlanDocument plan)=>
        plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedInnerWhereMarker"))
            .ToLookup(node=>node.Properties["GeneratedInnerWhereMarker"],StringComparer.Ordinal);

    private static IEnumerable<(string Id,SyntaxNode Syntax)> InnerWhereRanges(SyntaxNode body,SemanticModel model,
        ILookup<string,ExecutionPlanNode> filters,IReadOnlyDictionary<string,ExecutionPlanNode> nodes){
        if(filters.Count==0){yield break;}
        foreach(var (marker,call,_) in EnumeratedSourcePlan.InnerWhereCalls(body)){
            if(call.Expression is not MemberAccessExpressionSyntax access||EnumeratedSourcePlan.Capture(call,model) is not {} emitted){continue;}
            foreach(var node in filters[marker]){
                var pending=new List<(string Id,SyntaxNode Syntax)>();
                if(!MatchEnumeratedSource(nodes,node.Id,emitted,pending)){continue;}
                yield return (node.Id,access.Name);
                for(var index=1;index<pending.Count;index++){
                    var item=pending[index];
                    if(!nodes[item.Id].Properties.ContainsKey("GeneratedInnerWhereMarker")){yield return item;}
                }
            }
        }
    }

    private static bool MatchEnumeratedSource(IReadOnlyDictionary<string,ExecutionPlanNode> nodes,string id,
        EnumeratedSourcePlan emitted,List<(string Id,SyntaxNode Syntax)> pending){
        if(!nodes.TryGetValue(id,out var node)||node.Inputs.Length!=emitted.Inputs.Length){return false;}
        if(!(node.Kind=="EnumeratedInput"&&emitted.Method is null||node.Kind=="LibraryOperator"&&emitted.Method is not null
            &&node.Label==emitted.Label&&node.Properties.TryGetValue("Implementation",out var implementation)&&implementation==emitted.Method)){return false;}
        pending.Add((id,emitted.Syntax));
        for(var index=0;index<node.Inputs.Length;index++){
            if(!node.Properties.TryGetValue("InputRole."+index,out var role)||role!=emitted.Inputs[index].Role
                ||!MatchEnumeratedSource(nodes,node.Inputs[index],emitted.Inputs[index].Source,pending)){return false;}
        }
        return true;
    }

    private static GeneratedExecutionCode Capture(MethodDeclarationSyntax method,SemanticModel model,SyntaxTree tree,IReadOnlyDictionary<string,string> sourceOperators){
        var symbol=model.GetDeclaredSymbol(method);
        var key=symbol?.ToDisplayString();
        if(key is{Length:>DetailLimit}){key=null;}
        if(method.Body is null){return Empty("Unknown",key,null,null,"GeneratedCode.BodyUnavailable");}
        var text=tree.GetText().ToString(method.Body.Span);
        if(text.Length>BodyLimit){return Empty("Limited",key,null,null,"GeneratedCode.BodyLimit=65536");}
        var hash=ExecutionPlanWriter.Hash(text);
        if(symbol is null||key is null){return Empty("Unknown",key,hash,text,"GeneratedCode.MethodSymbolUnavailable");}
        var errors=model.GetDiagnostics(method.Span).Where(item=>item.Severity==DiagnosticSeverity.Error).Take(127).Select(item=>"GeneratedCode.BindingError="+item.Id).Distinct().ToArray();
        if(errors.Length>0){return new("Unknown",key,hash,text,[],[],[],errors);}
        if(model.GetOperation(method) is not IMethodBodyOperation body){return Empty("Unknown",key,hash,text,"GeneratedCode.MethodBodyOperationUnavailable");}
        try{
            var graph=ControlFlowGraph.Create(body);
            var collector=new Collector(method.Body.Span,tree);
            return collector.Read(graph,key,hash,text,sourceOperators);
        }catch(GraphLimit error){return Empty("Limited",key,hash,text,error.Message) with{OmittedBlockCount=error.Blocks,OmittedOperationCount=error.Operations};}
        catch(ArgumentException){return Empty("Unknown",key,hash,text,"GeneratedCode.ControlFlowGraphUnsupportedArgument");}
        catch(InvalidOperationException){return Empty("Unknown",key,hash,text,"GeneratedCode.ControlFlowGraphUnavailable");}
        catch(NotSupportedException){return Empty("Unknown",key,hash,text,"GeneratedCode.ControlFlowGraphUnsupported");}
    }
    private static GeneratedExecutionCode Empty(string status,string? key,string? hash,string? text,string diagnostic)=>new(status,key,hash,text,[],[],[],[diagnostic]);
    private static string Serialize(ExecutionPlanDocument plan,GeneratedExecutionCode code,GeneratedExecutionCode? profiled=null){
        var result=plan with{GeneratedCode=code,ProfiledGeneratedCode=profiled};
        if(code.Status!="Available"){result=result with{MetadataComplete=false};}
        if(profiled is not null&&profiled.Status!="Available"){result=result with{MetadataComplete=false};}
        while(true){
            var json=NetStandardJson.Serialize(result);
            if(Encoding.UTF8.GetByteCount(json)<=ByteLimit){return json;}
            if(result.ProfiledGeneratedCode is {Expansion:not null} measured){result=result with{ProfiledGeneratedCode=measured with{Expansion=null},MetadataComplete=false};continue;}
            if(result.GeneratedCode is {Expansion:not null} generated){result=result with{GeneratedCode=generated with{Expansion=null},MetadataComplete=false};continue;}
            if(result.StageCodeJson is not null){result=result with{StageCodeJson=null,MetadataComplete=false};continue;}
            if(result.ProfiledGeneratedCode?.BodyText is not null){result=result with{ProfiledGeneratedCode=Empty("Limited",null,null,null,"GeneratedCode.ProfiledMetadataByteLimit=2097152"),MetadataComplete=false};continue;}
            if(result.GeneratedCode?.BodyText is not null){result=result with{GeneratedCode=Empty("Limited",null,null,null,"GeneratedCode.MetadataByteLimit=2097152"),MetadataComplete=false};continue;}
            if(result.Nodes.Length>0){
                var count=Math.Max(1,result.Nodes.Length/4);var nodes=result.Nodes.Take(result.Nodes.Length-count).ToArray();var ids=new HashSet<string>(nodes.Select(node=>node.Id),StringComparer.Ordinal);
                result=result with{Nodes=nodes.Select(node=>node with{Inputs=node.Inputs.Where(ids.Contains).ToArray()}).ToArray(),Edges=result.Edges.Where(edge=>ids.Contains(edge.From)&&ids.Contains(edge.To)).ToArray(),OmittedNodeCount=result.OmittedNodeCount+count,MetadataComplete=false};continue;
            }
            result=result with{Trace=result.Trace with{Events=[],LayerTerminations=[],Summary=result.Trace.Summary with{AppliedRuleNames=[]}}};
            if(Encoding.UTF8.GetByteCount(NetStandardJson.Serialize(result))>ByteLimit){return NetStandardJson.Serialize(plan with{GeneratedCode=null,StageCodeJson=null});}
        }
    }
    private sealed class Collector(Microsoft.CodeAnalysis.Text.TextSpan span,SyntaxTree tree){
        private readonly Dictionary<ControlFlowRegion,int> regionIds=new();
        private readonly List<GeneratedControlRegion> regions=new();
        private readonly HashSet<string> diagnostics=new(StringComparer.Ordinal);
        private int operationCount,detailCharacters,localCount;
        private bool limited;
        internal GeneratedExecutionCode Read(ControlFlowGraph graph,string key,string hash,string text,IReadOnlyDictionary<string,string> sourceOperators){
            if(graph.Blocks.Length>BlockLimit){throw new GraphLimit("GeneratedCode.BlockLimit=2048",graph.Blocks.Length,0);}
            if(graph.LocalFunctions.Length>0){this.diagnostics.Add("GeneratedCode.LocalFunctionBodiesNotExpanded");}
            this.Regions(graph.Root);
            var blocks=new List<GeneratedBasicBlock>();var edges=new List<GeneratedControlEdge>();
            foreach(var block in graph.Blocks){
                var operations=new List<GeneratedOperation>();
                foreach(var operation in block.Operations){operations.AddRange(this.Operations(operation));}
                GeneratedOperation? branch=null;
                if(block.BranchValue is not null){var values=this.Operations(block.BranchValue);branch=values[0];operations.AddRange(values.Skip(1));}
                blocks.Add(new(block.Ordinal,block.Kind.ToString(),block.IsReachable,block.ConditionKind.ToString(),operations.ToArray(),branch){
                    SourceOperatorIds=FindSourceOperators(block,sourceOperators)
                });
                this.Edge(block.Ordinal,block.FallThroughSuccessor,"FallThrough",edges);
                this.Edge(block.Ordinal,block.ConditionalSuccessor,"Conditional",edges);
            }
            var status="Available";if(this.limited){status="Limited";}
            return new(status,key,hash,text,blocks.ToArray(),edges.ToArray(),this.regions.ToArray(),this.diagnostics.OrderBy(value=>value,StringComparer.Ordinal).Take(128).ToArray());
        }
        private static string[] FindSourceOperators(BasicBlock block,IReadOnlyDictionary<string,string> sourceOperators){
            if(sourceOperators.Count==0||block.ConditionKind==ControlFlowConditionKind.None||block.BranchValue?.Syntax is not{} syntax){return [];}
            var condition=syntax.AncestorsAndSelf().OfType<IfStatementSyntax>().FirstOrDefault(statement=>statement.Condition.Span.Contains(syntax.Span))?.Condition;
            if(condition is null){return [];}
            return condition.DescendantTrivia().Where(trivia=>trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
                .Select(trivia=>sourceOperators.TryGetValue(trivia.ToString(),out var id)?id:null).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        }
        private string? Text(string? value){
            if(value is null){return null;}
            if(value.Length>DetailLimit||this.detailCharacters+value.Length>131072){this.limited=true;this.diagnostics.Add("GeneratedCode.DetailLimit=4096;Total=131072");return null;}
            this.detailCharacters+=value.Length;return value;
        }
        private void Regions(ControlFlowRegion root){
            var pending=new Queue<(ControlFlowRegion Region,int? Parent)>();pending.Enqueue((root,null));this.regionIds.Add(root,0);
            while(pending.Count>0){
                var item=pending.Dequeue();var locals=new List<string>();
                foreach(var local in item.Region.Locals){if(++this.localCount>OperationLimit){throw new GraphLimit("GeneratedCode.LocalLimit=8192",0,0);}var value=this.Text(local.ToDisplayString());if(value is not null){locals.Add(value);}}
                this.regions.Add(new(this.regionIds[item.Region],item.Region.Kind.ToString(),item.Region.FirstBlockOrdinal,item.Region.LastBlockOrdinal,item.Parent,locals.ToArray()));
                foreach(var nested in item.Region.NestedRegions){if(this.regionIds.Count>=RegionLimit){throw new GraphLimit("GeneratedCode.RegionLimit=2048",0,0);}this.regionIds.Add(nested,this.regionIds.Count);pending.Enqueue((nested,this.regionIds[item.Region]));}
            }
        }
        private int[] RegionIds(ImmutableArray<ControlFlowRegion> regions)=>regions.Select(region=>this.regionIds[region]).ToArray();
        private void Edge(int from,ControlFlowBranch? edge,string kind,List<GeneratedControlEdge> output){
            if(edge is null){return;}
            int? destination=null;if(edge.Destination is not null){destination=edge.Destination.Ordinal;}
            output.Add(new(from,destination,kind,edge.Semantics.ToString(),this.RegionIds(edge.EnteringRegions),this.RegionIds(edge.LeavingRegions),this.RegionIds(edge.FinallyRegions)));
        }
        private List<GeneratedOperation> Operations(IOperation root){
            var result=new List<GeneratedOperation>();var pending=new Stack<(IOperation Operation,int Depth)>();pending.Push((root,0));
            while(pending.Count>0){
                var item=pending.Pop();var operation=item.Operation;
                if(++this.operationCount>OperationLimit){throw new GraphLimit("GeneratedCode.OperationLimit=8192",0,1);}
                if(item.Depth>128){throw new GraphLimit("GeneratedCode.OperationDepthLimit=128",0,1);}
                var start=-1;var length=0;
                if(operation.Syntax.SyntaxTree==tree&&span.Contains(operation.Syntax.Span)){start=operation.Syntax.SpanStart-span.Start;length=operation.Syntax.Span.Length;}
                var symbol=Symbol(operation);
                if(operation is IFlowAnonymousFunctionOperation){this.diagnostics.Add("GeneratedCode.AnonymousFunctionBodiesNotExpanded");}
                if(symbol is IMethodSymbol method&&method.Locations.Any(location=>location.SourceTree==tree&&!span.Contains(location.SourceSpan))){this.diagnostics.Add("GeneratedCode.HelperBodiesNotExpanded");}
                var reference=this.Text(symbol?.ToDisplayString());
                if(operation is IFlowCaptureOperation capture){reference="Capture "+capture.Id;}
                else if(operation is IFlowCaptureReferenceOperation captured){reference="Capture "+captured.Id;}
                result.Add(new("operation"+this.operationCount,operation.Kind.ToString(),start,length,this.Text(operation.Type?.ToDisplayString()),reference,operation.IsImplicit));
                foreach(var child in operation.ChildOperations.Reverse()){pending.Push((child,item.Depth+1));}
            }
            return result;
        }
        private static ISymbol? Symbol(IOperation operation){
            switch(operation){
                case IInvocationOperation value:return value.TargetMethod;
                case IMethodReferenceOperation value:return value.Method;
                case ILocalReferenceOperation value:return value.Local;
                case IParameterReferenceOperation value:return value.Parameter;
                case IFieldReferenceOperation value:return value.Field;
                case IPropertyReferenceOperation value:return value.Property;
                case IEventReferenceOperation value:return value.Event;
                case IVariableDeclaratorOperation value:return value.Symbol;
                case IObjectCreationOperation value:return value.Constructor;
                case IConversionOperation value:return value.OperatorMethod;
                case IBinaryOperation value:return value.OperatorMethod;
                case IUnaryOperation value:return value.OperatorMethod;
                case IBranchOperation value:return value.Target;
                case ILabeledOperation value:return value.Label;
                default:return null;
            }
        }
    }
    private sealed class GraphLimit(string message,int blocks,int operations):Exception(message){
        internal int Blocks{get;}=blocks;
        internal int Operations{get;}=operations;
    }
}
