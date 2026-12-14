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
    private readonly ImmutableArray<Model.RelationalToken> tokens;
    private readonly Dictionary<string,(Uri Uri,SourceText Text,TextSpan Span)> external=new(StringComparer.Ordinal);
    private sealed record Reference(string Id,string Name,TextSpan Span,string Detail,bool Declaration=false);
    private readonly List<Reference> references=[];
    private readonly Dictionary<string,Model.RelationalDeclaration> declarations=new(StringComparer.Ordinal);
    internal static RelationalLanguageModel Load(Uri uri,string content,int version){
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
        return new(uri,root,content,version,ReadSources(root,project));
    }
    private static SourceFile[] ReadSources(string root,bool project){
        var files=new List<SourceFile>();
        long bytes=0;
        // 評価中に MSBuild ターゲットや利用者の生成器を実行しない。リンクを経由して外のファイルを読まない。
        void Visit(DirectoryInfo directory,int depth){
            if(depth>32){throw new ArgumentException("DB のソース階層が深すぎます。");}
            foreach(var entry in directory.EnumerateFileSystemInfos()){
                if((entry.Attributes&FileAttributes.ReparsePoint)!=0){continue;}
                if(entry is DirectoryInfo child){
                    if(project&&!entry.Name.StartsWith('.')&&!entry.Name.Equals("bin",StringComparison.OrdinalIgnoreCase)&&
                        !entry.Name.Equals("obj",StringComparison.OrdinalIgnoreCase)&&entry.Name!="node_modules"){Visit(child,depth+1);}
                }else if(entry is FileInfo file&&SourceEditor.IsCSharpPath(file.Name)){
                    bytes+=file.Length;
                    if(files.Count>=255||bytes>4*1024*1024){throw new ArgumentException("DB のソース容量・件数の上限を超えています。");}
                    files.Add(new(Path.GetRelativePath(root,file.FullName).Replace('\\','/'),File.ReadAllText(file.FullName)));
                }
            }
        }
        Visit(new(root),0);
        return files.ToArray();
    }
    private RelationalLanguageModel(Uri uri,string root,string content,int version,SourceFile[] files){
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
        if(candidates.Count!=1){throw new ArgumentException("同じ DB の C# 定義から DatabaseContainer を一つ特定できません。");}
        var entry=candidates.Single();
        var db=new Definition("editor",entry.Split('.').Last(),DefinitionKind.Database,entry,"",source);
        this.definition=db with{Source=source with{Files=[..files,new(this.path,content)]}};
        var compilation=DatabaseDesigner.Compilation(db);
        var objects=ImmutableArray.CreateBuilder<Model.RelationalCatalogObject>();
        foreach(var item in DatabaseDesigner.ReadDatabaseStructure(db,compilation).Objects.Where(item=>item is{UsesRelation:true,Kind:"Table"})){
            if(compilation.GetTypeByMetadataName(item.RecordType.Replace("global::","",StringComparison.Ordinal)) is not{} row){continue;}
            objects.Add(new(item.Schema.Length==0?null:item.Schema,item.Name,Model.RelationalCatalogKind.Relation,Model.DatabaseContainerGeneration.RelationalHeadingOf(row)));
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
        if(method=="textDocument/documentSymbol"){
            return this.parsed.File.Declarations.Select(item=>new{name=item.Name.Text,kind=item.HasParameterList?12:7,
                detail=Signature(item),range=this.Range(Span(item.Span)),selectionRange=this.Range(Span(item.Name.Span))}).ToArray();
        }
        if(method=="textDocument/formatting"){return this.Format();}
        if(method=="textDocument/codeAction"){return this.Actions(args.GetProperty("range"));}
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
        case "textDocument/rename":return this.Rename(reference,args.GetProperty("newName").GetString()!);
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
