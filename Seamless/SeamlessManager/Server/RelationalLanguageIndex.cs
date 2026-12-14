extern alias DatabaseModel;
using Microsoft.CodeAnalysis.Text;
using Model=DatabaseModel::Shared.Database.Generation;
namespace Seamless.Management.Server;
internal sealed partial class RelationalLanguageModel{
    private readonly List<(string Id,TextSpan Span,Model.RelationalBoundExpression[] Arguments)> calls=[];
    private readonly List<(string Owner,Model.RelationalBoundExpression Expression)> expressions=[];
    private readonly Dictionary<(string Owner,string Name),HashSet<string>> inputs=[];
    private Reference? At(int offset)=>this.references.FirstOrDefault(item=>item.Span.Contains(offset))??
        this.references.FirstOrDefault(item=>item.Span.End==offset);
    private static string Key(Model.RelationalDeclaration item)=>Model.RelationalCatalog.Qualify(item.Schema?.Text,item.Name.Parts.Last().Name);
    private void Index(){
        foreach(var syntax in this.parsed.File.Declarations){
            if(syntax.Schema is{} schema){
                this.IndexSchema(schema.Parts.Select(item=>(item.Name,item.Span)),true);
                this.IndexSchema(syntax.Name.Parts.SkipLast(1).Select(item=>(item.Name,item.Span)),false);
            }
            var key=Key(syntax);
            this.declarations.TryAdd(key,syntax);
            var name=syntax.Name.Parts.Last();
            this.references.Add(new(key,name.Name,Span(name.Span),Signature(syntax),true));
            foreach(var parameter in syntax.Parameters){
                this.references.Add(new(key+":"+parameter.Name.Name,parameter.Name.Name,Span(parameter.Name.Span),parameter.Type.Text+" "+parameter.Name.Name,true));
            }
        }
        foreach(var declaration in this.bound.Declarations){
            this.VisitPlan(declaration.QualifiedName,declaration.Plan);
        }
    }
    private void IndexSchema(IEnumerable<(string Name,Model.RelationalSpan Span)> parts,bool declaration){
        var id="schema:";
        foreach(var (name,span) in parts){
            id+=(id=="schema:"?"":".")+name;
            if(!this.references.Any(item=>item.Span==Span(span))){
                this.references.Add(new(id,name,Span(span),"schema "+id[7..],declaration));
            }
        }
    }
    private void Add(string id,string name,Model.RelationalSpan span,string detail){
        var range=Span(span);
        if(this.text.ToString(range).StartsWith('@')){range=new(range.Start+1,range.Length-1);}
        if(range.Length>name.Length&&this.text.ToString(range).EndsWith("."+name,StringComparison.Ordinal)){range=new(range.End-name.Length,name.Length);}
        if(this.text.ToString(range).Trim('\u0060')==name&&!this.references.Any(item=>item.Span==range)){
            this.references.Add(new(id,name,range,detail));
        }
    }
    private void Call(string owner,string id,string name,Model.RelationalSpan span,IEnumerable<Model.RelationalBoundExpression> arguments){
        var parts=this.tokens.Where(item=>item.Span.Start>=span.Start&&item.Span.End<=span.End&&item.Span.Length>0)
            .SkipWhile(item=>item.Kind!=Model.RelationalTokenKind.Identifier)
            .TakeWhile(item=>item.Kind is Model.RelationalTokenKind.Identifier or Model.RelationalTokenKind.Dot)
            .Where(item=>item.Kind==Model.RelationalTokenKind.Identifier).ToArray();
        var token=parts.LastOrDefault(item=>item.Text==name);
        if(token is null){return;}
        if(parts.Length>1&&string.Join(".",parts.Select(item=>item.Text))==id){
            this.IndexSchema(parts.SkipLast(1).Select(item=>(item.Text,item.Span)),false);
        }
        this.Add(id,name,token.Span,this.declarations.TryGetValue(id,out var syntax)?Signature(syntax):id);
        if(!this.inputs.TryGetValue((owner,name),out var boundNames)){this.inputs[(owner,name)]=boundNames=[];}
        boundNames.Add(id);
        this.calls.Add((id,Span(span),arguments.ToArray()));
        foreach(var argument in arguments){this.VisitExpression(owner,argument,null);}
    }
    private void VisitPlan(string owner,Model.RelationalPlan plan){
        switch(plan){
        case Model.RelationalScanPlan scan:
            this.Call(owner,scan.Relation.QualifiedName,scan.Relation.Name,scan.Span,[]);
            break;
        case Model.RelationalCallPlan call:
            this.Call(owner,Model.RelationalCatalog.Qualify(call.Schema,call.Name),call.Name,call.Span,call.Arguments);
            break;
        case Model.RelationalRecursiveReferencePlan recursive:
            this.Call(owner,owner,owner.Split('.').Last(),recursive.Span,[]);
            break;
        case Model.RelationalFilterPlan filter:
            this.VisitPlan(owner,filter.Input);
            this.VisitExpression(owner,filter.Condition,filter.Input.Heading);
            break;
        case Model.RelationalProjectPlan project:
            this.VisitPlan(owner,project.Input);
            foreach(var column in project.Columns){this.VisitExpression(owner,column.Expression,project.Input.Heading);}
            break;
        case Model.RelationalRenamePlan rename:this.VisitPlan(owner,rename.Input);break;
        case Model.RelationalJoinPlan join:
            this.VisitPlan(owner,join.Left);
            this.VisitPlan(owner,join.Right);
            if(join.Condition is{} condition){this.VisitExpression(owner,condition,null);}
            break;
        case Model.RelationalSetPlan set:
            this.VisitPlan(owner,set.Left);
            this.VisitPlan(owner,set.Right);
            break;
        case Model.RelationalDividePlan divide:
            this.VisitPlan(owner,divide.Left);
            this.VisitPlan(owner,divide.Right);
            break;
        case Model.RelationalGroupPlan group:
            this.VisitPlan(owner,group.Input);
            foreach(var aggregate in group.Aggregates){
                if(aggregate.Argument is{} argument){this.VisitExpression(owner,argument,group.Input.Heading);}
            }
            break;
        case Model.RelationalRecursivePlan recursive:
            this.VisitPlan(owner,recursive.Base);
            this.VisitPlan(owner,recursive.Step);
            break;
        case Model.RelationalScalarPlan scalar:this.VisitExpression(owner,scalar.Expression,null);break;
        }
    }
    private void VisitExpression(string owner,Model.RelationalBoundExpression expression,Model.RelationalHeading? heading){
        this.expressions.Add((owner,expression));
        switch(expression){
        case Model.RelationalBoundParameter parameter:
            this.Add(owner+":"+parameter.Name,parameter.Name,parameter.Span,parameter.Type.Name+" "+parameter.Name);
            break;
        case Model.RelationalBoundColumn column:{
            var inputs=heading?.Inputs.Where(pair=>pair.Value.Contains(column.Name)).Select(pair=>pair.Key).ToArray()??[];
            var qualifier=inputs.Length==1?inputs[0]:owner;
            var raw=this.text.ToString(Span(column.Span));
            if(raw.EndsWith("."+column.Name,StringComparison.Ordinal)){qualifier=raw[..^(column.Name.Length+1)];}
            var input=qualifier;
            if(this.inputs.TryGetValue((owner,qualifier),out var names)&&names.Count==1){
                input=names.Single();
                if(raw==qualifier+"."+column.Name){
                    var prefix=column.Span with{End=column.Span.Start+qualifier.Length};
                    this.Add(input,qualifier,prefix,input);
                }
            }
            var id=input+"."+column.Name;
            this.Add(id,column.Name,column.Span,column.Type.Name+" "+id);
            break;
        }
        case Model.RelationalBoundUnary unary:this.VisitExpression(owner,unary.Operand,heading);break;
        case Model.RelationalBoundBinary binary:
            this.VisitExpression(owner,binary.Left,heading);
            this.VisitExpression(owner,binary.Right,heading);
            break;
        case Model.RelationalBoundScalarCall call:
            this.Call(owner,Model.RelationalCatalog.Qualify(call.Schema,call.Name),call.Name,call.Span,call.Arguments);
            break;
        }
    }
}
