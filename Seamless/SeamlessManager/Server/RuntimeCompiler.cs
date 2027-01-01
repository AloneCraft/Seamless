using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Seamless.Management.Server;

public sealed record CompiledSource(byte[] AssemblyBytes,BuildResult Result):IDisposable{
    private readonly byte[] image=AssemblyBytes;
    public byte[] AssemblyBytes{get=>this.ImportedBuild?.AssemblyBytes??this.image;init=>this.image=value;}
    internal CapturedSourceBuild? ImportedBuild{get;init;}
    internal QueryAuditMetadata? AuditMetadata{get;init;}
    internal GeneratedSourceFile[] GeneratedSources{get;init;}=[];
    internal CompiledSource Retain(){
        if(this.ImportedBuild is null){return this;}
        return new([],this.Result){ImportedBuild=this.ImportedBuild.Retain(),AuditMetadata=this.AuditMetadata};
    }
    public void Dispose()=>this.ImportedBuild?.Dispose();
    public object? InvokeStatic(string type,string member,object?[]? arguments=null){
        if(this.AssemblyBytes.Length==0){throw new ManagementException("Validation","コンパイルに失敗しています。");}
        var context=new ManagedLoadContext(imported:this.ImportedBuild);
        try{using var stream=new MemoryStream(this.AssemblyBytes);return context.LoadFromStream(stream).GetType(type,true)!.GetMethod(member,BindingFlags.Public|BindingFlags.Static)!.Invoke(null,arguments);}
        finally{context.Unload();}
    }
}

public sealed partial class RuntimeCompiler{
    private static readonly ActivitySource Activity=new("Seamless.Management.RuntimeCompiler");

    public CompiledSource Compile(SourceSnapshot source,IReadOnlyList<byte[]>? dependencies=null,string? entryType=null,string? entryMember=null)=>this.CompileCore(source,dependencies,entryType,entryMember,null);
    internal CompiledSource CompileAdHoc(SourceSnapshot source,IReadOnlyList<byte[]> dependencies,Guid instanceId,Func<SemanticModel,DiagnosticInfo[]> check){
        using var activity=Activity.StartActivity(nameof(CompileAdHoc));
        activity?.SetTag("seamless.store_instance_id",instanceId.ToString("N"));
        var compiled=this.CompileCore(source,dependencies,null,null,null,check);
        activity?.SetTag("seamless.source_hash",compiled.Result.SourceHash);
        return compiled;
    }
    /// <summary>一時クエリの補完用に、公開済みのDBを参照して意味解析だけを行う。</summary>
    internal CSharpCompilation AnalyzeAdHoc(SourceSnapshot source,IReadOnlyList<byte[]> dependencies)=>
        this.Prepare(source,dependencies,null,checkPolicy:false).Compilation;
    internal CompiledSource CompileForGeneration(SourceSnapshot source,Guid generation){if(generation==Guid.Empty){throw new ArgumentException("A generation identity is required.",nameof(generation));}return this.CompileCore(source,null,null,null,generation.ToString("N"));}
    /// <summary>コンパイルと同じ準備でDB生成器とFLinq生成器を走らせ、利用者ファイルと生成ファイルを返す。ユーザーコードの実行とEmitは行わない。</summary>
    /// <remarks>方針違反や生成器の診断があっても、得られた生成ファイルはそのまま返す。区分は利用者・DB生成器・FLinq生成器。</remarks>
    public GeneratedSourceFile[] GenerateSources(SourceSnapshot source){
        var prepared=this.Prepare(source,null,null);
        var files=prepared.Source.Files.Select(static file=>new GeneratedSourceFile("User",file.Path,file.Text)).ToList();
        if(prepared.Policy.Length>0){return files.ToArray();}
        var schemaCompilation=RunSchemaGenerators(prepared.Compilation,prepared.Parse,prepared.AdditionalFiles,out _);
        files.AddRange(schemaCompilation.SyntaxTrees.Except(prepared.Compilation.SyntaxTrees).Select(static tree=>new GeneratedSourceFile("Database",GeneratedPath(tree),tree.GetText().ToString())));
        var output=RunLinqGenerator(prepared.Compilation,prepared.Parse,prepared.AdditionalFiles,out _);
        files.AddRange(output.SyntaxTrees.Except(prepared.Compilation.SyntaxTrees).Select(static tree=>new GeneratedSourceFile("FLinq",GeneratedPath(tree),tree.GetText().ToString())));
        return files.ToArray();
    }
    /// <summary>ユーザー環境でソースから FLinq 実行計画（段階コード・展開宣言を含む）を生成する。Emit は行わない。</summary>
    internal ExecutionPlanDocument[] GeneratePlanDocuments(SourceSnapshot source,IReadOnlyList<byte[]>? dependencies=null){
        var prepared=this.Prepare(source,dependencies,null,checkPolicy:false);
        if(prepared.Policy.Length>0){return [];}
        var output=RunLinqGenerator(prepared.Compilation,prepared.Parse,prepared.AdditionalFiles,out _);
        var plans=new List<ExecutionPlanDocument>();
        foreach(var tree in output.SyntaxTrees.Except(prepared.Compilation.SyntaxTrees)){
            foreach(var attribute in tree.GetRoot().DescendantNodes().OfType<AttributeSyntax>()){
                if(!attribute.Name.ToString().EndsWith(".ExecutionPlanAttribute",StringComparison.Ordinal)||
                    attribute.ArgumentList?.Arguments.Count!=2||
                    attribute.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax versionLiteral||
                    versionLiteral.Token.Value is not int version||
                    attribute.ArgumentList.Arguments[1].Expression is not LiteralExpressionSyntax jsonLiteral||
                    jsonLiteral.Token.Value is not string json){continue;}
                try{plans.Add(ExecutionPlanDocument.ParseJson(json,version));}
                catch(Exception ex) when (ex is InvalidDataException or NotSupportedException or System.Text.Json.JsonException){}
            }
        }
        return plans.ToArray();
    }
    private static string GeneratedPath(SyntaxTree tree)=>GeneratedHintPath(tree.FilePath);

    // Roslyn と SDK が先頭に付けるアセンブリ名・生成器名を除き、生成器が指定した相対パスを保持する。
    internal static string GeneratedHintPath(string path){
        var parts=path.Replace('\\','/').Split('/');
        if(parts.Length<=2){return parts[^1];}
        return string.Join("/",parts,2,parts.Length-2);
    }
    internal (CSharpCompilation Compilation,string Assembly) CompileRegisteredForDisplay(SourceSnapshot source,byte[] database){
        var compilation=this.Prepare(source,[database],null,checkPolicy:false).Compilation;
        var reference=compilation.References.Last();
        var assembly=compilation.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol??
            throw new ManagementException("SchemaMismatch","登録クエリの参照DBを解決できません。");
        return (compilation,assembly.Name);
    }
    internal CSharpCompilation CompileSchemaForEditing(SourceSnapshot source)=>this.CompileSchemaForEditing(source,relationalOptimization:true);
    internal CSharpCompilation CompileSchemaForEditing(SourceSnapshot source,bool relationalOptimization){
        // 受け入れ済みの定義を表示するための解析。ソリューションの定義は Server を開く入口も含むので、使用制限はかけ直さない。
        var prepared=this.Prepare(source,null,null,checkPolicy:false);
        return (CSharpCompilation)RunSchemaGenerators(prepared.Compilation,prepared.Parse,prepared.AdditionalFiles,out _,relationalOptimization);
    }
    internal CSharpCompilation CompileSchemaForCodeAssistance(SourceSnapshot source){
        // 下書きのエラーを直すための解析。成果物の出力と実行は通常の検証を通す。
        var prepared=this.Prepare(source,null,null,checkPolicy:false);
        return (CSharpCompilation)RunSchemaGenerators(prepared.Compilation,prepared.Parse,prepared.AdditionalFiles,out _);
    }
    internal CSharpCompilation CompileRegisteredForCodeAssistance(SourceSnapshot source,SourceSnapshot database){
        var reference=this.CompileSchemaForCodeAssistance(database).ToMetadataReference();
        return this.Prepare(source,null,null,checkPolicy:false).Compilation.AddReferences(reference);
    }
    internal string ReadBuildableQuerySource(Definition query,Definition database){
        var parts=CopySourceUnits(database.Source).Concat(CopySourceUnits(query.Source)).ToArray();
        var namespaces=parts.SelectMany(unit=>unit.Members.OfType<BaseNamespaceDeclarationSyntax>()
            .Select(member=>SyntaxFactory.NamespaceDeclaration(member.Name).WithExterns(unit.Externs.AddRange(member.Externs))
                .WithUsings(UniqueUsings(unit.Usings.Where(usingDirective=>usingDirective.GlobalKeyword.RawKind==0).Concat(member.Usings)))
                .WithMembers(member.Members).WithLeadingTrivia(member.GetLeadingTrivia()).WithTrailingTrivia(member.GetTrailingTrivia())))
            .GroupBy(member=>(Name:member.Name.WithoutTrivia().ToString(),Imports:member.Externs.ToString()+"\n"+member.Usings.ToString()))
            .Select(group=>group.First().WithMembers(SyntaxFactory.List(group.SelectMany(member=>member.Members))));
        var globalUnits=parts.Where(unit=>unit.Members.Any(member=>member is not BaseNamespaceDeclarationSyntax)).ToArray();
        var root=SyntaxFactory.CompilationUnit()
            .WithExterns(SyntaxFactory.List(globalUnits.SelectMany(unit=>unit.Externs).DistinctBy(item=>item.Identifier.ValueText)))
            .WithUsings(UniqueUsings(parts.SelectMany(unit=>unit.Usings.Where(item=>item.GlobalKeyword.RawKind!=0))
                .Concat(globalUnits.SelectMany(unit=>unit.Usings))))
            .WithAttributeLists(SyntaxFactory.List(parts.SelectMany(unit=>unit.AttributeLists)))
            .WithMembers(SyntaxFactory.List(globalUnits.SelectMany(unit=>unit.Members.Where(member=>member is not BaseNamespaceDeclarationSyntax))
                .Concat(namespaces)));
        var text=root.NormalizeWhitespace(eol:"\n").ToFullString()+"\n";
        var source=query.Source with{
            Files=[new("Query.cs",text)],Defines=null,
            References=query.Source.References.Concat(database.Source.References).Distinct().ToArray()
        };
        var compilation=this.CompileSchemaForCodeAssistance(source);
        var error=compilation.GetDiagnostics().FirstOrDefault(item=>item.Severity==DiagnosticSeverity.Error);
        if(error is not null){throw new ManagementException("Validation","単独ビルド用 C# を作成できません。"+error.GetMessage());}
        return text;
    }

    private IEnumerable<CompilationUnitSyntax> CopySourceUnits(SourceSnapshot source){
        var compilation=this.CompileSchemaForCodeAssistance(source);
        var csharpPaths=source.Files.Where(SourceEditor.IsCSharp).Select(file=>file.Path).ToHashSet(StringComparer.Ordinal);
        foreach(var tree in compilation.SyntaxTrees){
            var relational=SourceEditor.IsGeneratedRelationalPath(tree.FilePath);
            if(!csharpPaths.Contains(tree.FilePath)&&!relational){continue;}
            yield return DatabaseDesigner.PrepareCopyUnit((CompilationUnitSyntax)tree.GetRoot(),tree.FilePath);
        }
    }

    private static SyntaxList<UsingDirectiveSyntax> UniqueUsings(IEnumerable<UsingDirectiveSyntax> directives)=>
        SyntaxFactory.List(directives.OrderByDescending(item=>item.GlobalKeyword.RawKind!=0)
            .DistinctBy(item=>item.WithoutTrivia().NormalizeWhitespace().ToString()));

    internal (RelationalConversionDraft Tables,Definition Definition,RelationalQueryConversion[] Queries) ConvertDatabaseRelations(Definition source,string targetId,string targetName){
        var tables=DatabaseDesigner.ConvertRelations(source,targetId,targetName);
        var prepared=this.Prepare(source.Source,null,null);
        if(prepared.Policy.Length>0){throw new ManagementException("Validation",prepared.Policy[0].Message);}
        var compilation=(CSharpCompilation)RunSchemaGenerators(prepared.Compilation,prepared.Parse,prepared.AdditionalFiles,out _);
        var (definition,queries)=DatabaseDesigner.ConvertRelationQueries(source,compilation,tables);
        return (tables,definition,queries);
    }
    private sealed record PreparedCompilation(SourceSnapshot Source,string Hash,CSharpParseOptions Parse,CSharpCompilation Compilation,SyntaxTree[] Trees,AdditionalText[] AdditionalFiles,DiagnosticInfo[] Policy);
    private sealed class RelationalSource(SourceFile file):AdditionalText{
        private readonly SourceText text=SourceText.From(file.Text,System.Text.Encoding.UTF8);
        public override string Path=>file.Path;
        public override SourceText GetText(CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();return this.text;}
    }
    private PreparedCompilation Prepare(SourceSnapshot source,IReadOnlyList<byte[]>? dependencies,string? generation,bool checkPolicy=true){
        source=source.Freeze();SourceEditor.Validate(source);var hash=source.Hash();var name="Seamless.Managed_"+hash[..24];
        if(generation is not null){name+="_g"+generation;}
        var references=SourceEditor.PlatformReferences().ToList();
        var paths=references.OfType<PortableExecutableReference>().Select(reference=>reference.FilePath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        void Add(Assembly assembly){if(assembly.IsDynamic){return;}var path=global::Seamless.Execution.CompilationReferences.PathFor(assembly);if(!paths.Add(path)){return;}references.Add(MetadataReference.CreateFromFile(path));foreach(var item in assembly.GetReferencedAssemblies()){Add(Assembly.Load(item));}}
        Add(typeof(global::Seamless.Database.DatabaseContainer).Assembly);Add(typeof(ManagementExecutionContext).Assembly);Add(typeof(global::Seamless.Linq.Enumerable).Assembly);
        // 取り込んだ DB(SQL Server から)は bit の型と、訳したビューが呼ぶ組み込み関数を使う。使わない DB の成果物には参照が残らない。
        Add(typeof(global::Seamless.Database.SqlServer.Types.Bit).Assembly);
        foreach(var reference in source.References){var path=paths.SingleOrDefault(path=>Path.GetFileNameWithoutExtension(path)==reference.Name);if(path is null||Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))!=reference.Sha256){throw new ManagementException("ReferenceMismatch","許可済み参照と一致しません: "+reference.Name);}}
        foreach(var dependency in dependencies??[]){references.Add(MetadataReference.CreateFromImage(dependency));}
        var parse=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]).WithFeatures([new("InterceptorsNamespaces","Intercept"),new("InterceptorsPreviewNamespaces","Intercept")]);
        var trees=source.Files.Where(SourceEditor.IsCSharp).Select(file=>CSharpSyntaxTree.ParseText(file.Text,parse,file.Path)).ToArray();
        var additionalFiles=source.Files.Where(file=>SourceEditor.IsRelationalPath(file.Path)).Select(file=>(AdditionalText)new RelationalSource(file)).ToArray();
        var compilation=CSharpCompilation.Create(name,trees,references,new(OutputKind.DynamicallyLinkedLibrary,optimizationLevel:OptimizationLevel.Release,allowUnsafe:true,nullableContextOptions:NullableContextOptions.Enable,deterministic:true));
        if(checkPolicy){var policy=ValidatePolicy(compilation,trees);if(policy.Length>0){return new(source,hash,parse,compilation,trees,additionalFiles,policy);}}
        var companion=new System.Text.StringBuilder();
        foreach(var tree in trees){var model=compilation.GetSemanticModel(tree);foreach(var declaration in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Where(node=>node.Identifier.ValueText=="DatabaseGenerator")){
            if(model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol marker||marker.GetMembers("Collectible").Length>0){continue;}
            var ns=marker.ContainingNamespace.ToDisplayString();if(ns.Length>0){companion.Append("namespace ").Append(ns).Append('{');}
            companion.Append("internal static partial class DatabaseGenerator{internal const bool Collectible=true;}");if(ns.Length>0){companion.Append('}');}
        }}
        if(companion.Length>0){compilation=compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(companion.ToString(),parse,"ManagementCollectible.g.cs"));}
        return new(source,hash,parse,compilation,trees,additionalFiles,[]);
    }
    private static Compilation RunSchemaGenerators(CSharpCompilation compilation,CSharpParseOptions parse,AdditionalText[] additionalFiles,out System.Collections.Immutable.ImmutableArray<Diagnostic> diagnostics,bool relationalOptimization=true){
        GeneratorDriver schema=CSharpGeneratorDriver.Create([new global::Seamless.Database.Generator.DatabaseSchemaGenerator().AsSourceGenerator(),new global::Seamless.Database.Generator.DatabaseContainerGenerator().AsSourceGenerator()],additionalTexts:additionalFiles,parseOptions:parse,optionsProvider:relationalOptimization?null:UnoptimizedRelationalOptions.Instance);
        schema.RunGeneratorsAndUpdateCompilation(compilation,out var schemaCompilation,out diagnostics);
        return schemaCompilation;
    }
    private sealed class UnoptimizedRelationalOptions:Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider{
        internal static readonly UnoptimizedRelationalOptions Instance=new();
        private static readonly Options Enabled=new(true),Empty=new(false);
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GlobalOptions=>Enabled;
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(SyntaxTree tree)=>Empty;
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(AdditionalText textFile)=>Empty;
        private sealed class Options(bool disableOptimization):Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions{
            public override bool TryGetValue(string key,[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]out string? value){
                value=disableOptimization&&key=="build_property.SeamlessRelationalOptimization"?"false":null;
                return value is not null;
            }
        }
    }
    private static Compilation RunLinqGenerator(Compilation compilation,CSharpParseOptions parse,AdditionalText[] additionalFiles,out System.Collections.Immutable.ImmutableArray<Diagnostic> diagnostics){
        GeneratorDriver linq=CSharpGeneratorDriver.Create([new global::Seamless.FLinq.Generator.FLinqIncrementalGenerator().AsSourceGenerator()],additionalTexts:additionalFiles,parseOptions:parse);
        // FLinqの解析はDBスキーマを内部生成する。生成済み部分を渡すと同じメンバーが重複し、DB内の呼び出しを束縛できない。
        linq.RunGeneratorsAndUpdateCompilation(compilation,out var output,out diagnostics);
        return output;
    }
    // 移行元の行の保存形式にはアセンブリ名が含まれる。旧定義の検証済み成果物から名前だけを引き継ぐ。
    internal CompiledSource CompileOfflineSource(SourceSnapshot source,CompiledSource original)=>
        this.CompileCore(source,null,null,null,null,storageAssembly:DraftSdkBuilder.DatabaseName(original.AssemblyBytes));
    private CompiledSource CompileCore(SourceSnapshot source,IReadOnlyList<byte[]>? dependencies,string? entryType,string? entryMember,string? generation,
        Func<SemanticModel,DiagnosticInfo[]>? check=null,string? storageAssembly=null){
        var prepared=this.Prepare(source,dependencies,generation,checkPolicy:false);var hash=prepared.Hash;var parse=prepared.Parse;
        if(storageAssembly is not null){prepared=prepared with{Compilation=prepared.Compilation.WithAssemblyName(storageAssembly)};}
        Compilation compilation=prepared.Compilation;
        // 一時クエリのDB型は参照成果物で確定している。
        System.Collections.Immutable.ImmutableArray<Diagnostic> schemaDiagnostics=[];
        var schemaCompilation=check is null?RunSchemaGenerators(prepared.Compilation,parse,prepared.AdditionalFiles,out schemaDiagnostics):compilation;
        var policy=ValidatePolicy((CSharpCompilation)schemaCompilation,prepared.Trees);
        if(check is not null){
            policy=[..policy,..check(schemaCompilation.GetSemanticModel(prepared.Trees.Single(tree=>tree.FilePath=="Query.cs")))];
        }
        if(policy.Length>0){return new([],new(hash,"",policy,[]));}
        var databaseDiagnostics=schemaCompilation.WithAnalyzers([
            new global::Seamless.Database.Generator.RelationalAssignmentAnalyzer(),
            new global::Seamless.Database.Generator.DatabaseAccessPolicyAnalyzer()])
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        if(databaseDiagnostics.Any(item=>item.Severity==DiagnosticSeverity.Error)){
            return new([],new(hash,"",databaseDiagnostics.Select(SourceEditor.ToDiagnostic).ToArray(),[]));
        }
        var collationErrors=new List<DiagnosticInfo>();
        foreach(var tree in prepared.Trees){
            var rewriter=new CollatedQueryRewriter(schemaCompilation.GetSemanticModel(tree),collationErrors);
            var root=tree.GetRoot();
            var rewritten=rewriter.Visit(root);
            if(rewritten==root){continue;}
            var replacement=tree.WithRootAndOptions(rewritten!,tree.Options);
            compilation=compilation.ReplaceSyntaxTree(tree,replacement);
            schemaCompilation=schemaCompilation.ReplaceSyntaxTree(tree,replacement);
        }
        if(collationErrors.Count>0){return new([],new(hash,"",collationErrors.ToArray(),[]));}
        IMethodSymbol? auditEntry=null;if(entryType is not null){
            if(global::Seamless.Database.Generator.ManagedQueryEntryGenerator.FindEntry(schemaCompilation,entryType,entryMember??"") is not{} entry){
                return new([],new(hash,"",[new("ManagementEntry","公開のstaticメソッドまたは型付き読取口への拡張メンバーを1つ指定してください。")],[]));
            }
            var bridge=global::Seamless.Database.Generator.ManagedQueryEntryGenerator.Bridge(entryType,entry);
            var bridgeTree=CSharpSyntaxTree.ParseText(bridge,parse,"ManagementEntry.g.cs");
            compilation=compilation.AddSyntaxTrees(bridgeTree);schemaCompilation=schemaCompilation.AddSyntaxTrees(bridgeTree);
            auditEntry=global::Seamless.Database.Generator.ManagedQueryEntryGenerator.AuditMethod(schemaCompilation,entry);
        }
        var output=RunLinqGenerator(compilation,parse,prepared.AdditionalFiles,out var linqDiagnostics);
        output=output.AddSyntaxTrees(schemaCompilation.SyntaxTrees.Except(compilation.SyntaxTrees));
        using var pe=new MemoryStream();
        ResourceDescription[] resources=[];
        if(entryType is null&&check is null){
            var exportSource=new Seamless.Database.Compilation.PublishedSqlObjects(source.Files.Where(SourceEditor.IsCSharp).Select(f=>new Seamless.Database.Compilation.NativeSourceFile(f.Path,f.Text)).ToArray(),source.Defines??[]);
            resources=[exportSource.AsResource()];
        }
        var emit=output.Emit(pe,manifestResources:resources);
        var diagnostics=schemaDiagnostics.Concat(linqDiagnostics).Concat(emit.Diagnostics).Where(item=>item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning||item.Id=="FLINQ011").Distinct().Select(SourceEditor.ToDiagnostic).Select(item=>{if(item.Code is "FLINQ002" or "CS8785"){return item with{Severity="Error"};}return item;}).ToArray();
        if(!emit.Success||diagnostics.Any(item=>item.Severity=="Error")){return new([],new(hash,"",diagnostics,[]));}
        var bytes=pe.ToArray();var artifactHash=Convert.ToHexString(SHA256.HashData(bytes));QueryAuditMetadata? audit=null;if(auditEntry is not null){audit=QueryAuditMetadataBuilder.Create(auditEntry,schemaCompilation,bytes,hash,artifactHash);}pe.Position=0;return new(bytes,new(hash,artifactHash,diagnostics,ExecutionPlanDocument.Read(pe))){AuditMetadata=audit};
    }

    private sealed class CollatedQueryRewriter(SemanticModel model,List<DiagnosticInfo> errors):CSharpSyntaxRewriter{
        public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node){
            var visited=(BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
            if(!node.IsKind(SyntaxKind.EqualsExpression)&&!node.IsKind(SyntaxKind.NotEqualsExpression)){return visited;}
            if(model.GetTypeInfo(node.Left).ConvertedType?.SpecialType!=SpecialType.System_String
                ||model.GetTypeInfo(node.Right).ConvertedType?.SpecialType!=SpecialType.System_String){return visited;}
            var collation=this.Merge(this.Name(node.Left),this.Name(node.Right));
            if(collation is null){return visited;}
            var equal=SyntaxFactory.ParseExpression($"{Comparer(collation)}.Equals(({visited.Left}),({visited.Right}))");
            return (node.IsKind(SyntaxKind.NotEqualsExpression)?SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression,equal):equal)
                .WithTriviaFrom(visited);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node){
            var visited=(InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if(model.GetSymbolInfo(node).Symbol is not IMethodSymbol method
                ||method.ContainingType.ToDisplayString() is not ("System.Linq.Enumerable" or "Seamless.Linq.Enumerable")
                ||method.Name is not ("Join" or "GroupJoin" or "GroupBy" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
                ||method.Parameters.Any(static parameter=>parameter.Name=="comparer")){return visited;}
            if(method.ContainingType.GetMembers(method.Name).OfType<IMethodSymbol>().All(candidate=>
                candidate.Arity!=method.Arity||candidate.Parameters.Length!=(method.ReducedFrom??method).Parameters.Length+1
                ||candidate.Parameters[^1].Name!="comparer")){return visited;}
            if(model.GetOperation(node) is not Microsoft.CodeAnalysis.Operations.IInvocationOperation call){return visited;}
            string? collation=null;
            foreach(var argument in call.Arguments){
                if(argument.Parameter?.Name is not ("keySelector" or "outerKeySelector" or "innerKeySelector")
                    ||argument.Syntax is not ArgumentSyntax { Expression:LambdaExpressionSyntax { ExpressionBody:{} body } }){continue;}
                collation=this.Merge(collation,this.Name(body));
            }
            if(collation is null){return visited;}
            var comparer=SyntaxFactory.Argument(SyntaxFactory.ParseExpression(Comparer(collation)))
                .WithNameColon(SyntaxFactory.NameColon("comparer"));
            return visited.AddArgumentListArguments(comparer);
        }

        private string? Name(ExpressionSyntax expression){
            while(expression is ParenthesizedExpressionSyntax parentheses){expression=parentheses.Expression;}
            return model.GetSymbolInfo(expression).Symbol?.GetAttributes().FirstOrDefault(attribute=>
                attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.CollationAttribute")?.ConstructorArguments[0].Value as string;
        }

        private string? Merge(string? first,string? second){
            if(first is not null&&second is not null&&!first.Equals(second,StringComparison.OrdinalIgnoreCase)){
                errors.Add(new("CollationConflict",$"\"{first}\" と \"{second}\" を比較するクエリには比較器を明示してください。"));
                return null;
            }
            return first??second;
        }

        private static string Comparer(string name)=>
            "global::Seamless.Database.SqlServer.Functions.SqlCollation.Get("+Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(name,true)+").Comparer";
    }
    // 使用制限の規則は DB 生成器の解析器(SDK のビルドでも働く)と同じものを使う。
    internal static DiagnosticInfo[] ValidatePolicy(CSharpCompilation compilation,SyntaxTree[] trees)=>
        trees.SelectMany(tree=>global::Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer.Check(compilation.GetSemanticModel(tree),CancellationToken.None)
            .Select(item=>new DiagnosticInfo("ManagementCodePolicy",item.Reason,tree.FilePath,item.Node.SpanStart,item.Node.Span.Length))).ToArray();
}

