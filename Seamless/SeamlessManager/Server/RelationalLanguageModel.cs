extern alias DatabaseModel;
using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Model=DatabaseModel::Shared.Database.Generation;
using Kind=DatabaseModel::Shared.Database.Generation.RelationalTokenKind;
namespace Seamless.Management.Server;
internal sealed partial class RelationalLanguageModel{
    private readonly Uri uri;
    private readonly SourceText text;
    private readonly int version;
    private readonly string path;
    private readonly string root;
    private readonly Definition definition;
    private readonly Model.RelationalParseResult parsed;
    private readonly Model.RelationalBindResult bound;
    private readonly Model.RelationalCatalog catalog;
    private readonly HashSet<string> databaseNames=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> relationRowTypes=new(StringComparer.Ordinal);
    private readonly ImmutableArray<Model.RelationalToken> tokens;
    private readonly Dictionary<string,(Uri Uri,SourceText Text,TextSpan Span)> external=new(StringComparer.Ordinal);
    private sealed record Reference(string Id,string Name,TextSpan Span,string Detail,bool Declaration=false);
    private readonly List<Reference> references=[];
    private readonly Dictionary<string,Model.RelationalDeclaration> declarations=new(StringComparer.Ordinal);
    internal static RelationalLanguageModel Load(Uri uri,string content,int version,IEnumerable<(string Path,string Text)> openDocuments){
        var folder=Path.GetDirectoryName(uri.LocalPath)!;
        var root=folder;
        var project=false;
        for(var ancestor=new DirectoryInfo(folder);ancestor is not null;ancestor=ancestor.Parent){
            if(ancestor.Parent is null){break;}
            if(ancestor.Name.Equals("Database",StringComparison.OrdinalIgnoreCase)&&ancestor.Parent?.Name.Equals("Server",StringComparison.OrdinalIgnoreCase)==true){
                root=ancestor.FullName;
                project=true;
                break;
            }
            if(ancestor.EnumerateFiles("*.csproj").Any()){root=ancestor.FullName;project=true;break;}
        }
        var related=new Dictionary<string,string>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        var sources=ReadSources(root,project,related);
        foreach(var (path,text) in openDocuments){
            var relative=Path.GetRelativePath(root,path);
            if(Path.IsPathRooted(relative)){continue;}
            var parts=relative.Split(Path.DirectorySeparatorChar);
            if(parts.Length>1&&(!project||parts.SkipLast(1).Any(name=>!IsSourceDirectory(name)))){continue;}
            related[path]=text;
        }
        related.Remove(uri.LocalPath);
        return new(uri,root,content,version,sources,related);
    }
    private static bool IsSourceDirectory(string name)=>!name.StartsWith('.')&&!name.Equals("bin",StringComparison.OrdinalIgnoreCase)&&
        !name.Equals("obj",StringComparison.OrdinalIgnoreCase)&&name!="node_modules";
    private static SourceFile[] ReadSources(string root,bool project,Dictionary<string,string>? related=null){
        var files=new List<SourceFile>();
        long bytes=0;
        // 評価中に MSBuild ターゲットや利用者の生成器を実行しない。リンクを経由して外のファイルを読まない。
        void Visit(DirectoryInfo directory,int depth){
            if(depth>32){throw new ArgumentException("DB のソース階層が深すぎます。");}
            foreach(var entry in directory.EnumerateFileSystemInfos()){
                if((entry.Attributes&FileAttributes.ReparsePoint)!=0){continue;}
                if(entry is DirectoryInfo child){
                    if(project&&IsSourceDirectory(entry.Name)){Visit(child,depth+1);}
                }else if(entry is FileInfo file&&(SourceEditor.IsCSharpPath(file.Name)||related is not null&&SourceEditor.IsRelationalPath(file.Name))){
                    bytes+=file.Length;
                    if(files.Count+(related?.Count??0)>=256||bytes>4*1024*1024){throw new ArgumentException("DB のソース容量・件数の上限を超えています。");}
                    var text=File.ReadAllText(file.FullName);
                    if(related is not null&&SourceEditor.IsRelationalPath(file.Name)){related.Add(file.FullName,text);continue;}
                    if(!IsGeneratedSource(file.Name,text)){
                        files.Add(new(Path.GetRelativePath(root,file.FullName).Replace('\\','/'),text));
                    }
                }
            }
        }
        Visit(new(root),0);
        return files.ToArray();
    }
    private static bool IsGeneratedSource(string file,string text){
        // Roslyn の生成ファイル名と、最初のトークンより前にある生成ヘッダーだけを判定する。
        var name=Path.GetFileNameWithoutExtension(file);
        if(name.StartsWith("TemporaryGeneratedFile_",StringComparison.OrdinalIgnoreCase)||
            name.EndsWith(".g",StringComparison.OrdinalIgnoreCase)||name.EndsWith(".g.i",StringComparison.OrdinalIgnoreCase)||
            name.EndsWith(".designer",StringComparison.OrdinalIgnoreCase)||name.EndsWith(".generated",StringComparison.OrdinalIgnoreCase)){return true;}
        foreach(var trivia in SyntaxFactory.ParseLeadingTrivia(text)){
            if(!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)&&!trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)){continue;}
            var comment=trivia.ToString();
            if(comment.Contains("<auto-generated",StringComparison.OrdinalIgnoreCase)||comment.Contains("<autogenerated",StringComparison.OrdinalIgnoreCase)){return true;}
        }
        return false;
    }
    private RelationalLanguageModel(Uri uri,string root,string content,int version,SourceFile[] files,Dictionary<string,string>? related=null){
        this.uri=uri;
        this.root=root;
        this.path=Path.GetRelativePath(root,uri.LocalPath).Replace('\\','/');
        this.version=version;
        this.text=SourceText.From(content);
        this.tokens=Model.RelationalLexer.Lex(content,[]);
        this.parsed=Model.RelationalParser.Parse(content);
        var source=new SourceSnapshot("project",files,[]);
        var candidates=new HashSet<string>(StringComparer.Ordinal);
        foreach(var file in files){
            foreach(var type in CSharpSyntaxTree.ParseText(file.Text).GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()){
                if(type.BaseList is null||!type.BaseList.Types.Any(item=>item.Type.DescendantTokens().Last().ValueText=="DatabaseContainer")){continue;}
                var name=string.Join(".",type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(item=>item.Name.ToString()).Append(type.Identifier.ValueText));
                if(this.parsed.File.Database is not{} database||database.Text==name||database.Text==type.Identifier.ValueText){candidates.Add(name);}
            }
        }
        if(candidates.Count>1){throw new ArgumentException("C# に DB のクラスが複数あります。このファイルで使う DB の名前を database で指定してください。");}
        if(candidates.Count==0){
            var problem=SourceChanges.ReadProblems(source).FirstOrDefault();
            throw new ArgumentException(problem is null?"C# に、このファイルで使う DB のクラス（DatabaseContainer を継承したクラス）が見つかりません。":
                $"C# に誤りがあるため、DB の定義を読めません。{problem.File}({problem.Line},{problem.Column}): {problem.Message}");
        }
        var entry=candidates.Single();
        // 製品生成器の AssignRelationalFiles と同じく、同じ DB に複数の .rel がある場合は部分的な変更を出さない。
        if(related is not null){
            foreach(var (file,text) in related){
                var name=Model.RelationalParser.Parse(text).File.Database;
                if(name is not null&&name.Text!=(name.Parts.Length==1?entry.Split('.').Last():entry)){continue;}
                var diagnostic=new Model.RelationalDiagnostic("REL0002","同じ DB の .rel は1ファイルにまとめてください。"+Path.GetRelativePath(root,file),
                    this.parsed.File.Database?.Span??new Model.RelationalSpan(0,0,1,1),this.path);
                this.parsed=this.parsed with{Diagnostics=this.parsed.Diagnostics.Add(diagnostic)};
                break;
            }
        }
        var db=new Definition("editor",entry.Split('.').Last(),DefinitionKind.Database,entry,"",source);
        this.definition=db with{Source=source with{Files=[..files,new(this.path,content)]}};
        var compilation=DatabaseDesigner.Compilation(db);
        var objects=ImmutableArray.CreateBuilder<Model.RelationalCatalogObject>();
        foreach(var item in DatabaseDesigner.ReadDatabaseStructure(db,compilation).Objects){
            // C# の表・ビュー・関数は REL から読めないものも同じスキーマの名前を占める。
            this.databaseNames.Add(item.Id);
            if(item is not{UsesRelation:true,Kind:"Table"}){continue;}
            if(compilation.GetTypeByMetadataName(item.RecordType.Replace("global::","",StringComparison.Ordinal)) is not{} row){continue;}
            objects.Add(new(item.Schema.Length==0?null:item.Schema,item.Name,Model.RelationalCatalogKind.Relation,Model.DatabaseContainerGeneration.RelationalHeadingOf(row)));
            this.relationRowTypes[objects[^1].QualifiedName]=row.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            this.Map(item.Id,row);
            foreach(var member in row.GetMembers().OfType<IPropertySymbol>()){this.Map(item.Id+"."+member.Name,member);}
        }
        this.catalog=new(objects.ToImmutable(),name=>Model.DatabaseContainerGeneration.ResolveRelationalType(compilation,name));
        this.bound=this.Bind(this.parsed.File);
        this.Index();
    }
    private Model.RelationalBindResult Bind(Model.RelationalFile file)=>Model.RelationalBinder.Bind(this.catalog,[new(this.path,null,file)]);
    private void Map(string name,ISymbol symbol){
        if(symbol.Locations.FirstOrDefault(location=>location.IsInSource) is{SourceTree:{} tree} source){
            this.external[name]=(new Uri(Path.Combine(this.root,tree.FilePath)),tree.GetText(),source.SourceSpan);
        }
    }
    private static object Position(LinePosition position)=>new{line=position.Line,character=position.Character};
    private static object Range(SourceText text,TextSpan span){
        var lines=text.Lines.GetLinePositionSpan(span);
        return new{start=Position(lines.Start),end=Position(lines.End)};
    }
    private object Range(TextSpan span)=>Range(this.text,span);
    private static TextSpan Span(Model.RelationalSpan span)=>new(span.Start,span.Length);
    private int Offset(JsonElement position)=>this.text.Lines.GetPosition(new(position.GetProperty("line").GetInt32(),position.GetProperty("character").GetInt32()));
    internal object[] Diagnostics()=>this.parsed.Diagnostics.Concat(this.bound.Diagnostics)
        .Select(item=>(object)new{range=this.Range(Span(item.Span)),message=item.Message,code=item.Id,severity=1,source="Seamless"}).ToArray();
    internal object? Request(string method,JsonElement args,CancellationToken cancellationToken){
        bool CheckEdits()=>args.TryGetProperty("_seamlessCheckEdits",out var check)&&check.ValueKind==JsonValueKind.True;
        if(method=="textDocument/documentSymbol"){
            return this.parsed.File.Declarations.Select(item=>new{name=item.Name.Text,kind=item.HasParameterList?12:7,
                detail=Signature(item),range=this.Range(Span(item.Span)),selectionRange=this.Range(Span(item.Name.Span))}).ToArray();
        }
        if(method=="textDocument/formatting"){return this.Format();}
        if(method=="textDocument/codeAction"){
            // Visual Studio は range に行全体、context._vs_selectionRange に実際の選択範囲を渡す。
            var selected=args.TryGetProperty("context",out var context)&&context.TryGetProperty("_vs_selectionRange",out var span)
                &&span.ValueKind==JsonValueKind.Object?span:args.GetProperty("range");
            return this.Actions(selected,CheckEdits());
        }
        var position=this.Offset(args.GetProperty("position"));
        if(method=="textDocument/completion"){
            var result=NativeRuntime.CompleteRelational(this.definition,this.definition.Source,this.path,position,false,cancellationToken);
            return new{isIncomplete=result.Limited,items=result.Items.Select(item=>new{
                label=item.InsertText,detail=item.DisplayText,kind=item.Kind switch{"Column"=>5,"Keyword"=>14,"Function"=>3,_=>6},
                textEdit=new{newText=item.InsertText,range=this.Range(new(result.Start,result.Length))}
            }).ToArray()};
        }
        if(method=="textDocument/signatureHelp"){return this.SignatureHelp(position);}
        var reference=this.At(position);
        if(reference is null){return null;}
        switch(method){
        case "textDocument/hover":
            return new{contents=new{kind="plaintext",value=reference.Detail},range=this.Range(reference.Span)};
        case "textDocument/definition":
            if(this.external.TryGetValue(reference.Id,out var source)){return new{uri=source.Uri.AbsoluteUri,range=Range(source.Text,source.Span)};}
            return this.references.Where(item=>item.Id==reference.Id&&item.Declaration).Select(item=>new{uri=this.uri.AbsoluteUri,range=this.Range(item.Span)}).ToArray();
        case "textDocument/references":{
            var include=args.GetProperty("context").GetProperty("includeDeclaration").GetBoolean();
            var results=this.references.Where(item=>item.Id==reference.Id&&(include||!item.Declaration))
                .Select(item=>(object)new{uri=this.uri.AbsoluteUri,range=this.Range(item.Span)}).ToList();
            results.AddRange(this.CSharpReferences(reference).Select(item=>(object)new{uri=item.Uri,range=Range(item.Text,item.Span)}));
            results.AddRange(this.ClientReferences(reference).Select(item=>(object)new{uri=item.Uri,range=Range(item.Text,item.Span)}));
            if(include&&this.external.TryGetValue(reference.Id,out var original)){results.Add(new{uri=original.Uri.AbsoluteUri,range=Range(original.Text,original.Span)});}
            return results;
        }
        case "textDocument/prepareRename":
            return this.CanRename(reference)?new{range=this.Range(reference.Span),placeholder=reference.Name}:null;
        case "textDocument/rename":return this.Rename(reference,args.GetProperty("newName").GetString()!,CheckEdits());
        default:throw new ArgumentException("対応していないメソッドです。");
        }
    }
    private static string Signature(Model.RelationalDeclaration item)=>item.Name.Text+(item.HasParameterList?
        "("+string.Join(", ",item.Parameters.Select(parameter=>parameter.Type.Text+" "+parameter.Name.Name))+")":"");
    private object? SignatureHelp(int position){
        var nested=0;
        var argument=0;
        for(var index=this.tokens.Length-1;index>=1;index--){
            var token=this.tokens[index];
            if(token.Span.Start>=position){continue;}
            if(token.Kind==Kind.CloseParen){nested++;continue;}
            if(token.Kind==Kind.Comma&&nested==0){argument++;}
            if(token.Kind!=Kind.OpenParen||nested-->0){continue;}
            var name=this.tokens[index-1].Text;
            if(index>=3&&this.tokens[index-2].Kind==Kind.Dot){name=this.tokens[index-3].Text+"."+name;}
            if(!this.declarations.TryGetValue(name,out var declaration)||!declaration.HasParameterList){return null;}
            return new{signatures=new[]{new{label=Signature(declaration),parameters=declaration.Parameters.Select(item=>new{label=item.Type.Text+" "+item.Name.Name}).ToArray()}},
                activeSignature=0,activeParameter=argument};
        }
        return null;
    }
    private object[] Format(){
        if(!this.parsed.Diagnostics.IsEmpty){return [];}
        var result=new List<object>();
        var indent=0;
        var lastLine=-1;
        foreach(var token in this.tokens){
            if(token.Kind==Kind.Indent){indent++;continue;}
            if(token.Kind==Kind.Dedent){indent--;continue;}
            if(token.Kind is Kind.EndOfFile or Kind.NewLine||token.Span.Line==lastLine){continue;}
            lastLine=token.Span.Line;
            var line=this.text.Lines[lastLine-1];
            var prefix=TextSpan.FromBounds(line.Start,token.Span.Start);
            var newText=new string(' ',4*indent);
            var original=this.text.ToString(prefix);
            if(string.IsNullOrWhiteSpace(original)&&original!=newText){result.Add(new{range=this.Range(prefix),newText});}
        }
        return result.ToArray();
    }
}
