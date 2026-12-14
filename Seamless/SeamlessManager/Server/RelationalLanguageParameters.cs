extern alias DatabaseModel;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Model=DatabaseModel::Shared.Database.Generation;
using Kind=DatabaseModel::Shared.Database.Generation.RelationalTokenKind;
namespace Seamless.Management.Server;
internal sealed partial class RelationalLanguageModel{
    private void ParameterActions(TextSpan selection,List<object> actions){
        var syntax=this.parsed.File.Declarations.FirstOrDefault(item=>Span(item.Span).Contains(selection));
        if(syntax is not{HasParameterList:true,IsRecursive:false}){return;}
        var key=Key(syntax);
        var literal=this.expressions.Where(pair=>pair.Owner==key).Select(pair=>pair.Expression).OfType<Model.RelationalBoundLiteral>()
            .FirstOrDefault(value=>Span(value.Span).Contains(selection));
        var parameter=syntax.Parameters.FirstOrDefault(item=>Span(item.Span).Contains(selection));
        if(literal is null&&parameter is null){return;}
        var declaration=this.references.Single(item=>item.Id==key&&item.Declaration);
        var calls=this.calls.Where(call=>call.Id==key).ToArray();
        var code=this.CSharpReferences(declaration).Concat(this.ClientReferences(declaration)).ToArray();
        if(code.Any(item=>item.Invocation is null)){return;}
        var rel=new List<TextChange>();
        var edits=new Dictionary<string,List<object>>();
        void EditCode(CodeReference item,TextChange change){
            if(!edits.TryGetValue(item.Uri,out var list)){edits.Add(item.Uri,list=[]);}
            list.Add(new{range=Range(item.Text,change.Span),newText=change.NewText});
        }
        string title;
        if(literal is not null){
            var name="値";
            while(this.tokens.Any(token=>token.Text==name)){name+="_";}
            title="定数を引数「"+name+"」に変更して呼び出し元を更新";
            var relValue=this.text.ToString(Span(literal.Span));
            var csValue=literal.Value is string value?Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,true):relValue;
            var open=this.tokens.First(token=>token.Span.Start>=syntax.Name.Span.End&&token.Kind==Kind.OpenParen);
            var suffix=syntax.Parameters.IsEmpty?"":", ";
            rel.Add(new(new(open.Span.End,0),literal.Type.Name+" "+name+suffix));
            rel.Add(new(Span(literal.Span),name));
            foreach(var call in calls){
                var token=this.tokens.First(item=>item.Kind==Kind.OpenParen&&call.Span.Contains(Span(item.Span)));
                rel.Add(new(new(token.Span.End,0),relValue+suffix));
            }
            foreach(var item in code){
                var list=item.Invocation!.ArgumentList;
                EditCode(item,new(new(list.OpenParenToken.Span.End,0),csValue+(list.Arguments.Count==0?"":", ")));
            }
        }else{
            var index=syntax.Parameters.IndexOf(parameter!);
            var name=parameter!.Name.Name;
            if(this.references.Any(item=>item.Id==key+":"+name&&!item.Declaration)){return;}
            title="未使用の引数「"+name+"」を削除して呼び出し元を更新";
            var declarationRange=DeleteRange(syntax.Parameters.Select(item=>Span(item.Span)).ToArray(),index);
            if(!this.SafeSeparator(declarationRange,Span(parameter.Span))){return;}
            rel.Add(new(declarationRange,""));
            foreach(var call in calls){
                if(call.Arguments[index] is not (Model.RelationalBoundLiteral or Model.RelationalBoundParameter)){return;}
                var range=DeleteRange(call.Arguments.Select(item=>Span(item.Span)).ToArray(),index);
                if(!this.SafeSeparator(range,Span(call.Arguments[index].Span))){return;}
                rel.Add(new(range,""));
            }
            foreach(var item in code){
                var arguments=item.Invocation!.ArgumentList.Arguments;
                var named=arguments.FirstOrDefault(argument=>argument.NameColon?.Name.Identifier.ValueText==name);
                var slot=named is null?index:arguments.IndexOf(named);
                if(slot>=arguments.Count||named is null&&arguments[slot].NameColon is not null){return;}
                // 評価を伴う式、利用者の注釈を消さない。
                if(arguments[slot].Expression is not LiteralExpressionSyntax){return;}
                var range=DeleteRange(arguments.Select(argument=>argument.Span).ToArray(),slot);
                if(item.Text.ToString(range).Contains('/',StringComparison.Ordinal)){return;}
                EditCode(item,new(range,""));
            }
        }
        rel.Sort((left,right)=>left.Span.Start.CompareTo(right.Span.Start));
        var next=Model.RelationalParser.Parse(this.text.WithChanges(rel).ToString());
        if(!next.Diagnostics.IsEmpty||!this.Bind(next.File).Diagnostics.IsEmpty){return;}
        var documents=new List<object>{this.Document(rel)};
        foreach(var pair in edits){
            documents.Add(new{textDocument=new{uri=pair.Key,version=(int?)null},edits=pair.Value});
        }
        actions.Add(new{title,kind="refactor.rewrite",edit=new{documentChanges=documents}});
    }
    private static TextSpan DeleteRange(TextSpan[] spans,int index){
        if(spans.Length==1){return spans[0];}
        return index+1<spans.Length?TextSpan.FromBounds(spans[index].Start,spans[index+1].Start):
            TextSpan.FromBounds(spans[index-1].End,spans[index].End);
    }
    private bool SafeSeparator(TextSpan range,TextSpan item){
        if(range==item){return true;}
        var gap=range.Start==item.Start?TextSpan.FromBounds(item.End,range.End):TextSpan.FromBounds(range.Start,item.Start);
        return this.text.ToString(gap).Trim()==",";
    }
}
