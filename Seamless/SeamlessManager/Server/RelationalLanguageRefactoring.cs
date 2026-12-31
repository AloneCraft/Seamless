extern alias DatabaseModel;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Model=DatabaseModel::Shared.Database.Generation;
using Kind=DatabaseModel::Shared.Database.Generation.RelationalTokenKind;
namespace Seamless.Management.Server;
internal sealed partial class RelationalLanguageModel{
    internal static RelationalLanguageModel? ForTree(Definition definition){
        var files=definition.Source.Files;
        var relational=files.Where(file=>SourceEditor.IsRelationalPath(file.Path)).ToArray();
        if(relational.Length==0){return null;}
        if(relational.Length>1){throw new ManagementException("Validation","同じ DB の .rel は1ファイルにまとめてください。");}
        var file=relational[0];
        var root=Path.GetFullPath(".");
        try{
            var model=new RelationalLanguageModel(new Uri(Path.Combine(root,file.Path)),root,file.Text,0,[..files.Where(SourceEditor.IsCSharp)]);
            var problem=model.parsed.Diagnostics.Concat(model.bound.Diagnostics).FirstOrDefault();
            if(problem is not null){throw new ManagementException("Validation",problem.Message);}
            return model;
        }catch(ArgumentException e){throw new ManagementException("Validation",e.Message);}
    }
    internal Definition? RenameFromTree(Definition definition,string id,string name,bool query){
        if(query&&!this.declarations.ContainsKey(id)){return null;}
        var token=Model.RelationalLexer.Lex(name,[])[0];
        if(token.Kind!=Kind.Identifier||token.Text!=name){throw new ManagementException("Validation","関係代数で使える名前を指定してください。");}
        var target=id[..(id.LastIndexOf('.')+1)]+name;
        if(target!=id&&(this.declarations.ContainsKey(target)||this.databaseNames.Contains(target))){
            throw new ManagementException("Conflict","同名の宣言があります。");
        }
        var changes=this.references.Where(item=>item.Id==id).Select(item=>new TextChange(item.Span,name)).OrderBy(item=>item.Span.Start).ToArray();
        var code=query?this.CSharpReferences(this.references.First(item=>item.Id==id&&item.Declaration)).ToLookup(item=>new Uri(item.Uri).LocalPath):null;
        var files=definition.Source.Files.Select(file=>{
            if(SourceEditor.IsRelationalPath(file.Path)){return file with{Text=this.text.WithChanges(changes).ToString()};}
            if(code is null){return file;}
            var spans=code[Path.Combine(this.root,file.Path)].Select(item=>item.Span).Distinct().OrderBy(span=>span.Start);
            return file with{Text=SourceText.From(file.Text).WithChanges(spans.Select(span=>new TextChange(span,name))).ToString()};
        }).ToArray();
        var result=definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
        _=ForTree(result);
        return result;
    }
    private bool CanRename(Reference reference)=>this.parsed.Diagnostics.IsEmpty&&this.bound.Diagnostics.IsEmpty&&
        (this.references.Any(item=>item.Id==reference.Id&&item.Declaration)||this.external.ContainsKey(reference.Id));
    private object Rename(Reference reference,string name,bool checkEdits){
        if(this.parsed.Diagnostics.FirstOrDefault(item=>item.Id=="REL0002") is{} duplicate){throw new ArgumentException(duplicate.Message);}
        if(!this.CanRename(reference)){throw new ArgumentException("変更する宣言を一意に解決できません。");}
        var tokens=Model.RelationalLexer.Lex(name,[]);
        if(tokens[0].Kind!=Kind.Identifier||tokens[0].Text!=name||tokens[0].Span.Length!=name.Length){
            throw new ArgumentException("REL の識別子を指定してください。");
        }
        if(this.declarations.ContainsKey(reference.Id)||this.relationRowTypes.ContainsKey(reference.Id)){
            var target=reference.Id[..(reference.Id.LastIndexOf('.')+1)]+name;
            if(target!=reference.Id&&this.databaseNames.Contains(target)){throw new ArgumentException("変更後の名前が C# の定義と競合しています。");}
        }
        var changes=this.references.Where(item=>item.Id==reference.Id).Select(item=>new TextChange(item.Span,name)).OrderBy(change=>change.Span.Start).ToArray();
        var result=this.text.WithChanges(changes);
        var documents=new List<CodeEdits>();
        var files=this.definition.Source.Files.Where(SourceEditor.IsCSharp).ToDictionary(file=>file.Path);
        var code=this.CSharpReferences(reference);
        if(this.external.TryGetValue(reference.Id,out var source)){code=code.Append(new(source.Uri.AbsoluteUri,source.Text,source.Span,null));}
        void AddCodeChanges(IEnumerable<CodeReference> references){
            foreach(var group in references.DistinctBy(item=>(item.Uri,item.Span)).GroupBy(item=>item.Uri)){
                if(!SyntaxFacts.IsValidIdentifier(name)){throw new ArgumentException("C# の識別子として使える名称を指定してください。");}
                var path=new Uri(group.Key).LocalPath;
                var original=group.First().Text;
                if(File.ReadAllText(path)!=original.ToString()){throw new ArgumentException("解析中に編集されたファイルがあります。"+path);}
                var relative=Path.GetRelativePath(this.root,path).Replace('\\','/');
                if(files.ContainsKey(relative)){
                    var editsToApply=group.OrderBy(item=>item.Span.Start).Select(item=>new TextChange(item.Span,name));
                    files[relative]=new(relative,original.WithChanges(editsToApply).ToString());
                }
                var edits=group.Select(item=>new{range=Range(item.Text,item.Span),newText=name}).ToArray();
                documents.Add(new(group.Key,original,edits));
            }
        }
        AddCodeChanges(code);
        var next=new RelationalLanguageModel(this.uri,this.root,result.ToString(),this.version,files.Values.ToArray());
        if(!next.parsed.Diagnostics.IsEmpty||!next.bound.Diagnostics.IsEmpty){throw new ArgumentException("変更後の名前が競合しています。");}
        // 同名の列が暗黙に引数へ再束縛される場合、診断がなくても変更しない。
        var before=this.expressions.Select(pair=>pair.Expression.GetType());
        if(!before.SequenceEqual(next.expressions.Select(pair=>pair.Expression.GetType()))){
            throw new ArgumentException("変更により列または引数の参照先が変わります。");
        }
        AddCodeChanges(this.ClientReferences(reference,rename:(next,name)));
        return this.WorkspaceEdit(changes,documents,checkEdits);
    }
    private sealed record CodeReference(string Uri,SourceText Text,TextSpan Span,InvocationExpressionSyntax? Invocation,string[]? ClientParameters=null);
    private CodeReference[] SignatureReferences(Reference declaration){
        var code=this.CSharpReferences(declaration).Concat(this.ClientReferences(declaration,includeTypes:false)).ToArray();
        if(code.Any(item=>item.Invocation is null)){
            throw new ArgumentException("直接の呼び出し以外の参照があります。メソッドグループやデリゲートを確認してから引数を変更してください。");
        }
        return code;
    }
    // C# の同名のメソッドは、生成された宣言の #line がこの REL の行を指すときだけ参照にする。
    private IEnumerable<CodeReference> CSharpReferences(Reference reference){
        if(reference.Id.StartsWith("schema:",StringComparison.Ordinal)){
            foreach(var item in this.SchemaReferences(reference)){yield return item;}
            yield break;
        }
        var key=reference.Id.Split(':')[0];
        var relation=this.external.TryGetValue(key,out var external);
        if(!this.declarations.TryGetValue(key,out var declaration)&&!relation){yield break;}
        var files=this.definition.Source.Files.Where(SourceEditor.IsCSharp)
            .Where(file=>file.Text.Contains(reference.Name,StringComparison.Ordinal)).Select(file=>file.Path).ToHashSet();
        if(files.Count==0){yield break;}
        var compilation=new RuntimeCompiler().CompileSchemaForCodeAssistance(this.definition.Source);
        foreach(var tree in compilation.SyntaxTrees.Where(tree=>files.Contains(tree.FilePath))){
            var model=compilation.GetSemanticModel(tree);
            foreach(var item in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>()){
                if(item.Identifier.ValueText!=reference.Name||model.GetSymbolInfo(item).Symbol is not{} symbol){continue;}
                if(relation){
                    var source=Path.GetRelativePath(this.root,external.Uri.LocalPath).Replace('\\','/');
                    bool IsDeclaration(ISymbol value)=>value.Locations.Any(location=>location.SourceTree?.FilePath==source&&location.SourceSpan==external.Span);
                    if(IsDeclaration(symbol)||symbol is IPropertySymbol{Type:INamedTypeSymbol type}&&
                        symbol.Locations.All(location=>location.SourceTree is not null&&!files.Contains(location.SourceTree.FilePath))&&
                        type.TypeArguments.Any(IsDeclaration)){
                        yield return new(new Uri(Path.Combine(this.root,tree.FilePath)).AbsoluteUri,tree.GetText(),item.Identifier.Span,null);
                    }
                    continue;
                }
                if(reference.Id!=key){
                    if(symbol is not IParameterSymbol){continue;}
                    symbol=symbol.ContainingSymbol;
                }
                if(symbol is not (IPropertySymbol or IMethodSymbol)){continue;}
                if(!symbol.Locations.Where(location=>location.IsInSource).Select(location=>location.GetMappedLineSpan())
                    .Any(line=>line.Path==this.path&&line.StartLinePosition.Line==declaration!.Name.Span.Line-1)){continue;}
                var expression=item.Parent is MemberAccessExpressionSyntax member?member:(ExpressionSyntax)item;
                yield return new(new Uri(Path.Combine(this.root,tree.FilePath)).AbsoluteUri,tree.GetText(),item.Identifier.Span,
                    expression.Parent as InvocationExpressionSyntax);
            }
        }
    }
    private IEnumerable<CodeReference> SchemaReferences(Reference reference){
        var schema=reference.Id[7..];
        var root=this.definition.EntryType[..Math.Max(0,this.definition.EntryType.LastIndexOf('.'))];
        var namespaces=new[]{"Tables","Relations","Views","Functions"}.Select(scope=>root+"."+scope+"."+schema).ToHashSet();
        var files=this.definition.Source.Files.Where(SourceEditor.IsCSharp).Select(file=>file.Path).ToHashSet();
        var compilation=new RuntimeCompiler().CompileSchemaForCodeAssistance(this.definition.Source);
        foreach(var tree in compilation.SyntaxTrees.Where(tree=>files.Contains(tree.FilePath))){
            var model=compilation.GetSemanticModel(tree);
            foreach(var item in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>().Where(item=>item.Identifier.ValueText==reference.Name)){
                var symbol=model.GetSymbolInfo(item).Symbol;
                if(symbol is INamespaceSymbol ns&&namespaces.Contains(ns.ToDisplayString())||
                    symbol is IPropertySymbol property&&property.ContainingType.ToDisplayString().StartsWith(this.definition.EntryType+".",StringComparison.Ordinal)&&
                    property.Locations.All(location=>location.SourceTree is not null&&!files.Contains(location.SourceTree.FilePath))){
                    yield return new(new Uri(Path.Combine(this.root,tree.FilePath)).AbsoluteUri,tree.GetText(),item.Identifier.Span,null);
                }
            }
        }
    }
    private sealed record CodeEdits(string Uri,SourceText Original,object Edits);
    private object WorkspaceEdit(IEnumerable<TextChange> changes,List<CodeEdits> code,bool checkEdits){
        object Document(string uri,int? version,SourceText original,object edits){
            var textDocument=new{uri,version};
            if(!checkEdits||code.Count==0){return new{textDocument,edits};}
            // 位置を計算した本文を照合する。ディスク上の再読込では未保存の REL や解析後の変更を区別できない。
            var bytes=System.Text.Encoding.UTF8.GetBytes(original.ToString());
            return new{textDocument,edits,_seamlessOriginalSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))};
        }
        var rel=changes.Select(change=>new{range=this.Range(change.Span),newText=change.NewText}).ToArray();
        var documents=new List<object>{Document(this.uri.AbsoluteUri,this.version,this.text,rel)};
        foreach(var file in code){documents.Add(Document(file.Uri,null,file.Original,file.Edits));}
        return new{documentChanges=documents};
    }
    private object[] Actions(JsonElement range,bool checkEdits){
        if(!this.parsed.Diagnostics.IsEmpty||!this.bound.Diagnostics.IsEmpty){return [];}
        var selection=TextSpan.FromBounds(this.Offset(range.GetProperty("start")),this.Offset(range.GetProperty("end")));
        var actions=new List<object>();
        void Offer(string title,string kind,params TextChange[] changes)=>OfferChecked(title,kind,null,changes);
        void OfferChecked(string title,string kind,Func<Model.RelationalBindResult,bool>? verify,params TextChange[] changes){
            var candidate=Model.RelationalParser.Parse(this.text.WithChanges(changes).ToString());
            if(!candidate.Diagnostics.IsEmpty){return;}
            var bound=this.Bind(candidate.File);
            if(bound.Diagnostics.IsEmpty&&(verify is null||verify(bound))){
                actions.Add(new{title,kind,edit=this.WorkspaceEdit(changes,[],false)});
            }
        }
        var name="抽出";
        while(this.declarations.ContainsKey(name)||this.databaseNames.Contains(name)){name+="_";}
        var newline=this.text.ToString().Contains("\r\n",StringComparison.Ordinal)?"\r\n":"\n";
        foreach(var (owner,expression) in this.expressions.Where(pair=>Span(pair.Expression.Span)==selection)){
            if(this.declarations[owner].IsRecursive||this.declarations[owner].Schema is not null){continue;}
            var body=this.text.ToString(selection);
            if(body.Contains('\n')){continue;}
            var references=this.expressions.Where(pair=>selection.Contains(Span(pair.Expression.Span))&&
                pair.Expression is Model.RelationalBoundColumn or Model.RelationalBoundParameter).Select(pair=>pair.Expression).ToArray();
            var captures=references.Select(item=>this.text.ToString(Span(item.Span))).Distinct().ToArray();
            var names=captures.Select(item=>item.Split('.').Last().TrimStart('@')).ToArray();
            if(names.Length!=names.Distinct().Count()){continue;}
            var parameters=captures.Select((item,index)=>references.First(arg=>this.text.ToString(Span(arg.Span))==item).Type.Name+" "+names[index]);
            var code=SourceText.From(body).WithChanges(references.Select(item=>new TextChange(new TextSpan(item.Span.Start-selection.Start,item.Span.Length),
                names[Array.IndexOf(captures,this.text.ToString(Span(item.Span)))])));
            Offer("式を関数へ抽出","refactor.extract",new(selection,name+"("+string.Join(", ",captures)+")"),
                new(new(this.text.Length,0),newline+newline+expression.Type.Name+" "+name+"("+string.Join(", ",parameters)+") = "+code+newline));
            break;
        }
        foreach(var syntax in this.declarations.Values){
            if(syntax.IsRecursive||syntax.Schema is not null||!syntax.Parameters.IsEmpty||syntax.Body.Source is Model.RelationalScalarBody){continue;}
            var body=Span(syntax.Body.Span)==selection?this.text.ToString(selection):this.ViewLine(syntax.Body,selection);
            if(body is null){continue;}
            var line=this.text.Lines.GetLineFromPosition(syntax.Span.Start);
            var indent=this.text.ToString(TextSpan.FromBounds(line.Start,syntax.Span.Start));
            OfferChecked("処理をビューへ抽出","refactor.extract",candidate=>this.SameView(this.bound,candidate,Key(syntax),name,selection.Start),
                new(selection,name),new(new(this.text.Length,0),newline+newline+indent+name+" = "+body+newline));
        }
        foreach(var call in this.calls.Where(call=>call.Span.Contains(selection))){
            if(!this.declarations.TryGetValue(call.Id,out var syntax)||syntax.IsRecursive||syntax.Schema is not null){continue;}
            var scalar=syntax.Body.Source as Model.RelationalScalarBody;
            var bodySpan=Span(scalar?.Expression.Span??syntax.Body.Span);
            var body=this.text.ToString(bodySpan).TrimEnd();
            if(body.Contains('\n')&&!syntax.HasParameterList&&this.ViewLine(syntax.Body,bodySpan) is{} line){body=line;}
            // 例外を起こし得る式の重複評価、引数の捕捉、別スキーマの参照への変化を避ける。
            if(body.Contains('\n')||call.Arguments.Any(item=>item is not Model.RelationalBoundLiteral)){continue;}
            var enclosing=this.parsed.File.Declarations.FirstOrDefault(item=>Span(item.Span).Contains(call.Span));
            if(enclosing is not{Schema:null,Parameters.IsEmpty:true,IsRecursive:false}){continue;}
            var replacements=new List<TextChange>();
            for(var index=0;index<syntax.Parameters.Length;index++){
                var id=call.Id+":"+syntax.Parameters[index].Name.Name;
                var value=this.text.ToString(Span(call.Arguments[index].Span));
                foreach(var item in this.references.Where(item=>item.Id==id&&!item.Declaration)){
                    var start=item.Span.Start;
                    if(start>0&&this.text[start-1]=='@'){start--;}
                    replacements.Add(new(TextSpan.FromBounds(start-bodySpan.Start,item.Span.End-bodySpan.Start),value));
                }
            }
            var inline=SourceText.From(body).WithChanges(replacements.OrderBy(change=>change.Span.Start)).ToString();
            var edit=new TextChange(call.Span,"("+inline+")");
            if(syntax.HasParameterList){Offer("関数をインライン化","refactor.inline",edit);}
            else{OfferChecked("ビューをインライン化","refactor.inline",candidate=>this.SameView(candidate,this.bound,Key(enclosing),call.Id,call.Span.Start),edit);}
        }
        this.SignatureActions(selection,actions,checkEdits);
        this.ParameterActions(selection,actions,checkEdits);
        return actions.ToArray();
    }
    private void SignatureActions(TextSpan selection,List<object> actions,bool checkEdits){
        var syntax=this.parsed.File.Declarations.FirstOrDefault(item=>item.Parameters.Any(parameter=>Span(parameter.Span).Contains(selection)));
        if(syntax is null||syntax.IsRecursive){return;}
        var index=syntax.Parameters.IndexOf(syntax.Parameters.First(parameter=>Span(parameter.Span).Contains(selection)));
        var key=Key(syntax);
        var calls=this.calls.Where(call=>call.Id==key).ToArray();
        var declaration=this.references.Single(item=>item.Id==key&&item.Declaration);
        var code=this.SignatureReferences(declaration);
        if(code.Any(item=>item.Invocation!.ArgumentList.Arguments.Count<syntax.Parameters.Length)){return;}
        if(index>0){Swap(index-1,index);}
        if(index+1<syntax.Parameters.Length){Swap(index,index+1);}
        void Swap(int left,int right){
            var changes=new List<TextChange>();
            void Exchange(TextSpan first,TextSpan second){
                changes.Add(new(first,this.text.ToString(second)));
                changes.Add(new(second,this.text.ToString(first)));
            }
            Exchange(Span(syntax.Parameters[left].Span),Span(syntax.Parameters[right].Span));
            foreach(var call in calls){
                if(!Simple(call.Arguments[left])||!Simple(call.Arguments[right])){return;}
                Exchange(Span(call.Arguments[left].Span),Span(call.Arguments[right].Span));
            }
            changes.Sort((first,second)=>first.Span.Start.CompareTo(second.Span.Start));
            var candidate=Model.RelationalParser.Parse(this.text.WithChanges(changes).ToString());
            if(!candidate.Diagnostics.IsEmpty||!this.Bind(candidate.File).Diagnostics.IsEmpty){return;}
            var documents=new List<CodeEdits>();
            foreach(var group in code.GroupBy(item=>item.Uri)){
                var edits=new List<object>();
                foreach(var item in group){
                    var arguments=item.Invocation!.ArgumentList.Arguments;
                    // C# の呼び出し側は式を入れ替えず、元の評価順を保った名前付き引数にする。
                    var nameOrder=item.ClientParameters??syntax.Parameters.Select(parameter=>parameter.Name.Name).ToArray();
                    if(arguments.Count>nameOrder.Length){return;}
                    for(var i=0;i<arguments.Count;i++){
                        if(arguments[i].NameColon is not null){continue;}
                        var position=new TextSpan(arguments[i].SpanStart,0);
                        var name=nameOrder[i];
                        edits.Add(new{range=Range(item.Text,position),newText=(SyntaxFacts.GetKeywordKind(name)==SyntaxKind.None?"":"@")+name+": "});
                    }
                }
                if(edits.Count>0){documents.Add(new(group.Key,group.First().Text,edits));}
            }
            actions.Add(new{title=$"引数「{syntax.Parameters[left].Name.Name}」と「{syntax.Parameters[right].Name.Name}」の順序を変更",kind="refactor.rewrite",
                edit=this.WorkspaceEdit(changes,documents,checkEdits)});
        }
        static bool Simple(Model.RelationalBoundExpression value)=>value is Model.RelationalBoundLiteral or Model.RelationalBoundParameter or Model.RelationalBoundColumn;
    }
}
