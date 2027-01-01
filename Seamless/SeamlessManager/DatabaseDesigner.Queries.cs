using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management;

public enum DatabaseQueryKind{View,ScalarFunction,TableFunction,Property}
public sealed record ParameterDesign(string Name,string Type);
/// <summary>ビュー・関数の設計。<see cref="Body"/> は本体の文で、受け手(入口)は <c>q</c> で読む(例: <c>return q.Database.Orders.Where(o=&gt;o.Active).Select(o=&gt;new Views.Active(o.Id));</c>)。本体は return 文1つ(式1つ)。</summary>
public sealed record QueryDesign(string Name,string Schema,DatabaseQueryKind Kind,ColumnDesign[] Columns,ParameterDesign[] Parameters,string ReturnType,string Body,string? OriginalPath=null){
    public string Path=>string.Join(".",new[]{this.Schema,this.Name}.Where(value=>value.Length>0));
}

public static partial class DatabaseDesigner{
    private const string QueryReceiver="q";
    private const string SetTypePrefix="global::Seamless.Collections.ISet<";
    private const string RowsTypePrefix="global::System.Collections.Generic.IEnumerable<";
    private static string RowCollectionPrefix(bool allowsDuplicates){
        if(allowsDuplicates){return RowsTypePrefix;}else{return SetTypePrefix;}
    }

    // テーブル関数の戻り型(ISet<行> か IEnumerable<行>)の行の型。どちらの形でもなければ null。書いた名前だけを見る。
    // IEnumerable<T> の T が行の型かは宣言を見ないと分からないので、RequireSingleValue で確かめる。
    private static (string Element,bool AllowsDuplicates)? RowCollectionType(string type){
        var syntax=SyntaxFactory.ParseTypeName(type);
        if(syntax is QualifiedNameSyntax qualified){syntax=qualified.Right;}
        if(syntax is AliasQualifiedNameSyntax alias){syntax=alias.Name;}
        if(syntax is GenericNameSyntax{Identifier.ValueText:"ISet" or "IEnumerable",TypeArgumentList.Arguments.Count:1} rows){
            return (rows.TypeArgumentList.Arguments[0].ToString(),rows.Identifier.ValueText=="IEnumerable");
        }
        return null;
    }
    // 1つの値を返すはずのプロパティ・スカラー関数が、IEnumerable<行> のためにビュー・テーブル関数へ変わっていないかを、書き換えた後の分類で確かめる。
    private static Definition RequireSingleValue(Definition definition,string path,string returnType){
        if(RowCollectionType(returnType) is{AllowsDuplicates:true}&&FindQueryMember(Compilation(definition),definition,path) is{Kind:"View" or "TableFunction"}){
            throw new ManagementException("Validation","行の集まりではなく、1件の値の型を戻り型に指定してください。");
        }
        return definition;
    }
    public static CatalogObject[] Objects(Definition definition)=>ReadDatabaseStructure(definition).Objects;
    internal static (CatalogObject[] Objects,string[] Schemas) ReadDatabaseStructure(Definition definition,CSharpCompilation? input=null){
        var compilation=input??Compilation(definition);var container=Container(compilation,definition);
        var declarations=SourceStructure.Read(definition.Source).Objects;
        var relations=RelationalSourceObjects(definition).ToArray();
        var schemas=Schemas(container,declarations,relations);
        var objects=new Dictionary<string,CatalogObject>(StringComparer.Ordinal);
        var positions=new Dictionary<string,(int File,int Offset)>(StringComparer.Ordinal);
        var files=definition.Source.Files.Select((file,index)=>(file.Path,index)).ToDictionary(item=>item.Path,item=>item.index,StringComparer.Ordinal);
        void Remember(string path,string? file,int offset){
            if(file is not null&&files.TryGetValue(file,out var index)){positions[path]=(index,offset);}
        }
        var ancestors=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        // [共存] 手書きの表のプロパティが使う行の型は、DB の生成器が表のプロパティを作らないので、宣言だけの表として数えない。
        var handWritten=new HashSet<string>(StringComparer.Ordinal);
        Walk(container,"","");
        foreach(var item in declarations.Where(item=>item.Root==container.ContainingNamespace.ToDisplayString()&&item.Kind!="Views"&&!handWritten.Contains(item.Type))){
            var path=string.Join(".",new[]{item.Schema,item.Name}.Where(value=>value.Length>0));
            var entry=new CatalogObject(path,item.Name,item.Schema,"Table",item.Type);
            if(item.Kind=="Relations"){
                entry=entry with{UsesRelation=true,SourceDeclaration=(item.File,item.Start,item.Length)};
            }
            if(objects.TryAdd(path,entry)){Remember(path,item.File,item.Start);}
        }
        foreach(var query in QueryMembers(compilation,container,schemas)){
            if(objects.TryAdd(query.Path,new(query.Path,query.Member.Name,query.Schema,query.Kind,TypeName(query.Result)){
                Parameters=query.Member is IMethodSymbol method?method.Parameters.Select(parameter=>new CatalogField(parameter.Name,TypeName(parameter.Type))).ToArray():null,
                ReturnType=query.Kind is "ScalarFunction" or "TableFunction"&&query.Member is IMethodSymbol function?TypeName(function.ReturnType):null
            })){
                Remember(query.Path,query.Syntax.SyntaxTree.FilePath,query.Syntax.SpanStart);
            }
        }
        foreach(var query in relations){
            if(query.SourceDeclaration is{} source&&objects.TryAdd(query.Id,query)){Remember(query.Id,source.Path,source.Start);}
        }
        return (objects.Values.OrderBy(item=>positions.GetValueOrDefault(item.Id,(int.MaxValue,int.MaxValue))).ToArray(),schemas);

        void Walk(INamedTypeSymbol owner,string prefix,string schema){
            if(!ancestors.Add(owner)){return;}
            try{
                foreach(var member in owner.GetMembers().Where(member=>!member.IsStatic&&!member.IsImplicitlyDeclared)){
                    ITypeSymbol? result=null;
                    if(member is IPropertySymbol property){result=property.Type;}
                    else if(member is IMethodSymbol{MethodKind:MethodKind.Ordinary} method){result=method.ReturnType;}
                    if(result is not INamedTypeSymbol type){continue;}
                    var path=prefix+member.Name;
                    if(IsSchemaType(type)){Walk(type,path+".",path);continue;}
                    if(type.ContainingNamespace.ToDisplayString()!="Seamless.Database"){continue;}
                    // 取引を通さない表(db.X、Set<T>)は一覧と行のデータだけ。構造の編集は C# で行う。
                    // Relation は表(Kind は Table)として数え、印 UsesRelation で分ける(公開済みの目録と同じ)。
                    var kind=type.Name switch{"Table" or "Relation"=>"Table","Set"=>"Set",_=>null};
                    if(kind is null||type.TypeArguments.Length==0){continue;}
                    objects.Add(path,new(path,member.Name,schema,kind,TypeName(type.TypeArguments[^1])){UsesRelation=type.Name=="Relation"});
                    var declared=member is IPropertySymbol table&&IsGeneratedTable(table)?type.TypeArguments[^1]:member;
                    var location=declared.Locations.FirstOrDefault(value=>value.IsInSource);
                    Remember(path,location?.SourceTree?.FilePath,location?.SourceSpan.Start??0);
                    if(kind=="Table"){handWritten.Add(type.TypeArguments[^1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));}
                }
            }finally{ancestors.Remove(owner);}
        }
    }

    private static IEnumerable<CatalogObject> RelationalSourceObjects(Definition definition)=>
        ReadRelationalDeclarations(definition).Select(item=>item.Object);
    private static IEnumerable<(CatalogObject Object,SourceFile File,global::Shared.Database.Generation.RelationalDeclaration Declaration)> ReadRelationalDeclarations(Definition definition){
        foreach(var file in definition.Source.Files.Where(file=>SourceEditor.IsRelationalPath(file.Path))){
            var syntax=global::Shared.Database.Generation.RelationalParser.Parse(file.Text).File;
            if(syntax.Database is{} database&&database.Text!=definition.EntryType&&database.Text!=definition.EntryType.Split('.').Last()){continue;}
            foreach(var declaration in syntax.Declarations){
                var schema=declaration.Schema?.Text??"";
                var parts=declaration.Name.Parts;
                if(parts.Length>1&&string.Join(".",parts.Take(parts.Length-1).Select(part=>part.Name))!=schema){continue;}
                var name=parts[^1].Name;
                var kind="View";
                if(declaration.Body.Source is global::Shared.Database.Generation.RelationalScalarBody){kind="ScalarFunction";}
                else if(declaration.HasParameterList){kind="TableFunction";}
                yield return (new CatalogObject(QualifyRelation(schema,name),name,schema,kind,""){
                    UsesRelation=true,SourceDeclaration=(file.Path,declaration.Span.Start,declaration.Span.Length),
                    Parameters=declaration.HasParameterList?declaration.Parameters.Select(parameter=>new CatalogField(parameter.Name.Name,parameter.Type.Text)).ToArray():null
                },file,declaration);
            }
        }
    }
    internal static ObjectDefinitionPart? ReadRelationalMemberPart(Definition definition,CatalogObject target){
        var matches=RelationalSourceObjects(definition).Where(candidate=>candidate.Id==target.Id).Take(2).ToArray();
        if(matches.Length!=1||matches[0].SourceDeclaration is not{} location){return null;}
        var file=definition.Source.Files.Single(候補=>候補.Path==location.Path);
        return new(target.Id,"Member",location.Path,location.Start,location.Length,file.Text.Substring(location.Start,location.Length));
    }
    internal static (int Start,int Length)[] RelationalDeclarationRanges(string text)=>
        global::Shared.Database.Generation.RelationalParser.Parse(text).File.Declarations.Select(declaration=>(declaration.Span.Start,declaration.Span.Length)).ToArray();
    public static QueryDesign ReadQuery(Definition definition,string path){
        var compilation=Compilation(definition);
        var query=FindQueryMember(compilation,definition,path)??throw new ManagementException("NotFound","問い合わせがありません: "+path);
        var body=QueryBody(query);
        var kind=query.Kind switch{"View"=>DatabaseQueryKind.View,"TableFunction"=>DatabaseQueryKind.TableFunction,"Property"=>DatabaseQueryKind.Property,_=>DatabaseQueryKind.ScalarFunction};
        var columns=Array.Empty<ColumnDesign>();
        if(kind!=DatabaseQueryKind.ScalarFunction){columns=ReadEditableColumns(compilation,query.Result as INamedTypeSymbol,null,false);}
        var parameters=(query.Member as IMethodSymbol)?.Parameters.Select(parameter=>new ParameterDesign(parameter.Name,TypeName(parameter.Type))).ToArray()??[];
        var returnType=kind switch{DatabaseQueryKind.View=>"",DatabaseQueryKind.TableFunction=>RowCollectionPrefix(query.AllowsDuplicates)+TypeName(query.Result)+">",_=>TypeName(query.Result)};
        return new(query.Member.Name,query.Schema,kind,columns,parameters,returnType,body,path);
    }
    // 本体の文。式の本体は return 文として見せる。
    private static string QueryBody(QueryMember query){
        ArrowExpressionClauseSyntax? arrow=null;BlockSyntax? block=null;
        switch(query.Syntax){
            case PropertyDeclarationSyntax property:
                arrow=property.ExpressionBody;
                var getter=property.AccessorList?.Accessors.SingleOrDefault(static accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
                if(arrow is null){arrow=getter?.ExpressionBody;block=getter?.Body;}
                break;
            case MethodDeclarationSyntax method:arrow=method.ExpressionBody;block=method.Body;break;
        }
        if(block is not null){return block.SyntaxTree.GetText().ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(block.OpenBraceToken.Span.End,block.CloseBraceToken.SpanStart));}
        if(arrow is not null){
            var prefix="return ";if(arrow.Expression is ThrowExpressionSyntax){prefix="";}
            var text=arrow.SyntaxTree.GetText().ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(arrow.ArrowToken.Span.End,arrow.Expression.Span.End));
            return prefix+text+";";
        }
        throw new ManagementException("Unsupported","処理本体の形式を解釈できません。C#で編集してください。");
    }
    internal static Definition RemoveQuery(Definition definition,string path){
        var compilation=Compilation(definition);
        var query=FindQueryMember(compilation,definition,path)??throw new ManagementException("NotFound","問い合わせがありません: "+path);
        var declaration=query.Syntax;
        MemberDeclarationSyntax removal=declaration;
        if(declaration.Parent is ExtensionBlockDeclarationSyntax extension&&extension.Members.Count==1){
            removal=extension;
            if(extension.Parent is ClassDeclarationSyntax owner&&owner.Members.Count==1){removal=owner;}
        }
        var sourcePath=removal.SyntaxTree.FilePath;
        var sourceFile=definition.Source.Files.Single(file=>file.Path==sourcePath);
        var updatedText=sourceFile.Text.Remove(removal.SpanStart,removal.Span.Length);
        if(ManagedFilePath(definition)==sourcePath&&query.Result is INamedTypeSymbol managedRow&&
            managedRow.DeclaringSyntaxReferences is [var managedReference]&&managedReference.GetSyntax() is RecordDeclarationSyntax managedRecord&&
            managedRecord.SyntaxTree==removal.SyntaxTree&&
            OwnedQueryResultType(definition,query,Container(compilation,definition).ContainingNamespace.ToDisplayString()) is not null&&
            !UsesResultType(compilation,managedRow,managedRecord.SyntaxTree,removal,searchDeclarationFile:true)){
            MemberDeclarationSyntax obsolete=managedRecord;
            if(obsolete.Parent is ClassDeclarationSyntax{Members.Count:1} wrapper){obsolete=wrapper;}
            while(obsolete.Parent is NamespaceDeclarationSyntax{Members.Count:1} outer){obsolete=outer;}
            updatedText=sourceFile.Text;
            foreach(var node in new[]{removal,obsolete}.OrderByDescending(node=>node.SpanStart)){
                updatedText=updatedText.Remove(node.SpanStart,node.Span.Length);
            }
        }
        var removeFile=IsGeneratedQueryFile(path,sourcePath)&&IsEmptyQueryFile(updatedText);
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files
            .Where(file=>!removeFile||file.Path!=sourcePath)
            .Select(file=>file.Path==sourcePath?file with{Text=updatedText}:file).ToArray(),Revision=Guid.NewGuid().ToString("N")}};
        // 専用の結果型ファイルは、他のソースで参照されていない場合だけ片付ける。
        if(query.Kind is "View" or "TableFunction" or "Property"&&query.Result is INamedTypeSymbol row&&row.DeclaringSyntaxReferences is [var reference]&&reference.GetSyntax() is RecordDeclarationSyntax record){
            var folder=query.Kind switch{"View"=>"Views/","Property"=>"Properties/",_=>"Functions/"};
            var rowPath=folder+(query.Schema.Length==0?"":query.Schema.Replace('.','/')+"/")+row.Name+".cs";
            if(record.SyntaxTree.FilePath==rowPath&&IsDedicatedResultFile(record)&&
                !UsesResultType(compilation,row,record.SyntaxTree,removal)){
                definition=WithoutSourceFile(definition,rowPath);
            }
        }
        if(query.Kind=="View"){
            var ns=Container(compilation,definition).ContainingNamespace.ToDisplayString()+".Views";
            if(query.Schema.Length>0){ns+="."+query.Schema;}
            definition=RemoveUnusedStarterResult(definition,compilation,ns,"Views/"+path.Replace('.','/')+".cs",query.Member.Name,removal);
        }
        return definition;
    }

    public static Definition ApplyQuery(Definition definition,QueryDesign design)=>ApplyQuery(definition,design,formatBody:false);
    internal static Definition CreateStarterView(Definition definition,string name,string schema,Func<string,string> starterBody,Func<SourceSnapshot,CSharpCompilation>? compileSchema=null)=>
        ApplyQuery(ConsolidateManagedQueryNamespaces(definition,compileSchema),new(name,schema,DatabaseQueryKind.View,[new("Id","int",false)],[],"",starterBody(name)),formatBody:true,starterBody);

    internal static Definition ApplyQuery(Definition definition,QueryDesign design,bool formatBody)=>ApplyQuery(definition,design,formatBody,null);
    internal static Definition ApplyQuery(Definition definition,QueryDesign design,bool formatBody,Func<string,string>? starterBody){
        ObjectName(design.Name);SchemaName(design.Schema);
        if(!Enum.IsDefined(design.Kind)||SyntaxFactory.ParseStatement("{\n"+design.Body+"\n}").ContainsDiagnostics){throw new ManagementException("Validation","処理本体のC#構文を確認してください。");}
        // [本体] FLinq は本体が式1つ(return 文1つ)のビュー・関数だけを呼び出し側へ展開し、展開できなければコンパイルエラー(FLINQ007)にする。
        // 入力の時点で同じ形を求める。新しく作るときの仮の本体(throw 文1つ)は書き換える前の形として認める。
        if(((BlockSyntax)SyntaxFactory.ParseStatement("{\n"+design.Body+"\n}")).Statements is not [ReturnStatementSyntax{Expression:not null} or ThrowStatementSyntax]){
            throw new ManagementException("Validation","ビュー・関数の本体は return 文1つ(式1つ)にしてください。FLinq が呼び出し側へ展開します。");
        }
        if(design.Parameters.Select(parameter=>parameter.Name).Distinct(StringComparer.Ordinal).Count()!=design.Parameters.Length){throw new ManagementException("Validation","引数名が重複しています。");}
        foreach(var parameter in design.Parameters){Identifier(parameter.Name);if(parameter.Name==QueryReceiver||SyntaxFactory.ParseTypeName(parameter.Type).ContainsDiagnostics){throw new ManagementException("Validation","引数の名前または型を確認してください。");}}
        if((design.Kind is DatabaseQueryKind.View or DatabaseQueryKind.Property)&&design.Parameters.Length>0){throw new ManagementException("Validation","ビューには引数を指定できません。");}
        if(design.Kind is DatabaseQueryKind.View or DatabaseQueryKind.TableFunction||design.Kind==DatabaseQueryKind.Property&&design.Columns.Length>0){
            if(design.Columns.Length==0||design.Columns.Select(column=>column.Name).Distinct(StringComparer.Ordinal).Count()!=design.Columns.Length){throw new ManagementException("Validation","重複しない結果列を指定してください。");}
            foreach(var column in design.Columns){Identifier(column.Name);if(SyntaxFactory.ParseTypeName(column.Type).ContainsDiagnostics){throw new ManagementException("Validation","結果列の名前または型を確認してください。");}}
        }else if(SyntaxFactory.ParseTypeName(design.ReturnType).ContainsDiagnostics||RowCollectionType(design.ReturnType) is{AllowsDuplicates:false}){throw new ManagementException("Validation","戻り型を確認してください。");}
        if(design.OriginalPath is not null){
            var previous=ReadQuery(definition,design.OriginalPath);
            if((previous.Kind==DatabaseQueryKind.View)!=(design.Kind==DatabaseQueryKind.View)){throw new ManagementException("Conflict","ビューと関数の種類は変更できません。");}
            if(design.OriginalPath!=design.Path){throw new ManagementException("Unsupported","問い合わせの名前・所属先の変更はC#で編集してください。");}
            if(previous.Kind!=design.Kind){throw new ManagementException("Unsupported","関数の種類の変更はC#で編集してください。");}
            return UpdateExistingQuery(definition,previous,design);
        }
        var compilation=Compilation(definition);var container=Container(compilation,definition);var owner=Owner(container,design.Schema);
        if(Objects(definition).Any(item=>item.Id==design.Path)||owner.GetMembers(design.Name).Length>0||design.Schema.Length==0&&Schemas(definition).Contains(design.Name,StringComparer.Ordinal)){
            throw new ManagementException("Conflict","同じ所属先に同名のスキーマまたはオブジェクトがあります。");
        }
        var ns=container.ContainingNamespace.ToDisplayString();
        // ビューの行型は Views.<スキーマ>、テーブル関数の行型は Functions のスキーマクラスに置く。
        var rowNamespace=ns+(design.Kind==DatabaseQueryKind.Property?".Properties":".Views");
        var rowClass=design.Kind==DatabaseQueryKind.TableFunction?FunctionResultClass(compilation,ns,design.Schema,design.Name):null;
        if(rowClass is not null){rowNamespace=ns+".Functions";}
        else if(design.Schema.Length>0){rowNamespace+="."+design.Schema;}
        var folder=design.Kind switch{DatabaseQueryKind.TableFunction=>"Functions/",DatabaseQueryKind.Property=>"Properties/",_=>"Views/"};if(design.Schema.Length>0){folder+=design.Schema+"/";}
        var queryFile=QueryFileStem(design.Path)+".cs";
        if(starterBody is not null){
            if(definition.Source.Files.FirstOrDefault(file=>file.Path.Equals(queryFile,StringComparison.OrdinalIgnoreCase)) is{} existing){
                if(!IsEmptyQueryFile(existing.Text)){
                    throw new ManagementException("Conflict","別の宣言や記述があるため、ビューのソースファイルを作成できません: "+existing.Path);
                }
                definition=WithoutSourceFile(definition,existing.Path);
            }
            var cleaned=RemoveUnusedStarterResult(definition,compilation,rowNamespace,folder+design.Name+".cs",design.Name);
            if(cleaned!=definition){definition=cleaned;compilation=Compilation(definition);}
        }
        var resultType=design.ReturnType;
        var allowsDuplicates=false;
        var queryBody=design.Body;
        string[] usings=["global::System.Linq","global::Seamless.Linq"];
        if(design.Kind is DatabaseQueryKind.View or DatabaseQueryKind.TableFunction||design.Kind==DatabaseQueryKind.Property&&design.Columns.Length>0){
            var qualifyViewResult=design.Kind==DatabaseQueryKind.View&&ManagedFilePath(definition) is not null;
            if(!qualifyViewResult&&rowClass is null){usings=[..usings,"global::"+rowNamespace];}
            var rowName=design.Name;
            if(starterBody is not null){
                rowName=AvailableQueryResultName(definition,compilation,rowNamespace,folder,rowName);
            }
            if(design.Kind==DatabaseQueryKind.TableFunction){
                var collection=RowCollectionType(design.ReturnType)??throw new ManagementException("Validation","テーブル関数の戻り型は ISet<行> または IEnumerable<行> にしてください。");
                allowsDuplicates=collection.AllowsDuplicates;
                rowName=SyntaxFactory.ParseTypeName(collection.Element).GetLastToken().ValueText;Identifier(rowName);
                if(rowName!=design.Name){usings=[..usings,"static global::"+rowNamespace+".@"+rowClass];}
            }
            var row="public readonly record struct @"+rowName+"("+string.Join(",",design.Columns.Select(column=>column.Type+" @"+column.Name))+");";
            var qualified="global::"+rowNamespace+(rowClass is null?"":".@"+rowClass)+".@"+rowName;
            if(starterBody is not null){queryBody=starterBody(qualifyViewResult?qualified:rowName);}
            if(rowClass is not null){
                definition=WriteNewFile(definition,folder+rowName+".cs",[],rowNamespace,"public static partial class @"+rowClass+"{\n"+row+"\n}");
            }else if(qualifyViewResult){
                definition=WriteNewFile(definition,folder+rowName+".cs",[],rowNamespace,row);
            }else{
                definition=WriteNewFile(definition,folder+rowName+".cs",["System.Linq"],rowNamespace,row);
            }
            resultType=design.Kind==DatabaseQueryKind.Property?qualified:RowCollectionPrefix(allowsDuplicates)+qualified+">";
        }
        var standaloneProperty=design.Kind==DatabaseQueryKind.Property;
        var receiver=design.Schema.Length>0?"global::"+ns+"."+ScopedReaderName(design.Schema)
            :"global::"+(standaloneProperty?container.ToDisplayString():ns)+".IReader";
        var newLine=SourceNewLine.Default;
        const string bodyMarker="__SeamlessQueryBody__();";
        var body=formatBody?queryBody:bodyMarker;
        string member;
        if(design.Kind is DatabaseQueryKind.View or DatabaseQueryKind.Property){member="public "+resultType+" @"+design.Name+"{get{"+newLine+body+newLine+"}}";}
        else{member="public "+resultType+" @"+design.Name+"("+string.Join(",",design.Parameters.Select(parameter=>parameter.Type+" @"+parameter.Name))+"){"+newLine+body+newLine+"}";}
        var queriesClass=standaloneProperty?container.Name+(design.Schema.Length==0?"":"_"+design.Schema.Replace('.','_'))+"Queries"
            :QuerySchemaClass(design.Schema,design.Name);
        var queries="public static partial class @"+queriesClass+"{"+newLine+"extension("+receiver+" "+QueryReceiver+"){"+newLine+member+newLine+"}"+newLine+"}";
        if(standaloneProperty){return Checked(WriteNewFile(definition,queryFile,usings,ns,queries,formatBody?null:(bodyMarker,queryBody)));}
        var extensions="namespace @Extensions{"+newLine+string.Concat(usings.Select(item=>"using "+item+";"+newLine))+queries+newLine+"}";
        return Checked(WriteNewFile(definition,queryFile,[],ns,extensions,formatBody?null:(bodyMarker,queryBody)));

        Definition Checked(Definition created){
            if(design.Kind is DatabaseQueryKind.ScalarFunction or DatabaseQueryKind.Property){return RequireSingleValue(created,design.Path,resultType);}
            return created;
        }
    }
    private static Definition WithoutSourceFile(Definition definition,string path)=>
        definition with{Source=definition.Source with{Files=definition.Source.Files.Where(file=>file.Path!=path).ToArray()}};
    private static bool IsEmptyQueryFile(string text){
        var root=SyntaxFactory.ParseCompilationUnit(text);
        return CanDiscardFile(root)&&root.DescendantNodes().OfType<MemberDeclarationSyntax>().All(node=>node is BaseNamespaceDeclarationSyntax);
    }
    private static bool CanDiscardFile(CompilationUnitSyntax root)=>!root.ContainsDiagnostics&&root.AttributeLists.Count==0&&
        root.DescendantNodes().OfType<UsingDirectiveSyntax>().All(node=>node.GlobalKeyword.RawKind==0)&&
        root.DescendantTrivia().All(trivia=>trivia.IsKind(SyntaxKind.WhitespaceTrivia)||trivia.IsKind(SyntaxKind.EndOfLineTrivia));
    private static bool IsDedicatedResultFile(RecordDeclarationSyntax record){
        var root=(CompilationUnitSyntax)record.SyntaxTree.GetRoot();
        return CanDiscardFile(root)&&root.DescendantNodes().OfType<MemberDeclarationSyntax>().All(member=>
            member is BaseNamespaceDeclarationSyntax||member==record||
            member==record.Parent&&member is ClassDeclarationSyntax wrapper&&wrapper.Modifiers.Any(SyntaxKind.PartialKeyword));
    }
    private static Definition RemoveUnusedStarterResult(Definition definition,CSharpCompilation compilation,string ns,string path,string name,MemberDeclarationSyntax? removal=null){
        if(!definition.Source.Files.Any(file=>file.Path==path)||
            compilation.GetTypeByMetadataName(ns+"."+name) is not{TypeKind:TypeKind.Struct,IsRecord:true,IsReadOnly:true} row||
            row.DeclaringSyntaxReferences is not [var reference]||reference.GetSyntax() is not RecordDeclarationSyntax record||
            record.SyntaxTree.FilePath!=path||record is not{ParameterList.Parameters.Count:>0,Members.Count:0,BaseList:null,TypeParameterList:null,AttributeLists.Count:0}||
            record.ParameterList.Parameters.Any(parameter=>parameter.Modifiers.Count>0||parameter.AttributeLists.Count>0||parameter.Default is not null)){
            return definition;
        }
        if(!IsDedicatedResultFile(record)||UsesResultType(compilation,row,record.SyntaxTree,removal)){
            return definition;
        }
        return WithoutSourceFile(definition,path);
    }
    private static bool UsesResultType(CSharpCompilation compilation,INamedTypeSymbol row,SyntaxTree declaration,MemberDeclarationSyntax? removal,bool searchDeclarationFile=false){
        foreach(var tree in compilation.SyntaxTrees){
            if(tree==declaration&&!searchDeclarationFile){continue;}
            var model=compilation.GetSemanticModel(tree);
            foreach(var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()){
                if(name.Identifier.ValueText!=row.Name||tree==removal?.SyntaxTree&&removal.Span.Contains(name.Span)){continue;}
                // q.v はビューの参照。型を指す Views.v や、解決できない型名は残す。
                if(name.Parent is MemberAccessExpressionSyntax access&&access.Name==name&&
                    model.GetSymbolInfo(access.Expression).Symbol is IParameterSymbol or ILocalSymbol){continue;}
                var symbol=model.GetSymbolInfo(name).Symbol;
                if(symbol is null||SymbolEqualityComparer.Default.Equals(symbol,row)){return true;}
            }
        }
        return false;
    }
    private static string QueryFileStem(string path)=>"Queries/"+path.Replace('.','/');
    private static bool IsGeneratedQueryFile(string path,string sourcePath){
        var stem=QueryFileStem(path);
        if(sourcePath==stem+".cs"){return true;}
        return sourcePath.StartsWith(stem+".",StringComparison.Ordinal)&&sourcePath.EndsWith(".cs",StringComparison.Ordinal)
            &&int.TryParse(sourcePath.AsSpan(stem.Length+1,sourcePath.Length-stem.Length-4),out var suffix)&&suffix>=2;
    }
    private static string AvailableQueryResultName(Definition definition,CSharpCompilation compilation,string ns,string folder,string prefix,string metadataSeparator="."){
        var name=prefix;
        for(var suffix=2;definition.Source.Files.Any(file=>file.Path.Equals(folder+name+".cs",StringComparison.OrdinalIgnoreCase))
            ||compilation.GetTypeByMetadataName(ns+metadataSeparator+name) is not null;suffix++){
            name=prefix+suffix;
        }
        return name;
    }
    private static string QuerySchemaClass(string schema,string member){
        var name=schema.Length==0?"Root":schema.Replace('.','_');
        return name==member?name+"_":name;
    }
    private static string FunctionResultClass(CSharpCompilation compilation,string rootNamespace,string schema,string member){
        var name=QuerySchemaClass(schema,member);
        var functions=compilation.Assembly.GlobalNamespace;
        foreach(var part in (rootNamespace+".Functions").Split('.')){
            if(functions.GetNamespaceMembers().FirstOrDefault(item=>item.Name==part) is not{} next){return name;}
            functions=next;
        }
        while(functions.GetNamespaceMembers().Any(item=>item.Name==name)||
            functions.GetTypeMembers(name).Any(item=>!item.IsStatic||item.DeclaringSyntaxReferences.Any(reference=>
                reference.GetSyntax() is not ClassDeclarationSyntax syntax||!syntax.Modifiers.Any(SyntaxKind.PartialKeyword)))){name+="_";}
        return name;
    }
    private static Definition UpdateExistingQuery(Definition definition,QueryDesign previous,QueryDesign design){
        var target=Objects(definition).Single(item=>item.Id==previous.Path);var baseline=ReadObjectDefinition(definition,target);
        var returnType=design.ReturnType;if(design.Kind==DatabaseQueryKind.View){returnType=baseline.ReturnType;}
        var updated=definition;
        if(!baseline.Columns.Select(column=>(column.Name,column.Type)).SequenceEqual(design.Columns.Select(column=>(column.Name,column.Type)))||!baseline.Parameters.SequenceEqual(design.Parameters)||baseline.ReturnType!=returnType){
            var edit=ApplyObjectStructure(definition,baseline,design.Columns,design.Parameters,returnType);
            if(!edit.Succeeded){throw new ManagementException("Validation",string.Join("\n",edit.Diagnostics.Select(diagnostic=>diagnostic.Message)));}
            updated=edit.Definition!;
        }
        if(previous.Body==design.Body){return updated;}
        var query=FindQueryMember(Compilation(updated),updated,design.Path)??throw new ManagementException("Conflict","問い合わせの宣言が変更されています。");
        var newLine=SourceNewLine.Of(updated.Source.Files.Single(item=>item.Path==query.Syntax.SyntaxTree.FilePath).Text);
        var block=(BlockSyntax)SyntaxFactory.ParseStatement("{"+newLine+design.Body+newLine+"}");
        MemberDeclarationSyntax replaced=query.Syntax switch{
            PropertyDeclarationSyntax property=>property.WithExpressionBody(null).WithSemicolonToken(default)
                .WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.SingletonList(SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration,block)))),
            MethodDeclarationSyntax method=>method.WithExpressionBody(null).WithSemicolonToken(default).WithBody(block),
            _=>throw new ManagementException("Unsupported","処理本体の形式を解釈できません。C#で編集してください。")
        };
        var syntax=query.Syntax;
        var source=SourceEditor.Replace(updated.Source,syntax.SyntaxTree.FilePath,syntax.SpanStart,syntax.Span.Length,replaced.WithoutLeadingTrivia().WithoutTrailingTrivia().ToFullString());
        return updated with{Source=source};
    }
    // 新しいファイルはLFで作る。AppendLineはWindowsでCRLFとなり、同じ定義でもOSごとにソースと成果物のハッシュが変わる。
    private static Definition WriteNewFile(Definition definition,string path,string[] usings,string ns,string text,(string Marker,string Body)? body=null){
        if(definition.Source.Files.Any(file=>file.Path==path)){throw new ManagementException("Conflict","ソースファイルが既にあります: "+path);}
        var newLine=SourceNewLine.Default;
        var builder=new System.Text.StringBuilder();
        var managed=ManagedFilePath(definition);
        if(managed is null){foreach(var item in usings){builder.Append("using ").Append(item).Append(';').Append(newLine);}}
        var parts=ns.Split('.',StringSplitOptions.RemoveEmptyEntries);
        foreach(var part in parts){builder.Append("namespace @").Append(part).Append('{').Append(newLine);}
        if(managed is not null){foreach(var item in usings){builder.Append("using ").Append(item).Append(';').Append(newLine);}}
        builder.Append(text).Append(newLine);foreach(var _ in parts){builder.Append('}').Append(newLine);}
        var source=FormatCompactSource(builder.ToString());
        if(body is{} replacement){source=source.Replace(replacement.Marker,replacement.Body,StringComparison.Ordinal);}
        if(managed is not null){
            definition=ConsolidateManagedQueryNamespaces(definition);
            return InsertManagedQueryNamespace(definition,managed,source)??AppendManagedSource(definition,managed,source);
        }
        return definition with{Source=definition.Source with{Files=[..definition.Source.Files,new(path,source)]}};
    }

    private static Definition ConsolidateManagedQueryNamespaces(Definition definition,Func<SourceSnapshot,CSharpCompilation>? compileSchema=null){
        if(ManagedFilePath(definition) is not{} path){return definition;}
        var file=definition.Source.Files.Single(item=>item.Path==path);
        var text=file.Text;
        while(true){
            var root=SyntaxFactory.ParseCompilationUnit(text);
            var destination=ManagedQueryRoot(root,definition);
            if(destination is null){break;}
            string? merged=null;
            foreach(var block in root.Members.OfType<NamespaceDeclarationSyntax>()){
                if(block==destination||NamespaceName(block)!=NamespaceName(destination)||!IsQueryNamespaceBlock(block)){continue;}
                merged=MergeManagedQueryNamespace(text,destination,block,existing:true);
                if(merged is null&&compileSchema is not null){merged=MergeLegacyLinqNamespace(definition,file with{Text=text},destination,block,compileSchema);}
                if(merged is not null){break;}
            }
            if(merged is null){break;}
            text=merged;
        }
        if(text==file.Text){return definition;}
        return ManagedDatabaseFiles.ReplaceFile(definition,file,text);
    }

    private static Definition? InsertManagedQueryNamespace(Definition definition,string path,string source){
        var file=definition.Source.Files.Single(item=>item.Path==path);
        var root=SyntaxFactory.ParseCompilationUnit(file.Text);
        var destination=ManagedQueryRoot(root,definition);
        if(destination is null||SyntaxFactory.ParseCompilationUnit(source).Members is not [NamespaceDeclarationSyntax block]||
            NamespaceName(block)!=NamespaceName(destination)){return null;}
        var text=MergeManagedQueryNamespace(file.Text,destination,block,existing:false);
        if(text is null){return null;}
        return ManagedDatabaseFiles.ReplaceFile(definition,file,text);
    }

    private static NamespaceDeclarationSyntax? ManagedQueryRoot(CompilationUnitSyntax root,Definition definition){
        if(root.ContainsDiagnostics||root.DescendantTrivia().Any(trivia=>trivia.IsDirective&&
            trivia.GetStructure() is not (NullableDirectiveTriviaSyntax or PragmaWarningDirectiveTriviaSyntax))){return null;}
        var ns=definition.EntryType[..definition.EntryType.LastIndexOf('.')];
        var container=definition.EntryType[(definition.EntryType.LastIndexOf('.')+1)..];
        var matches=root.Members.OfType<NamespaceDeclarationSyntax>().Where(block=>NamespaceName(block)==ns&&
            block.Members.OfType<ClassDeclarationSyntax>().Any(type=>type.Identifier.ValueText==container)).Take(2).ToArray();
        if(matches.Length==1){return matches[0];}
        return null;
    }

    private static string? MergeManagedQueryNamespace(string text,NamespaceDeclarationSyntax destination,NamespaceDeclarationSyntax block,bool existing,bool mergeLinqImports=false){
        var original=block;
        // 既存のコードを移すときは、すべての外側の using の有効範囲を一致させる。
        // 新規の結果型は、生成先のDB名前空間の内側に置く。
        if(!mergeLinqImports&&!SameNamespaceImports(destination,block)&&(existing||block.Usings.Count!=0||block.Externs.Count!=0||
            block.Members.Any(item=>item is not NamespaceDeclarationSyntax))){return null;}
        while(block.Members is [NamespaceDeclarationSyntax child]){
            var matching=destination.Members.OfType<NamespaceDeclarationSyntax>()
                .FirstOrDefault(item=>NamespaceName(item)==NamespaceName(child)&&SameNamespaceImports(item,child));
            if(matching is null){break;}
            if(!OnlyWhitespaceOutsideMembers(child)){break;}
            destination=matching;
            block=child;
        }
        if(block.ContainsDiagnostics||block.ContainsDirectives||block.Members.Count==0||
            block.Members.SelectMany(item=>item.DescendantTokens()).Any(token=>token.Text.Contains('\n')||token.Text.Contains('\r'))){return null;}
        SyntaxNode insertionTarget=destination;
        IEnumerable<MemberDeclarationSyntax> additions=block.Members;
        if(!existing&&NamespaceName(destination) is "Extensions" or "Functions"&&
            block.Members is [ClassDeclarationSyntax partial]&&
            destination.Members.OfType<ClassDeclarationSyntax>().FirstOrDefault(type=>type.Identifier.ValueText==partial.Identifier.ValueText) is{} target&&
            target.Modifiers.Any(SyntaxKind.PartialKeyword)){
            insertionTarget=target;
            additions=partial.Members;
            if(partial.Members is [ExtensionBlockDeclarationSyntax{ParameterList:{} parameters} extension]&&
                target.Members.OfType<ExtensionBlockDeclarationSyntax>().FirstOrDefault(existingExtension=>
                    existingExtension.ParameterList is{} existingParameters&&existingParameters.DescendantTokens().Select(token=>token.ValueText)
                        .SequenceEqual(parameters.DescendantTokens().Select(token=>token.ValueText))) is{} existingExtension){
                insertionTarget=existingExtension;
                additions=extension.Members;
            }
        }
        var snippet=string.Join("\n",additions.Select(member=>insertionTarget is NamespaceDeclarationSyntax
            ?FormatCompactSource(member.ToFullString()).TrimEnd()
            :RelativeMemberText(member)));
        var insertion=AppendMember(insertionTarget,snippet);
        if(!existing){return text.Remove(insertion.Start,insertion.Length).Insert(insertion.Start,insertion.Text);}
        var edits=new[]{insertion,(Start:original.FullSpan.Start,Length:original.FullSpan.Length,Text:"")};
        foreach(var edit in edits.OrderByDescending(edit=>edit.Start)){text=text.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text);}
        return text;
    }

    private static string RelativeMemberText(MemberDeclarationSyntax member){
        var text=member.SyntaxTree.GetText();
        var line=text.Lines.GetLineFromPosition(member.SpanStart);
        var indentation=text.ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(line.Start,member.SpanStart));
        var source=member.ToFullString().ReplaceLineEndings("\n").TrimEnd();
        if(indentation.Any(character=>!char.IsWhiteSpace(character))){return source;}
        return string.Join("\n",source.Split('\n').Select(part=>part.StartsWith(indentation,StringComparison.Ordinal)
            ?part[indentation.Length..]:part));
    }

    private static string? MergeLegacyLinqNamespace(Definition definition,SourceFile file,NamespaceDeclarationSyntax destination,NamespaceDeclarationSyntax block,Func<SourceSnapshot,CSharpCompilation> compileSchema){
        if(block.Members.Any(member=>member is not ClassDeclarationSyntax)||block.Externs.Count!=0||destination.Externs.Count!=0){return null;}
        string[] linq=["using global::System.Linq;","using global::Seamless.Linq;"];
        var destinationImports=destination.Usings.Select(item=>item.NormalizeWhitespace().ToString()).ToArray();
        var queryImports=block.Usings.Select(item=>item.NormalizeWhitespace().ToString()).ToArray();
        if(destinationImports.Except(linq,StringComparer.Ordinal).Any()||linq.Except(queryImports,StringComparer.Ordinal).Any()||
            queryImports.Except(linq.Append("using global::"+NamespaceName(destination)+".Views;"),StringComparer.Ordinal).Any()){return null;}
        var candidate=MergeManagedQueryNamespace(file.Text,destination,block,existing:true,mergeLinqImports:true);
        if(candidate is null){return null;}
        // 旧クエリの using を移す前に、移動元と移動先の両方で型・メソッドの解決が変わらないことを調べる。
        var index=ManagedQueryRoot(SyntaxFactory.ParseCompilationUnit(candidate),definition)!.OpenBraceToken.Span.End;
        var newLine=FileNewLine(destination);
        candidate=candidate.Insert(index,string.Concat(linq.Except(destinationImports,StringComparer.Ordinal).Select(item=>newLine+"    "+item)));
        return SameQueryBindings(definition,file,destination,block,candidate,compileSchema)?candidate:null;
    }

    private static bool SameQueryBindings(Definition definition,SourceFile file,NamespaceDeclarationSyntax destination,NamespaceDeclarationSyntax block,string candidate,Func<SourceSnapshot,CSharpCompilation> compileSchema){
        CSharpCompilation compilation;
        try{
            compilation=compileSchema(definition.Source with{Files=[file]});
        }catch(ManagementException){return false;}
        var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==file.Path);
        var oldRoot=(CompilationUnitSyntax)tree.GetRoot();
        var oldDestination=(NamespaceDeclarationSyntax)oldRoot.FindNode(destination.Span);
        var oldBlock=(NamespaceDeclarationSyntax)oldRoot.FindNode(block.Span);
        var newTree=tree.WithChangedText(Microsoft.CodeAnalysis.Text.SourceText.From(candidate));
        var newDestination=ManagedQueryRoot((CompilationUnitSyntax)newTree.GetRoot(),definition);
        if(newDestination is null){return false;}
        var oldMembers=oldDestination.Members.Concat(oldBlock.Members).ToArray();
        if(oldMembers.Length!=newDestination.Members.Count){return false;}
        var oldModel=compilation.GetSemanticModel(tree);
        var newModel=compilation.ReplaceSyntaxTree(tree,newTree).GetSemanticModel(newTree);
        for(var i=0;i<oldMembers.Length;i++){
            var before=oldMembers[i];
            var after=newDestination.Members[i];
            if(!SyntaxFactory.AreEquivalent(before,after)||!Errors(oldModel,before).SequenceEqual(Errors(newModel,after))){return false;}
            if(!Bindings(oldModel,before).SequenceEqual(Bindings(newModel,after))){return false;}
        }
        return true;

        static IEnumerable<string> Errors(SemanticModel model,SyntaxNode node)=>model.GetDiagnostics(node.Span)
            .Where(item=>item.Severity==DiagnosticSeverity.Error).Select(item=>item.Id+" "+item.GetMessage()).Order(StringComparer.Ordinal);
        static IEnumerable<string?> Bindings(SemanticModel model,SyntaxNode member){
            foreach(var node in member.DescendantNodes()){
                if(node is ExpressionSyntax expression){
                    var type=model.GetTypeInfo(expression);
                    yield return Describe(type.Type);
                    yield return Describe(type.ConvertedType);
                    yield return Describe(model.GetSymbolInfo(expression).Symbol);
                }else if(node is QueryClauseSyntax clause){
                    var query=model.GetQueryClauseInfo(clause);
                    yield return Describe(query.CastInfo.Symbol);
                    yield return Describe(query.OperationInfo.Symbol);
                }else if(node is SelectOrGroupClauseSyntax terminal){
                    yield return Describe(model.GetSymbolInfo(terminal).Symbol);
                }
            }
        }
        static string? Describe(ISymbol? symbol){
            var display=symbol?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            return symbol is IMethodSymbol{ReducedFrom:{} method}
                ?method.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)+" / "+display:display;
        }
    }

    private static bool IsQueryNamespaceBlock(NamespaceDeclarationSyntax block){
        if(!OnlyWhitespaceOutsideMembers(block)||block.Members.Count==0){return false;}
        return block.Members.All(member=>member switch{
            NamespaceDeclarationSyntax nested when NamespaceName(nested) is "Views" or "Functions" or "Properties" or "Extensions"=>OnlyWhitespaceOutsideMembers(nested),
            ClassDeclarationSyntax type=>type.Identifier.ValueText.StartsWith("Database",StringComparison.Ordinal)&&
                type.Identifier.ValueText.EndsWith("Queries",StringComparison.Ordinal)&&type.Members.Count>0&&
                type.Members.All(item=>item is ExtensionBlockDeclarationSyntax),
            _=>false
        });
    }

    private static bool OnlyWhitespaceOutsideMembers(NamespaceDeclarationSyntax block)=>
        block.WithMembers(default).DescendantTrivia().All(trivia=>trivia.IsKind(SyntaxKind.WhitespaceTrivia)||trivia.IsKind(SyntaxKind.EndOfLineTrivia));
    private static string NamespaceName(NamespaceDeclarationSyntax block)=>string.Concat(block.Name.DescendantTokens().Select(token=>token.ValueText));
    private static bool SameNamespaceImports(NamespaceDeclarationSyntax left,NamespaceDeclarationSyntax right)=>
        left.Externs.Select(item=>item.ToString()).SequenceEqual(right.Externs.Select(item=>item.ToString()),StringComparer.Ordinal)&&
        left.Usings.Select(item=>item.NormalizeWhitespace().ToString()).Order(StringComparer.Ordinal)
            .SequenceEqual(right.Usings.Select(item=>item.NormalizeWhitespace().ToString()).Order(StringComparer.Ordinal),StringComparer.Ordinal);
}
