using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Seamless.Database;
using Shared.Database.Generation;

namespace Seamless.Management;

public sealed record ColumnDesign(string Name,string Type,bool PrimaryKey,string? OriginalName=null,string? Expression=null){
    internal string? SqlName{get;init;}
    internal bool AllowsNull{get;init;}
    internal bool HasNoSqlMapping{get;init;}
}
public sealed record ForeignKeyDesign(string Name,string ReferencedTable,string[] Columns,string[] ReferencedColumns){
    internal string? Parent{get;init;}
    internal string? Children{get;init;}
    internal int OnDelete{get;init;}
    internal int OnUpdate{get;init;}
}
internal sealed record TableTriggerDesign(string Name,TriggerEvent Events,bool Enabled);
public sealed record TableDesign(string Name,string Schema,ColumnDesign[] Columns,ForeignKeyDesign[] ForeignKeys,string? OriginalPath=null){
    public string Path=>string.Join(".",new[]{this.Schema,this.Name}.Where(value=>value.Length>0));
    public bool UsesRelation{get;init;}
    internal string[] ImportedKeyOrder{get;init;}=[];
}
/// <summary>ソースの対象宣言だけを変更する。GUIで解釈できない宣言は拒否し、C#編集へ渡す。</summary>
public static partial class DatabaseDesigner{
    internal const string ContainerClassName="DatabaseContainer";
    public static Definition Empty(string id,string name){
        var identifier=string.Concat(name.Select(character=>SyntaxFacts.IsIdentifierPartCharacter(character)?character:'_'));
        if(identifier.Length==0||!SyntaxFacts.IsIdentifierStartCharacter(identifier[0])||SyntaxFacts.GetKeywordKind(identifier)!=SyntaxKind.None){
            identifier="_"+identifier;
        }
        return EmptyDatabase(id,name,identifier,"Database.cs");
    }
    internal static Definition EmptyManagedDatabase(string id,string name){
        ValidateManagedDatabaseName(name);
        return EmptyDatabase(id,name,name,name+".cs");
    }
    private static Definition EmptyDatabase(string id,string name,string ns,string path){
        var source="namespace "+ns+"{\n"+
            "    using global::System.Linq;\n"+
            "    using global::Seamless.Linq;\n"+
            "    internal static partial class DatabaseGenerator;\n"+
            "    public sealed partial class "+ContainerClassName+"(global::Seamless.Database.DatabaseContainerOptions options):global::Seamless.Database.DatabaseContainer(options){\n"+
            "    }\n}\n";
        return new(id,name,DefinitionKind.Database,ns+"."+ContainerClassName,"",new("1",[new(path,source)],[]));
    }
    internal static bool IsManagedDatabaseName(string name){
        if(name.Length is 0 or >128||!SyntaxFacts.IsValidIdentifier(name)||name.StartsWith('@')||
            SyntaxFacts.GetKeywordKind(name)!=SyntaxKind.None){return false;}
        var upper=name.ToUpperInvariant();
        return upper is not ("CON" or "PRN" or "AUX" or "NUL" or "SYSTEM")&&
            !(upper.Length==4&&(upper.StartsWith("COM",StringComparison.Ordinal)||upper.StartsWith("LPT",StringComparison.Ordinal))&&"0123456789¹²³".Contains(upper[3]));
    }
    private static void ValidateManagedDatabaseName(string name){
        if(!IsManagedDatabaseName(name)){throw new ManagementException("Validation","DB名にはC#の名前空間とファイル名に使える名前を入力してください: "+name);}
    }
    internal static Definition PrepareManagedDatabase(Definition definition,string name){
        ValidateManagedDatabaseName(name);
        var managedPath=ManagedFilePath(definition);
        if(managedPath==name+".cs"){return definition;}
        var compilation=Compilation(definition);
        var database=Container(compilation,definition);
        var oldNamespace=database.ContainingNamespace;
        var converted=new List<string>();
        var renamedFiles=new List<SourceFile>();
        var relations=new List<SourceFile>();
        foreach(var file in definition.Source.Files){
            if(SourceEditor.IsRelationalPath(file.Path)){
                var changed=ChangeRelationalDatabase(file,database,name);
                if(managedPath is null){relations.Add(changed);}else{renamedFiles.Add(changed);}
                continue;
            }
            var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==file.Path);
            var unit=(CompilationUnitSyntax)tree.GetRoot();
            if(unit.ContainsDiagnostics||(managedPath is null||file.Path==managedPath)&&(unit.ContainsDirectives||unit.AttributeLists.Count>0||unit.Externs.Count>0||
                unit.Usings.Any(item=>item.GlobalKeyword.RawKind!=0)||unit.Members.Count==0||
                unit.Members.Any(item=>item is not BaseNamespaceDeclarationSyntax))){
                throw new ManagementException("Validation","1ファイルにまとめられない宣言があります: "+file.Path);
            }
            var rewrite=new ManagedDatabaseRename(compilation.GetSemanticModel(tree),database,oldNamespace,name);
            var updated=(CompilationUnitSyntax)rewrite.Visit(unit)!;
            if(managedPath is not null){
                // 名前だけを変更する定義は、末尾コメントを含めてソース全体を引き継ぐ。主ファイルだけ新しい名前にし、追加ファイルのパスは変えない。
                renamedFiles.Add(file with{Path=file.Path==managedPath?name+".cs":file.Path,Text=updated.ToFullString()});
                continue;
            }
            foreach(var member in updated.Members.OfType<BaseNamespaceDeclarationSyntax>()){
                var block=member as NamespaceDeclarationSyntax??SyntaxFactory.NamespaceDeclaration(member.Name)
                    .WithLeadingTrivia(member.GetLeadingTrivia()).WithMembers(member.Members)
                    .WithUsings(member.Usings).WithExterns(member.Externs);
                block=block.WithUsings(updated.Usings.AddRange(block.Usings))
                    .WithNamespaceKeyword(block.NamespaceKeyword.WithTrailingTrivia(SyntaxFactory.Space))
                    .WithOpenBraceToken(block.OpenBraceToken.WithTrailingTrivia(SyntaxFactory.LineFeed));
                converted.Add(block.ToFullString().TrimEnd());
            }
        }
        if(managedPath is not null){return definition with{EntryType=name+"."+ContainerClassName,Source=definition.Source with{Files=renamedFiles.ToArray()}};}
        var source=definition.Source with{Files=[new(name+".cs",string.Join("\n",converted)+"\n"),..relations]};
        return definition with{EntryType=name+"."+ContainerClassName,Source=source};
    }
    private static SourceFile ChangeRelationalDatabase(SourceFile file,INamedTypeSymbol database,string name){
        var target=RelationalParser.Parse(file.Text).File.Database;
        if(target is null||target.Text!=database.Name&&target.Text!=database.ToDisplayString()){return file;}
        var span=target.Span;
        var updated=file.Text.Remove(span.Start,span.End-span.Start).Insert(span.Start,name+"."+ContainerClassName);
        return file with{Text=updated};
    }
    private sealed class ManagedDatabaseRename(SemanticModel model,INamedTypeSymbol database,INamespaceSymbol oldNamespace,string name):CSharpSyntaxRewriter{
        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node){
            var symbol=model.GetSymbolInfo(node).Symbol;
            if(SymbolEqualityComparer.Default.Equals(symbol,database)){return WithName(node,ContainerClassName);}
            if(SymbolEqualityComparer.Default.Equals(symbol,oldNamespace)){return WithName(node,name);}
            return base.VisitIdentifierName(node);
        }
        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node){
            var updated=(ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;
            if(SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(node),database)){
                return updated.WithIdentifier(SyntaxFactory.Identifier(ContainerClassName).WithTriviaFrom(updated.Identifier));
            }
            return updated;
        }
        public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node){
            var updated=(ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
            if(SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(node)?.ContainingType,database)){
                return updated.WithIdentifier(SyntaxFactory.Identifier(ContainerClassName).WithTriviaFrom(updated.Identifier));
            }
            return updated;
        }
        private static IdentifierNameSyntax WithName(IdentifierNameSyntax node,string replacement)=>
            node.WithIdentifier(SyntaxFactory.Identifier(replacement).WithTriviaFrom(node.Identifier));
    }
    private static string? ManagedFilePath(Definition definition)=>
        ManagedDatabaseFiles.HasLayout(definition)?definition.Source.Files[0].Path:null;
    private static Definition AppendManagedDeclarations(Definition definition,string path,string ns,string[] usings,string declaration){
        var source=definition.Source.Files.Single(file=>file.Path==path);
        var root=ManagedQueryRoot(SyntaxFactory.ParseCompilationUnit(source.Text),definition);
        if(root is not null&&NamespaceName(root)==ns&&usings.Length==0){
            var edit=AppendMember(root,FormatCompactSource(declaration));
            return ManagedDatabaseFiles.ReplaceFile(definition,source,source.Text.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text));
        }
        var block=FormatCompactSource("namespace "+ns+"{\n"+string.Concat(usings.Select(value=>"using "+value+";\n"))+declaration+"\n}");
        return AppendManagedSource(definition,path,block);
    }
    private static Definition AppendManagedSource(Definition definition,string path,string block){
        var files=definition.Source.Files.Select(file=>{
            if(file.Path!=path){return file;}
            var newline=SourceNewLine.Of(file.Text);
            return file with{Text=file.Text.TrimEnd()+newline+block.TrimEnd().ReplaceLineEndings(newline)+newline};
        }).ToArray();
        return definition with{Source=definition.Source with{Files=files}};
    }
    internal const string ImplicitUsings="global using System;global using System.IO;global using System.Collections.Generic;global using System.Linq;"+
        "global using System.Net.Http;global using System.Threading;global using System.Threading.Tasks;";
    /// <summary>ソースの一覧には、SDK が自動で足す using が入らない。無いと Sum などの型が決まらず、中の参照を見落とす。</summary>
    internal static CSharpCompilation AddImplicitUsings(CSharpCompilation compilation)=>
        compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(ImplicitUsings,(CSharpParseOptions)compilation.SyntaxTrees.First().Options,"ImplicitUsings.g.cs"));
    internal static CSharpCompilation Compilation(Definition definition){
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:definition.Source.Defines??[]);
        var compilation=CSharpCompilation.Create("Design",definition.Source.Files.Where(SourceEditor.IsCSharp).Select(file=>CSharpSyntaxTree.ParseText(file.Text,options,path:file.Path)),SourceEditor.PlatformReferences());
        var generated=GeneratedTableProperties(compilation,definition);
        if(generated.Length==0){return compilation;}
        return compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(generated,options,path:GeneratedTablesPath));
    }
    // [生成される表] Tables・Relations・Work の行の型だけで宣言した表は、表のプロパティを DB の生成器が作る(Shared/Database.Generation の CollectDeclaredObjects)。
    // 設計器は生成器を通さずに読むので、同じ規則で表のプロパティだけを利用者のソースではない仮のファイルへ合成し、手書きの表と同じく列挙・読み取り・列の編集をできるようにする。
    // キーの型は生成器が作る型のまま(設計器からは解決しない)にし、主キーは行の型の[Key]で表す。仮のファイルは書き換えない。
    internal const string GeneratedTablesPath="<seamless-generated>/Tables.g.cs";
    private static bool IsGeneratedTable(IPropertySymbol property)=>property.DeclaringSyntaxReferences.Any(reference=>reference.SyntaxTree.FilePath==GeneratedTablesPath);
    private static string GeneratedTableProperties(CSharpCompilation compilation,Definition definition){
        if(compilation.GetTypeByMetadataName(definition.EntryType) is not{} container){return "";}
        var root=container.ContainingNamespace.IsGlobalNamespace?"":container.ContainingNamespace.ToDisplayString();
        var handWritten=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var owners=new Dictionary<string,INamedTypeSymbol>(StringComparer.Ordinal);
        var ancestors=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        Walk(container,"");
        var builder=new System.Text.StringBuilder();
        var prefix=root.Length==0?"":root+".";
        var tablePrefix=prefix+"Tables";
        var relationPrefix=prefix+"Relations";
        var workPrefix=prefix+"Work";
        foreach(var row in SourceTypes(compilation.Assembly.GlobalNamespace).Where(type=>type.TypeKind==TypeKind.Struct&&type.ContainingType is null&&type.Arity==0)){
            var ns=row.ContainingNamespace.IsGlobalNamespace?"":row.ContainingNamespace.ToDisplayString();
            var relation=Schema(ns,relationPrefix);
            var schema=relation??Schema(ns,tablePrefix)??Schema(ns,workPrefix);
            // Relations は [Key] がなくても生成器が全列のキーを作り、関係代入の対象にする。
            if(schema is null||handWritten.Contains(row)||!owners.TryGetValue(schema,out var owner)||owner.GetMembers(row.Name).Length>0){continue;}
            if(relation is null&&KeyColumns(row).Length==0){continue;}
            var keyType="global::"+prefix+"Keys"+(schema.Length==0?"":"."+schema)+".@"+row.Name;
            var kind=relation is null?"Table":"Relation";
            var property="public global::Seamless.Database."+kind+"<"+keyType+","+TypeName(row)+"> @"+row.Name+"=>throw null!;";
            builder.Append(Wrap(owner,property)).Append('\n');
        }
        return builder.ToString();

        static string? Schema(string ns,string prefix){
            if(ns==prefix){return "";}
            return ns.Length>prefix.Length&&ns[prefix.Length]=='.'&&ns.StartsWith(prefix,StringComparison.Ordinal)?ns[(prefix.Length+1)..]:null;
        }

        void Walk(INamedTypeSymbol owner,string prefix){
            if(!ancestors.Add(owner)){return;}
            try{
                owners.TryAdd(prefix,owner);
                foreach(var property in owner.GetMembers().OfType<IPropertySymbol>()){
                    if(property.Type is not INamedTypeSymbol named){continue;}
                    if((named.Name is "Table" or "Relation")&&named.TypeArguments.Length==2&&named.TypeArguments[1] is INamedTypeSymbol record){handWritten.Add(record);}
                    else if(named.BaseType?.Name=="DatabaseSchema"){Walk(named,prefix.Length==0?property.Name:prefix+"."+property.Name);}
                }
            }finally{ancestors.Remove(owner);}
        }
    }
    private static IEnumerable<INamedTypeSymbol> SourceTypes(INamespaceSymbol ns){
        foreach(var type in ns.GetTypeMembers()){if(type.DeclaringSyntaxReferences.Length>0){yield return type;}}
        foreach(var child in ns.GetNamespaceMembers()){foreach(var type in SourceTypes(child)){yield return type;}}
    }
    // 合成するメンバーを、所属の型(入れ子なら外側の型も)の partial 宣言で包む。
    private static string Wrap(INamedTypeSymbol owner,string member){
        var text="partial class @"+owner.Name+"{"+member+"}";
        for(var outer=owner.ContainingType;outer is not null;outer=outer.ContainingType){text="partial class @"+outer.Name+"{"+text+"}";}
        if(!owner.ContainingNamespace.IsGlobalNamespace){text="namespace "+owner.ContainingNamespace.ToDisplayString()+"{"+text+"}";}
        return text;
    }
    private static INamedTypeSymbol Container(CSharpCompilation compilation,Definition definition)=>compilation.GetTypeByMetadataName(definition.EntryType)??throw new ManagementException("Unsupported","DBの宣言を特定できません。C#で編集してください。");
    private static INamedTypeSymbol Owner(INamedTypeSymbol container,string schema){var owner=container;foreach(var part in schema.Split('.',StringSplitOptions.RemoveEmptyEntries)){owner=(owner.GetMembers(part).OfType<IPropertySymbol>().SingleOrDefault()?.Type as INamedTypeSymbol)??throw new ManagementException("Unsupported","スキーマの宣言を特定できません: "+schema);}return owner;}
    private static IPropertySymbol Property(INamedTypeSymbol container,string path){var split=path.LastIndexOf('.');var schema="";var name=path;if(split>=0){schema=path[..split];name=path[(split+1)..];}return Owner(container,schema).GetMembers(name).OfType<IPropertySymbol>().SingleOrDefault()??throw new ManagementException("NotFound","表の宣言がありません: "+path);}
    public static (string Path,int Start,int Length,string Text) TableSource(Definition definition,string path){
        var compilation=Compilation(definition);var property=Property(Container(compilation,definition),path);
        if(IsGeneratedTable(property)){var row=Declaration(RowTypes(property)[1]);return(row.SyntaxTree.FilePath,row.SpanStart,row.Span.Length,row.ToFullString());}
        var syntax=property.DeclaringSyntaxReferences.Single().GetSyntax();
        var text=syntax.ToFullString()+string.Concat(RowTypes(property).SelectMany(type=>type.DeclaringSyntaxReferences).Select(reference=>reference.GetSyntax().ToFullString()));
        return(syntax.SyntaxTree.FilePath,syntax.SpanStart,syntax.Span.Length,text);
    }
    private static INamedTypeSymbol[] RowTypes(IPropertySymbol property){if(property.Type is not INamedTypeSymbol{TypeArguments.Length:2} table||table.Name is not ("Table" or "Relation")||table.TypeArguments.Any(type=>type is not INamedTypeSymbol)){throw new ManagementException("Unsupported","この表はC#で編集してください。");}return table.TypeArguments.Cast<INamedTypeSymbol>().ToArray();}
    private static string TypeName(ITypeSymbol type)=>type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions|SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier));
    private static TypeDeclarationSyntax Declaration(INamedTypeSymbol type){
        var declarations=type.DeclaringSyntaxReferences.Where(reference=>reference.SyntaxTree.FilePath!=GeneratedTablesPath).Take(2).ToArray();
        if(declarations.Length==1&&declarations[0].GetSyntax() is TypeDeclarationSyntax source){return source;}
        throw new ManagementException("Unsupported","複数の宣言や外部型はC#で編集してください: "+type.Name);
    }
    public static TableDesign Read(Definition definition,string path){
        var container=Container(Compilation(definition),definition);
        return ReadTable(definition,path,Property(container,path),TableProperties(container));
    }
    // 同じ定義を左ツリー・関係図・追加欄で読む。保存するのは設計情報だけで、Roslynのコンパイルは保持しない。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Definition,RelationshipReader> RelationshipReaders=new();
    internal sealed record RelationshipModel(IReadOnlyList<TableDesign> Tables,IReadOnlySet<(string Table,string Name)> ImportedRelations,IReadOnlyDictionary<string,(int X,int Y)> Positions);
    private sealed class RelationshipReader{
        private readonly object gate=new();
        private RelationshipModel? model;
        internal RelationshipModel Read(Definition definition){
            lock(this.gate){
                if(this.model is not null){return this.model;}
                var tables=ReadTables(definition,out var imported,out var positions);
                this.model=new(tables.OrderBy(table=>table.Path,StringComparer.Ordinal).ToArray(),imported,positions);
                return this.model;
            }
        }
    }
    internal static RelationshipModel ReadRelationshipModel(Definition definition)=>RelationshipReaders.GetValue(definition,static _=>new()).Read(definition);
    internal static TableDesign[] ReadTables(Definition definition,out HashSet<(string Table,string Name)> importedRelations)=>
        ReadTables(definition,out importedRelations,out _);
    internal static TableDesign[] ReadTables(Definition definition,out HashSet<(string Table,string Name)> importedRelations,out Dictionary<string,(int X,int Y)> diagramPositions){
        importedRelations=[];
        diagramPositions=new(StringComparer.Ordinal);
        var compilation=Compilation(definition);
        var properties=TableProperties(Container(compilation,definition));
        var tables=properties.Select(item=>ReadTable(definition,item.Key,item.Value,properties,validateEditor:false)).ToArray();
        var imported=new Dictionary<(string Schema,string Name),(string Path,Dictionary<string,string> Columns,string? Features)>();
        foreach(var (path,property) in properties){
            if(DiagramPosition(property)?.ConstructorArguments is{Length:2} coordinates&&
               coordinates[0].Value is int x&&coordinates[1].Value is int y&&x>=0&&y>=0){diagramPositions.Add(path,(x,y));}
            var row=RowTypes(property)[1];
            // 手書きの表も、別の表に宣言された外部キーの参照先になれる。
            var columns=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var column in Columns(row)){columns.Add(DatabaseSqlNames.Of(column),column.Name);}
            imported.Add((SqlSchema(property),DatabaseSqlNames.TableName(property)),(path,columns,DatabaseSqlNames.HasSqlTableRules(row)
                ?DatabaseSqlNames.SqlTableRules(row,compilation,properties.Values):null));
        }
        var positions=tables.Select((table,index)=>(table.Path,index)).ToDictionary(item=>item.Path,item=>item.index,StringComparer.Ordinal);
        foreach(var source in imported.Values){
            if(source.Features is null){continue;}
            using var document=global::System.Text.Json.JsonDocument.Parse(source.Features);
            var relations=new List<ForeignKeyDesign>();
            var index=positions[source.Path];
            var table=tables[index];
            foreach(var feature in document.RootElement.EnumerateArray()){
                var kind=feature.GetProperty("Kind").GetString();
                if(kind=="PrimaryKey"){
                    var original=feature.GetProperty("Definition").GetProperty("Columns").EnumerateArray()
                        .Select(column=>source.Columns.GetValueOrDefault(column.GetProperty("Name").GetString()!)).OfType<string>().ToArray();
                    var current=table.Columns.Where(column=>column.PrimaryKey).Select(column=>column.Name).ToHashSet(StringComparer.Ordinal);
                    if(original.Length==current.Count&&current.SetEquals(original)){table=table with{ImportedKeyOrder=original};}
                }
                if(kind!="ForeignKey"){continue;}
                var key=feature.GetProperty("Definition");
                var targetSchema=key.GetProperty("ReferencedSchema").GetString()!;
                var targetName=key.GetProperty("ReferencedTable").GetString()!;
                var targetPath=imported.TryGetValue((targetSchema,targetName),out var target)?target.Path:string.Join(".",new[]{targetSchema,targetName}.Where(part=>part.Length>0));
                var pairs=key.GetProperty("Columns").EnumerateArray().Select(pair=>(From:pair.GetProperty("Column").GetString()!,To:pair.GetProperty("ReferencedColumn").GetString()!)).ToArray();
                var name=key.GetProperty("Name").GetString()!;
                relations.Add(new(name,targetPath,pairs.Select(pair=>source.Columns.GetValueOrDefault(pair.From,pair.From)).ToArray(),
                    pairs.Select(pair=>target.Columns?.GetValueOrDefault(pair.To,pair.To)??pair.To).ToArray()));
                importedRelations.Add((source.Path,name));
            }
            tables[index]=table with{ForeignKeys=[..table.ForeignKeys,..relations]};
        }
        return tables;
    }
    private static AttributeData? DiagramPosition(IPropertySymbol property)=>property.GetAttributes()
        .FirstOrDefault(attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.RelationshipDiagramPositionAttribute");
    internal static Definition ClearRelationshipPosition(Definition definition,string path){
        var property=Property(Container(Compilation(definition),definition),path);
        if(DiagramPosition(property)?.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax attribute){return definition;}
        var list=(AttributeListSyntax)attribute.Parent!;
        var root=list.SyntaxTree.GetRoot();
        if(list.Attributes.Count==1){
            var owner=(PropertyDeclarationSyntax)list.Parent!;
            var cleared=owner.WithAttributeLists(owner.AttributeLists.Remove(list));
            if(owner.AttributeLists[0]==list){cleared=cleared.WithLeadingTrivia(owner.GetLeadingTrivia());}
            root=root.ReplaceNode(owner,cleared);
        }else{
            root=root.ReplaceNode(list,list.WithAttributes(list.Attributes.Remove(attribute)));
        }
        var files=definition.Source.Files.Select(file=>file.Path==list.SyntaxTree.FilePath?file with{Text=root.ToFullString()}:file).ToArray();
        return definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
    }
    internal static Definition ApplyRelationshipPosition(Definition definition,string path,int x,int y){
        if(x<0||y<0){throw new ManagementException("Validation","テーブルの位置が範囲外です。");}
        var property=Property(Container(Compilation(definition),definition),path);
        if(IsGeneratedTable(property)){
            definition=MaterializeTableProperty(definition,path);
            property=Property(Container(Compilation(definition),definition),path);
        }
        if(property.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax() is not PropertyDeclarationSyntax syntax){
            throw new ManagementException("Unsupported","この表の位置はC#で編集してください。");
        }
        var position=(PropertyDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(FormattableString.Invariant(
            $"[global::Seamless.Database.RelationshipDiagramPosition({x},{y})] int Placeholder => 0;"))!;
        var leading=syntax.GetLeadingTrivia();
        var indentation=leading.LastOrDefault().IsKind(SyntaxKind.WhitespaceTrivia)?leading.Last():default;
        var attributeList=position.AttributeLists[0].WithTrailingTrivia(SyntaxFactory.EndOfLine(FileNewLine(syntax)));
        if(indentation.RawKind!=0){attributeList=attributeList.WithTrailingTrivia(attributeList.GetTrailingTrivia().Add(indentation));}
        var trimmed=syntax.WithoutLeadingTrivia();
        PropertyDeclarationSyntax updated;
        if(DiagramPosition(property)?.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax previous){
            if(previous.Parent is AttributeListSyntax{Attributes.Count:1} previousList&&
                !previousList.GetTrailingTrivia().Any(trivia=>trivia.IsKind(SyntaxKind.EndOfLineTrivia))&&
                previousList.GetTrailingTrivia().All(trivia=>trivia.IsKind(SyntaxKind.WhitespaceTrivia))){
                updated=syntax.ReplaceNode(previousList,attributeList.WithLeadingTrivia(previousList.GetLeadingTrivia()));
            }else{
                updated=syntax.ReplaceNode(previous,position.AttributeLists[0].Attributes[0].WithTriviaFrom(previous));
            }
        }else{
            updated=trimmed.WithAttributeLists(trimmed.AttributeLists.Insert(0,attributeList)).WithLeadingTrivia(leading);
        }
        var text=syntax.SyntaxTree.GetRoot().ReplaceNode(syntax,updated).ToFullString();
        var files=definition.Source.Files.Select(file=>file.Path==syntax.SyntaxTree.FilePath?file with{Text=text}:file).ToArray();
        return definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
    }
    internal static string? RelationshipProblem(TableDesign 子,TableDesign? 親,ForeignKeyDesign 参照,bool 取り込みか){
        if(親 is null){return "参照先のテーブルがありません。";}
        if(子.UsesRelation!=親.UsesRelation){return "Table と Relation の間には外部キーを宣言できません。";}
        if(参照.Columns.Length==0||参照.Columns.Length!=参照.ReferencedColumns.Length||
           参照.Columns.Distinct(StringComparer.Ordinal).Count()!=参照.Columns.Length||
           参照.ReferencedColumns.Distinct(StringComparer.Ordinal).Count()!=参照.ReferencedColumns.Length){return "列の対応を確認してください。";}
        for(var i=0;i<参照.Columns.Length;i++){
            var 子列=子.Columns.FirstOrDefault(列=>列.Name==参照.Columns[i]);
            var 親列=親.Columns.FirstOrDefault(列=>列.Name==参照.ReferencedColumns[i]);
            if(子列 is null||親列 is null){return "参照に使う列がありません。";}
            if(!取り込みか&&子列.Type.TrimEnd('?')!=親列.Type.TrimEnd('?')){return "対応する列の型が一致しません。";}
        }
        if(!取り込みか&&!親.Columns.Where(列=>列.PrimaryKey).Select(列=>列.Name).ToHashSet(StringComparer.Ordinal).SetEquals(参照.ReferencedColumns)){
            return "参照先の主キーが変更されています。";
        }
        return null;
    }
    // [外部キー/宣言] 外部キーは子の行型の列のプロパティに [ForeignKey<参照先>] で書く。表のプロパティには書かない。
    // 列の宣言順で対応しないときは nameof で明示し、同じ参照先を複数組で指すときは全てに Name= を書く。
    internal static Definition ApplyRelationships(Definition definition,string path,ForeignKeyDesign[] relations,bool keepExisting=false){
        var container=Container(Compilation(definition),definition);
        var property=Property(container,path);
        var row=RowTypes(property)[1];
        var columns=Columns(row).Select(column=>(Column:column,Syntax:column.DeclaringSyntaxReferences.Where(reference=>reference.SyntaxTree.FilePath!=GeneratedTablesPath)
            .Select(reference=>reference.GetSyntax()).OfType<PropertyDeclarationSyntax>().FirstOrDefault())).ToArray();
        if(columns.Length==0||columns.Any(static column=>column.Syntax is null)||columns.Select(static column=>column.Syntax!.SyntaxTree).Distinct().Count()!=1){
            throw new ManagementException("Unsupported","この表の外部キーはC#で編集してください。");
        }
        var added=columns.ToDictionary(static column=>column.Column.Name,static _=>new List<string>(),StringComparer.Ordinal);
        var tables=TableProperties(container);
        foreach(var relation in relations){
            if(relation.Columns.Length==0||relation.Columns.Length!=relation.ReferencedColumns.Length||relation.Columns.Any(column=>!added.ContainsKey(column))){
                throw new ManagementException("Validation","外部キーの列の対応を確認してください: "+relation.Name);
            }
            string type;string targetName;string[] targetKeys;
            if(tables.TryGetValue(relation.ReferencedTable,out var target)){
                var targetRow=RowTypes(target)[1];
                type=TypeName(targetRow);targetName=DatabaseSqlNames.TableName(target);targetKeys=KeyColumns(targetRow);
                if(!targetKeys.ToHashSet(StringComparer.Ordinal).SetEquals(relation.ReferencedColumns)||targetKeys.Length!=relation.ReferencedColumns.Length){
                    throw new ManagementException("Validation","外部キーは参照先の主キーのすべての列を指してください: "+relation.Name);
                }
            }else{
                // 参照先の表がまだ下書きに無い(後から足す・循環する表を順に足す)。設計器が作る行型の名前で書いておき、表を足すと解決する。
                var split=relation.ReferencedTable.LastIndexOf('.');
                var targetSchema=split<0?"":relation.ReferencedTable[..split];targetName=relation.ReferencedTable[(split+1)..];
                type="global::"+container.ContainingNamespace.ToDisplayString()+".Tables."+(targetSchema.Length==0?"":targetSchema.Replace('.','_')+"_")+targetName;
                targetKeys=relation.ReferencedColumns;
            }
            var ordered=targetKeys.Select(key=>relation.Columns[Array.IndexOf(relation.ReferencedColumns,key)]).ToArray();
            var automatic=DatabaseSqlNames.ForeignKeyName(DatabaseSqlNames.TableName(property),targetName,
                ordered.Select(column=>DatabaseSqlNames.Of(columns.Single(item=>item.Column.Name==column).Column)));
            var grouped=relations.Count(other=>other.ReferencedTable==relation.ReferencedTable)>1;
            var inOrder=columns.Select(item=>item.Column.Name).Where(column=>relation.Columns.Contains(column,StringComparer.Ordinal)).SequenceEqual(ordered,StringComparer.Ordinal);
            var name=relation.Name!=automatic||grouped?"Name="+Literal(relation.Name):null;
            for(var index=0;index<relation.Columns.Length;index++){
                var arguments=new List<string>();
                if(!inOrder){arguments.Add("nameof("+type+"."+relation.ReferencedColumns[index]+")");}
                if(name is not null){arguments.Add(name);}
                if(index==0){
                    var role=path==relation.ReferencedTable?relation.Columns[0]:null;
                    var parent=relation.Parent??(role is null?null:"Parent_"+role);
                    var children=relation.Children??(role is null?null:"Children_"+role);
                    if(parent is not null){arguments.Add("Parent="+Literal(parent));}
                    if(children is not null){arguments.Add("Children="+Literal(children));}
                    if(relation.OnDelete!=0){arguments.Add("OnDelete=global::Seamless.Database.ForeignKeyAction."+(ForeignKeyAction)relation.OnDelete);}
                    if(relation.OnUpdate!=0){arguments.Add("OnUpdate=global::Seamless.Database.ForeignKeyAction."+(ForeignKeyAction)relation.OnUpdate);}
                }
                added[relation.Columns[index]].Add("[global::Seamless.Database.ForeignKey<"+type+">"+(arguments.Count==0?"":"("+string.Join(",",arguments)+")")+"]");
            }
        }
        var tree=columns[0].Syntax!.SyntaxTree;
        var root=tree.GetRoot();
        var updated=root.ReplaceNodes(columns.Select(static column=>column.Syntax!),(original,_)=>{
            var column=columns.Single(item=>item.Syntax==original);
            var trimmed=original.WithoutLeadingTrivia();
            var lists=trimmed.AttributeLists.Select(list=>list.WithAttributes(SyntaxFactory.SeparatedList(list.Attributes.Where(attribute=>keepExisting||!IsForeignKeyAttribute(attribute)))))
                .Where(static list=>list.Attributes.Count>0).ToList();
            foreach(var attribute in added[column.Column.Name]){
                lists.Add(((PropertyDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(attribute+"int Placeholder{get;}")!).AttributeLists[0]);
            }
            return trimmed.WithAttributeLists(SyntaxFactory.List(lists)).WithLeadingTrivia(original.GetLeadingTrivia());
        });
        var files=definition.Source.Files.Select(file=>file.Path==tree.FilePath?file with{Text=updated.ToFullString()}:file).ToArray();
        return definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
    }
    /// <summary>今ある宣言を残したまま、外部キーを1つ足す。</summary>
    internal static Definition AddRelationship(Definition definition,string path,ForeignKeyDesign relation){
        var tables=ReadTables(definition,out _);
        var child=tables.SingleOrDefault(table=>table.Path==path)??throw new ManagementException("NotFound","表がありません: "+path);
        if(tables.Any(table=>table.ForeignKeys.Any(other=>other.Name==relation.Name))){throw new ManagementException("Conflict","同じ名前の外部キーがあります: "+relation.Name);}
        if(child.ForeignKeys.Any(other=>other.ReferencedTable==relation.ReferencedTable&&other.Columns.ToHashSet(StringComparer.Ordinal).SetEquals(relation.Columns))){
            throw new ManagementException("Conflict","同じ列の外部キーがもうあります。");
        }
        if(RelationshipProblem(child,tables.SingleOrDefault(table=>table.Path==relation.ReferencedTable),relation,false) is{} problem){throw new ManagementException("Validation",problem);}
        if(child.ForeignKeys.Any(other=>other.ReferencedTable==relation.ReferencedTable)){
            var model=ReadRelationshipModel(definition);
            var existing=child.ForeignKeys.Where(other=>!model.ImportedRelations.Contains((path,other.Name)));
            return ApplyRelationships(definition,path,[..existing,relation]);
        }
        return ApplyRelationships(definition,path,[relation],keepExisting:true);
    }
    /// <summary>外部キーを1つ消す。取り込んだ規則がある表では、規則の一覧からも消す。</summary>
    internal static Definition RemoveRelationship(Definition definition,string path,string name){
        var compilation=Compilation(definition);
        var properties=TableProperties(Container(compilation,definition));
        var relation=ReadTables(definition,out _).SingleOrDefault(table=>table.Path==path)?.ForeignKeys.SingleOrDefault(item=>item.Name==name)
            ??throw new ManagementException("NotFound","外部キーがありません: "+name);
        var row=RowTypes(properties[path])[1];
        var target=RowTypes(properties[relation.ReferencedTable])[1];
        var rules=row.GetMembers("ForeignKeyRules").OfType<IFieldSymbol>().SingleOrDefault()?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax();
        var rule=rules?.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>().SingleOrDefault(item=>item.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>()
            .Any(assignment=>assignment.Left.ToString()=="Name"&&assignment.Right is LiteralExpressionSyntax literal&&Equals(literal.Token.Value,name))==true);
        var removed=new List<SyntaxNode>();
        foreach(var column in Columns(row).Where(column=>relation.Columns.Contains(column.Name,StringComparer.Ordinal))){
            var attributes=column.GetAttributes().Where(attribute=>attribute.AttributeClass is{Name:"ForeignKeyAttribute",TypeArguments:[var referenced]}&&SymbolEqualityComparer.Default.Equals(referenced,target)).ToArray();
            // 規則の一覧にある外部キーや、同じ表を2つ以上の外部キーで指す列では、名前の一致する属性だけを選ぶ。
            var named=attributes.Where(attribute=>attribute.NamedArguments.Any(argument=>argument.Key=="Name"&&Equals(argument.Value.Value,name))).ToArray();
            removed.AddRange((named.Length>0?named:rule is null&&attributes.Length==1?attributes:[]).Select(attribute=>attribute.ApplicationSyntaxReference!.GetSyntax()));
        }
        if(rule is not null){
            var element=(SyntaxNode?)rule.FirstAncestorOrSelf<ExpressionElementSyntax>()??rule;
            var last=rules!.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>().Count(item=>item.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().Any(assignment=>assignment.Left.ToString()=="Columns")==true)==1;
            removed.Add(last?rules.FirstAncestorOrSelf<FieldDeclarationSyntax>()!:element);
        }
        if(removed.Count==0){throw new ManagementException("Unsupported","この外部キーは C# で編集してください。");}
        var files=definition.Source.Files.ToArray();
        foreach(var group in removed.GroupBy(node=>node.SyntaxTree)){
            // 属性の一覧が空になるときは、角かっこごと消す。
            var nodes=group.Select(node=>node.Parent is AttributeListSyntax{Attributes.Count:1} list?list:node).Distinct().ToArray();
            var index=Array.FindIndex(files,file=>file.Path==group.Key.FilePath);
            var text=files[index].Text;
            foreach(var node in nodes.OrderByDescending(static node=>node.SpanStart)){text=RemoveText(text,node);}
            files[index]=files[index] with{Text=text};
        }
        return definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
    }
    // 前後の字下げとコメントを残して、節の文字だけを消す。並びの1つなら区切りの「,」も、行に何も残らないなら改行も消す。
    private static string RemoveText(string text,SyntaxNode node){
        var (start,end)=(node.SpanStart,node.Span.End);
        if(node.Parent is CollectionExpressionSyntax or AttributeListSyntax or InitializerExpressionSyntax){
            if(node.GetLastToken().GetNextToken() is var next&&next.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.CommaToken)){end=next.Span.End;}
            else if(node.GetFirstToken().GetPreviousToken() is var previous&&previous.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.CommaToken)){start=previous.SpanStart;}
        }
        while(end<text.Length&&text[end] is (' ' or '\t')){end++;}
        var line=start;
        while(line>0&&text[line-1] is (' ' or '\t')){line--;}
        if((line==0||text[line-1]=='\n')&&end<text.Length&&text[end] is ('\r' or '\n')){
            start=line;
            end+=text[end]=='\r'&&end+1<text.Length&&text[end+1]=='\n'?2:1;
        }
        return text.Remove(start,end-start);
    }
    // 型引数の中にも「.」があるので、名前を文字列で区切らず、構文の最後の名前(ForeignKey<…>)で見分ける。
    private static bool IsForeignKeyAttribute(AttributeSyntax attribute)=>(attribute.Name switch{
        QualifiedNameSyntax qualified=>qualified.Right,
        AliasQualifiedNameSyntax alias=>alias.Name,
        var name=>name
    }) is GenericNameSyntax{Identifier.ValueText:"ForeignKey" or "ForeignKeyAttribute"};
    // [表のプロパティ] 行型だけで宣言した表やリレーションに、位置などの属性を付けるため、partial の表のプロパティを手で書いた形にする。
    private static Definition MaterializeTableProperty(Definition definition,string path){
        var property=Property(Container(Compilation(definition),definition),path);
        if(!IsGeneratedTable(property)){return definition;}
        if(property.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax() is not PropertyDeclarationSyntax syntax){
            throw new ManagementException("Unsupported","この表はC#で編集してください。");
        }
        var owner=property.ContainingType.DeclaringSyntaxReferences.Where(reference=>reference.SyntaxTree.FilePath!=GeneratedTablesPath)
            .Select(reference=>reference.GetSyntax()).OfType<TypeDeclarationSyntax>().First();
        var accessors=property.Type.Name=="Relation"?"{get;set;}":"{get;}";
        var edit=AppendMember(owner,"public partial "+syntax.Type+" "+syntax.Identifier.Text+accessors);
        var files=definition.Source.Files.Select(file=>file.Path==owner.SyntaxTree.FilePath?file with{Text=file.Text.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text)}:file).ToArray();
        return definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
    }
    private static string SqlSchema(IPropertySymbol table){
        for(var type=table.ContainingType.BaseType;type is not null;type=type.BaseType){
            if(type.ToDisplayString()=="Seamless.Database.DatabaseSchema"){return DatabaseSqlNames.Of(table.ContainingType);}
        }
        return "dbo";
    }
    internal static Definition RenameRelationship(Definition definition,string path,string previous,string name){
        if(previous==name){return definition;}
        var model=ReadRelationshipModel(definition);
        var table=model.Tables.SingleOrDefault(table=>table.Path==path);
        if(table is null||!table.ForeignKeys.Any(relation=>relation.Name==previous)){
            throw new ManagementException("NotFound","リレーションシップがありません。");
        }
        if(model.Tables.Any(table=>table.ForeignKeys.Any(relation=>relation.Name==name))){
            throw new ManagementException("Conflict","同名のリレーションシップがあります。");
        }
        if(!model.ImportedRelations.Contains((path,previous))){
            var relations=table.ForeignKeys.Where(relation=>!model.ImportedRelations.Contains((path,relation.Name)))
                .Select(relation=>relation.Name==previous?relation with{Name=name}:relation).ToArray();
            return ApplyRelationships(definition,path,relations);
        }
        var property=Property(Container(Compilation(definition),definition),path);
        var row=RowTypes(property)[1];
        if(row.GetMembers(DatabaseSqlNames.SqlTableRulesField).OfType<IFieldSymbol>().SingleOrDefault()?.DeclaringSyntaxReferences.FirstOrDefault()
            ?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value:ArrayCreationExpressionSyntax { Initializer:{} initializers } }){
            var rule=initializers.Expressions.OfType<AnonymousObjectCreationExpressionSyntax>().Where(item=>
                Field(item,"Kind") is LiteralExpressionSyntax { Token.Value:"ForeignKey" })
                .Select(item=>Field(item,"Definition")).OfType<AnonymousObjectCreationExpressionSyntax>()
                .Select(item=>Field(item,"Name")).OfType<LiteralExpressionSyntax>().SingleOrDefault(item=>Equals(item.Token.Value,previous))
                ??throw new ManagementException("Unsupported","外部キーの名前を C# 宣言から特定できません。");
            return Replace(rule,Literal(name));
        }
        throw new ManagementException("Unsupported","外部キーの名前を C# 宣言から特定できません。");

        static ExpressionSyntax? Field(AnonymousObjectCreationExpressionSyntax value,string field)=>
            value.Initializers.SingleOrDefault(item=>item.NameEquals?.Name.Identifier.ValueText==field)?.Expression;
        Definition Replace(ExpressionSyntax expression,string replacement){
            var files=definition.Source.Files.Select(file=>file.Path==expression.SyntaxTree.FilePath
                ?file with{Text=file.Text.Remove(expression.SpanStart,expression.Span.Length).Insert(expression.SpanStart,replacement)}:file).ToArray();
            return definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
        }
    }
    internal static MigrationDefinition? RecoverTableMigration(Definition published,Definition draft){
        var beforeCompilation=Compilation(published);
        var afterCompilation=Compilation(draft);
        if(beforeCompilation.GetTypeByMetadataName(published.EntryType) is not{} before||
            afterCompilation.GetTypeByMetadataName(draft.EntryType) is not{} after){return null;}
        var oldTables=TableProperties(before);
        var newTables=TableProperties(after);
        var additions=newTables.Keys.Except(oldTables.Keys,StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if(additions.Count==0){return null;}
        var oldRows=UniqueManagedRowTypes(oldTables,before.ContainingNamespace.ToDisplayString());
        var newRows=UniqueManagedRowTypes(newTables,after.ContainingNamespace.ToDisplayString());
        var renames=new List<TableMigration>();
        foreach(var (row,source) in oldRows){
            if(!newTables.ContainsKey(source)&&newRows.TryGetValue(row,out var target)&&additions.Remove(target)){
                renames.Add(new(target,source,[],[]));
            }
        }
        return new(1,renames.ToArray(),[],additions.ToArray());

        static Dictionary<string,string> UniqueManagedRowTypes(Dictionary<string,IPropertySymbol> tables,string root){
            var prefix=root+".Tables.";
            return tables.Select(item=>(Path:item.Key,Row:((INamedTypeSymbol)item.Value.Type).TypeArguments[1]))
                .Where(item=>item.Row.TypeKind!=TypeKind.Error&&item.Row.DeclaringSyntaxReferences.Length>0)
                .Select(item=>(item.Path,Type:item.Row.ToDisplayString()))
                .Where(item=>item.Type.StartsWith(prefix,StringComparison.Ordinal))
                .GroupBy(item=>item.Type[prefix.Length..],StringComparer.Ordinal)
                .Where(group=>group.Count()==1)
                .ToDictionary(group=>group.Key,group=>group.Single().Path,StringComparer.Ordinal);
        }
    }
    internal static Definition CopyTable(Definition definition,string path,string name){
        var properties=TableProperties(Container(Compilation(definition),definition));
        var original=ReadTable(definition,path,properties[path],properties);
        var usedNames=properties.SelectMany(item=>ReadTable(definition,item.Key,item.Value,properties,validateEditor:false).ForeignKeys)
            .Select(static relation=>relation.Name).ToHashSet(StringComparer.Ordinal);
        var relations=original.ForeignKeys.Select(relation=>{
            var prefix=relation.Name+"_"+name;
            var candidate=prefix;
            for(var suffix=2;!usedNames.Add(candidate);suffix++){candidate=prefix+"_"+suffix;}
            return relation with{Name=candidate};
        }).ToArray();
        var columns=original.Columns.Select(column=>new ColumnDesign(column.Name,column.Type,column.PrimaryKey)).ToArray();
        return Apply(definition,new TableDesign(name,original.Schema,columns,relations){UsesRelation=original.UsesRelation});
    }
    private static TableDesign ReadTable(Definition definition,string path,IPropertySymbol property,Dictionary<string,IPropertySymbol> tables,bool validateEditor=true){
        var types=RowTypes(property);var keyNames=KeyColumns(types[1]);var keys=keyNames.ToHashSet(StringComparer.Ordinal);
        if(validateEditor&&keyNames.Length==0){throw new ManagementException("Unsupported","主キー([Key])の無い表はC#で編集してください。");}
        if(validateEditor&&!IsGeneratedTable(property)){
            var syntax=(PropertyDeclarationSyntax)property.DeclaringSyntaxReferences.Single().GetSyntax();
            if(!PartialTableDeclaration(syntax)){
                if(TableGetter(syntax) is not{} getter||getter.ArgumentList.Arguments[0].Expression is not SimpleLambdaExpressionSyntax lambda){throw new ManagementException("Unsupported","カスタム実装の表はC#で編集してください。");}
                if(!IsKeySelector(lambda,keyNames)){throw new ManagementException("Unsupported","計算を含むキーの定義はC#で編集してください。");}
            }
        }
        var existing=definition.Migration?.Tables.SingleOrDefault(table=>table.Target==path);
        var columns=Columns(types[1]).Select(item=>new ColumnDesign(item.Name,TypeName(item.Type),keys.Contains(item.Name),item.Name,existing?.Columns.SingleOrDefault(column=>column.Target==item.Name)?.Expression)).ToArray();
        // [外部キー/宣言] 子の行型の列に付けた [ForeignKey<参照先>]。相手の表は C# の経路、列は C# のメンバー名で持つ。
        var relations=DatabaseSqlNames.ForeignKeys(types[1]).Keys.Select(relation=>(relation,Target:tables.FirstOrDefault(item=>
                SymbolEqualityComparer.Default.Equals(RowTypes(item.Value)[1],relation.Referenced)).Key)).Where(static item=>item.Target is not null)
            .Select(item=>new ForeignKeyDesign(item.relation.Name??DatabaseSqlNames.ForeignKeyName(DatabaseSqlNames.TableName(property),DatabaseSqlNames.TableName(tables[item.Target!]),
                item.relation.Columns.Select(DatabaseSqlNames.Of)),item.Target!,item.relation.Columns.Select(static column=>column.Name).ToArray(),
                item.relation.ReferencedColumns.Select(static column=>column.Name).ToArray()){Parent=item.relation.Parent,Children=item.relation.Children,OnDelete=item.relation.OnDelete,OnUpdate=item.relation.OnUpdate}).ToArray();
        var split=path.LastIndexOf('.');
        var design=split<0?new TableDesign(path,"",columns,relations,path):new TableDesign(path[(split+1)..],path[..split],columns,relations,path);
        return design with{UsesRelation=property.Type.Name=="Relation"};
    }
    private static bool PartialTableDeclaration(PropertyDeclarationSyntax syntax)=>syntax.Modifiers.Any(SyntaxKind.PartialKeyword)&&
        syntax.AccessorList is{} accessors&&accessors.Accessors.All(accessor=>accessor.SemicolonToken.IsKind(SyntaxKind.SemicolonToken));
    internal static Definition RenameRelationshipTable(Definition definition,string path,string name){
        var design=Read(definition,path);
        if(name==design.Name){return definition;}
        if(IsGeneratedTable(Property(Container(Compilation(definition),definition),path))){
            definition=MaterializeTableProperty(definition,path);
        }
        return Apply(definition,design with{Name=name});
    }
    // [予約名] すべての入口がルートの入口を返す Database を持つので、表・スキーマ・ビュー・関数の名前に使えない(DB生成器の SDB002 と同じ)。
    private const string RootAccessName="Database";
    // [スキーマ/1段] スキーマ名は型名から決まり、型は <root>.Schemas に置く。入れ子のスキーマは型の置き場所が作れず、SQL Server にも無いので受け付けない。
    private static void SchemaName(string value){
        if(value.Length==0){return;}
        if(value.Contains('.')){throw new ManagementException("Validation","スキーマは1段だけです。入れ子のスキーマは作れません: "+value);}
        ObjectName(value);
    }
    private static void ObjectName(string value){Identifier(value);if(value==RootAccessName){throw new ManagementException("Validation","名前 Database は、入口からルートへ戻る Database と重なるので使えません。");}}
    private static void Identifier(string value){if(!SyntaxFacts.IsValidIdentifier(value)){throw new ManagementException("Validation","有効なC#識別子を入力してください: "+value);}}
    private static string Literal(string value)=>SyntaxFactory.Literal(value).Text;
    // [改行] Managerが作る断片は書き込み先のファイルの改行に合わせる。利用者の本文は書き換えない。
    private static string FileNewLine(SyntaxNode node)=>SourceNewLine.Of(node.SyntaxTree.GetText().ToString());
    /// <summary>Managerが作った断片(利用者の本文を含まないもの)の改行を、書き込み先のファイルの改行へそろえる。</summary>
    private static string GeneratedText(string generated,SyntaxNode target){var newLine=FileNewLine(target);return newLine==SourceNewLine.Default?generated:generated.Replace(SourceNewLine.Default,newLine,StringComparison.Ordinal);}
    private static (int Start,int Length,string Text) AppendMember(SyntaxNode owner,string member){
        var newLine=FileNewLine(owner);
        var source=owner.SyntaxTree.GetText();
        var line=source.Lines.GetLineFromPosition(owner.SpanStart);
        var indent=source.ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(line.Start,owner.SpanStart));
        if(!indent.AsSpan().Trim().IsEmpty){
            indent=new string(' ',4*owner.Ancestors().Count(node=>node is NamespaceDeclarationSyntax or TypeDeclarationSyntax or ExtensionBlockDeclarationSyntax));
        }
        var indented=string.Join(newLine,member.Trim().ReplaceLineEndings("\n").Split('\n')
            .Select(text=>indent+"    "+text));
        if(owner is TypeDeclarationSyntax type&&type.OpenBraceToken.RawKind==0&&type.SemicolonToken is{RawKind:>0,IsMissing:false} semicolon){
            return(semicolon.SpanStart,semicolon.Span.Length,"{"+newLine+indented+newLine+indent+"}");
        }
        var close=owner switch{
            NamespaceDeclarationSyntax ns=>ns.CloseBraceToken,
            ExtensionBlockDeclarationSyntax extension=>extension.CloseBraceToken,
            _=>((TypeDeclarationSyntax)owner).CloseBraceToken
        };
        if(close.RawKind==0||close.IsMissing){throw new ManagementException("Validation","宣言を追加する前に、クラスの閉じ括弧を確認してください。");}
        var previous=close.GetPreviousToken();
        var start=previous.Span.End;
        // コメントや指示は保持し、閉じ括弧の手前の余分な空白だけを置き換える。
        foreach(var trivia in previous.TrailingTrivia.Concat(close.LeadingTrivia)){
            if(!trivia.IsKind(SyntaxKind.WhitespaceTrivia)&&!trivia.IsKind(SyntaxKind.EndOfLineTrivia)){
                start=trivia.FullSpan.End;
            }
        }
        var separator=start>0&&source[start-1] is '\r' or '\n'?"":newLine;
        return(start,close.SpanStart-start,separator+indented+newLine+indent);
    }
    public static string[] Tables(Definition definition)=>TableProperties(Container(Compilation(definition),definition)).Keys.ToArray();
    private static Dictionary<string,IPropertySymbol> TableProperties(INamedTypeSymbol container,bool includeKeyless=false){
        var result=new Dictionary<string,IPropertySymbol>(StringComparer.Ordinal);
        var ancestors=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        Walk(container,"");
        return result;
        void Walk(INamedTypeSymbol type,string prefix){
            if(!ancestors.Add(type)){return;}
            try{
                foreach(var property in type.GetMembers().OfType<IPropertySymbol>()){
                    if(property.Type is not INamedTypeSymbol named){continue;}
                    if((named.Name is "Table" or "Relation")&&(named.TypeArguments.Length==2||includeKeyless&&named.TypeArguments.Length==1)){
                        if(!result.TryAdd(prefix+property.Name,property)){throw new ManagementException("Conflict","同名の表があります: "+prefix+property.Name);}
                    }else if(named.BaseType?.Name=="DatabaseSchema"){
                        Walk(named,prefix+property.Name+".");
                    }
                }
            }finally{ancestors.Remove(type);}
        }
    }
    private static Definition EnsureSchema(Definition definition,string schema){
        SchemaName(schema);
        var parts=schema.Split('.',StringSplitOptions.RemoveEmptyEntries);var path="";foreach(var part in parts){ObjectName(part);var compilation=Compilation(definition);var container=Container(compilation,definition);var owner=Owner(container,path);if(owner.GetMembers(part).Length>0){
                if(owner.GetMembers(part).OfType<IPropertySymbol>().SingleOrDefault()?.Type is not INamedTypeSymbol type||!IsSchemaType(type)){throw new ManagementException("Conflict","スキーマ名が既存オブジェクトと競合しています: "+part);}
                path=string.Join(".",new[]{path,part}.Where(value=>value.Length>0));continue;
            }
            var full=string.Join(".",new[]{path,part}.Where(value=>value.Length>0));var ns=container.ContainingNamespace.ToDisplayString();var typeNamespace=ns+".Schemas"+(path.Length==0?"":"."+path);var typeName=part;if(compilation.GetTypeByMetadataName(typeNamespace+"."+typeName) is not null){throw new ManagementException("Conflict","スキーマ型名が競合しています。");}
            var syntax=Declaration(owner);var receiver="this.Database";if(SymbolEqualityComparer.Default.Equals(owner,container)){receiver="this";}
            var text="public global::"+typeNamespace+"."+typeName+" "+part+"=>new("+receiver+");";var edit=AppendMember(syntax,text);var files=definition.Source.Files.Select(file=>{if(file.Path==syntax.SyntaxTree.FilePath){return file with{Text=file.Text.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text)};}return file;}).ToList();
            var fileName="Schemas/"+full+".cs";if(files.Any(file=>file.Path==fileName)){throw new ManagementException("Conflict","スキーマのソースファイルが既に存在します。");}
            var declaration="public sealed partial class "+typeName+"(global::Seamless.Database.DatabaseContainer db):global::Seamless.Database.DatabaseSchema(db){ }";
            definition=definition with{Source=definition.Source with{Files=files.ToArray()}};
            if(ManagedFilePath(definition) is{} managed){definition=AppendManagedDeclarations(definition,managed,ns,[],"namespace "+typeNamespace.Substring(ns.Length+1)+"{"+declaration+"}");}
            else{definition=definition with{Source=definition.Source with{Files=[..files,new(fileName,Format("namespace "+typeNamespace+";"+declaration))]}};}
            path=full;
        }return definition;
    }
    public static Definition Apply(Definition definition,TableDesign design){
        definition=EnsureSchema(definition,design.Schema);
        if(ManagedFilePath(definition) is not null){design=design with{Columns=design.Columns.Select(column=>column with{Type=ManagedColumnType(column.Type)}).ToArray()};}
        ObjectName(design.Name);SchemaName(design.Schema);if(design.Columns.Length==0||!design.Columns.Any(column=>column.PrimaryKey)||design.Columns.Select(column=>column.Name).Distinct().Count()!=design.Columns.Length){throw new ManagementException("Validation","列と主キーを指定し、列名の重複を解消してください。");}
        foreach(var column in design.Columns){Identifier(column.Name);if(SyntaxFactory.ParseTypeName(column.Type).ContainsDiagnostics){throw new ManagementException("Validation","列の型が不正です: "+column.Name);}if(column.PrimaryKey&&ExplicitNullableType(column.Type)){throw new ManagementException("Validation","主キーをNULL許容にはできません: "+column.Name);}}
        var compilation=Compilation(definition);var container=Container(compilation,definition);var edits=new List<(string File,int Start,int Length,string Text)>();var files=definition.Source.Files.ToList();var ns=container.ContainingNamespace.ToDisplayString();var owner=container;
        if(design.Schema.Length>0){owner=Owner(container,design.Schema);}
        IPropertySymbol? property=null;if(design.OriginalPath is not null){property=Property(container,design.OriginalPath);}if(owner.GetMembers(design.Name).Any(member=>!SymbolEqualityComparer.Default.Equals(member,property))){throw new ManagementException("Conflict","同名のオブジェクトがあります。");}
        string keyType,recordType;var shapeChanged=true;
        string? managedRow=null;
        var generatedTable=property is not null&&IsGeneratedTable(property);
        if(generatedTable&&design.OriginalPath!=design.Path){
            throw new ManagementException("Unsupported","Tablesの行の型だけで宣言した表の名前・所属は、C#で編集してください。");
        }
        // [外部キー/宣言] 外部キーは最後に子の行型の列へ書く(ApplyRelationships)。表のプロパティには書かない。
        var relationsChanged=design.ForeignKeys.Length>0||design.OriginalPath is not null&&Read(definition,design.OriginalPath).ForeignKeys.Length>0;
        if(property is not null){var types=RowTypes(property);keyType=KeyTypeSyntax(property);recordType=TypeName(types[1]);var original=Read(definition,design.OriginalPath!);shapeChanged=!original.Columns.Select(column=>(column.Name,column.Type,column.PrimaryKey)).SequenceEqual(design.Columns.Select(column=>(column.Name,column.Type,column.PrimaryKey)));
            if(shapeChanged){
                if(Tables(definition).Where(path=>path!=design.OriginalPath).Select(path=>RowTypes(Property(container,path))[1]).Any(other=>SymbolEqualityComparer.Default.Equals(other,types[1]))){throw new ManagementException("Unsupported","行型を他の表と共有しています。影響を確認してC#で編集してください。");}
                ReplaceFields(types[1],design.Columns);
            }
        }
        else{
            var prefix=design.Schema.Replace('.','_');if(prefix.Length>0){prefix+="_";}prefix+=design.Name;
            keyType="global::"+ns+".Keys."+prefix;recordType="global::"+ns+".Tables."+prefix;
            if(compilation.GetTypeByMetadataName(ns+".Keys."+prefix) is not null||compilation.GetTypeByMetadataName(ns+".Tables."+prefix) is not null){throw new ManagementException("Conflict","行・キー型が既に存在します。C#で型を指定してください。");}
            // 行の型だけを Tables に書き、主キーの列に [Key] を付ける。キーの型 Keys.<名前> は DB の生成器が作る。
            var row="public partial struct "+prefix+"{"+Fields(design.Columns)+"}";
            if(ManagedFilePath(definition) is not null){managedRow=row;}
            else{
                var fileName="Tables/"+prefix+".cs";
                if(files.Any(file=>file.Path==fileName)){throw new ManagementException("Conflict","表のソースファイルが既に存在します。");}
                files.Add(new(fileName,Format("using System;\nnamespace "+ns+".Tables{"+row+"}")));
            }
        }
        var attributes="";
        var kind=design.UsesRelation?"Relation":"Table";
        var setterSource=design.UsesRelation?"set=>AssignRelation(this."+design.Name+",value);":"";
        var declaration=attributes+"\npublic global::Seamless.Database."+kind+"<"+keyType+","+recordType+"> "+design.Name+
            "{get=>this."+kind+"<"+keyType+","+recordType+">(row=>row.Key);"+setterSource+"}\n";
        if(property is null||generatedTable&&design.UsesRelation){var type=Declaration(owner);var edit=AppendMember(type,declaration);edits.Add((type.SyntaxTree.FilePath,edit.Start,edit.Length,edit.Text));}
        else if(!generatedTable){var syntax=(PropertyDeclarationSyntax)property.DeclaringSyntaxReferences.Single().GetSyntax();
            var partial=PartialTableDeclaration(syntax);
            var originalFactory=TableGetter(syntax);
            if(shapeChanged&&!partial&&originalFactory is null){throw new ManagementException("Unsupported","カスタム実装の表はC#で編集してください。");}
            var generated=(PropertyDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(declaration)!;
            var original=Read(definition,design.OriginalPath!);
            var sameKind=original.UsesRelation==design.UsesRelation;
            if(sameKind&&original.Schema==design.Schema){generated=generated.WithType(syntax.Type);}
            if(partial){
                var accessors=syntax.AccessorList;
                if(!sameKind){
                    var declarationAccessors=generated.AccessorList!.Accessors.Select(accessor=>accessor.WithExpressionBody(null));
                    accessors=accessors!.WithAccessors(SyntaxFactory.List(declarationAccessors));
                }
                generated=generated.WithModifiers(syntax.Modifiers).WithAccessorList(accessors);
            }
            else if(sameKind&&!shapeChanged){
                var accessors=syntax.AccessorList;
                if(accessors?.Accessors.FirstOrDefault(accessor=>accessor.IsKind(SyntaxKind.SetAccessorDeclaration)) is{} setter){
                    accessors=accessors.ReplaceNode(setter,RenamedSetter(setter));
                }
                generated=generated.WithExpressionBody(syntax.ExpressionBody).WithAccessorList(accessors).WithSemicolonToken(syntax.SemicolonToken);
            }else if(sameKind&&syntax.AccessorList?.Accessors.FirstOrDefault(accessor=>accessor.IsKind(SyntaxKind.SetAccessorDeclaration)) is{} originalSetter){
                var accessors=generated.AccessorList!;
                generated=generated.WithAccessorList(accessors.WithAccessors(SyntaxFactory.List([accessors.Accessors[0],RenamedSetter(originalSetter)])));
            }
            if(!partial&&(!sameKind||shapeChanged)&&originalFactory is not null&&TableGetterExpression(syntax) is{} originalGetter
                &&originalGetter!=originalFactory&&TableGetter(generated) is{} newFactory){
                // 型が変わってもトリガー宣言を下書きに残し、ビルド時に Relation との組み合わせを検査する。
                var accessors=generated.AccessorList!;
                var getter=accessors.Accessors.First(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
                var chain=originalGetter.ReplaceNode(originalFactory,newFactory.WithTriviaFrom(originalFactory));
                generated=generated.WithAccessorList(accessors.ReplaceNode(getter,getter.WithExpressionBody(SyntaxFactory.ArrowExpressionClause(chain))));
            }
            AccessorDeclarationSyntax RenamedSetter(AccessorDeclarationSyntax setter){
                if(syntax.Identifier.ValueText==design.Name||setter.ExpressionBody?.Expression is not InvocationExpressionSyntax{
                    Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Assign",Expression:MemberAccessExpressionSyntax{Expression:ThisExpressionSyntax} receiver},
                    ArgumentList.Arguments:[{Expression:IdentifierNameSyntax{Identifier.ValueText:"value"}}]}||
                    receiver.Name.Identifier.ValueText!=syntax.Identifier.ValueText){return setter;}
                return setter.ReplaceNode(receiver.Name,SyntaxFactory.IdentifierName(generated.Identifier).WithTriviaFrom(receiver.Name));
            }
            var kept=syntax.AttributeLists.Select(list=>list.WithAttributes(SyntaxFactory.SeparatedList(list.Attributes.Where(attribute=>!attribute.Name.ToString().EndsWith("ForeignKey",StringComparison.Ordinal)&&!attribute.Name.ToString().EndsWith("ForeignKeyAttribute",StringComparison.Ordinal))))).Where(list=>list.Attributes.Count>0);
            generated=generated.WithAttributeLists(SyntaxFactory.List(kept.Concat(generated.AttributeLists)));
            if(original.Schema!=design.Schema){var targetOwner=Declaration(owner);edits.Add((syntax.SyntaxTree.FilePath,syntax.SpanStart,syntax.Span.Length,""));edits.Add((targetOwner.SyntaxTree.FilePath,targetOwner.CloseBraceToken.SpanStart,0,GeneratedText("\n"+generated.WithoutLeadingTrivia().WithoutTrailingTrivia().ToFullString()+"\n",targetOwner)));}
            else{edits.Add((syntax.SyntaxTree.FilePath,syntax.SpanStart,syntax.Span.Length,generated.WithoutLeadingTrivia().WithoutTrailingTrivia().ToFullString()));}
        }
        foreach(var group in edits.GroupBy(edit=>edit.File)){var index=files.FindIndex(file=>file.Path==group.Key);var text=files[index].Text;foreach(var edit in group.OrderByDescending(edit=>edit.Start)){text=text.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text);}files[index]=files[index] with{Text=text};}
        var migration=definition.Migration??new(1,[],[]);var mappings=migration.Tables.ToList();
        var newTables=(migration.NewTables??[]).ToList();if(design.OriginalPath is null){newTables.Add(design.Path);}else if(newTables.Remove(design.OriginalPath)){newTables.Add(design.Path);}
        if(design.OriginalPath is not null&&!(migration.NewTables??[]).Contains(design.OriginalPath)){
            var original=Read(definition,design.OriginalPath);var previous=mappings.SingleOrDefault(table=>table.Target==design.OriginalPath);mappings.RemoveAll(table=>table.Target==design.OriginalPath);
            var columns=design.Columns.Select(column=>{var old=previous?.Columns.SingleOrDefault(item=>item.Target==column.OriginalName);string? source=column.OriginalName;if(old is not null){source=old.Source;}return new ColumnMigration(column.Name,source,column.Expression);}).ToArray();
            var removed=(previous?.DroppedColumns??[]).Concat(original.Columns.Where(column=>!design.Columns.Any(next=>next.OriginalName==column.Name)).Select(column=>{var old=previous?.Columns.SingleOrDefault(item=>item.Target==column.Name);if(old is not null){return old.Source;}return column.Name;}).OfType<string>()).Distinct().ToArray();
            mappings.Add(new(design.Path,previous?.Source??design.OriginalPath,columns,removed));
        }
        var result=definition with{Source=definition.Source with{Files=files.ToArray(),Revision=Guid.NewGuid().ToString("N")},Migration=migration with{Tables=mappings.ToArray(),NewTables=newTables.ToArray()}};
        if(ManagedFilePath(result) is{} managedPath){
            result=MergeManagedTableNamespaces(result,managedPath,ns,managedRow);
        }
        if(relationsChanged){result=ApplyRelationships(result,design.Path,design.ForeignKeys);}
        return result;
        void ReplaceFields(INamedTypeSymbol type,ColumnDesign[] columns){
            var syntax=Declaration(type);var properties=syntax.Members.OfType<PropertyDeclarationSyntax>().ToArray();if(properties.Any(item=>item.ExpressionBody is not null||item.Initializer is not null)){throw new ManagementException("Unsupported","カスタムプロパティを持つ型はC#で編集してください。");}
            var members=syntax.Members.Where(member=>member is not PropertyDeclarationSyntax).ToList();foreach(var column in columns){var original=properties.SingleOrDefault(item=>item.Identifier.ValueText==column.OriginalName);if(original is null){members.Add(SyntaxFactory.ParseMemberDeclaration(Field(column))!);}else{members.Add(WithKeyAttribute(original.WithType(SyntaxFactory.ParseTypeName(column.Type).WithTriviaFrom(original.Type)).WithIdentifier(SyntaxFactory.Identifier(column.Name).WithTriviaFrom(original.Identifier)),column.PrimaryKey));}}
            edits.Add((syntax.SyntaxTree.FilePath,syntax.SpanStart,syntax.Span.Length,syntax.WithMembers(SyntaxFactory.List(members)).WithoutLeadingTrivia().WithoutTrailingTrivia().ToFullString()));
        }
    }
    private static string Fields(IEnumerable<ColumnDesign> columns)=>string.Join("\n",columns.Select(Field));
    private static ExpressionSyntax? TableGetterExpression(PropertyDeclarationSyntax property){
        var getter=property.AccessorList?.Accessors.FirstOrDefault(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
        return property.ExpressionBody?.Expression??getter?.ExpressionBody?.Expression??
            (getter?.Body?.Statements is [ReturnStatementSyntax returned]?returned.Expression:null);
    }
    private static InvocationExpressionSyntax? TableGetter(PropertyDeclarationSyntax property){
        var expression=TableGetterExpression(property);
        while(expression is InvocationExpressionSyntax{
            Expression:MemberAccessExpressionSyntax{Expression:var receiver,Name.Identifier.ValueText:"After" or "AfterInsert" or "AfterUpdate" or "AfterDelete"}}){
            expression=receiver;
        }
        return expression is InvocationExpressionSyntax{
            Expression:MemberAccessExpressionSyntax{Expression:ThisExpressionSyntax,Name:GenericNameSyntax{Identifier.ValueText:"Table" or "Relation"}},
            ArgumentList.Arguments.Count:1} factory?factory:null;
    }

    internal static TableTriggerDesign[] ReadTableTriggers(Definition definition,string path)=>
        TableTriggerDeclarations(definition,path).Select(static item=>item.Trigger).ToArray();

    internal static Definition SetTableTriggerEnabled(Definition definition,string path,TableTriggerDesign baseline,bool enabled){
        var matches=TableTriggerDeclarations(definition,path).Where(item=>item.Trigger.Name==baseline.Name).ToArray();
        if(matches is not [var match]||match.Trigger!=baseline){
            throw new ManagementException("Conflict","トリガーの宣言が変更されています。現在の定義を確認してください。");
        }
        if(baseline.Enabled==enabled){return definition;}
        var invocation=match.Invocation;
        var literal=SyntaxFactory.LiteralExpression(enabled?SyntaxKind.TrueLiteralExpression:SyntaxKind.FalseLiteralExpression);
        var changed=match.EnabledArgument is{} argument
            ?invocation.ReplaceNode(argument.Expression,literal.WithTriviaFrom(argument.Expression))
            :invocation.AddArgumentListArguments(SyntaxFactory.Argument(literal).WithNameColon(SyntaxFactory.NameColon("enabled")));
        var file=definition.Source.Files.Single(item=>item.Path==invocation.SyntaxTree.FilePath);
        var source=file.Text.Remove(invocation.SpanStart,invocation.Span.Length).Insert(invocation.SpanStart,changed.ToString());
        return ManagedDatabaseFiles.ReplaceFile(definition,file,source);
    }

    private static IEnumerable<(TableTriggerDesign Trigger,InvocationExpressionSyntax Invocation,ArgumentSyntax? EnabledArgument)>
        TableTriggerDeclarations(Definition definition,string path){
        var compilation=Compilation(definition);
        var property=Property(Container(compilation,definition),path);
        property=property.PartialImplementationPart??property;
        if(property.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax() is not PropertyDeclarationSyntax syntax||
            syntax.SyntaxTree.FilePath==GeneratedTablesPath||TableGetter(syntax)?.Expression is not
                MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Table"}){yield break;}
        var model=compilation.GetSemanticModel(syntax.SyntaxTree);
        var triggers=new List<(TableTriggerDesign,InvocationExpressionSyntax,ArgumentSyntax?)>();
        var expression=TableGetterExpression(syntax);
        while(expression is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Expression:var receiver}} invocation
            &&model.GetOperation(invocation) is IInvocationOperation call
            &&call.TargetMethod.ContainingType.OriginalDefinition.ToDisplayString() is "Seamless.Database.Table<TKey, TRecord>" or "Seamless.Database.Table<TRecord>"){
            var events=call.TargetMethod.Name switch{
                "AfterInsert"=>TriggerEvent.Insert,
                "AfterUpdate"=>TriggerEvent.Update,
                "AfterDelete"=>TriggerEvent.Delete,
                _=>call.Arguments.FirstOrDefault(static argument=>argument.Parameter?.Name=="events")?.Value.ConstantValue
                    is {HasValue:true,Value:int mask}?(TriggerEvent)mask:0
            };
            var state=call.Arguments.FirstOrDefault(static argument=>argument.Parameter?.Name=="enabled");
            if((int)events is >=1 and <=7&&(state is null||state.Value.ConstantValue is {HasValue:true,Value:bool})
                &&call.Arguments.FirstOrDefault(static argument=>argument.Parameter?.Name=="handler")?.Value
                    is IDelegateCreationOperation{Target:IMethodReferenceOperation reference}){
                triggers.Add((new(reference.Method.Name,events,state?.Value.ConstantValue.Value is not false),invocation,state?.Syntax as ArgumentSyntax));
            }
            expression=receiver;
        }
        for(var index=triggers.Count-1;index>=0;index--){yield return triggers[index];}
    }

    private static string ManagedColumnType(string type){
        var name=type.TrimEnd('?');
        return name is "Guid" or "DateTime" or "DateTimeOffset" or "DateOnly" or "TimeOnly" or "TimeSpan"
            ?"global::System."+type:type;
    }

    private static Definition MergeManagedTableNamespaces(Definition definition,string path,string ns,string? row){
        var file=definition.Source.Files.Single(item=>item.Path==path);
        var root=SyntaxFactory.ParseCompilationUnit(file.Text);
        var database=root.Members.OfType<NamespaceDeclarationSyntax>().SingleOrDefault(item=>item.Name.ToString()==ns&&
            item.Members.OfType<ClassDeclarationSyntax>().Any(type=>type.Identifier.ValueText==ContainerClassName));
        var flat=root.Members.OfType<NamespaceDeclarationSyntax>().Where(item=>item.Name.ToString()==ns+".Tables"&&IsGeneratedRows(item)).ToArray();
        if(database is null){
            return row is null?definition:AppendManagedDeclarations(definition,path,ns+".Tables",[],row);
        }
        var nested=database.Members.OfType<NamespaceDeclarationSyntax>().Where(item=>item.Name.ToString()=="Tables").ToArray();
        if(nested.Length>1||database.ContainsDirectives){
            return row is null?definition:AppendManagedDeclarations(definition,path,ns+".Tables",[],row);
        }
        if(flat.Length==0&&row is null){return definition;}
        var target=nested.SingleOrDefault();
        var additions=flat.SelectMany(block=>block.Members).Select(member=>member.ToFullString()).ToList();
        if(row is not null){additions.Add(row);}
        var text=string.Join("\n",additions.Select(FormatCompactSource));
        var edit=target is null?AppendMember(database,FormatCompactSource("namespace Tables{\n"+text+"\n}")):AppendMember(target,text);
        var changes=flat.Select(block=>(Start:block.FullSpan.Start,Length:block.FullSpan.Length,Text:"")).Append(edit);
        var source=file.Text;
        foreach(var change in changes.OrderByDescending(change=>change.Start)){
            source=source.Remove(change.Start,change.Length).Insert(change.Start,change.Text);
        }
        return ManagedDatabaseFiles.ReplaceFile(definition,file,source);

        static bool IsGeneratedRows(NamespaceDeclarationSyntax block)=>
            !block.ContainsDirectives&&
            block.WithMembers(default).DescendantTrivia().All(trivia=>trivia.IsKind(SyntaxKind.WhitespaceTrivia)||trivia.IsKind(SyntaxKind.EndOfLineTrivia))&&
            block.Externs.Count==0&&block.Usings.All(item=>item.ToString()=="using System;")&&
            block.Members.All(member=>member is StructDeclarationSyntax type&&type.Modifiers.Any(SyntaxKind.PartialKeyword)&&
                type.AttributeLists.Count==0&&type.BaseList is null&&type.TypeParameterList is null&&type.Members.All(field=>
                    field is PropertyDeclarationSyntax property&&property.Modifiers.Any(SyntaxKind.PartialKeyword)&&
                    property.ExpressionBody is null&&property.Initializer is null&&property.AccessorList is{} access&&
                    access.Accessors.All(accessor=>accessor.Body is null&&accessor.ExpressionBody is null)&&
                    IsQualified(property.Type)&&property.AttributeLists.SelectMany(list=>list.Attributes).All(attribute=>
                        attribute.Name.ToString()=="global::Seamless.Database.Key"&&attribute.ArgumentList is null)));

        static bool IsQualified(TypeSyntax type)=>type switch{
            PredefinedTypeSyntax=>true,
            ArrayTypeSyntax array=>IsQualified(array.ElementType),
            NullableTypeSyntax nullable=>IsQualified(nullable.ElementType),
            _=>type.ToString().StartsWith("global::",StringComparison.Ordinal)&&
                !type.DescendantNodesAndSelf().OfType<GenericNameSyntax>().Any()
        };
    }
    private static string Field(ColumnDesign column)=>(column.PrimaryKey?"[global::Seamless.Database.Key] ":"")+"public partial "+column.Type+" "+column.Name+"{get;}";
    // [主キー] 設計器は DB の生成器を通さずに読むので、キーの型(生成される Keys.<名前>)ではなく行の型の [Key] から主キーの列を読む。
    private static bool IsKeyAttribute(AttributeSyntax attribute)=>attribute.Name.ToString().Split('.').Last() is "Key" or "KeyAttribute";
    private static IPropertySymbol[] Columns(INamedTypeSymbol row)=>row.GetMembers().OfType<IPropertySymbol>().Where(item=>!item.IsStatic&&!item.IsIndexer&&item.DeclaredAccessibility==Accessibility.Public&&item.Name!="Key").ToArray();
    private static string[] KeyColumns(INamedTypeSymbol row)=>Columns(row).Where(property=>property.DeclaringSyntaxReferences.Select(reference=>reference.GetSyntax()).OfType<PropertyDeclarationSyntax>().Any(declaration=>declaration.AttributeLists.SelectMany(list=>list.Attributes).Any(IsKeyAttribute))).Select(property=>property.Name).ToArray();
    private static PropertyDeclarationSyntax WithKeyAttribute(PropertyDeclarationSyntax property,bool key){
        var lists=property.AttributeLists.Select(list=>list.WithAttributes(SyntaxFactory.SeparatedList(list.Attributes.Where(attribute=>!IsKeyAttribute(attribute))))).Where(list=>list.Attributes.Count>0).ToList();
        if(key){lists.Insert(0,SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::Seamless.Database.Key")))).WithTrailingTrivia(SyntaxFactory.Space));}
        if(lists.Count==0&&property.AttributeLists.Count==0){return property;}
        var trivia=property.GetLeadingTrivia();
        return property.WithoutLeadingTrivia().WithAttributeLists(SyntaxFactory.List(lists)).WithLeadingTrivia(trivia);
    }
    // キーの選び方：row=>row.Key、または主キーの列を宣言の順に並べた row=>new(row.A,…)。
    private static bool IsKeySelector(SimpleLambdaExpressionSyntax lambda,string[] keyNames){
        var parameter=lambda.Parameter.Identifier.ValueText;
        if(lambda.Body is MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax receiver,Name.Identifier.ValueText:"Key"}&&receiver.Identifier.ValueText==parameter){return true;}
        ArgumentListSyntax? arguments=null;if(lambda.Body is ImplicitObjectCreationExpressionSyntax implicitKey){arguments=implicitKey.ArgumentList;}else if(lambda.Body is ObjectCreationExpressionSyntax explicitKey){arguments=explicitKey.ArgumentList;}
        return arguments is not null&&arguments.Arguments.Count==keyNames.Length&&arguments.Arguments.Select((argument,index)=>argument.Expression is MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax owner} member&&owner.Identifier.ValueText==parameter&&member.Name.Identifier.ValueText==keyNames[index]).All(value=>value);
    }
    // 表のプロパティに書かれたキーの型(生成される型なので設計器からは解決できない)。
    private static string KeyTypeSyntax(IPropertySymbol property){
        var type=((PropertyDeclarationSyntax)property.DeclaringSyntaxReferences.Single().GetSyntax()).Type;
        var generic=type switch{GenericNameSyntax name=>name,QualifiedNameSyntax{Right:GenericNameSyntax name}=>name,AliasQualifiedNameSyntax{Name:GenericNameSyntax name}=>name,_=>null};
        if(generic is not{TypeArgumentList.Arguments.Count:2}){throw new ManagementException("Unsupported","この表はC#で編集してください。");}
        return generic.TypeArgumentList.Arguments[0].ToString();
    }
    private static string Format(string text)=>SyntaxFactory.ParseCompilationUnit(text).NormalizeWhitespace(eol:"\n").ToFullString()+"\n";
    public static Definition Remove(Definition definition,string path){
        var compilation=Compilation(definition);var container=Container(compilation,definition);var property=Property(container,path);
        var removals=new List<SyntaxNode>{TableDeclaration(property)};
        // 手書きの表の行の型が Tables にあると、DB の生成器がその行の型から表を作り直す(手順B 以降)。ほかの表が使っていなければ行の型も消す。
        if(!IsGeneratedTable(property)&&RowTypes(property)[1] is INamedTypeSymbol row&&IsTablesRecord(row,container)&&
            !Tables(definition).Where(other=>other!=path).Any(other=>SymbolEqualityComparer.Default.Equals(RowTypes(Property(container,other))[1],row))){
            removals.AddRange(row.DeclaringSyntaxReferences.Select(reference=>reference.GetSyntax()).Where(syntax=>definition.Source.Files.Any(file=>file.Path==syntax.SyntaxTree.FilePath)));
        }
        var files=definition.Source.Files.Select(file=>{
            var text=file.Text;var changed=false;
            foreach(var syntax in removals.Where(syntax=>syntax.SyntaxTree.FilePath==file.Path).OrderByDescending(syntax=>syntax.SpanStart)){text=text.Remove(syntax.SpanStart,syntax.Span.Length);changed=true;}
            // 行の型を消して型の宣言が残らないファイル(Tables/<名前>.cs など)はファイルごと消す(同じ名前で作り直せるように)。
            if(changed&&!SyntaxFactory.ParseCompilationUnit(text).DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Any()&&!SyntaxFactory.ParseCompilationUnit(text).DescendantNodes().OfType<DelegateDeclarationSyntax>().Any()){return null;}
            return file with{Text=text};
        }).OfType<SourceFile>().ToArray();
        var source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")};
        var migration=definition.Migration??new(1,[],[]);var prior=migration.Tables.SingleOrDefault(table=>table.Target==path);var dropped=migration.DroppedTables;
        if(!(migration.NewTables??[]).Contains(path)){dropped=dropped.Append(prior?.Source??path).Distinct().ToArray();}
        return definition with{Source=source,Migration=migration with{Tables=migration.Tables.Where(table=>table.Target!=path).ToArray(),DroppedTables=dropped,NewTables=(migration.NewTables??[]).Where(table=>table!=path).ToArray()}};
    }
    // 行の型が <根>.Tables の名前空間(またはその下)にあるか。手順B 以降、DB の生成器はこの行の型から表を作る。
    private static bool IsTablesRecord(INamedTypeSymbol row,INamedTypeSymbol container){
        var root=container.ContainingNamespace.ToDisplayString();var tables=root.Length==0?"Tables":root+".Tables";var ns=row.ContainingNamespace.ToDisplayString();
        return ns==tables||ns.StartsWith(tables+".",StringComparison.Ordinal);
    }
    // 表を表す宣言：手書きの表は表のプロパティ、生成される表は行の型の宣言。
    private static SyntaxNode TableDeclaration(IPropertySymbol property)=>IsGeneratedTable(property)?Declaration(RowTypes(property)[1]):property.DeclaringSyntaxReferences.Single().GetSyntax();
}
