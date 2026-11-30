using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Hosting;

public sealed record GeneratedAssemblyBuildOptions(string WorkingDirectory,string CacheDirectory,string DotNetExecutable,string GeneratorAssemblyPath,IReadOnlyList<string> ReferencePaths){
    public TimeSpan Timeout{get;init;}=TimeSpan.FromMinutes(10);
    public IReadOnlyList<string> NativeAnalyzerPaths{get;init;}=[];
}

/// <summary>配布された runtime / generator だけで、世代ごとの隔離プロジェクトをビルドする。</summary>
public sealed partial class GeneratedAssemblyBuilder{
    private readonly GeneratedAssemblyBuildOptions options;
    public GeneratedAssemblyBuilder(GeneratedAssemblyBuildOptions options){
        ArgumentNullException.ThrowIfNull(options);ArgumentNullException.ThrowIfNull(options.ReferencePaths);this.options=options with{ReferencePaths=Array.AsReadOnly(options.ReferencePaths.ToArray()),NativeAnalyzerPaths=Array.AsReadOnly(options.NativeAnalyzerPaths.ToArray())};
        foreach(var path in new[]{options.WorkingDirectory,options.CacheDirectory,options.DotNetExecutable,options.GeneratorAssemblyPath}.Concat(options.ReferencePaths).Concat(options.NativeAnalyzerPaths)){if(!Path.IsPathFullyQualified(path)){throw new ArgumentException("Generation build paths must be absolute.",nameof(options));}}
        if(!File.Exists(options.DotNetExecutable)||!File.Exists(options.GeneratorAssemblyPath)||options.ReferencePaths.Concat(options.NativeAnalyzerPaths).Any(static path=>!File.Exists(path))){throw new FileNotFoundException("A configured generation build dependency is missing.");}
        if(options.Timeout<=TimeSpan.Zero){throw new ArgumentOutOfRangeException(nameof(options));}
    }
    public Task<GeneratedAssemblyArtifact> BuildAsync(DatabaseCatalog catalog,CancellationToken cancellationToken=default)=>this.BuildAsync(catalog,null,cancellationToken);
    internal async Task<GeneratedAssemblyArtifact> BuildAsync(DatabaseCatalog catalog,string? authorSource,CancellationToken cancellationToken,
        IReadOnlyList<RetiredAuthoredTable>? retiredTables=null){
        ArgumentNullException.ThrowIfNull(catalog);cancellationToken.ThrowIfCancellationRequested();
        var generated=CSharpDatabaseGenerator.Generate(catalog,true,true,false,true);
        var compiledSource=authorSource;
        string? procedureSource=null;
        if(authorSource is not null){
            var (fullRowTables,relations)=this.FindAuthoredTables(catalog,generated,authorSource,retiredTables,cancellationToken,out compiledSource,out procedureSource);
            if(fullRowTables.Count>0||relations.Count>0){generated=CSharpDatabaseGenerator.GenerateGatewayAuthorTables(catalog,fullRowTables,relations);}
        }
        var id=Guid.NewGuid().ToString("N");
        if(compiledSource is not null){generated=generated with{Files=[..generated.Files,new(Compilation.PublishedSqlObjects.GatewayAuthorPath,compiledSource)]};}
        var root=Path.Combine(this.options.WorkingDirectory,id);var cache=Path.Combine(this.options.CacheDirectory,id);Directory.CreateDirectory(root);Directory.CreateDirectory(cache);
        foreach(var source in generated.Files){
            var path=Path.GetFullPath(Path.Combine(root,"Sources",source.RelativePath));var prefix=Path.GetFullPath(Path.Combine(root,"Sources"))+Path.DirectorySeparatorChar;
            if(!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)){throw new InvalidDataException("A generated source path escapes the generation directory.");}
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);await File.WriteAllTextAsync(path,source.RelativePath==Compilation.PublishedSqlObjects.GatewayAuthorPath?procedureSource??source.Content:source.Content,cancellationToken).ConfigureAwait(false);
        }
        var assemblyName="Seamless.Generated.Generation_"+id;
        var properties=new XElement("PropertyGroup",new XElement("TargetFramework","net10.0"),new XElement("LangVersion","14"),new XElement("Nullable","enable"),new XElement("AssemblyName",assemblyName),new XElement("BaseIntermediateOutputPath",Path.Combine(cache,"obj")+Path.DirectorySeparatorChar),new XElement("OutputPath",Path.Combine(root,"assembly")+Path.DirectorySeparatorChar),new XElement("AppendTargetFrameworkToOutputPath","false"),new XElement("UseSharedCompilation","false"),new XElement("NuGetAudit","false"));
        var references=new XElement("ItemGroup",this.options.ReferencePaths.Distinct(StringComparer.OrdinalIgnoreCase).Select(path=>new XElement("Reference",new XAttribute("Include",Path.GetFileNameWithoutExtension(path)),new XElement("HintPath",path),new XElement("Private","false"))));
        references.Add(new XElement("Analyzer",new XAttribute("Include",this.options.GeneratorAssemblyPath)));
        if(compiledSource is not null){
            properties.Add(new XElement("Features","InterceptorsPreview"),new XElement("InterceptorsNamespaces","Intercept"),
                new XElement("InterceptorsPreviewNamespaces","Intercept"));
            var analyzer=global::Seamless.Execution.CompilationReferences.PathFor(typeof(global::Seamless.FLinq.Generator.FLinqIncrementalGenerator).Assembly);
            references.Add(new XElement("Analyzer",new XAttribute("Include",analyzer)));
        }
        var exportSource=new Compilation.PublishedSqlObjects(generated.Files.Select(f=>new Compilation.NativeSourceFile(f.RelativePath,f.Content)).ToArray(),[]);
        var resource=Compilation.PublishedSqlObjects.Resource;
        await File.WriteAllBytesAsync(Path.Combine(root,resource),JsonSerializer.SerializeToUtf8Bytes(exportSource),cancellationToken).ConfigureAwait(false);
        references.Add(new XElement("EmbeddedResource",new XAttribute("Include",resource),new XElement("LogicalName",resource)));
        var definesFile=Compilation.PublishedSqlObjects.SdkDefinesResource;
        await File.WriteAllTextAsync(Path.Combine(root,definesFile),"",cancellationToken).ConfigureAwait(false);
        references.Add(new XElement("EmbeddedResource",new XAttribute("Include",definesFile),new XElement("LogicalName",definesFile)));
        var captureDefines=new XElement("Target",new XAttribute("Name","CapturePublishedDefines"),new XAttribute("BeforeTargets","CoreCompile"),
            new XElement("WriteLinesToFile",new XAttribute("File",definesFile),new XAttribute("Lines","$(DefineConstants)"),new XAttribute("Overwrite","true")));
        var project=Path.Combine(root,"Generation.csproj");new XDocument(new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),properties,references,captureDefines)).Save(project);
        new XDocument(new XElement("configuration",new XElement("packageSources",new XElement("clear")))).Save(Path.Combine(root,"NuGet.Config"));
        await this.CompileProjectAsync(root,cache,project,cancellationToken).ConfigureAwait(false);
        var assembly=Path.Combine(root,"assembly",assemblyName+".dll");string hash;using(var input=File.OpenRead(assembly)){hash=Convert.ToHexString(SHA256.HashData(input));}
        var typeName=generated.TypeNamespace+"."+generated.DatabaseName;
        var manifest=Path.Combine(root,"assembly.json");
        await using(var file=new FileStream(manifest,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){
            await JsonSerializer.SerializeAsync(file,new Manifest(1,id,Path.GetRelativePath(root,assembly),hash,typeName,generated.SchemaFingerprint),cancellationToken:cancellationToken).ConfigureAwait(false);file.Flush(true);
        }
        return new(id,assembly,hash,typeName,generated,cache){Catalog=catalog,AuthorSource=authorSource};
    }

    private (HashSet<(string Schema,string Table)> FullRows,HashSet<(string Schema,string Table)> Relations) FindAuthoredTables(DatabaseCatalog catalog,GeneratedDatabase generated,string source,
        IReadOnlyList<RetiredAuthoredTable>? retiredTables,CancellationToken cancellation,out string compiledSource,out string? procedureSource){
        compiledSource=source;
        var (root,model)=this.ReadAuthorSource(source,cancellation);
        var compilation=model.Compilation;
        var fullRowType=compilation.GetTypeByMetadataName("Seamless.Database.Table`1");
        var fullRowRelationType=compilation.GetTypeByMetadataName("Seamless.Database.Relation`1");
        var keyedRelationType=compilation.GetTypeByMetadataName("Seamless.Database.Relation`2");
        var fullRows=new HashSet<(string,string)>();
        var relations=new HashSet<(string,string)>();
        var indexes=new Dictionary<PropertyDeclarationSyntax,AttributeListSyntax>();
        foreach(var syntax in root.DescendantNodes().OfType<PropertyDeclarationSyntax>()){
            cancellation.ThrowIfCancellationRequested();
            if(model.GetDeclaredSymbol(syntax,cancellation) is not IPropertySymbol{Type:INamedTypeSymbol type} property||
                property.ContainingType.ContainingNamespace.ToDisplayString()!=generated.TypeNamespace+".Schemas"||
                property.ContainingType.ContainingType is not null){continue;}
            var path=property.ContainingType.Name+"."+property.Name;
            if(retiredTables?.FirstOrDefault(previous=>previous.ClrPath==path&&
                previous.Sha256==Compilation.PublishedSqlObjects.ViewSignature(syntax)) is{} retired){
                throw new Query.SqlQueryException("The C# definition would restore a dropped table: "+retired.Schema+"."+retired.Name+".",2714);
            }
            var fullRowRelation=SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,fullRowRelationType);
            var keyedRelation=SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,keyedRelationType);
            var fullRow=fullRowRelation||SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,fullRowType);
            if(!fullRow&&!keyedRelation){continue;}
            var binding=generated.Tables.SingleOrDefault(item=>item.Kind==GeneratedRelationKind.Table&&item.ObjectName==path);
            if(binding is null){continue;}
            var table=catalog.Schemas.Single(item=>item.Name==binding.SourceSchema).Tables.Single(item=>item.Name==binding.SourceTable);
            if(fullRow){
                if(table.PrimaryKey is not null){throw new InvalidDataException($"全列キーの宣言と SQL の主キー定義が競合しています: {binding.SourceSchema}.{binding.SourceTable}");}
                fullRows.Add((binding.SourceSchema,binding.SourceTable));
            }
            if(fullRowRelation||keyedRelation){relations.Add((binding.SourceSchema,binding.SourceTable));}
            if(table.SecondaryIndexes.Count==0){continue;}
            var declared=property.GetAttributes().Where(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.IndexAttribute")
                .Select(static attribute=>attribute.ConstructorArguments.FirstOrDefault().Value as string).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing=table.SecondaryIndexes.Where(index=>!declared.Contains(index.Name)).Select(index=>{
                var column=binding.Columns.Single(column=>column.SourceName==index.Column);
                var arguments=new List<AttributeArgumentSyntax>{StringArgument(index.Name),StringArgument(column.PropertyName)};
                if(column.Type.Kind==DatabaseTypeKind.String){
                    arguments.Add(SyntaxFactory.AttributeArgument(SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression))
                        .WithNameEquals(SyntaxFactory.NameEquals("UseColumnCollation")));
                }
                return SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::Seamless.Database.IndexAttribute"),
                    SyntaxFactory.AttributeArgumentList(SyntaxFactory.SeparatedList(arguments)));
            }).ToArray();
            if(missing.Length!=0){indexes.Add(syntax,SyntaxFactory.AttributeList(SyntaxFactory.SeparatedList(missing)));}
        }
        var procedureRoot=PrepareRelationProcedureBodies(root,model,generated.TypeNamespace+".Procedures",cancellation);
        if(indexes.Count!=0){
            compiledSource=AddIndexes(root).ToFullString();
        }
        procedureSource=procedureRoot is null?null:AddIndexes(procedureRoot).ToFullString();
        return (fullRows,relations);

        SyntaxNode AddIndexes(SyntaxNode sourceRoot){
            if(indexes.Count==0){return sourceRoot;}
            var targets=sourceRoot.DescendantNodes().OfType<PropertyDeclarationSyntax>()
                .Zip(root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
                .Where(pair=>indexes.ContainsKey(pair.Second)).ToDictionary(pair=>pair.First,pair=>indexes[pair.Second]);
            return sourceRoot.ReplaceNodes(targets.Keys,(original,rewritten)=>rewritten.AddAttributeLists(targets[original]));
        }
        static AttributeArgumentSyntax StringArgument(string value)=>SyntaxFactory.AttributeArgument(
            SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,SyntaxFactory.Literal(value)));
    }
    internal GatewaySchemaCatalog RemoveAuthoredTables(GatewaySchemaCatalog previous,GatewaySchemaCatalog next,CancellationToken cancellation){
        if(previous.AuthorSource is not{} source){return next;}
        var remainingIds=next.Tables.Select(table=>table.Id).ToHashSet();
        var removed=previous.Tables.Where(table=>!remainingIds.Contains(table.Id))
            .Select(table=>(table.Schema,table.Name)).ToHashSet();
        if(removed.Count==0){return next;}
        var generated=CSharpDatabaseGenerator.Generate(previous.Definition,true,true,false,true);
        var paths=generated.Tables.Where(table=>table.Kind==GeneratedRelationKind.Table&&removed.Contains((table.SourceSchema,table.SourceTable)))
            .ToDictionary(table=>table.ObjectName,StringComparer.Ordinal);
        var (root,model)=this.ReadAuthorSource(source,cancellation);
        var declarations=new List<PropertyDeclarationSyntax>();
        var retired=new List<RetiredAuthoredTable>();
        foreach(var syntax in root.DescendantNodes().OfType<PropertyDeclarationSyntax>()){
            if(model.GetDeclaredSymbol(syntax,cancellation) is not IPropertySymbol{Type:INamedTypeSymbol type} property
                ||property.ContainingType.ContainingType is not null
                ||property.ContainingType.ContainingNamespace.ToDisplayString()!=generated.TypeNamespace+".Schemas"
                ||type.OriginalDefinition.ContainingNamespace.ToDisplayString()!="Seamless.Database"
                ||type.OriginalDefinition.MetadataName is not ("Table`1" or "Table`2" or "Relation`1" or "Relation`2")){continue;}
            var path=property.ContainingType.Name+"."+property.Name;
            if(!paths.TryGetValue(path,out var table)){continue;}
            declarations.Add(syntax);
            retired.Add(new(table.SourceSchema,table.SourceTable,path,Compilation.PublishedSqlObjects.ViewSignature(syntax)));
        }
        if(declarations.Count==0){return next;}
        return next with{
            AuthorSource=root.RemoveNodes(declarations,SyntaxRemoveOptions.KeepExteriorTrivia|SyntaxRemoveOptions.KeepUnbalancedDirectives)!.ToFullString(),
            RetiredAuthoredTables=[..next.RetiredAuthoredTables??[],..retired]
        };
    }
    private (SyntaxNode Root,SemanticModel Model) ReadAuthorSource(string source,CancellationToken cancellation){
        var tree=CSharpSyntaxTree.ParseText(source,new CSharpParseOptions(LanguageVersion.CSharp14),cancellationToken:cancellation);
        var references=this.options.ReferencePaths.Distinct(StringComparer.OrdinalIgnoreCase)
            .Concat([typeof(object).Assembly.Location,typeof(global::System.Runtime.GCSettings).Assembly.Location])
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(static path=>MetadataReference.CreateFromFile(path));
        var compilation=CSharpCompilation.Create("GatewayAuthorDeclarations",[tree],references);
        return (tree.GetRoot(cancellation),compilation.GetSemanticModel(tree));
    }
    // Gateway invokes the procedure via reflection. A concrete call site inside the original entry lets FLinq replace its body.
    private static SyntaxNode? PrepareRelationProcedureBodies(SyntaxNode root,SemanticModel model,string procedureNamespace,CancellationToken cancellation){
        var bodies=new Dictionary<TypeDeclarationSyntax,(string Helper,List<(MethodDeclarationSyntax Entry,MethodDeclarationSyntax Forwarder,MethodDeclarationSyntax Body)> Methods)>();
        foreach(var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>()){
            if(method.TypeParameterList is not null||method.AttributeLists.Count==0||
                !method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(static call=>call.Expression is
                    MemberAccessExpressionSyntax{Name.Identifier.ValueText:"AssignRelations"} or SimpleNameSyntax{Identifier.ValueText:"AssignRelations"})){continue;}
            var extension=method.Parent as ExtensionBlockDeclarationSyntax;
            if((extension?.Parent??method.Parent) is not TypeDeclarationSyntax owner||
                model.GetDeclaredSymbol(owner,cancellation) is not INamedTypeSymbol containingType||
                containingType.ContainingType is not null||containingType.ContainingNamespace.ToDisplayString()!=procedureNamespace){continue;}
            var attributes=method.AttributeLists.SelectMany(list=>list.Attributes)
                .Where(attribute=>model.GetTypeInfo(attribute,cancellation).Type?.ToDisplayString()==typeof(ProcedureAttribute).FullName).ToHashSet();
            if(attributes.Count==0){continue;}
            var parameters=method.ParameterList.Parameters;
            if(extension?.ParameterList?.Parameters is [var receiver]){
                parameters=parameters.Insert(0,receiver);
            }
            var existing=parameters.Select(static parameter=>parameter.WithModifiers(
                SyntaxFactory.TokenList(parameter.Modifiers.Where(static token=>!token.IsKind(SyntaxKind.ThisKeyword)))));
            if(!bodies.TryGetValue(owner,out var group)){
                var helper="__SeamlessRelationProcedures";
                while(containingType.GetMembers(helper).Length!=0){helper+="_";}
                bodies.Add(owner,group=(helper,[]));
            }
            var name=method.Identifier.Text;
            var modifiers=SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.InternalKeyword),SyntaxFactory.Token(SyntaxKind.StaticKeyword))
                .AddRange(method.Modifiers.Where(static token=>token.IsKind(SyntaxKind.AsyncKeyword)||token.IsKind(SyntaxKind.UnsafeKeyword)));
            var lists=method.AttributeLists.Select(list=>list.WithAttributes(SyntaxFactory.SeparatedList(list.Attributes.Where(attribute=>!attributes.Contains(attribute)))))
                .Where(static list=>list.Attributes.Count!=0);
            var body=method.WithModifiers(modifiers)
                .WithAttributeLists(SyntaxFactory.List(lists)).WithParameterList(method.ParameterList.WithParameters(SyntaxFactory.SeparatedList(existing)))
                .NormalizeWhitespace().WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);
            var arguments=string.Join(",",parameters.Select(static parameter=>string.Concat(parameter.Modifiers
                .Where(static token=>token.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword).Select(static token=>token.Text+" "))+parameter.Identifier.Text));
            var statement=(BlockSyntax)SyntaxFactory.ParseStatement("{"+(method.ReturnType is PredefinedTypeSyntax{Keyword.RawKind:(int)SyntaxKind.VoidKeyword}?"":"return ")+group.Helper+"."+name+"("+arguments+");}");
            var forwarder=method.WithBody(statement).WithExpressionBody(null).WithSemicolonToken(default)
                .WithModifiers(SyntaxFactory.TokenList(method.Modifiers.Where(static token=>!token.IsKind(SyntaxKind.AsyncKeyword))));
            group.Methods.Add((method,forwarder,body));
        }
        return bodies.Count==0?null:root.ReplaceNodes(bodies.Keys,(original,rewritten)=>{
            var (helperName,entries)=bodies[original];
            var forwarders=entries.ToDictionary(static entry=>entry.Entry,static entry=>entry.Forwarder);
            // FLinq reconstructs ordinary methods, but skips methods whose declaring type is static.
            var helper=SyntaxFactory.ClassDeclaration(helperName).AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword),SyntaxFactory.Token(SyntaxKind.SealedKeyword))
                .AddMembers(entries.Select(static entry=>entry.Body).ToArray()).NormalizeWhitespace().WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);
            return rewritten.ReplaceNodes(forwarders.Keys,(entry,_)=>forwarders[entry]).AddMembers(helper);
        });
    }
    private async Task CompileProjectAsync(string root,string cache,string project,CancellationToken cancellationToken){
        var outputLog=Path.Combine(cache,"build.stdout.log");var errorLog=Path.Combine(cache,"build.stderr.log");
        var start=new ProcessStartInfo(this.options.DotNetExecutable){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var argument in new[]{"build",project,"--configuration","Release","--nologo","-m:1","-p:UseSharedCompilation=false"}){start.ArgumentList.Add(argument);}
        var intermediate=Path.Combine(cache,"obj")+Path.DirectorySeparatorChar;
        start.ArgumentList.Add("-p:BaseIntermediateOutputPath="+intermediate);start.ArgumentList.Add("-p:MSBuildProjectExtensionsPath="+intermediate);
        var temporary=Path.Combine(root,"tmp");Directory.CreateDirectory(temporary);start.Environment["TEMP"]=temporary;start.Environment["TMP"]=temporary;
        start.Environment["DOTNET_CLI_HOME"]=Path.Combine(this.options.CacheDirectory,"cli");start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]="1";start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"]="1";start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]="0";start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"]="false";start.Environment["NUGET_PACKAGES"]=Path.Combine(this.options.CacheDirectory,"packages");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);timeout.CancelAfter(this.options.Timeout);
        using var process=Process.Start(start)??throw new InvalidOperationException("The generation compiler could not be started.");
        await using var output=new FileStream(outputLog,FileMode.Create,FileAccess.Write,FileShare.Read);await using var error=new FileStream(errorLog,FileMode.Create,FileAccess.Write,FileShare.Read);
        var copyOutput=process.StandardOutput.BaseStream.CopyToAsync(output);var copyError=process.StandardError.BaseStream.CopyToAsync(error);
        try{await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);}
        catch(OperationCanceledException){
            if(!process.HasExited){process.Kill(true);await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);}
            await Task.WhenAll(copyOutput,copyError).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();throw new TimeoutException("The generation build exceeded its timeout. Logs: "+cache);
        }
        await Task.WhenAll(copyOutput,copyError).ConfigureAwait(false);await output.FlushAsync(cancellationToken).ConfigureAwait(false);await error.FlushAsync(cancellationToken).ConfigureAwait(false);
        if(process.ExitCode!=0){throw new InvalidDataException("The generated project did not compile. Logs: "+cache);}
    }
    private sealed record Manifest(int Version,string Id,string Assembly,string Sha256,string TypeName,string SchemaFingerprint);
}

public sealed record GeneratedAssemblyArtifact(string Id,string AssemblyPath,string Sha256,string TypeName,GeneratedDatabase Generated,string LogDirectory){
    internal string? AuthorSource{get;init;}
    public DatabaseCatalog? Catalog{get;init;}
    public LoadedDatabaseGeneration Load(DatabaseContainerOptions options)=>new(this,options);
}

/// <summary>Database / adapter と ALC を同じ世代として所有する。外部の参照は lease 側で管理する。</summary>
public sealed class LoadedDatabaseGeneration:IDisposable{
    private GenerationLoadContext? context;
    private DatabaseContainer? database;
    private InProcessDatabaseAdapter? adapter;
    internal LoadedDatabaseGeneration(GeneratedAssemblyArtifact artifact,DatabaseContainerOptions options){
        this.Generated=artifact.Generated;
        if(!artifact.Generated.IsCollectible){throw new InvalidDataException("The generated database is not in the collectible profile.");}
        using(var input=File.OpenRead(artifact.AssemblyPath)){if(!string.Equals(Convert.ToHexString(SHA256.HashData(input)),artifact.Sha256,StringComparison.OrdinalIgnoreCase)){throw new InvalidDataException("The generated assembly hash does not match.");}}
        var loading=new GenerationLoadContext();this.context=loading;this.UnloadReference=new(loading);
        try{
            var assembly=loading.LoadFromAssemblyPath(artifact.AssemblyPath);var type=assembly.GetType(artifact.TypeName,true)!;
            if(type.GetField("GeneratedSchemaFingerprint")?.GetRawConstantValue() as string!=artifact.Generated.SchemaFingerprint){throw new InvalidDataException("The generated schema fingerprint does not match.");}
            options=options with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
            this.database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
            var initialize=type.GetMethod("EnsureTablesCreated",Type.EmptyTypes)??throw new InvalidDataException("The generated database has no table initializer.");initialize.Invoke(this.database,null);this.adapter=new(this.database,artifact.Generated.Tables,artifact.Catalog,artifact.AuthorSource);
        }catch(TargetInvocationException error)when(error.InnerException is not null){this.Dispose();global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();throw;}
        catch{this.Dispose();throw;}
    }
    public WeakReference UnloadReference{get;}
    public GeneratedDatabase Generated{get;}
    public DatabaseContainer Database=>this.database??throw new ObjectDisposedException(nameof(LoadedDatabaseGeneration));
    public InProcessDatabaseAdapter Adapter=>this.adapter??throw new ObjectDisposedException(nameof(LoadedDatabaseGeneration));
    public void Dispose(){
        this.database?.Dispose();this.database=null;this.adapter=null;var loading=this.context;this.context=null;if(loading is not null){CollectibleFormatterCache.Release(loading);loading.Unload();}
    }
    private sealed class GenerationLoadContext():AssemblyLoadContext(isCollectible:true){
        protected override Assembly? Load(AssemblyName name)=>Default.Assemblies.FirstOrDefault(assembly=>AssemblyName.ReferenceMatchesDefinition(assembly.GetName(),name));
    }
}
