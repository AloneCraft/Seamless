using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

/// <summary>説明付与後の実メソッドを束縛し、属性外の本文相対範囲だけを保存する。</summary>
internal static class GeneratedControlFlowCapture{
    private const int BodyLimit=65536,BlockLimit=2048,OperationLimit=8192,RegionLimit=2048,DetailLimit=4096,ByteLimit=2*1024*1024;
    internal static string Complete(string source,ImmutableArray<FLinqIncrementalGenerator.Linq傍受対象型> targets,ExecutionPlanDraft[] drafts){
        if(drafts.Length==0||targets.Length==0){return source;}
        var options=targets[0].Invocation.SyntaxTree.Options as CSharpParseOptions??new CSharpParseOptions(LanguageVersion.Preview);
        var tree=CSharpSyntaxTree.ParseText(source,options,path:targets[0].SourcePath+".FLinq.control.g.cs");
        var root=tree.GetRoot();
        var compilation=targets[0].SemanticModel.Compilation.AddSyntaxTrees(tree);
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
                captured=captured with{PlanRanges=PlanRanges(method,model,draft.Document,captured)};
                if(draft.StageTrace is {} stage&&captured.BodyText is {} bodyText){
                    var stageRanges=captured.PlanRanges.ToList();
                    bodyText=AppendFinalPredicateCode(root,method,draft.Document,bodyText,stageRanges);
                    stages[stage.Json]=FLinqIncrementalGenerator.SerializeStageTrace(stage.Trace,stage.Original,stage.Logical,stage.Pipeline,
                        bodyText,stage.Plan,stageRanges.ToArray());
                }
                GeneratedExecutionCode? profiled=null;
                if(draft.ProfiledMethodName is{} name){
                    var profileMethod=method.Parent?.ChildNodes().OfType<MethodDeclarationSyntax>().SingleOrDefault(candidate=>candidate.Identifier.ValueText==name);
                    profiled=Empty("Unknown",null,null,null,"GeneratedCode.ProfiledBodyUnavailable");
                    if(profileMethod is not null){
                        profiled=Capture(profileMethod,model,tree,sourceOperators);
                        profiled=profiled with{PlanRanges=PlanRanges(profileMethod,model,draft.Document,profiled)};
                    }
                }
                var json=Serialize(draft.Document,captured,profiled);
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

    private static string AppendFinalPredicateCode(SyntaxNode root,MethodDeclarationSyntax method,ExecutionPlanDocument plan,
        string bodyText,List<GeneratedPlanRange> ranges){
        var mapped=new HashSet<string>(ranges.Select(range=>range.NodeId),StringComparer.Ordinal);
        var needed=plan.Nodes.Where(node=>!mapped.Contains(node.Id)&&node.Properties.ContainsKey("GeneratedPredicateMarker"))
            .ToLookup(node=>node.Properties["GeneratedPredicateMarker"],StringComparer.Ordinal);
        if(needed.Count==0||method.Body is not {} body){return bodyText;}

        var usedTypes=new HashSet<string>(body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Select(creation=>creation.Type).OfType<SimpleNameSyntax>().Select(type=>type.Identifier.ValueText),StringComparer.Ordinal);
        var code=new StringBuilder(bodyText);
        Add(body,0);
        foreach(var type in root.DescendantNodes().OfType<StructDeclarationSyntax>().Where(type=>usedTypes.Contains(type.Identifier.ValueText))){
            foreach(var helper in type.Members.OfType<MethodDeclarationSyntax>().Where(member=>member.Identifier.ValueText=="TryGetNext")){
                var offset=code.Length+2;
                if(offset+helper.Span.Length>BodyLimit){continue;}
                if(Add(helper,offset)){code.Append("\n\n").Append(helper.ToString());}
            }
        }
        return code.ToString();

        bool Add(SyntaxNode node,int offset){
            var added=false;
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
        void Add(string id,SyntaxNode syntax){
            if(body.Span.Contains(syntax.Span)&&syntax.Span.Length>0){mappings.Add(new(id,syntax.SpanStart-body.SpanStart,syntax.Span.Length));}
        }
        bool Match(string id,EnumeratedSourcePlan emitted,List<(string Id,SyntaxNode Syntax)> pending){
            if(!nodes.TryGetValue(id,out var node)||node.Inputs.Length!=emitted.Inputs.Length){return false;}
            if(node.Kind=="EnumeratedInput"&&emitted.Method is null||node.Kind=="LibraryOperator"&&emitted.Method is not null&&node.Label==emitted.Label&&
                node.Properties.TryGetValue("Implementation",out var implementation)&&implementation==emitted.Method){
                pending.Add((id,emitted.Syntax));
                for(var i=0;i<node.Inputs.Length;i++){
                    if(!node.Properties.TryGetValue("InputRole."+i,out var role)||role!=emitted.Inputs[i].Role||!Match(node.Inputs[i],emitted.Inputs[i].Source,pending)){return false;}
                }
                return true;
            }
            return false;
        }
        foreach(var wrapped in body.DescendantNodes().OfType<ParenthesizedExpressionSyntax>()){
            foreach(var marker in wrapped.OpenParenToken.TrailingTrivia.Concat(wrapped.Expression.GetLeadingTrivia())){
                if(!marker.IsKind(SyntaxKind.MultiLineCommentTrivia)){continue;}
                foreach(var root in markers[marker.ToString()]){
                    if(root.Inputs.Length!=1||EnumeratedSourcePlan.Capture(wrapped.Expression,model) is not{} emitted){continue;}
                    var pending=new List<(string Id,SyntaxNode Syntax)>();
                    if(!Match(root.Inputs[0],emitted,pending)){continue;}
                    Add(root.Id,wrapped.Expression);
                    foreach(var item in pending){Add(item.Id,item.Syntax);}
                }
            }
        }
        var fused=plan.Nodes.Where(node=>node.Properties.ContainsKey("GeneratedFusedMarker")).ToLookup(node=>node.Properties["GeneratedFusedMarker"],StringComparer.Ordinal);
        var begins=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var trivia in body.DescendantTrivia().Where(value=>value.IsKind(SyntaxKind.MultiLineCommentTrivia))){
            var marker=trivia.ToString();
            if(!marker.StartsWith("/*flinq-fused:",StringComparison.Ordinal)){continue;}
            if(marker.EndsWith(":begin*/",StringComparison.Ordinal)){
                begins[marker.Substring(2,marker.Length-10)]=trivia.Span.End-body.SpanStart;
            }else if(marker.EndsWith(":end*/",StringComparison.Ordinal)){
                var key=marker.Substring(2,marker.Length-8);
                if(!begins.TryGetValue(key,out var start)){continue;}
                begins.Remove(key);
                var end=trivia.SpanStart-body.SpanStart;
                if(start<0||end>code.BodyText.Length){continue;}
                while(start<end&&char.IsWhiteSpace(code.BodyText[start])){start++;}
                while(end>start&&char.IsWhiteSpace(code.BodyText[end-1])){end--;}
                if(end>start){foreach(var node in fused[key]){mappings.Add(new(node.Id,start,end-start));}}
            }
        }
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
    private static GeneratedExecutionCode Capture(MethodDeclarationSyntax method,SemanticModel model,SyntaxTree tree,IReadOnlyDictionary<string,string> sourceOperators){
        var symbol=model.GetDeclaredSymbol(method);
        var key=symbol?.ToDisplayString();
        if(key is{Length:>DetailLimit}){key=null;}
        if(method.Body is null){return Empty("Unknown",key,null,null,"GeneratedCode.BodyUnavailable");}
        var text=tree.GetText().ToString(method.Body.Span);
        if(text.Length>BodyLimit){return Empty("Limited",key,null,null,"GeneratedCode.BodyLimit=65536");}
        var hash=Hash(text);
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
    private static string Hash(string text){using var hash=SHA256.Create();return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-","");}
    private static string Serialize(ExecutionPlanDocument plan,GeneratedExecutionCode code,GeneratedExecutionCode? profiled=null){
        var result=plan with{GeneratedCode=code,ProfiledGeneratedCode=profiled};
        if(code.Status!="Available"){result=result with{MetadataComplete=false};}
        if(profiled is not null&&profiled.Status!="Available"){result=result with{MetadataComplete=false};}
        while(true){
            var json=NetStandardJson.Serialize(result);
            if(Encoding.UTF8.GetByteCount(json)<=ByteLimit){return json;}
            if(result.ProfiledGeneratedCode?.BodyText is not null){result=result with{ProfiledGeneratedCode=Empty("Limited",null,null,null,"GeneratedCode.ProfiledMetadataByteLimit=2097152"),MetadataComplete=false};continue;}
            if(result.GeneratedCode?.BodyText is not null){result=result with{GeneratedCode=Empty("Limited",null,null,null,"GeneratedCode.MetadataByteLimit=2097152"),MetadataComplete=false};continue;}
            if(result.Nodes.Length>0){
                var count=Math.Max(1,result.Nodes.Length/4);var nodes=result.Nodes.Take(result.Nodes.Length-count).ToArray();var ids=new HashSet<string>(nodes.Select(node=>node.Id),StringComparer.Ordinal);
                result=result with{Nodes=nodes.Select(node=>node with{Inputs=node.Inputs.Where(ids.Contains).ToArray()}).ToArray(),Edges=result.Edges.Where(edge=>ids.Contains(edge.From)&&ids.Contains(edge.To)).ToArray(),OmittedNodeCount=result.OmittedNodeCount+count,MetadataComplete=false};continue;
            }
            result=result with{Trace=result.Trace with{Events=[],LayerTerminations=[],Summary=result.Trace.Summary with{AppliedRuleNames=[]}}};
            if(Encoding.UTF8.GetByteCount(NetStandardJson.Serialize(result))>ByteLimit){return NetStandardJson.Serialize(plan with{GeneratedCode=null});}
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
