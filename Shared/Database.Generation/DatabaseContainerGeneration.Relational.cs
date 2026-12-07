using Microsoft.CodeAnalysis.Text;
namespace Shared.Database.Generation;

// [関係代数言語] `.rel`(追加ファイル)を読み、DB ごとに Relation ビュー・Relation 関数の C# を足す(Document/関係代数言語/CSharpとDBの連携設計.md)。
// どの DB に属するかはフォルダで決まる(言語仕様6.8)：DB の型と同じ名前のフォルダの下に置き、その下のフォルダがスキーマ。
// 訳した C# は手書きのビュー・関数と同じ形(読み取り入口への拡張メンバー)なので、FLinq が呼び出し側へ取り込む。
internal sealed partial class DatabaseContainerGeneration{
    /// <summary>追加ファイルの `.rel` 1つ。</summary>
    internal sealed record RelationalText(string Path,string Text);

    /// <summary>DB に割り当てた `.rel` 1つ。<see cref="Schema"/> はフォルダで決まるスキーマ(無ければ null)。</summary>
    private sealed record RelationalFile(string Path,string Text,string? Schema);

    private static readonly Dictionary<string,DiagnosticDescriptor>RelationalDescriptors=new(StringComparer.Ordinal);

    internal static bool IsRelationalFile(string path)=>path.EndsWith(".rel",StringComparison.OrdinalIgnoreCase);

    /// <summary>論理最適化を止める MSBuild のプロパティ(<c>false</c> で止まる)。</summary>
    internal const string RelationalOptimizationProperty="build_property.SeamlessRelationalOptimization";

    internal static bool RelationalOptimizationEnabled(global::Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions options)=>
        !(options.TryGetValue(RelationalOptimizationProperty,out var value)&&string.Equals(value?.Trim(),"false",StringComparison.OrdinalIgnoreCase));

    // フォルダの名前から DB を決める。いちばん近い(深い)フォルダで決め、同じ名前の DB の型が2つあれば決めない(REL0002)。
    private static Dictionary<INamedTypeSymbol,List<RelationalFile>>AssignRelationalFiles(SourceProductionContext context,ImmutableArray<RelationalText>texts,IReadOnlyList<INamedTypeSymbol>databases){
        var result=new Dictionary<INamedTypeSymbol,List<RelationalFile>>(SymbolEqualityComparer.Default);
        foreach(var text in texts.OrderBy(static text=>text.Path,StringComparer.Ordinal)){
            var folders=text.Path.Split('/','\\');
            INamedTypeSymbol? owner=null;
            string? schema=null;
            string? problem="`.rel` が、DB の型と同じ名前のフォルダの下にない(言語仕様6.8)";
            for(var index=folders.Length-2;index>=0;index--){
                var matches=databases.Where(database=>string.Equals(database.Name,folders[index],StringComparison.Ordinal)).ToArray();
                if(matches.Length==0){continue;}
                if(matches.Length>1){
                    problem="フォルダ `"+folders[index]+"` と同じ名前の DB の型が2つ以上ある: "+string.Join("、",matches.Select(static match=>match.ToDisplayString()));
                    break;
                }
                owner=matches[0];
                problem=null;
                if(index+1<folders.Length-1){schema=string.Join(".",folders.Skip(index+1).Take(folders.Length-index-2));}
                break;
            }
            if(problem is not null){
                ReportRelational(context,new RelationalDiagnostic("REL0002",problem,new RelationalSpan(0,0,1,1),text.Path),text.Text);
                continue;
            }
            if(!result.TryGetValue(owner!,out var files)){
                files=[];
                result.Add(owner!,files);
            }
            files.Add(new RelationalFile(text.Path,text.Text,schema));
        }
        return result;
    }

    // 1つの DB の `.rel` を全部まとめて訳す。誤りは `.rel` の位置で出す。
    private static void GenerateRelational(SourceProductionContext context,Compilation compilation,INamedTypeSymbol database,
        IReadOnlyList<RelationalFile> files,IEnumerable<ObjectDeclaration> tables,IEnumerable<ObjectDeclaration> queries,bool optimize){
        var objects=new List<RelationalCatalogObject>();
        var rowTypes=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var table in tables){
            var (schema,name)=SplitObjectName(table.Name);
            if(IsRelation(table)&&table.RowSymbol is INamedTypeSymbol row){
                var item=new RelationalCatalogObject(schema,name,RelationalCatalogKind.Relation,RelationalHeadingOf(row));
                objects.Add(item);
                rowTypes[item.QualifiedName]=table.RecordTypeName;
            }else{
                objects.Add(new RelationalCatalogObject(schema,name,RelationalCatalogKind.Table,new RelationalHeading([])));
            }
        }
        foreach(var query in queries){
            var (schema,name)=SplitObjectName(query.Name);
            var kind=RelationalCatalogKind.Function;
            if(query.Query?.IsProperty==true){kind=RelationalCatalogKind.View;}
            objects.Add(new RelationalCatalogObject(schema,name,kind,new RelationalHeading([])));
        }
        var catalog=new RelationalCatalog(objects.ToImmutableArray(),written=>ResolveRelationalType(compilation,written));
        var texts=files.ToDictionary(static file=>file.Path,static file=>file.Text,StringComparer.Ordinal);
        var sources=new List<RelationalSourceFile>();
        var parseFailed=false;
        foreach(var file in files){
            var parsed=RelationalParser.Parse(file.Text);
            foreach(var diagnostic in parsed.Diagnostics){
                ReportRelational(context,diagnostic with{Path=file.Path},file.Text);
                parseFailed=true;
            }
            sources.Add(new RelationalSourceFile(file.Path,file.Schema,parsed.File));
        }
        var bound=RelationalBinder.Bind(catalog,sources);
        foreach(var diagnostic in bound.Diagnostics){
            ReportRelational(context,diagnostic,texts[diagnostic.Path!]);
        }
        var extensionClass=database.Name+"の関係問い合わせ";
        while(database.ContainingNamespace.GetTypeMembers(extensionClass).Length>0){extensionClass+="_";}
        var target=new RelationalCSharpTarget(NamespaceName(database.ContainingNamespace),database.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),extensionClass,
            relation=>rowTypes[relation.QualifiedName]);
        var declarations=bound.Declarations;
        if(optimize){declarations=RelationalOptimizer.Optimize(declarations);}
        var output=RelationalCSharpWriter.Write(target,declarations);
        foreach(var diagnostic in output.Diagnostics){
            ReportRelational(context,diagnostic,texts[diagnostic.Path!]);
        }
        // 構文の誤りがあれば、読めた定義だけを訳すと名前の欠けた生成物になるので、何も足さない。
        if(parseFailed||output.MemberCount==0){return;}
        context.AddSource(database.ToDisplayString()+".Relational.g.cs",SourceText.From(output.Source,Encoding.UTF8));
    }

    private static (string? Schema,string Name) SplitObjectName(string name){
        var dot=name.LastIndexOf('.');
        if(dot<0){return(null,name);}
        return(name.Substring(0,dot),name.Substring(dot+1));
    }

    // 見出しは行型のインスタンスのプロパティの宣言順(DatabaseSqlNames と同じ数え方)。
    private static RelationalHeading RelationalHeadingOf(INamedTypeSymbol row){
        var columns=row.GetMembers().OfType<IPropertySymbol>().Where(static property=>!property.IsStatic&&!property.IsIndexer&&property.PartialDefinitionPart is null)
            .Select(static property=>new RelationalColumn(property.Name,RelationalTypeOf(property.Type)));
        return new RelationalHeading(columns.ToImmutableArray());
    }

    private static RelationalType RelationalTypeOf(ITypeSymbol type){
        switch(type.SpecialType){
            case SpecialType.System_Boolean:
                return RelationalType.Bool;
            case SpecialType.System_Int32:
                return RelationalType.Int;
            case SpecialType.System_Int64:
                return RelationalType.Long;
            case SpecialType.System_Decimal:
                return RelationalType.Decimal;
            case SpecialType.System_Double:
                return RelationalType.Double;
            case SpecialType.System_String:
                return RelationalType.String;
        }
        var name=type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if(type.SpecialType==SpecialType.System_DateTime||name is "global::System.DateTimeOffset" or "global::System.DateOnly" or "global::System.TimeOnly" or "global::System.TimeSpan"){
            return RelationalType.Ordered(name);
        }
        return RelationalType.Other(name);
    }

    // 引数の型に書いた、組み込みでない型の名前(System.Guid など)。
    private static RelationalType? ResolveRelationalType(Compilation compilation,string written){
        var type=compilation.GetTypeByMetadataName(written);
        if(type is null){return null;}
        return RelationalTypeOf(type);
    }

    private static void ReportRelational(SourceProductionContext context,RelationalDiagnostic diagnostic,string text){
        DiagnosticDescriptor? descriptor;
        lock(RelationalDescriptors){
            if(!RelationalDescriptors.TryGetValue(diagnostic.Id,out descriptor)){
                descriptor=new DiagnosticDescriptor(diagnostic.Id,"関係代数言語(.rel)","{0}","Seamless.Relational",DiagnosticSeverity.Error,true);
                RelationalDescriptors.Add(diagnostic.Id,descriptor);
            }
        }
        var source=SourceText.From(text);
        var start=Math.Min(diagnostic.Span.Start,text.Length);
        var end=Math.Min(Math.Max(diagnostic.Span.End,start),text.Length);
        var span=TextSpan.FromBounds(start,end);
        var location=Location.Create(diagnostic.Path??"",span,source.Lines.GetLinePositionSpan(span));
        context.ReportDiagnostic(Diagnostic.Create(descriptor,location,diagnostic.Message));
    }
}
