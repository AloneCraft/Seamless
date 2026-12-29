using Microsoft.CodeAnalysis.Text;
namespace Shared.Database.Generation;

// [関係代数言語] `.rel`(追加ファイル)を読み、DB ごとに Relation ビュー・Relation 関数の C# を足す(Document/関係代数言語/CSharpとDBの連携設計.md)。
// DB とスキーマは `.rel` の database・schema で決まる(言語仕様6.8)。
// 訳した C# は手書きのビュー・関数と同じ形(読み取り入口への拡張メンバー)なので、FLinq が呼び出し側へ取り込む。
internal sealed partial class DatabaseContainerGeneration{
    /// <summary>追加ファイルの `.rel` 1つ。</summary>
    internal sealed record RelationalText(string Path,string Text,string? ChecksumDirective=null);

    private sealed record RelationalFile(string Path,string Text,global::Shared.Database.Generation.RelationalFile Syntax,bool HasParseErrors,string? ChecksumDirective);

    private static RelationalText ReadRelationalText(AdditionalText file,global::System.Threading.CancellationToken cancellationToken){
        var text=file.GetText(cancellationToken);
        if(text is null){return new(file.Path,"");}
        // Portable PDB に追加ファイルの原本を結び付ける。Manager はこの値を実ファイルのバイトと照合する。
        var algorithm=text.ChecksumAlgorithm==SourceHashAlgorithm.Sha256?"8829d00f-11b8-4213-878b-770e8597ac16":"ff1816ec-aa5e-4d10-87f7-6f4963833460";
        var checksum=BitConverter.ToString(text.GetChecksum().ToArray()).Replace("-","");
        return new(file.Path,text.ToString(),"#pragma checksum \""+file.Path+"\" \"{"+algorithm+"}\" \""+checksum+"\"\n");
    }

    private static readonly Dictionary<string,DiagnosticDescriptor>RelationalDescriptors=new(StringComparer.Ordinal);

    internal static bool IsRelationalFile(string path)=>path.EndsWith(".rel",StringComparison.OrdinalIgnoreCase);

    /// <summary>論理最適化を止める MSBuild のプロパティ(<c>false</c> で止まる)。</summary>
    internal const string RelationalOptimizationProperty="build_property.SeamlessRelationalOptimization";

    internal static int OptimizationLevel(global::Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions options){
        if(!options.TryGetValue("build_property.SeamlessOptimizationLevel",out var value)){return 3;}
        return value.Trim() switch{"0"=>0,"1"=>1,"2"=>2,"3"=>3,_=>-1};
    }
    internal static bool RelationalOptimizationEnabled(global::Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions options){
        if(options.TryGetValue("build_property.SeamlessOptimizationLevel",out _)){return OptimizationLevel(options)>0;}
        return !(options.TryGetValue(RelationalOptimizationProperty,out var value)&&string.Equals(value?.Trim(),"false",StringComparison.OrdinalIgnoreCase));
    }
    private static Dictionary<INamedTypeSymbol,List<RelationalFile>>AssignRelationalFiles(SourceProductionContext context,ImmutableArray<RelationalText>texts,IReadOnlyList<INamedTypeSymbol>databases){
        var result=new Dictionary<INamedTypeSymbol,List<RelationalFile>>(SymbolEqualityComparer.Default);
        foreach(var text in texts.OrderBy(static text=>text.Path,StringComparer.Ordinal)){
            var parsed=RelationalParser.Parse(text.Text);
            foreach(var diagnostic in parsed.Diagnostics){
                ReportRelational(context,diagnostic with{Path=text.Path},text.Text);
            }
            var name=parsed.File.Database;
            IReadOnlyList<INamedTypeSymbol> matches=databases;
            if(name is not null){
                matches=databases.Where(database=>name.Parts.Length==1?database.Name==name.Text:database.ToDisplayString()==name.Text).ToArray();
            }
            if(matches.Count!=1){
                if(!parsed.Diagnostics.IsEmpty){continue;}
                var problem="DB を1つに決められない。`database` でプロジェクトにある DB 型を指定する";
                if(name is not null){problem="`database "+name.Text+"` に一致する DB 型を1つに決められない";}
                ReportRelational(context,new RelationalDiagnostic("REL0002",problem,name?.Span??new RelationalSpan(0,0,1,1),text.Path),text.Text);
                continue;
            }
            var owner=matches[0];
            if(!result.TryGetValue(owner,out var files)){
                files=[];
                result.Add(owner,files);
            }
            files.Add(new RelationalFile(text.Path,text.Text,parsed.File,!parsed.Diagnostics.IsEmpty,text.ChecksumDirective));
        }
        foreach(var pair in result.Where(pair=>pair.Value.Count>1).ToArray()){
            var paths=string.Join("、",pair.Value.Select(file=>file.Path));
            foreach(var file in pair.Value){
                ReportRelational(context,new RelationalDiagnostic("REL0002","DB `"+pair.Key.Name+"` の `.rel` は1ファイルにまとめる: "+paths,
                    file.Syntax.Database?.Span??new RelationalSpan(0,0,1,1),file.Path),file.Text);
            }
            result.Remove(pair.Key);
        }
        return result;
    }

    // 1つの DB の `.rel` を訳す。誤りは `.rel` の位置で出す。
    private static ImmutableArray<ObjectDeclaration> GenerateRelational(SourceProductionContext context,Compilation compilation,INamedTypeSymbol database,
        IReadOnlyList<RelationalFile> files,IEnumerable<ObjectDeclaration> tables,IEnumerable<ObjectDeclaration> queries,bool optimize,bool namespaceReader){
        if(files.Any(file=>file.HasParseErrors)){return [];}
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
        var sources=files.Select(file=>new RelationalSourceFile(file.Path,null,file.Syntax));
        var bound=RelationalBinder.Bind(catalog,sources);
        foreach(var diagnostic in bound.Diagnostics){
            ReportRelational(context,diagnostic,texts[diagnostic.Path!]);
        }
        var extensionClass=database.Name+"の関係問い合わせ";
        while(database.ContainingNamespace.GetTypeMembers(extensionClass).Length>0){extensionClass+="_";}
        var databaseNamespace=NamespaceName(database.ContainingNamespace);
        var databaseType=database.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        // 訳せた定義だけを C# と同じ目録へ渡す。型は書き出した結果そのものを使う。
        var entries=ImmutableArray.CreateBuilder<ObjectDeclaration>();
        var input=SourceText.From(files[0].Text);
        void RegisterQuery(RelationalBoundDeclaration declaration,string kind,string resultType){
            var span=TextSpan.FromBounds(declaration.Span.Start,declaration.Span.End);
            var location=Location.Create(declaration.Path,span,input.Lines.GetLinePositionSpan(span));
            var item=new ObjectDeclaration(kind,declaration.QualifiedName,resultType,null,location,null);
            var prefix=string.IsNullOrEmpty(declaration.Schema)?"":declaration.Schema+".";
            entries.Add(item.WithQuery(new(NamespaceName(database.ContainingNamespace),declaration.Name,kind=="View",
                [..declaration.Parameters.Select(static parameter=>(parameter.Name,parameter.Type.Name,parameter.Type.Name,(ITypeSymbol?)null))],
                prefix,null,resultType)));
        }
        var target=new RelationalCSharpTarget(databaseNamespace,databaseType,extensionClass,
            relation=>rowTypes[relation.QualifiedName],RegisterQuery:RegisterQuery,
            ReaderType: schema=>schema.Length>0&&namespaceReader&&databaseNamespace.Length>0
                ?"global::"+databaseNamespace+"."+ScopedReaderInterface(schema):databaseType+"."+ReaderInterface(schema));
        var declarations=bound.Declarations;
        if(optimize){declarations=RelationalOptimizer.Optimize(declarations);}
        var output=RelationalCSharpWriter.Write(target,declarations);
        foreach(var diagnostic in output.Diagnostics){
            ReportRelational(context,diagnostic,texts[diagnostic.Path!]);
        }
        if(output.MemberCount==0){return [];}
        context.AddSource(database.HintName(".Relational.g.cs"),SourceText.From(files[0].ChecksumDirective+output.Source,Encoding.UTF8));
        return entries.ToImmutable();
    }

    private static (string? Schema,string Name) SplitObjectName(string name){
        var dot=name.LastIndexOf('.');
        if(dot<0){return(null,name);}
        return(name.Substring(0,dot),name.Substring(dot+1));
    }

    // 見出しは行型のインスタンスのプロパティの宣言順(DatabaseSqlNames と同じ数え方)。
    internal static RelationalHeading RelationalHeadingOf(INamedTypeSymbol row,bool hasGeneratedKey=false){
        var columns=row.GetMembers().OfType<IPropertySymbol>().Where(property=>!property.IsStatic&&!property.IsIndexer&&
            property.PartialDefinitionPart is null&&(!hasGeneratedKey||property.Name!="Key")&&
            // record の行に C# が足す、列ではないプロパティ。
            !(row.IsRecord&&property.Name=="EqualityContract"))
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
    internal static RelationalType? ResolveRelationalType(Compilation compilation,string written){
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
