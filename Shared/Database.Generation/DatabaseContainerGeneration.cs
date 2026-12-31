using static Shared.Database.Generation.DatabaseGenerationHelpers;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.Operations;

namespace Shared.Database.Generation;

internal sealed partial class DatabaseContainerGeneration:IIncrementalGenerator {
    private const string DatabaseNamespace = "Seamless.Database";
    private const string ContainerBaseFullName = "Seamless.Database.DatabaseContainer";
    private const string SchemaBaseFullName = "Seamless.Database.DatabaseSchema";
    private const string ReservedCatalogName = "DatabaseObjects";

    private static readonly DiagnosticDescriptor DuplicateName = new(
        id: "SDB001",
        title: "Duplicate database object name",
        messageFormat: "Database object name '{0}' is duplicated",
        category: "Seamless.Database.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
    private static readonly DiagnosticDescriptor ReservedName = new(
        id: "SDB002",
        title: "Reserved database object name",
        messageFormat: "Database object name '{0}' conflicts with a generated or inherited member",
        category: "Seamless.Database.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
    private static readonly DiagnosticDescriptor InvalidTableRule = new(
        "SDB006","テーブルルールを接続できません","{0}","Seamless.Database.Generator",DiagnosticSeverity.Error,true);
    private static readonly DiagnosticDescriptor ConnectedTableRule = new(
        "SDB007","テーブルルールの接続情報","{0}","Seamless.Database.Generator",DiagnosticSeverity.Hidden,true,
        customTags:[WellKnownDiagnosticTags.NotConfigurable]);
    private static readonly DiagnosticDescriptor InvalidDatabaseConstraint=new(
        "SDB011","DB 制約の宣言を確認してください","DB 制約 '{0}' は、DB の partial クラスに同名の制約を重複させず、IReader を一つ受け取る static bool メソッドとして宣言してください。",
        "Seamless.Database.Generator",DiagnosticSeverity.Error,true);

    private static readonly DiagnosticDescriptor SchemaPropertyName=new(
        "SDB012","スキーマのプロパティ名を型名とそろえてください","スキーマのプロパティ '{0}' の名前を、型名 '{1}' と同じにしてください。スキーマ名は型名(違うときは SqlName 属性)から決まります。",
        "Seamless.Database.Generator",DiagnosticSeverity.Error,true);

    private static readonly DiagnosticDescriptor NestedSchema=new(
        "SDB013","スキーマは1段だけです","スキーマ '{0}' の中にスキーマ '{1}' は置けません。スキーマは型名で名前が決まり、Container の外の Schemas 名前空間に置くため、入れ子にできません(SQL Server のスキーマにも入れ子はありません)。",
        "Seamless.Database.Generator",DiagnosticSeverity.Error,true);

    private static readonly DiagnosticDescriptor PartialRequired=new(
        "SDB014","partial を付けてください","'{0}' に partial を付けてください。DB の生成器がこの型に表・スキーマ・ビュー・関数の入口を足します。",
        "Seamless.Database.Generator",DiagnosticSeverity.Error,true);
    private static readonly DiagnosticDescriptor ForeignKeyMismatch=new(
        "SDB015","外部キーの列を参照先のキーとそろえてください","{0}",
        "Seamless.Database.Generator",DiagnosticSeverity.Error,true);
    private static readonly DiagnosticDescriptor InvalidOptimizationLevel=new(
        "SDB017","DB の最適化段階を確認してください","SeamlessOptimizationLevel には 0、1、2、3 のいずれかを指定してください。",
        "Seamless.Database.Generator",DiagnosticSeverity.Error,true);
    private static readonly DiagnosticDescriptor InvalidRelationColumn=new(
        "SDB016","Relation の列の型を確かめてください","{0}",
        "Seamless.Database.Generator",DiagnosticSeverity.Error,true);

    private static bool IsDatabaseConstraint(IMethodSymbol method)=>method.GetAttributes().Any(static attribute=>
        attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.DatabaseConstraintAttribute");

    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var types = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node,_) => node is TypeDeclarationSyntax,
                static (syntaxContext,_) => CreateTypeTarget(syntaxContext))
            .Where(static target => target is not null)
            .Select(static (target,_) => target!);

        var triggerCalls=context.SyntaxProvider.CreateSyntaxProvider(
            static (node,_)=>node is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{ Name.Identifier.ValueText:
                "After" or "AfterInsert" or "AfterUpdate" or "AfterDelete"}},
            static (syntaxContext,_)=>ReadTriggerCall(syntaxContext))
            .Where(static call=>call is not null).Select(static (call,_)=>call!);
        // [関係代数言語] `.rel` の追加ファイル。無ければ空なので、今の生成物は変わらない。
        var relational=context.AdditionalTextsProvider.Where(static text=>IsRelationalFile(text.Path))
            .Select(static (text,cancellationToken)=>ReadRelationalText(text,cancellationToken)).Collect();
        var optimize=context.AnalyzerConfigOptionsProvider.Select(static (provider,_)=>{
            var options=provider.GlobalOptions;
            return (OptimizationLevel(options),RelationalOptimizationEnabled(options),
                options.TryGetValue("build_property.SeamlessDatabaseBuild",out var enabled)&&string.Equals(enabled,"true",StringComparison.OrdinalIgnoreCase),
                ClientSourceRoot(options));
        });
        context.RegisterSourceOutput(types.Collect().Combine(triggerCalls.Collect()).Combine(relational.Combine(optimize)).Combine(context.CompilationProvider),static (productionContext,input)=>
            Generate(productionContext,input.Left.Left.Left,input.Left.Left.Right,input.Left.Right.Left,input.Left.Right.Right,input.Right));
    }

    private static TypeTarget? CreateTypeTarget(GeneratorSyntaxContext context) {
        var declaration = (TypeDeclarationSyntax)context.Node;
        if(context.SemanticModel.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol) {
            return null;
        }
        if(symbol.IsExtension){return null;}
        return new(symbol,declaration.Modifiers.Any(SyntaxKind.PartialKeyword)){Extensions=ReadExtensions(symbol,context.SemanticModel)};
    }

    // [ビュー・関数/書き方] ビュー・関数は、生成される入口の共通インターフェース(<コンテナ>.IReader、スキーマは <スキーマ>.IReader)への拡張メンバーとして書く。
    // その型はこの生成器が作るので、受け手の型はまだ解決できない。受け手の修飾名から、コンテナと所属スキーマを決める。
    private static ImmutableArray<ExtensionReceiver> ReadExtensions(INamedTypeSymbol symbol,SemanticModel model){
        if(!symbol.IsStatic||symbol.ContainingType is not null){return [];}
        var builder=ImmutableArray.CreateBuilder<ExtensionReceiver>();
        foreach(var extension in symbol.GetTypeMembers().Where(static type=>type.IsExtension&&type.Arity==0)){
            if(extension.ExtensionParameter?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ParameterSyntax{Type:QualifiedNameSyntax receiver}
                ||receiver.SyntaxTree!=model.SyntaxTree){
                continue;
            }
            var name=receiver.Right.Identifier.ValueText;
            var ownerSyntax=receiver.Left;
            var suffix=new Stack<string>();
            var owner=model.GetSymbolInfo(ownerSyntax).Symbol;
            while(owner is null&&ownerSyntax is QualifiedNameSyntax qualified){
                suffix.Push(qualified.Right.Identifier.ValueText);
                ownerSyntax=qualified.Left;
                owner=model.GetSymbolInfo(ownerSyntax).Symbol;
            }
            var ownerName=owner?.ToDisplayString()??ownerSyntax.ToString().Replace("global::",string.Empty).Replace("@",string.Empty);
            var schemaReader=string.Join(".",new[]{ownerName}.Concat(suffix));
            builder.Add(new(suffix.Count==0?owner:null,name,schemaReader,extension,NamespaceName(symbol.ContainingNamespace)));
        }
        return builder.ToImmutable();
    }

    internal static string ClientSourceRoot(global::Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions options){
        if(options.TryGetValue("build_property.SeamlessDatabaseSourceRoot",out var root)&&!string.IsNullOrWhiteSpace(root)){return root;}
        return options.TryGetValue("build_property.ProjectDir",out var project)?project:string.Empty;
    }
    static partial void EmitClientCatalog(SourceProductionContext context,INamedTypeSymbol container,ImmutableArray<ObjectDeclaration> queries,string sourceRoot);
    private static void Generate(SourceProductionContext context,ImmutableArray<TypeTarget> targets,ImmutableArray<TriggerCall> triggerCalls,
        ImmutableArray<RelationalText> relationalTexts,(int Level,bool Relational,bool DatabaseBuild,string SourceRoot) profile,Compilation compilation) {
        if(profile.Level<0){
            context.ReportDiagnostic(Diagnostic.Create(InvalidOptimizationLevel,Location.None));
            return;
        }
        if(targets.IsDefaultOrEmpty) {
            foreach(var text in relationalTexts){
                ReportRelational(context,new RelationalDiagnostic("REL0002","`.rel` の配置先になる DB 型がプロジェクトにない",new RelationalSpan(0,0,1,1),text.Path),text.Text);
            }
            return;
        }

        var uniqueTypes = targets
            .GroupBy(static target => target.Symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),StringComparer.Ordinal)
            .Select(static group => new TypeTarget(group.First().Symbol,group.Any(static target => target.IsPartial)){Extensions=[..group.SelectMany(static target=>target.Extensions)]})
            .ToArray();
        var receivers=uniqueTypes.SelectMany(static target=>target.Extensions).GroupBy(static receiver=>receiver.Extension,SymbolEqualityComparer.Default).Select(static group=>group.First()).ToArray();
        var markerNamespaces = new HashSet<string>(
            uniqueTypes
                .Where(static target => target.Symbol.Name=="DatabaseGenerator")
                .Select(static target => NamespaceName(target.Symbol.ContainingNamespace)),
            StringComparer.Ordinal);
        var declaredRoots = uniqueTypes
            .Select(static target => NamespaceName(target.Symbol.ContainingNamespace))
            .Where(static name => name.Contains("Tables") || name.Contains("Relations") || name.Contains("Views") || name.Contains("Work"))
            .Select(static name => {
                foreach (var kind in new[] { ".Tables", ".Relations", ".Views", ".Work" }) {
                    var idx = name.IndexOf(kind, StringComparison.Ordinal);
                    if (idx >= 0) return name.Substring(0, idx);
                }
                foreach (var kind in new[] { "Tables", "Relations", "Views", "Work" }) {
                    if (name == kind || name.StartsWith(kind + ".", StringComparison.Ordinal)) return string.Empty;
                }
                return name;
            })
            .Distinct(StringComparer.Ordinal);
        foreach(var root in declaredRoots){markerNamespaces.Add(root);}
        var ruleTables=new List<(INamedTypeSymbol Database,ObjectDeclaration Table)>();
        // [宣言/partial] DB の生成器がメンバーを足すので、DatabaseContainer の派生は partial でなければならない。黙って無視しない。
        foreach(var target in uniqueTypes.Where(target=>!target.IsPartial&&target.Symbol.TypeKind==TypeKind.Class&&!target.Symbol.IsAbstract
            &&target.Symbol.ContainingType is null&&DerivesFrom(target.Symbol,ContainerBaseFullName)
            &&markerNamespaces.Contains(NamespaceName(target.Symbol.ContainingNamespace)))){
            context.ReportDiagnostic(Diagnostic.Create(PartialRequired,target.Symbol.Locations.FirstOrDefault()??Location.None,target.Symbol.Name));
        }
        var containers=uniqueTypes.Where(IsContainer).ToArray();
        var relationalFiles=new Dictionary<INamedTypeSymbol,List<RelationalFile>>(SymbolEqualityComparer.Default);
        if(!relationalTexts.IsDefaultOrEmpty){
            var databases=containers.Where(target=>markerNamespaces.Contains(NamespaceName(target.Symbol.ContainingNamespace))).Select(static target=>target.Symbol).ToArray();
            relationalFiles=AssignRelationalFiles(context,relationalTexts,databases);
        }
        foreach(var target in containers
            .OrderBy(static target => target.Symbol.ToDisplayString(),StringComparer.Ordinal)) {
            var namespaceName = NamespaceName(target.Symbol.ContainingNamespace);
            if(!markerNamespaces.Contains(namespaceName)) {
                continue;
            }

            // [スキーマ/自動宣言] <root>.Schemas に書いたスキーマ型は、Container に同名のプロパティを自動で宣言する。
            // 生成したプロパティはこの回の解析では見えないので、同名のプロパティがあるものとして扱う。
            var autoSchemas=AutoSchemas(target.Symbol,uniqueTypes);
            var hasErrors=ReportSchemaPropertyNames(context,target.Symbol,autoSchemas);
            var declarations = CollectObjects(target.Symbol,autoSchemas);
            // [宣言/手書きの表] Tables の型を手書きの表のプロパティ(Table<Keys.X,Tables.X>)で使っていれば、その型の表のプロパティは作らない。
            // 手書きのプロパティは、1つの行の型を複数の表で共有するときや、外部キーの属性を付けるときに使う。
            var handWritten=new HashSet<string>(declarations.Where(static item=>item.ImportKind=="Table").Select(static item=>item.RecordTypeName),StringComparer.Ordinal);
            var declaredObjects = CollectDeclaredObjects(uniqueTypes, namespaceName).Where(item=>!handWritten.Contains(item.RecordTypeName)).ToImmutableArray();
            var tableObjects=declarations.Concat(declaredObjects).Where(static item=>item.ImportKind=="Table").ToArray();
            var schemaMarkers=SchemaMarkers(target.Symbol,autoSchemas);
            var namespaceReader=containers.Count(candidate=>SymbolEqualityComparer.Default.Equals(candidate.Symbol.ContainingNamespace,target.Symbol.ContainingNamespace))==1;
            var queries=CollectQueries(target.Symbol,receivers,[..tableObjects,..schemaMarkers],namespaceReader);
            var combined = declarations.Concat(declaredObjects).Concat(queries).ToImmutableArray();
            hasErrors|=ReportDiagnostics(context,combined);
            // [外部キー/宣言] 参照先のキーとそろわない [ForeignKey<参照先>] は SDB015(省略時は組の宣言順、2組以上は Name= で分ける)。
            var navigationNames=new HashSet<(string Receiver,string Name)>();
            var byRow=tableObjects.ToLookup(static item=>item.RowSymbol,SymbolEqualityComparer.Default);
            foreach(var row in combined.Select(static item=>item.RowSymbol).OfType<INamedTypeSymbol>().Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)){
                var relations=DatabaseSqlNames.ForeignKeys(row);
                foreach(var relation in relations.Keys){
                    var child=byRow[row].FirstOrDefault();
                    var parent=byRow[relation.Referenced].FirstOrDefault();
                    if(child is null||parent is null){
                        if(relation.OnDelete!=0||relation.OnUpdate!=0){
                            context.ReportDiagnostic(Diagnostic.Create(ForeignKeyMismatch,relation.Columns[0].Locations.FirstOrDefault()??Location.None,"連鎖操作には同じ DB 内の親表と子表が必要です。"));
                            hasErrors=true;
                        }
                        continue;
                    }
                    if((relation.OnDelete!=0||relation.OnUpdate!=0)&&(byRow[row].Count()!=1||byRow[relation.Referenced].Count()!=1||child.KeyTypeName is null||parent.KeyTypeName is null)){
                        context.ReportDiagnostic(Diagnostic.Create(ForeignKeyMismatch,relation.Columns[0].Locations.FirstOrDefault()??Location.None,"連鎖操作の親と子には主キーのある表を一つずつ指定してください。"));
                        hasErrors=true;
                    }
                    var self=SymbolEqualityComparer.Default.Equals(row,relation.Referenced);
                    if(self&&(relation.Parent is null||relation.Children is null)){
                        context.ReportDiagnostic(Diagnostic.Create(ForeignKeyMismatch,relation.Columns[0].Locations.FirstOrDefault()??Location.None,"自己参照には Parent と Children を指定してください。"));
                        hasErrors=true;
                    }
                    void CheckName(INamedTypeSymbol receiver,string property){
                        if(!navigationNames.Add((receiver.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),property))||receiver.GetMembers(property).Length>0){
                            context.ReportDiagnostic(Diagnostic.Create(ForeignKeyMismatch,relation.Columns[0].Locations.FirstOrDefault()??Location.None,$"{receiver.Name}.{property} は既に使われています。Parent と Children で参照名を分けてください。"));
                            hasErrors=true;
                        }
                    }
                    CheckName(row,relation.Parent??relation.Name??relation.Referenced.Name);
                    CheckName(relation.Referenced,relation.Children??relation.Name??row.Name);
                    if((relation.OnDelete!=0||relation.OnUpdate!=0)&&IsRelation(child)){
                        context.ReportDiagnostic(Diagnostic.Create(ForeignKeyMismatch,relation.Columns[0].Locations.FirstOrDefault()??Location.None,"Relation の外部キーに連鎖操作は指定できません。"));
                        hasErrors=true;
                    }
                    if(IsRelation(child)!=IsRelation(parent)){
                        context.ReportDiagnostic(Diagnostic.Create(ForeignKeyMismatch,relation.Columns[0].Locations.FirstOrDefault()??Location.None,"Table と Relation の間には外部キーを宣言できません。"));
                        hasErrors=true;
                    }
                }
                foreach(var (column,message) in relations.Errors){
                    context.ReportDiagnostic(Diagnostic.Create(ForeignKeyMismatch,column.Locations.FirstOrDefault()??Location.None,message));hasErrors=true;
                }
            }
            var schemaNames=combined.Where(static item=>item.Name.Contains('.')).Select(static item=>item.Name.Substring(0,item.Name.IndexOf('.')))
                .Concat(target.Symbol.GetMembers().OfType<IPropertySymbol>().Where(static property=>property.Type is INamedTypeSymbol type&&IsSchema(type)).Select(static property=>property.Name))
                .Concat(autoSchemas.Select(static schema=>schema.Name))
                .Distinct(StringComparer.Ordinal).ToArray();
            foreach(var item in combined.Where(item=>schemaNames.Contains(item.Name,StringComparer.Ordinal))){
                context.ReportDiagnostic(Diagnostic.Create(DuplicateName,item.Location,item.Name));hasErrors=true;
            }
            // [入口/Database] すべての入口がルートの入口を返す Database を持つので、表・スキーマ・ビュー・関数の名前に使えない。
            foreach(var item in combined.Concat(schemaMarkers).Where(static item=>item.Name.Split('.').Contains(RootAccessName,StringComparer.Ordinal))){
                var name=item.Kind==SchemaMarkerKind?item.Name.Substring(0,item.Name.Length-2):item.Name;
                context.ReportDiagnostic(Diagnostic.Create(ReservedName,item.Location,name));hasErrors=true;
            }
            foreach(var item in declaredObjects){
                var name=item.Name.Substring(item.Name.LastIndexOf('.')+1);
                // 名前 Database は上の [入口/Database] でルート・スキーマとも報告済み。
                var reserved=false;
                if(!item.Name.Contains('.')){
                    reserved=name is "EnsureTablesCreated" or "ImportTables" or "ImportTablesAsync" or "__ImportTablesInTransaction";
                    for(var type=target.Symbol.BaseType;type is not null;type=type.BaseType){
                        reserved|=type.GetMembers(name).Any(static member=>member.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal);
                    }
                }
                if(reserved){context.ReportDiagnostic(Diagnostic.Create(ReservedName,item.Location,item.Name));hasErrors=true;}
            }
            if(hasErrors) {
                continue;
            }
            foreach(var table in tableObjects.Where(static item=>item.Kind=="Table"&&item.RowSymbol is not null)){
                ruleTables.Add((target.Symbol,table));
                if(IsRelation(table)){ValidateRelationColumns(context,table);}
#if !NETSTANDARD2_0
                if(IsRelation(table)){ValidateImportedRelationFeatures(context,table,compilation);}
#endif
            }

            var constraints=target.Symbol.GetMembers().OfType<IMethodSymbol>().Where(IsDatabaseConstraint).ToArray();
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var constraint in constraints){
                if(constraint is {IsStatic:true,Arity:0,ReturnsByRef:false,ReturnsByRefReadonly:false,ReturnType.SpecialType:SpecialType.System_Boolean}
                    &&constraint.Parameters.Length==1&&constraint.Parameters[0] is {RefKind:RefKind.None,Type.Name:"IReader"}
                    &&names.Add(constraint.Name)){continue;}
                context.ReportDiagnostic(Diagnostic.Create(InvalidDatabaseConstraint,constraint.Locations.FirstOrDefault(),constraint.Name));
                hasErrors=true;
            }
            var schemaTypes=SchemaTypeNames(target.Symbol,autoSchemas,declaredObjects);
            var needsMembers=new HashSet<string>(queries.Select(static query=>query.Query!.SchemaPrefix)
                .Concat(declaredObjects.Where(static item=>item.Name.Contains('.')).Select(static item=>item.Name.Split('.')[0]+".")),StringComparer.Ordinal);
            foreach(var pair in schemaTypes.Where(pair=>needsMembers.Contains(pair.Key)&&pair.Value.Symbol is{} symbol&&!IsPartialType(symbol))){
                context.ReportDiagnostic(Diagnostic.Create(PartialRequired,pair.Value.Symbol!.Locations.FirstOrDefault()??Location.None,pair.Value.Symbol.Name));
                hasErrors=true;
            }
            if(hasErrors){continue;}
            var source = BuildSource(target.Symbol,combined,declaredObjects,schemaMarkers,namespaceReader,constraints,autoSchemas,schemaTypes);
            context.AddSource(target.Symbol.HintName(".Container.g.cs"),SourceText.From(source,Encoding.UTF8));
            if(HasRowAccess(target.Symbol)){
                context.AddSource(target.Symbol.HintName(".RowAccess.g.cs"),SourceText.From(BuildRowAccessSource(target.Symbol,tableObjects,autoSchemas,uniqueTypes,markerNamespaces,compilation),Encoding.UTF8));
            }
            if(relationalFiles.TryGetValue(target.Symbol,out var files)){
                queries=queries.AddRange(GenerateRelational(context,compilation,target.Symbol,files,tableObjects,queries,profile.Relational,namespaceReader));
            }
            if(profile.DatabaseBuild){EmitClientCatalog(context,target.Symbol,queries,profile.SourceRoot);}
            if(queries.Length>0||HasCalibrationEntry(target.Symbol)){
                context.AddSource(target.Symbol.HintName(".Queries.g.cs"),SourceText.From(BuildQueriesSource(target.Symbol,queries,namespaceReader,schemaTypes,profile.Level,
                    HasRowAccess(target.Symbol)?new DatabaseRowAccessGeneration(DeclaredKeys(uniqueTypes,markerNamespaces)):null),Encoding.UTF8));
            }
        }
        ValidateTableRules(context,uniqueTypes,ruleTables);
        ConnectDeclaredTriggers(context,ruleTables,triggerCalls);
    }

    private static bool IsTriggerDeclaration(IMethodSymbol method)=>method.Name is "After" or "AfterInsert" or "AfterUpdate" or "AfterDelete"
        &&method.ContainingType is{ Name:"Table",Arity:1 or 2 } table&&table.ContainingNamespace.ToDisplayString()==DatabaseNamespace;

    private static TriggerCall? ReadTriggerCall(GeneratorSyntaxContext context){
        var invocation=(InvocationExpressionSyntax)context.Node;
        var model=context.SemanticModel;
        if(model.GetOperation(invocation) is not IInvocationOperation call||!IsTriggerDeclaration(call.TargetMethod)){return null;}
        var location=invocation.GetLocation();
        ExpressionSyntax outer=invocation;
        while(outer.Parent is MemberAccessExpressionSyntax access&&access.Expression==outer&&
            access.Parent is InvocationExpressionSyntax next&&model.GetSymbolInfo(next).Symbol is IMethodSymbol nextMethod&&IsTriggerDeclaration(nextMethod)){
            outer=next;
        }
        var propertySyntax=outer.Parent switch{
            ArrowExpressionClauseSyntax{Parent:PropertyDeclarationSyntax property}=>property,
            ArrowExpressionClauseSyntax{Parent:AccessorDeclarationSyntax getter} when getter.IsKind(SyntaxKind.GetAccessorDeclaration)
                =>getter.Parent?.Parent as PropertyDeclarationSyntax,
            ReturnStatementSyntax{Parent:BlockSyntax{Statements.Count:1,Parent:AccessorDeclarationSyntax getter}}
                when getter.IsKind(SyntaxKind.GetAccessorDeclaration)=>getter.Parent?.Parent as PropertyDeclarationSyntax,
            _=>null
        };
        if(propertySyntax is null||model.GetDeclaredSymbol(propertySyntax) is not IPropertySymbol propertySymbol){
            return Invalid("表プロパティのゲッターで Table(...) に続けてトリガーを宣言してください。");
        }

        var factory=call;
        while(IsTriggerDeclaration(factory.TargetMethod)&&factory.Instance is IInvocationOperation previous){factory=previous;}
        var usesOwnFactory=IsTableFactory(factory.TargetMethod)&&
            factory.Instance is IInstanceReferenceOperation{ReferenceKind:InstanceReferenceKind.ContainingTypeInstance}&&
            factory.Arguments.FirstOrDefault(static argument=>argument.Parameter?.Name=="name")?.Value.ConstantValue
                is{HasValue:true,Value:string name}&&name==propertySymbol.Name;
        if(!usesOwnFactory&&!UsesFactoryWithGeneratedKey(invocation,propertySymbol,model)){
            return Invalid("宣言する表自身の Table(...) にトリガーを接続してください。");
        }
        var events=call.TargetMethod.Name switch{
            "AfterInsert"=>1,
            "AfterUpdate"=>2,
            "AfterDelete"=>4,
            _=>call.Arguments.FirstOrDefault(static argument=>argument.Parameter?.Name=="events")?.Value.ConstantValue is{HasValue:true,Value:int mask}?mask:0
        };
        if(events is <1 or >7){return Invalid("発火イベントは TriggerEvent の Insert、Update、Delete を定数で指定してください。");}
        var enabledArgument=call.Arguments.FirstOrDefault(static argument=>argument.Parameter?.Name=="enabled");
        if(enabledArgument is not null&&enabledArgument.Value.ConstantValue is not {HasValue:true,Value:bool}){
            return Invalid("トリガーの有効・無効は bool の定数で指定してください。");
        }
        if(call.Arguments.FirstOrDefault(static argument=>argument.Parameter?.Name=="handler")?.Value is not
            IDelegateCreationOperation{Target:IMethodReferenceOperation reference}||reference.Method is not
            {MethodKind:MethodKind.Ordinary,ReturnsVoid:true,IsAsync:false,IsGenericMethod:false} handler
            ||!handler.IsStatic&&reference.Instance is not IInstanceReferenceOperation{ReferenceKind:InstanceReferenceKind.ContainingTypeInstance}){
            return Invalid("同期 void の静的メソッド、または表と同じデータベースのインスタンスメソッドを指定してください。");
        }
        return new(location,propertySymbol,events,handler,enabledArgument?.Value.ConstantValue.Value is not false,null);

        TriggerCall Invalid(string message)=>new(location,null,0,null,false,message);
    }

    private static bool IsTableFactory(IMethodSymbol method)=>method.Name=="Table"
        &&method.ContainingType.ToDisplayString() is ContainerBaseFullName or SchemaBaseFullName;

    private static bool UsesFactoryWithGeneratedKey(InvocationExpressionSyntax invocation,IPropertySymbol property,SemanticModel model){
        // 同じ生成パスで作る Keys の型は入力のコンパイルにまだ存在せず、Table(...) の呼び出しが未解決になる。
        if(property.Type is not INamedTypeSymbol{TypeArguments.Length:2} table||table.TypeArguments[0] is not IErrorTypeSymbol){return false;}
        ExpressionSyntax expression=invocation;
        while(expression is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Expression:var receiver}} call
            &&model.GetSymbolInfo(call).Symbol is IMethodSymbol method&&IsTriggerDeclaration(method)){
            expression=receiver;
        }
        return expression is InvocationExpressionSyntax{
            Expression:MemberAccessExpressionSyntax{Expression:ThisExpressionSyntax,
                Name:GenericNameSyntax{Identifier.ValueText:"Table",TypeArgumentList.Arguments.Count:2}} member,
            ArgumentList.Arguments.Count:1} factory
            &&factory.ArgumentList.Arguments[0].NameColon is null or {Name.Identifier.ValueText:"keySelector"}
            &&model.GetMemberGroup(member).OfType<IMethodSymbol>().Any(IsTableFactory);
    }

    private static void ConnectDeclaredTriggers(SourceProductionContext context,
        List<(INamedTypeSymbol Database,ObjectDeclaration Table)> tables,ImmutableArray<TriggerCall> calls){
        var bindings=new List<(INamedTypeSymbol Database,ObjectDeclaration Table,TriggerCall Call)>();
        foreach(var call in calls){
            if(call.Error is{} error){
                context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,call.Location,error));
                continue;
            }
            var candidates=tables.Where(item=>SymbolEqualityComparer.Default.Equals(item.Table.SourceProperty,call.Property)
                ||SymbolEqualityComparer.Default.Equals(item.Table.SourceProperty?.PartialImplementationPart,call.Property)).ToArray();
            if(candidates.Length!=1||IsRelation(candidates[0].Table)){
                context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,call.Location,"トリガーを宣言する Table のプロパティを一意に解決できません。"));
                continue;
            }
            var (database,table)=candidates[0];
            var handler=call.Handler!;
            var changes=handler.Parameters.LastOrDefault();
            if(handler.Parameters.Length is <1 or >2||handler.Parameters.Any(static parameter=>parameter.RefKind!=RefKind.None)
                ||changes?.Type is not INamedTypeSymbol{ Name:"RowChanges",Arity:1 } transition
                ||transition.ContainingNamespace.ToDisplayString()!=DatabaseNamespace
                ||!SymbolEqualityComparer.Default.Equals(transition.TypeArguments[0],table.RowSymbol)
                ||handler.Parameters.Length==2&&!SymbolEqualityComparer.Default.Equals(handler.Parameters[0].Type,database)
                ||!handler.IsStatic&&!SymbolEqualityComparer.Default.Equals(call.Property!.ContainingType,database)){
                context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,call.Location,
                    $"トリガーは void {handler.Name}(RowChanges<{table.RowSymbol!.Name}> changes) または void {handler.Name}({database.Name} db,RowChanges<{table.RowSymbol.Name}> changes) で宣言してください。"));
                continue;
            }
            if(bindings.Any(item=>SymbolEqualityComparer.Default.Equals(item.Database,database)&&item.Table.Name==table.Name
                &&string.Equals(item.Call.Handler!.Name,handler.Name,StringComparison.OrdinalIgnoreCase))){
                context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,call.Location,$"表 '{table.Name}' にトリガー '{handler.Name}' が既に宣言されています。"));
                continue;
            }
            bindings.Add((database,table,call));
        }
        foreach(var databaseGroup in bindings.GroupBy(static item=>item.Database,SymbolEqualityComparer.Default)){
            var database=(INamedTypeSymbol)databaseGroup.Key!;
            var bridge=new StringBuilder();
            bridge.AppendLine("#nullable enable");
            bridge.AppendLine("#pragma warning disable CS8981");
            var metadataKey="Seamless.TableRule."+database.PlainName();
            foreach(var (_,table,call) in databaseGroup){
                var handler=call.Handler!;
                var events=string.Join(", ",new[]{"INSERT","UPDATE","DELETE"}.Where((_,index)=>(call.Events&(1<<index))!=0));
                bridge.AppendLine($"[assembly:global::System.Reflection.AssemblyMetadataAttribute({Literal(metadataKey)},{Literal(table.Name+"."+handler.Name+" (AFTER "+events+")")})]");
                var description=table.Name+"\n"+call.Events.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+"\n"+handler.GetDocumentationCommentId();
                if(!call.Enabled){description+="\nfalse";}
                bridge.AppendLine($"[assembly:global::System.Reflection.AssemblyMetadataAttribute({Literal(metadataKey+".DeclaredTrigger")},{Literal(description)})]");
            }
            if(!database.ContainingNamespace.IsGlobalNamespace){bridge.AppendLine($"namespace {database.ContainingNamespace.ToDisplayString()};");}
            bridge.AppendLine($"partial class {Identifier(database.Name)}{{");
            var operations=new[]{"Insert","Update","Delete"};
            for(var index=0;index<operations.Length;index++){
                var operation=operations[index];
                var handlers=databaseGroup.Where(item=>item.Call.Enabled&&(item.Call.Events&(1<<index))!=0).ToArray();
                if(handlers.Length==0){continue;}
                bridge.AppendLine($"    protected override global::System.Action<global::Seamless.Database.RowChanges<TRow>>? GetDeclaredTableAfter{operation}<TRow>(string tableName){{");
                foreach(var group in handlers.GroupBy(static item=>item.Table.Name,StringComparer.Ordinal)){
                    var table=group.First().Table;
                    bridge.AppendLine($"        if(tableName=={Literal(table.Name)} && typeof(TRow)==typeof({table.RecordTypeName})){{");
                    bridge.AppendLine($"            global::System.Action<global::Seamless.Database.RowChanges<{table.RecordTypeName}>>? invoke=null;");
                    foreach(var (_,_,call) in group){
                        var handler=call.Handler!;
                        var receiver=handler.IsStatic?handler.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat):"this";
                        var arguments=handler.Parameters.Length==2?"this,changes":"changes";
                        bridge.AppendLine($"            invoke+=changes=>{receiver}.{Identifier(handler.Name)}({arguments});");
                    }
                    bridge.AppendLine($"            return (global::System.Action<global::Seamless.Database.RowChanges<TRow>>)(object)invoke!+base.GetDeclaredTableAfter{operation}<TRow>(tableName);");
                    bridge.AppendLine("        }");
                }
                bridge.AppendLine($"        return base.GetDeclaredTableAfter{operation}<TRow>(tableName);");
                bridge.AppendLine("    }");
            }
            bridge.AppendLine("}");
            context.AddSource(database.HintName(".TableTriggers.g.cs"),SourceText.From(bridge.ToString(),Encoding.UTF8));
        }
    }

    // [Relation/列の型] Relation の列は NULL を持たず、型は参照を含まない型(blittable)か string だけ(Document/関係代数言語/RelationとManagerの設計.md の3・3b)。
    // 列は行型のインスタンスのプロパティ(DatabaseSqlNames と同じ数え方)。partial の列は生成器が裏の格納を作るので、宣言の型で見る。
    private static void ValidateRelationColumns(SourceProductionContext context,ObjectDeclaration table){
        if(table.RowSymbol is not INamedTypeSymbol row){return;}
        foreach(var column in row.GetMembers().OfType<IPropertySymbol>().Where(static property=>!property.IsStatic&&!property.IsIndexer&&property.PartialDefinitionPart is null)){
            var location=column.Locations.FirstOrDefault(static location=>location.IsInSource)??table.Location;
            var type=column.Type;
            var typeName=type.ToDisplayString();
            if(type.SpecialType==SpecialType.System_String){
                if(column.NullableAnnotation==NullableAnnotation.Annotated){
                    Report(location,$"Relation '{table.Name}' の列 '{column.Name}' は NULL を許す型 '{typeName}' です。Relation の列は NULL を持てません。'?' を外してください。");
                }else if(column.NullableAnnotation==NullableAnnotation.None){
                    Report(location,$"Relation '{table.Name}' の列 '{column.Name}' は NULL 注釈が無効な場所で宣言されています。Relation の列は NULL を持てないので、#nullable enable の中で宣言してください。");
                }
                continue;
            }
            if(!type.IsUnmanagedType){
                Report(location,$"Relation '{table.Name}' の列 '{column.Name}' の型 '{typeName}' は使えません。Relation の列は参照を含まない型(blittable)か string だけです。");
                continue;
            }
            if(FindNullable(type,0) is{} nullable){
                var inner="";
                if(!SymbolEqualityComparer.Default.Equals(nullable,type)){inner=$"(中の '{nullable.ToDisplayString()}')";}
                Report(location,$"Relation '{table.Name}' の列 '{column.Name}' は NULL を許す型 '{typeName}'{inner}です。Relation の列は NULL を持てません。");
            }
        }

        void Report(Location location,string message)=>context.ReportDiagnostic(Diagnostic.Create(InvalidRelationColumn,location,message));

        // 参照を含まない構造体の中に Nullable<T> があれば返す。
        static ITypeSymbol? FindNullable(ITypeSymbol type,int depth){
            if(type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){return type;}
            if(depth>=16||type.TypeKind!=TypeKind.Struct||type.SpecialType!=SpecialType.None){return null;}
            foreach(var inner in type.GetMembers().OfType<IFieldSymbol>().Where(static field=>!field.IsStatic&&!field.IsConst)){
                if(FindNullable(inner.Type,depth+1) is{} found){return found;}
            }
            return null;
        }
    }

    private sealed record TriggerCall(Location Location,IPropertySymbol? Property,int Events,IMethodSymbol? Handler,bool Enabled,string? Error);

#if !NETSTANDARD2_0
    private static void ValidateImportedRelationFeatures(SourceProductionContext context,ObjectDeclaration table,Compilation compilation){
        try{
            if(DatabaseSqlNames.SqlTableRules(table.RowSymbol!,compilation) is not{} features){return;}
            using var document=global::System.Text.Json.JsonDocument.Parse(features);
            if(document.RootElement.ValueKind!=global::System.Text.Json.JsonValueKind.Array){
                context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,table.Location,$"Relation '{table.Name}' の取り込み属性が配列ではありません。"));
                return;
            }
            var reportedTrigger=false;
            foreach(var feature in document.RootElement.EnumerateArray()){
                if(feature.ValueKind!=global::System.Text.Json.JsonValueKind.Object||!feature.TryGetProperty("Kind",out var kind)||
                    kind.ValueKind!=global::System.Text.Json.JsonValueKind.String){continue;}
                switch(kind.GetString()){
                    case "Trigger" when !reportedTrigger:
                        context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,table.Location,$"Relation '{table.Name}' に DML トリガーは設定できません。"));
                        reportedTrigger=true;
                        break;
                    case "Identity":
                        var message=$"Relation '{table.Name}' の取り込み属性に列名のない IDENTITY が残っています。";
                        if(feature.TryGetProperty("Name",out var name)&&name.ValueKind==global::System.Text.Json.JsonValueKind.String){
                            message=$"Relation '{table.Name}' の列 '{name.GetString()}' に IDENTITY が残っています。Relation として公開するときは下書きの IDENTITY を外してください。";
                        }
                        context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,table.Location,message));
                        break;
                }
            }
        }catch(Exception error)when(error is global::System.Text.Json.JsonException or FormatException){
            context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,table.Location,$"Relation '{table.Name}' の取り込み属性が正しい JSON ではありません。"));
        }
    }
#endif

    private static void ValidateTableRules(SourceProductionContext context,TypeTarget[] types,List<(INamedTypeSymbol Database,ObjectDeclaration Table)> tables){
        var triggerGroups=new (string Group,string Kind,string Label,string Operation)[]{
            ("AfterInsert","AFTER INSERT","挿入後トリガー","一括 INSERT につき1回"),
            ("AfterUpdate","AFTER UPDATE","更新後トリガー","一括 UPDATE につき1回"),
            ("AfterDelete","AFTER DELETE","削除後トリガー","一括 DELETE につき1回")
        };
        var connections=new List<(INamedTypeSymbol Database,ObjectDeclaration Table,INamedTypeSymbol Rules,bool Check,HashSet<string> TriggerGroups)>();
        foreach(var target in types){
            var rules=target.Symbol;
            var ns=rules.ContainingNamespace;
            if(rules.ContainingType is not null){continue;}
            var ruleNamespace=ns;
            while(!ruleNamespace.IsGlobalNamespace&&ruleNamespace.Name!="TableRules"){ruleNamespace=ruleNamespace.ContainingNamespace;}
            if(ruleNamespace.IsGlobalNamespace){continue;}
            if(!SymbolEqualityComparer.Default.Equals(ns,ruleNamespace)&&!target.IsPartial){continue;}
            if(rules.TypeKind!=TypeKind.Class||!rules.IsStatic||!target.IsPartial||rules.Arity!=0){
                Error(rules,"テーブルルールはジェネリックでない static partial class で宣言してください。");
                continue;
            }
            var root=ruleNamespace.ContainingNamespace;
            string? expectedRowNamespace=null;
            if(!SymbolEqualityComparer.Default.Equals(ns,ruleNamespace)){
                var suffix=ns.ToDisplayString().Substring(ruleNamespace.ToDisplayString().Length);
                expectedRowNamespace=(root.IsGlobalNamespace?"Tables":root.ToDisplayString()+".Tables")+suffix;
            }
            var candidates=tables.Where(item=>SymbolEqualityComparer.Default.Equals(item.Database.ContainingNamespace,root)
                &&item.Table.RowSymbol is{} row&&row.Name==rules.Name
                &&(expectedRowNamespace is null||row.ContainingNamespace.ToDisplayString()==expectedRowNamespace)).ToArray();
            if(candidates.Length!=1){
                var names=string.Join("、",candidates.Select(static item=>item.Database.Name+"."+item.Table.Name));
                Error(rules,candidates.Length==0?$"行型 {rules.Name} を使うテーブルがありません。":$"行型 {rules.Name} の対象が一意に決まりません。候補: {names}");
                continue;
            }
            var (database,table)=candidates[0];
            var rowType=table.RowSymbol!;
            var checkMethods=new List<IMethodSymbol>();
            var triggers=new List<(string Group,IMethodSymbol Method)>();
            var defaults=new List<IPropertySymbol>();
            var defaultColumns=new Dictionary<IPropertySymbol,IPropertySymbol>(SymbolEqualityComparer.Default);
            foreach(var group in rules.GetMembers().Where(IsExplicitRuleMember)){
                if(group is IFieldSymbol{IsConst:true}){continue;}
                if(group is not INamedTypeSymbol type||type.TypeKind!=TypeKind.Class||!type.IsStatic||type.Arity!=0
                    ||type.Name is not ("Default" or "Check" or "AfterInsert" or "AfterUpdate" or "AfterDelete")){
                    Error(group,$"'{group.Name}' は指定できません。ルールグループは Default、Check、AfterInsert、AfterUpdate、AfterDelete の static class で宣言してください。");
                    continue;
                }
                foreach(var member in type.GetMembers().Where(IsExplicitRuleMember)){
                    if(member is IFieldSymbol{IsConst:true}){continue;}
                    if(type.Name=="Default"&&member is IPropertySymbol{IsStatic:true,DeclaredAccessibility:Accessibility.Public,IsIndexer:false,RefKind:RefKind.None,GetMethod.DeclaredAccessibility:Accessibility.Public,SetMethod:null} property){
                        var column=rowType.GetMembers(property.Name).OfType<IPropertySymbol>().FirstOrDefault(static column=>!column.IsStatic&&!column.IsIndexer&&column.DeclaredAccessibility==Accessibility.Public);
                        if(column is null){Error(property,$"{table.Name} に列 {property.Name} がありません。");}
                        else if(!IsCompatibleDefault(property.Type,column.Type)){Error(property,$"{table.Name}.{column.Name} の型または NULL 許容性と一致しません。");}
                        else{
                            defaults.Add(property);
                            defaultColumns.Add(property,column);
                        }
                        continue;
                    }
                    if(type.Name=="Check"&&member is IMethodSymbol check&&RuleMethod(check)&&check.ReturnType.SpecialType==SpecialType.System_Boolean
                        &&check.Parameters.Length==1&&check.Parameters[0].RefKind==RefKind.None
                        &&SymbolEqualityComparer.Default.Equals(check.Parameters[0].Type,rowType)){
                        checkMethods.Add(check);
                        continue;
                    }
                    if((type.Name is "AfterInsert" or "AfterUpdate" or "AfterDelete")&&member is IMethodSymbol trigger&&RuleMethod(trigger)&&trigger.ReturnsVoid&&!trigger.IsAsync
                        &&trigger.Parameters.Length==2&&trigger.Parameters[0].RefKind==RefKind.None
                        &&trigger.Parameters[1] is {RefKind:RefKind.None,Type:INamedTypeSymbol changes}
                        &&SymbolEqualityComparer.Default.Equals(trigger.Parameters[0].Type,database)
                        &&changes.OriginalDefinition.Name=="RowChanges"&&changes.OriginalDefinition.ContainingNamespace.ToDisplayString()==DatabaseNamespace
                        &&changes.TypeArguments.Length==1&&SymbolEqualityComparer.Default.Equals(changes.TypeArguments[0],rowType)){
                        if(IsRelation(table)){Error(trigger,$"Relation '{table.Name}' に DML トリガーは設定できません。");}
                        else{triggers.Add((type.Name,trigger));}
                        continue;
                    }
                    var signature=type.Name switch{
                        "Default"=>"列と同名の public static 読み取り専用プロパティ",
                        "Check"=>$"public static bool {member.Name}({rowType.Name} row)",
                        _=>$"public static void {member.Name}({database.Name} db,RowChanges<{rowType.Name}> changes)"
                    };
                    Error(member,$"{type.Name}.{member.Name} は {signature} で宣言してください。補助フィールドには const を使ってください。");
                }
            }
            if(checkMethods.Count==0&&triggers.Count==0&&defaults.Count==0){continue;}
            var bridge=new StringBuilder();
            bridge.AppendLine("#nullable enable");
            bridge.AppendLine("#pragma warning disable CS8981");
            var factory=DefaultFactory(table,defaults);
            var metadataKey="Seamless.TableRule."+database.PlainName();
            foreach(var check in checkMethods){AppendBinding("CHECK","Check",check);}
            foreach(var (triggerGroup,kind,_,_) in triggerGroups){
                foreach(var trigger in triggers.Where(item=>item.Group==triggerGroup)){AppendBinding(kind,triggerGroup,trigger.Method);}
            }
            if(factory is not null){foreach(var property in defaults){AppendBinding("DEFAULT","Default",property);}}
            if(!ns.IsGlobalNamespace){bridge.AppendLine($"namespace {ns.ToDisplayString()};");}
            bridge.AppendLine($"static partial class {Identifier(rules.Name)}{{");
            if(checkMethods.Count>0){
                bridge.AppendLine($"    internal static void __SeamlessCheck({table.RecordTypeName} row){{");
                foreach(var check in checkMethods){
                    bridge.AppendLine("        try{");
                    bridge.AppendLine($"            if(!Check.{Identifier(check.Name)}(row)){{throw new global::Seamless.Database.TableCheckException({Literal(database.Name+"."+table.Name)},{Literal(check.Name)});}}");
                    bridge.AppendLine("        }catch(global::System.NotSupportedException error){");
                    bridge.AppendLine($"            throw new global::System.NotSupportedException({Literal(database.Name+"."+table.Name+"."+check.Name+": ")}+error.Message,error);");
                    bridge.AppendLine("        }");
                }
                bridge.AppendLine("    }");
            }
            foreach(var (triggerGroup,_,_,_) in triggerGroups){
                var methods=triggers.Where(item=>item.Group==triggerGroup).Select(static item=>item.Method)
                    .OrderBy(static method=>method.Name,StringComparer.Ordinal).ToArray();
                if(methods.Length==0){continue;}
                bridge.AppendLine($"    internal static global::System.Action<global::Seamless.Database.RowChanges<{table.RecordTypeName}>> __Seamless{triggerGroup}({database.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} db){{");
                bridge.AppendLine($"        global::System.Action<global::Seamless.Database.RowChanges<{table.RecordTypeName}>>? invoke=null;");
                foreach(var trigger in methods){
                    bridge.AppendLine($"        invoke+=changes=>{triggerGroup}.{Identifier(trigger.Name)}(db,changes);");
                }
                bridge.AppendLine("        return invoke!;");
                bridge.AppendLine("    }");
            }
            if(factory is null){
                foreach(var property in defaults){Error(property,$"{table.Name}.{property.Name} を引数として受け取る行のコンストラクターを一意に解決できません。");}
            }else if(defaults.Count>0){
                bridge.AppendLine($"    internal static {table.RecordTypeName} __SeamlessCreate({factory.Value.Parameters})=>new({factory.Value.Values});");
            }
            bridge.AppendLine("}");
            if(factory is{} invocation&&defaults.Count>0){
                var tableType=table.KeyTypeName is{} key
                    ?$"global::Seamless.Database.Table<{key},{table.RecordTypeName}>"
                    :$"global::Seamless.Database.Table<{table.RecordTypeName}>";
                var accessibility=database.DeclaredAccessibility==Accessibility.Public?"public":"internal";
                bridge.AppendLine($"{accessibility} static class {Identifier(rules.Name+"InsertExtensions")}{{");
                bridge.AppendLine($"    public static void Insert(this {tableType} __table,{invocation.Parameters})=>__table.Insert({Identifier(rules.Name)}.__SeamlessCreate({invocation.Arguments}));");
                bridge.AppendLine("}");
            }
            var hintName=rules.HintName(".Rules.g.cs");
            var generated=bridge.ToString();
            context.AddSource(hintName,SourceText.From(generated,Encoding.UTF8));
            connections.Add((database,table,rules,checkMethods.Count>0,new HashSet<string>(triggers.Select(static item=>item.Group),StringComparer.Ordinal)));
            void AppendBinding(string kind,string group,ISymbol member){
                bridge.AppendLine($"[assembly:global::System.Reflection.AssemblyMetadataAttribute({Literal(metadataKey)},{Literal(table.Name+"."+member.Name+" ("+kind+")")})]");
                bridge.AppendLine($"[assembly:global::System.Reflection.AssemblyMetadataAttribute({Literal(metadataKey+".Source")},{Literal(table.Name+"\n"+group+"\n"+rules.PlainName()+"\n"+member.Name)})]");
            }
            foreach(var check in checkMethods){
                ReportBinding(check,"Check","CHECK 制約","INSERT / UPDATE",null);
            }
            foreach(var (triggerGroup,_,label,operation) in triggerGroups){
                foreach(var trigger in triggers.Where(item=>item.Group==triggerGroup)){ReportBinding(trigger.Method,triggerGroup,label,operation,null);}
            }
            if(factory is not null){
                foreach(var property in defaults){
                    ReportBinding(property,"Default","既定値","INSERT で列を省略したとき",defaultColumns[property]);
                }
            }
            void ReportBinding(ISymbol member,string group,string kind,string operation,IPropertySymbol? column){
                var target=database.Name+"."+table.Name;
                if(column is not null){target+="."+column.Name;}
                var generatedCall=group+"."+Identifier(member.Name);
                var generatedCallStart=generated.IndexOf(generatedCall+"(",StringComparison.Ordinal);
                if(column is not null){
                    var precedingValue=Identifier(member.Name)+".Value:";
                    generatedCallStart=generated.IndexOf(precedingValue+generatedCall,StringComparison.Ordinal)+precedingValue.Length;
                }
                var properties=ImmutableDictionary<string,string?>.Empty
                    .Add("Database",database.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                    .Add("Table",table.Name)
                    .Add("Row",table.RecordTypeName)
                    .Add("Column",column?.Name)
                    // 列が別プロジェクトにある場合も、IDE は現在のソリューションから宣言を解決できる。
                    .Add("TableSymbolId",table.SourceProperty?.GetDocumentationCommentId())
                    .Add("RowSymbolId",rowType.GetDocumentationCommentId())
                    .Add("ColumnSymbolId",column?.GetDocumentationCommentId())
                    .Add("Group",group)
                    .Add("Operation",operation)
                    .Add("GeneratedHintName",hintName)
                    .Add("GeneratedCallStart",generatedCallStart.ToString(global::System.Globalization.CultureInfo.InvariantCulture))
                    .Add("GeneratedCallLength",generatedCall.Length.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
                var related=new List<Location>();
                if(table.Location.IsInSource){related.Add(table.Location);}
                if(column?.Locations.FirstOrDefault(static location=>location.IsInSource) is{} columnLocation){related.Add(columnLocation);}
                context.ReportDiagnostic(Diagnostic.Create(ConnectedTableRule,member.Locations.First(static location=>location.IsInSource),
                    related,properties,$"接続済み · {target} の{kind} · {operation}"));
            }
        }
        foreach(var group in connections.GroupBy(static item=>item.Database,SymbolEqualityComparer.Default)){
            var database=(INamedTypeSymbol)group.Key!;
            var bridge=new StringBuilder();
            bridge.AppendLine("#nullable enable");
            bridge.AppendLine("#pragma warning disable CS8981");
            if(!database.ContainingNamespace.IsGlobalNamespace){bridge.AppendLine($"namespace {database.ContainingNamespace.ToDisplayString()};");}
            bridge.AppendLine($"partial class {Identifier(database.Name)}{{");
            if(group.Any(static item=>item.Check)){
                bridge.AppendLine("    protected override global::System.Action<TRow>? GetTableCheck<TRow>(string tableName){");
                foreach(var (_,table,rules,_,_) in group.Where(static item=>item.Check)){
                    bridge.AppendLine($"        if(tableName=={Literal(table.Name)} && typeof(TRow)==typeof({table.RecordTypeName})){{");
                    bridge.AppendLine($"            return (global::System.Action<TRow>)(object)(global::System.Action<{table.RecordTypeName}>){rules.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.__SeamlessCheck;");
                    bridge.AppendLine("        }");
                }
                bridge.AppendLine("        return base.GetTableCheck<TRow>(tableName);");
                bridge.AppendLine("    }");
            }
            foreach(var (triggerGroup,_,_,_) in triggerGroups){
                var handlers=group.Where(item=>item.TriggerGroups.Contains(triggerGroup)).ToArray();
                if(handlers.Length==0){continue;}
                bridge.AppendLine($"    protected override global::System.Action<global::Seamless.Database.RowChanges<TRow>>? GetTable{triggerGroup}<TRow>(string tableName){{");
                foreach(var (_,table,rules,_,_) in handlers){
                    bridge.AppendLine($"        if(tableName=={Literal(table.Name)} && typeof(TRow)==typeof({table.RecordTypeName})){{");
                    bridge.AppendLine($"            global::System.Action<global::Seamless.Database.RowChanges<{table.RecordTypeName}>> invoke={rules.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.__Seamless{triggerGroup}(this);");
                    bridge.AppendLine("            return (global::System.Action<global::Seamless.Database.RowChanges<TRow>>)(object)invoke;");
                    bridge.AppendLine("        }");
                }
                bridge.AppendLine($"        return base.GetTable{triggerGroup}<TRow>(tableName);");
                bridge.AppendLine("    }");
            }
            bridge.AppendLine("}");
            context.AddSource(database.HintName(".TableChecks.g.cs"),SourceText.From(bridge.ToString(),Encoding.UTF8));
        }
        void Error(ISymbol symbol,string message){
            context.ReportDiagnostic(Diagnostic.Create(InvalidTableRule,symbol.Locations.FirstOrDefault(static location=>location.IsInSource),message));
        }
    }

    private static (string Parameters,string Arguments,string Values)? DefaultFactory(ObjectDeclaration table,List<IPropertySymbol> defaults){
        if(defaults.Count==0||table.RowSymbol is not INamedTypeSymbol row){return null;}
        var columns=row.GetMembers().OfType<IPropertySymbol>()
            .Where(static property=>!property.IsStatic&&!property.IsIndexer&&property.DeclaredAccessibility==Accessibility.Public).ToArray();
        var rules=defaults.ToDictionary(static property=>property.Name,StringComparer.Ordinal);
        var constructors=row.InstanceConstructors
            .Where(static method=>method.DeclaredAccessibility==Accessibility.Public&&method.Parameters.Length>0
                &&method.Parameters.All(static parameter=>parameter.RefKind==RefKind.None&&!parameter.Type.IsRefLikeType))
            .Select(method=>method.Parameters.Select(parameter=>{
                var column=columns.FirstOrDefault(property=>property.Name==parameter.Name);
                if(column is null){
                    var matches=columns.Where(property=>string.Equals(property.Name,parameter.Name,StringComparison.OrdinalIgnoreCase)).ToArray();
                    if(matches.Length==1){column=matches[0];}
                }
                var name=column?.Name??parameter.Name;
                return (Parameter:parameter,Name:name,Rule:rules.TryGetValue(name,out var rule)&&column is not null
                    &&IsCompatibleDefault(column.Type,parameter.Type)&&IsCompatibleDefault(rule.Type,parameter.Type)?rule:null);
            }).ToArray())
            .Where(parameters=>parameters.Select(static item=>item.Name).Distinct(StringComparer.Ordinal).Count()==parameters.Length
                &&parameters.Count(static item=>item.Rule is not null)==rules.Count)
            .ToArray();
        if(constructors.Length==1){
            return BuildFactory(constructors[0].Select(static item=>(item.Parameter.Type,item.Name,item.Rule)).ToArray(),null,null);
        }
        if(constructors.Length!=0||table.KeyTypeName is not{} keyType){
            return null;
        }
        // 部分プロパティで宣言した行のコンストラクターは別のジェネレーターが生成する。
        // 入力にある部分プロパティを使い、キーと値の引数を名前で結び付ける。
        var stored=columns.Where(static column=>column.IsPartialDefinition).ToArray();
        if(stored.Length==0||defaults.Any(rule=>!stored.Any(column=>column.Name==rule.Name))){return null;}
        var keys=new HashSet<string>(stored.Where(static column=>column.GetAttributes().Any(static attribute=>
            attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.KeyAttribute")).Select(static column=>column.Name),StringComparer.Ordinal);
        if(keys.Count==0){keys.UnionWith(stored.Select(static column=>column.Name));}
        var imported=stored.Select(column=>{
            rules.TryGetValue(column.Name,out var rule);
            return (column.Type,column.Name,Rule:(IPropertySymbol?)rule);
        }).ToArray();
        return BuildFactory(imported,keyType,keys);
    }

    private static (string Parameters,string Arguments,string Values) BuildFactory(
        (ITypeSymbol Type,string Name,IPropertySymbol? Rule)[] parameters,string? keyType,HashSet<string>? keys){
        var format=SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions|SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        var ordered=parameters.OrderBy(static parameter=>parameter.Rule is not null).ToArray();
        var declarations=ordered.Select(parameter=>{
            var type=parameter.Type.ToDisplayString(format);
            var name=Identifier(parameter.Name);
            return parameter.Rule is not null?$"global::Seamless.Database.InsertValue<{type}> {name}=default":$"{type} {name}";
        });
        IEnumerable<string> values=parameters.Select(Value);
        if(keyType is not null&&keys is not null){
            var keyArguments=parameters.Where(parameter=>keys.Contains(parameter.Name)).Select(NamedValue);
            values=parameters.Where(parameter=>!keys.Contains(parameter.Name)).Select(NamedValue)
                .Prepend($"new {keyType}({string.Join(",",keyArguments)})");
        }
        return (string.Join(",",declarations),string.Join(",",ordered.Select(parameter=>Identifier(parameter.Name))),string.Join(",",values));

        static string Value((ITypeSymbol Type,string Name,IPropertySymbol? Rule) parameter){
            var name=Identifier(parameter.Name);
            if(parameter.Rule is{} property){return $"{name}.IsSpecified?{name}.Value:Default.{Identifier(property.Name)}";}
            return name;
        }
        static string NamedValue((ITypeSymbol Type,string Name,IPropertySymbol? Rule) parameter)=>Identifier(parameter.Name)+":"+Value(parameter);
    }

    private static bool IsExplicitRuleMember(ISymbol symbol)=>!symbol.IsImplicitlyDeclared&&symbol is not IMethodSymbol{MethodKind:MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove};
    private static bool RuleMethod(IMethodSymbol method)=>method.IsStatic&&method.DeclaredAccessibility==Accessibility.Public&&method.Arity==0
        &&method.MethodKind==MethodKind.Ordinary&&method.RefKind==RefKind.None;
    private static bool IsCompatibleDefault(ITypeSymbol value,ITypeSymbol column){
        if(SymbolEqualityComparer.IncludeNullability.Equals(value.WithNullableAnnotation(NullableAnnotation.None),column.WithNullableAnnotation(NullableAnnotation.None))){
            return value.NullableAnnotation!=NullableAnnotation.Annotated||column.NullableAnnotation==NullableAnnotation.Annotated;
        }
        return column is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable
            &&SymbolEqualityComparer.Default.Equals(value,nullable.TypeArguments[0]);
    }

    private const string SchemaMarkerKind="Schema";
    // 入口からルートの入口へ戻るプロパティの名前。ビュー・関数の本体は表を常に <受け手>.Database.<スキーマ>.<表> と書く。
    private const string RootAccessName="Database";

    // コンテナにプロパティで宣言したスキーマ(DatabaseSchema の派生)の目印。表が無くても入口のインターフェースを作るために、表と同じ並びへ混ぜる。
    private static ObjectDeclaration[] SchemaMarkers(INamedTypeSymbol container,INamedTypeSymbol[] autoSchemas){
        var markers=new List<ObjectDeclaration>();var visited=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        Walk(container,"");
        foreach(var schema in autoSchemas){Add(schema,schema.Name);}
        return markers.ToArray();
        void Walk(INamedTypeSymbol owner,string prefix){
            if(!visited.Add(owner)){return;}
            foreach(var property in owner.GetMembers().OfType<IPropertySymbol>().Where(static property=>!property.IsStatic&&property.Type is INamedTypeSymbol type&&IsSchema(type))){
                Add((INamedTypeSymbol)property.Type,prefix+property.Name);
            }
            visited.Remove(owner);
        }
        void Add(INamedTypeSymbol schema,string path){
            markers.Add(new(SchemaMarkerKind,path+".*",string.Empty,null,Location.None,null));
            Walk(schema,path+".");
        }
    }

    // <root>.Schemas に利用者が書いたスキーマ型のうち、Container のプロパティでまだ使っていないもの。
    private static INamedTypeSymbol[] AutoSchemas(INamedTypeSymbol container,TypeTarget[] types){
        var root=NamespaceName(container.ContainingNamespace);
        var schemaNamespace=root.Length==0?"Schemas":root+".Schemas";
        var used=new HashSet<INamedTypeSymbol>(container.GetMembers().OfType<IPropertySymbol>().Select(static property=>property.Type).OfType<INamedTypeSymbol>(),SymbolEqualityComparer.Default);
        return types.Select(static type=>type.Symbol)
            .Where(symbol=>symbol.TypeKind==TypeKind.Class&&symbol.ContainingType is null&&!symbol.IsAbstract&&IsSchema(symbol)
                &&NamespaceName(symbol.ContainingNamespace)==schemaNamespace&&!used.Contains(symbol))
            .OrderBy(static symbol=>symbol.Name,StringComparer.Ordinal).ToArray();
    }

    // [スキーマ/名前] スキーマ名は型名から決まるので、入口のプロパティ名は型名と同じでなければならない。スキーマは1段だけ。
    private static bool ReportSchemaPropertyNames(SourceProductionContext context,INamedTypeSymbol container,INamedTypeSymbol[] autoSchemas){
        var hasErrors=false;
        foreach(var property in SchemaProperties(container)){
            var schema=(INamedTypeSymbol)property.Type;
            if(property.Name!=schema.Name){
                context.ReportDiagnostic(Diagnostic.Create(SchemaPropertyName,property.Locations.FirstOrDefault()??Location.None,property.Name,schema.Name));
                hasErrors=true;
            }
            hasErrors|=ReportNested(schema);
        }
        foreach(var schema in autoSchemas){hasErrors|=ReportNested(schema);}
        return hasErrors;
        bool ReportNested(INamedTypeSymbol schema){
            var nested=false;
            foreach(var inner in SchemaProperties(schema)){
                context.ReportDiagnostic(Diagnostic.Create(NestedSchema,inner.Locations.FirstOrDefault()??Location.None,schema.Name,inner.Name));
                nested=true;
            }
            return nested;
        }
        static IEnumerable<IPropertySymbol> SchemaProperties(INamedTypeSymbol owner)=>owner.GetMembers().OfType<IPropertySymbol>()
            .Where(static property=>!property.IsStatic&&property.Type is INamedTypeSymbol type&&IsSchema(type));
    }

    // ビュー・関数を拡張メンバーから集める。行の集まり(DatabaseRowCollections)を返すプロパティはビュー、メソッドはテーブル関数。それ以外の値を返すプロパティはプロパティ、メソッドはスカラー関数。
    // 受け手が入口のインターフェース(スキーマごとに1つ)なら、名前はそのスキーマに属する。
    private static ImmutableArray<ObjectDeclaration> CollectQueries(INamedTypeSymbol container,ExtensionReceiver[] receivers,ObjectDeclaration[] tables,bool namespaceReader){
        var prefixes=new HashSet<string>(StringComparer.Ordinal);
        var annotatedType=SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        foreach(var table in tables){
            var parts=table.Name.Split('.');
            for(var count=1;count<parts.Length;count++){prefixes.Add(string.Join(".",parts.Take(count))+".");}
        }
        var builder=ImmutableArray.CreateBuilder<ObjectDeclaration>();
        var root=container.ContainingNamespace.IsGlobalNamespace?"":container.ContainingNamespace.ToDisplayString()+".";
        var containerName=container.ToDisplayString();
        var scoped=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var prefix in prefixes){
            var schema=prefix.TrimEnd('.');
            scoped.Add(containerName+".Readers."+schema,prefix);
            if(namespaceReader){scoped.Add(root+schema,prefix);}
        }
        foreach(var receiver in receivers){
            string? prefix;
            if(receiver.InterfaceName!="IReader"){continue;}
            if(receiver.SchemaReader is{} owner&&scoped.TryGetValue(owner,out prefix)){}
            else if(SymbolEqualityComparer.Default.Equals(receiver.Owner,container)||
                namespaceReader&&receiver.Owner is INamespaceSymbol ownerNamespace&&ownerNamespace.ConstituentNamespaces
                    .Any(part=>SymbolEqualityComparer.Default.Equals(part,container.ContainingNamespace))){prefix="";}
            else{continue;}
            foreach(var member in receiver.Extension.GetMembers().Where(static member=>!member.IsStatic&&member.DeclaredAccessibility==Accessibility.Public)){
                string kind;ITypeSymbol result;IParameterSymbol[] parameters=[];var allowsDuplicates=false;
                if(member is IPropertySymbol{IsIndexer:false,GetMethod:not null,SetMethod:null} property){
                    if(DatabaseRowCollections.Read(property.Type) is{} rows){kind="View";(result,allowsDuplicates)=rows;}
                    else{kind="Property";result=property.Type;}
                }
                else if(member is IMethodSymbol{MethodKind:MethodKind.Ordinary,IsGenericMethod:false,ReturnsVoid:false} method){
                    if(method.GetAttributes().Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ProcedureAttribute")){continue;}
                    parameters=[..method.Parameters];
                    if(DatabaseRowCollections.Read(method.ReturnType) is{} rows){kind="TableFunction";(result,allowsDuplicates)=rows;}
                    else{kind="ScalarFunction";result=method.ReturnType;}
                }else{continue;}
                var declaration=CreateObject(kind,prefix+member.Name,result,null,member);
                builder.Add(declaration.WithQuery(new(receiver.Namespace,member.Name,member is IPropertySymbol,
                    [..parameters.Select(static parameter=>(parameter.Name,parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier)),(ITypeSymbol?)parameter.Type))],
                    prefix,kind=="View"&&member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax view
                        ?(view.ExpressionBody?.Expression as SyntaxNode??view.AccessorList)?.ToString():null,result.ToDisplayString(annotatedType)){AllowsDuplicates=allowsDuplicates,ResultSymbol=result}));
            }
        }
        return builder.ToImmutable();
    }

    // 名前で呼ぶ入口(Manager・Gateway 用)。拡張メンバーはその名前空間の中から普通に呼ぶので、拡張の静的クラスの名前空間ごとに補助クラスを作る。
    private static string BuildQueriesSource(INamedTypeSymbol container,ImmutableArray<ObjectDeclaration> queries,bool namespaceReader,IReadOnlyDictionary<string,(string Namespace,string Name,INamedTypeSymbol? Symbol)> schemaTypes,int optimizationLevel,DatabaseRowAccessGeneration? 値の読み書き){
        var builder=new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine("#nullable enable");
        // スキーマの型は SQL の名前(dbo など小文字だけのこともある)なので、CS8981 を出さない。
        builder.AppendLine("#pragma warning disable CS8981");
        builder.AppendLine("using global::System.Linq;");
        builder.AppendLine("using global::Seamless.Linq;");
        var containerType=container.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var 校正APIを生成するか=HasCalibrationEntry(container);
        var databaseNamespace=container.ContainingNamespace.IsGlobalNamespace?"":container.ContainingNamespace.ToDisplayString()+".";
        var nameCounts=queries.Where(static query=>query.Kind!="Property")
            .GroupBy(static query=>(query.Query!.IsProperty?"Views/":"Functions/")+query.Name,StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static 比較するグループ=>比較するグループ.Key,static 比較するグループ=>比較するグループ.Count(),StringComparer.OrdinalIgnoreCase);
        var 補助処理="__"+string.Concat(container.ToDisplayString().Select(static 候補の項目=>char.IsLetterOrDigit(候補の項目)?候補の項目:'_'))+"_Queries";
        var 項目一覧=new List<string>();var 位置=0;
        var 自動入口=new List<(QueryMember Query,string Kind,string RecordType,string Execute)>();
        var 校正ビュー一覧=new List<(string[] Path,int Index)>();
        foreach(var グループ in queries.GroupBy(static 比較するクエリ=>比較するクエリ.Query!.Namespace,StringComparer.Ordinal)){
            if(グループ.Key.Length>0){builder.AppendLine($"namespace {グループ.Key}{{");}
            builder.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            builder.AppendLine($"internal static partial class {補助処理}{{");
            builder.AppendLine("    private sealed class __公開クエリの校正対象属性:global::System.Attribute{public __公開クエリの校正対象属性(string 判定型,string 校正ソース名){}}");
            foreach(var クエリ in グループ){
                var 情報=クエリ.Query!;var メソッド="Query"+位置.ToString(global::System.Globalization.CultureInfo.InvariantCulture);位置++;
                var 呼出対象="reader"+string.Concat(情報.SchemaPrefix.Split(['.'],StringSplitOptions.RemoveEmptyEntries).Select(static 構成要素=>"."+Identifier(構成要素)));
                var 呼び出し=呼出対象+"."+Identifier(情報.Member);
                if(!情報.IsProperty){呼び出し+="("+string.Join(",",情報.Parameters.Select(static (引数,校正位置)=>$"({引数.CastType})arguments[{校正位置.ToString(global::System.Globalization.CultureInfo.InvariantCulture)}]!"))+")";}
                var ビューか=クエリ.Kind=="View";
                var 関数か=!情報.IsProperty;
                var 読取メソッド="Read"+メソッド;
                var フックのメソッド="Optimize"+メソッド;
                var 連続した入力=$"global::System.Collections.Generic.IEnumerable<{クエリ.RecordTypeName}>";
                var 読取器の型=containerType+"."+ReaderInterface(情報.SchemaPrefix);
                var 関数の仮引数=string.Concat(情報.Parameters.Select(static (引数,校正位置)=>$",{引数.CastType} arg{校正位置}"));
                var 関数の実引数=string.Concat(情報.Parameters.Select(static (引数,校正位置)=>$",({引数.CastType})arguments[{校正位置}]!"));
                var 関数の呼び出し=$"{読取メソッド}({呼出対象}{関数の実引数})";
                if(ビューか||関数か){
                    var 分類=ビューか?"Views":"Functions";
                    var 名前=情報.Member;
                    if(!namespaceReader||nameCounts[分類+"/"+クエリ.Name]>1){
                        using var ハッシュ=global::System.Security.Cryptography.SHA256.Create();
                        var 識別情報=containerType+"|"+情報.Namespace+"|"+分類+"|"+クエリ.Name+"|"+string.Join(",",情報.Parameters.Select(static 比較する引数=>比較する引数.RuntimeType));
                        名前+="_"+BitConverter.ToString(ハッシュ.ComputeHash(Encoding.UTF8.GetBytes(識別情報)),0,8).Replace("-","");
                    }
                    var スキーマ=情報.SchemaPrefix.Split(['.'],StringSplitOptions.RemoveEmptyEntries);
                    var 判定型="global::"+databaseNamespace+"Statistics."+分類+"."+string.Concat(スキーマ.Select(static 構成要素=>Identifier(構成要素)+"."))+Identifier(名前);
                    var 校正ソース名="Statistics/"+分類+"/"+string.Concat(スキーマ.Select(static 構成要素=>構成要素+"/"))+名前+".g.cs";
                    builder.AppendLine($"    [__公開クエリの校正対象属性({Literal(判定型)},{Literal(校正ソース名)})]");
                }
                if(ビューか){
                    builder.AppendLine($"    private static {連続した入力} {読取メソッド}({読取器の型} reader)=>reader.{Identifier(情報.Member)};");
                    builder.AppendLine($"    static partial void {フックのメソッド}({読取器の型} reader,ref {連続した入力}? rows);");
                    builder.AppendLine($"    static partial void BindLogical{メソッド}({読取器の型} reader,ref global::System.Func<object?>? execute);");
                    builder.AppendLine($"    static partial void BindPipeline{メソッド}({読取器の型} reader,ref global::System.Func<object?>? execute);");
                    builder.AppendLine($"    static partial void Capture{メソッド}(ref string? source);");
                    builder.AppendLine($"    internal static string? Source{メソッド}(){{string? source=null;Capture{メソッド}(ref source);return source;}}");
                }
                if(関数か){
                    var 戻り値型=連続した入力;
                    if(クエリ.Kind=="ScalarFunction"){戻り値型=情報.CSharpReturnType;}
                    var 実引数=string.Join(",",情報.Parameters.Select(static (_,比較する校正位置)=>$"arg{比較する校正位置}"));
                    builder.AppendLine($"    private static {戻り値型} {読取メソッド}({読取器の型} reader{関数の仮引数})=>reader.{Identifier(情報.Member)}({実引数});");
                    builder.AppendLine($"    static partial void {フックのメソッド}({読取器の型} reader{関数の仮引数},ref object? result,ref bool optimized);");
                    builder.AppendLine($"    static partial void BindLogical{メソッド}({読取器の型} reader,ref global::System.Func<object?[],object?>? execute);");
                    builder.AppendLine($"    static partial void BindPipeline{メソッド}({読取器の型} reader,ref global::System.Func<object?[],object?>? execute);");
                }
                if(ビューか||関数か){
                    builder.AppendLine($"    static partial void CaptureStages{メソッド}(ref string? trace);");
                    foreach(var 計測済み in new[]{"MeasureOriginal","MeasureLogical","MeasurePipeline","MeasureFinal"}){
                        builder.AppendLine($"    static partial void Bind{計測済み}{メソッド}({読取器の型} reader,ref global::System.Func<object?[],object?>? execute);");
                    }
                }
                var 校正登録="";
                if(校正APIを生成するか&&(ビューか||クエリ.Kind=="TableFunction")&&情報.Parameters.Length==0){
                    builder.AppendLine($"    static partial void 校正箇所を取得する{メソッド}(ref (int OperatorId,string Site)[] 校正箇所);");
                    builder.AppendLine($"    internal static (int OperatorId,string Site)[] 校正箇所一覧{メソッド}(){{(int OperatorId,string Site)[] 校正箇所=[];校正箇所を取得する{メソッド}(ref 校正箇所);return 校正箇所;}}");
                    if(ビューか){校正ビュー一覧.Add((クエリ.Name.Split('.'),項目一覧.Count));}
                    var クエリの名前空間=グループ.Key.Length==0?"global::":"global::"+グループ.Key+".";
                    校正登録=$",GetCalibrationSites={クエリの名前空間}{補助処理}.校正箇所一覧{メソッド}";
                }
                builder.AppendLine($"    private static object? Final{メソッド}({containerType}.IReader reader,object?[] arguments){{");
                if(ビューか){
                    builder.AppendLine($"        {連続した入力}? rows=null;{フックのメソッド}({呼出対象},ref rows);return rows??{読取メソッド}({呼出対象});");
                }else if(関数か){
                    builder.AppendLine($"        object? result=null;bool optimized=false;{フックのメソッド}({呼出対象}{関数の実引数},ref result,ref optimized);return optimized?result:{関数の呼び出し};");
                }else{builder.AppendLine($"        return {呼び出し};");}
                builder.AppendLine("    }");
                builder.AppendLine($"    internal static global::Seamless.Database.DatabaseQueryStageSession Stages{メソッド}(global::Seamless.Database.DatabaseContainer database,global::System.Threading.CancellationToken cancellation){{");
                builder.AppendLine($"        var reader=(({containerType})database).BeginRead(cancellation);");
                builder.AppendLine($"        try{{return BindStages{メソッド}(reader,reader);}}catch{{reader.Dispose();throw;}}");
                builder.AppendLine("    }");
                builder.AppendLine($"    internal static global::Seamless.Database.DatabaseQueryStageSession ProjectedStages{メソッド}(object reader)=>BindStages{メソッド}(({containerType}.IReader)reader,null);");
                builder.AppendLine($"    private static global::Seamless.Database.DatabaseQueryStageSession BindStages{メソッド}({containerType}.IReader reader,global::System.IDisposable? owner){{");
                var 元の呼び出し=ビューか?$"{読取メソッド}({呼出対象})":関数か?関数の呼び出し:呼び出し;
                if(ビューか){
                    builder.AppendLine($"        global::System.Func<object?>? logical=null;BindLogical{メソッド}({呼出対象},ref logical);");
                    builder.AppendLine($"        global::System.Func<object?>? pipeline=null;BindPipeline{メソッド}({呼出対象},ref pipeline);");
                }
                if(関数か){
                    builder.AppendLine($"        global::System.Func<object?[],object?>? logical=null;BindLogical{メソッド}({呼出対象},ref logical);");
                    builder.AppendLine($"        global::System.Func<object?[],object?>? pipeline=null;BindPipeline{メソッド}({呼出対象},ref pipeline);");
                }
                var 段階別実行の初期化式="";
                if(ビューか||関数か){
                    builder.AppendLine($"        string? trace=null;CaptureStages{メソッド}(ref trace);");
                    foreach(var 計測済み in new[]{"MeasureOriginal","MeasureLogical","MeasurePipeline","MeasureFinal"}){
                        builder.AppendLine($"        global::System.Func<object?[],object?>? {計測済み}=null;Bind{計測済み}{メソッド}({呼出対象},ref {計測済み});");
                    }
                    var 中央位置=ビューか?"ExecuteLogical=logical,ExecutePipeline=pipeline":"ExecuteLogicalWithArguments=logical,ExecutePipelineWithArguments=pipeline";
                    段階別実行の初期化式="{"+中央位置+",OptimizationTraceJson=trace,MeasureOriginal=MeasureOriginal,MeasureLogical=MeasureLogical,MeasurePipeline=MeasurePipeline,MeasureFinal=MeasureFinal}";
                }
                builder.AppendLine($"        return new(owner,arguments=>{元の呼び出し},arguments=>Final{メソッド}(reader,arguments)){段階別実行の初期化式};");
                builder.AppendLine("    }");
                // 比較用の Final 入口を維持し、通常実行と SQL の読取を同じ段階に固定する。
                var 実行=$"Final{メソッド}(reader,arguments)";
                var SQL実行=$"{連続した入力}? rows=null;{フックのメソッド}(reader,ref rows);return rows??{読取メソッド}(reader);";
                if(optimizationLevel==0){
                    実行=元の呼び出し;
                    SQL実行=$"return {読取メソッド}(reader);";
                }else if(optimizationLevel is 1 or 2&&(ビューか||関数か)){
                    var 段階=optimizationLevel==1?"Logical":"Pipeline";
                    var 委譲=ビューか?"global::System.Func<object?>":"global::System.Func<object?[],object?>";
                    var 理由=Literal($"'{クエリ.Name}' の最適化段階 O{optimizationLevel} に対応する実行コードがありません。");
                    var 引数=ビューか?"":",object?[] arguments";
                    var 実引数=ビューか?"":",arguments";
                    builder.AppendLine($"    private static object? Selected{メソッド}({読取器の型} reader{引数}){{");
                    builder.AppendLine($"        {委譲}? execute=null;Bind{段階}{メソッド}(reader,ref execute);");
                    builder.AppendLine($"        if(execute is null){{throw new global::System.NotSupportedException({理由});}}");
                    builder.AppendLine(ビューか?"        return execute();":"        return execute(arguments);");
                    builder.AppendLine("    }");
                    実行=$"Selected{メソッド}({呼出対象}{実引数})";
                    SQL実行=$"return ({連続した入力})Selected{メソッド}(reader)!;";
                }
                builder.AppendLine($"    internal static global::Seamless.Database.DatabaseQueryResult {メソッド}(global::Seamless.Database.DatabaseContainer database,object?[] arguments){{");
                builder.AppendLine($"        var reader=(({containerType})database).BeginRead();");
                builder.AppendLine($"        try{{return new global::Seamless.Database.DatabaseQueryResult(reader,{実行});}}catch{{reader.Dispose();throw;}}");
                builder.AppendLine("    }");
                var 名前空間=グループ.Key.Length==0?"global::":"global::"+グループ.Key+".";
                var SQL読取器="";
                if(ビューか){
                    builder.AppendLine($"    internal static global::System.Collections.IEnumerable Sql{メソッド}(global::Seamless.Database.DatabaseContainer database,global::Seamless.Transactions.TransactionScope? scope){{");
                    builder.AppendLine($"        var reader=({読取器の型})(({containerType})database).__OpenViewReader(typeof({読取器の型}),scope);");
                    builder.AppendLine($"        {SQL実行}");
                    builder.AppendLine("    }");
                    SQL読取器=$",{名前空間}{補助処理}.Sql{メソッド},{(情報.OriginalCSharp is{} 元の入力?Literal(元の入力):"null")},{名前空間}{補助処理}.Source{メソッド}()";
                }
                var 引数一覧=string.Join(",",情報.Parameters.Select(比較する引数=>$"new({Literal(比較する引数.Name)},typeof({比較する引数.RuntimeType})){引数の読み取り(比較する引数.Symbol)}"));
                var 結果の書き出し=値の読み書き is not null&&情報.ResultSymbol is{} 結果の型?$",Values={値の読み書き.ResultWriter(結果の型)}":"";
                項目一覧.Add($"new({Literal(クエリ.Name)},global::Seamless.Database.System.DatabaseObjectKind.{クエリ.Kind},typeof({クエリ.RecordTypeName}),[{引数一覧}],{名前空間}{補助処理}.{メソッド}{SQL読取器}){{OpenStageSession={名前空間}{補助処理}.Stages{メソッド},BindProjectedStages={名前空間}{補助処理}.ProjectedStages{メソッド}{校正登録}{結果の書き出し}}}");
                if(クエリ.Kind is "View" or "TableFunction" or "ScalarFunction"){自動入口.Add((情報,クエリ.Kind,クエリ.RecordTypeName,$"{名前空間}{補助処理}.{メソッド}"));}
            }
            builder.AppendLine("}");
            if(グループ.Key.Length>0){builder.AppendLine("}");}
        }
        var コンテナーの名前空間=NamespaceName(container.ContainingNamespace);
        if(コンテナーの名前空間.Length>0){builder.AppendLine($"namespace {コンテナーの名前空間}{{");}
        builder.AppendLine($"partial class {Identifier(container.Name)}{{");
        string 引数の読み取り(ITypeSymbol? 型)=>値の読み書き is null||型 is null?"":$"{{Read={値の読み書き.ArgumentReader(型)}}}";
        if(値の読み書き is not null){builder.AppendLine("#pragma warning disable").AppendLine("    private static class __QueryValues{").Append(値の読み書き.Members).AppendLine("    }").AppendLine("#pragma warning restore").AppendLine("#pragma warning disable CS8981");}
        builder.AppendLine("    private static readonly global::Seamless.Database.DatabaseQuery[] GeneratedQueries=[");
        foreach(var 項目記録 in 項目一覧){builder.AppendLine("        "+項目記録+",");}
        builder.AppendLine("    ];");
        builder.AppendLine("    public override global::System.Collections.Generic.IReadOnlyList<global::Seamless.Database.DatabaseQuery> Queries=>GeneratedQueries;");
        builder.AppendLine("    internal static global::System.Collections.Generic.IReadOnlyList<global::Seamless.Database.DatabaseQuery> __ProjectedQueryCatalog()=>GeneratedQueries;");
        if(校正APIを生成するか){
            var DB名=Identifier(container.Name);
            builder.AppendLine("    public DatabaseStatistics Statistics=>new(this);");
            builder.AppendLine($"    public sealed class DatabaseStatistics{{private readonly {DB名} データベース;internal DatabaseStatistics({DB名} データベース)=>this.データベース=データベース;");
            builder.AppendLine("        public global::Seamless.Database.CalibrationMode CalibrationMode{get=>this.データベース.GeneratedCalibrationMode;set=>this.データベース.GeneratedCalibrationMode=value;}");
            builder.AppendLine("        public CalibrationViews Views=>new(this.データベース);");
            builder.AppendLine("    }");
            ビューの校正APIを生成する("CalibrationViews",校正ビュー一覧,0);
            builder.AppendLine($"    public readonly struct ViewCalibration{{private readonly {DB名} データベース;private readonly int クエリ番号;internal ViewCalibration({DB名} データベース,int クエリ番号){{this.データベース=データベース;this.クエリ番号=クエリ番号;}}");
            builder.AppendLine("        public global::Seamless.Database.DatabaseViewCalibrationResult Calibrate()=>this.データベース.CalibrateGeneratedView(GeneratedQueries[this.クエリ番号]);");
            // 定義と同じアセンブリの試験補助が、校正の対象 DB と公開クエリを名前の文字列なしで解決するための読み取り口。
            builder.AppendLine($"        internal {DB名} 対象データベース=>this.データベース;");
            builder.AppendLine("        internal global::Seamless.Database.DatabaseQuery 対象クエリ=>GeneratedQueries[this.クエリ番号];");
            builder.AppendLine("    }");

            void ビューの校正APIを生成する(string 型名,IEnumerable<(string[] Path,int Index)> ビュー一覧,int 同時発行数){
                builder.AppendLine($"    public readonly struct {型名}{{private readonly {DB名} データベース;internal {型名}({DB名} データベース)=>this.データベース=データベース;");
                var グループ一覧=ビュー一覧.GroupBy(ビュー=>ビュー.Path[同時発行数],StringComparer.Ordinal).ToArray();
                foreach(var 観測したグループ in グループ一覧){
                    var 先頭=観測したグループ.First();
                    if(先頭.Path.Length==同時発行数+1){
                        builder.AppendLine($"        public ViewCalibration {Identifier(観測したグループ.Key)}=>new(this.データベース,{先頭.Index});");
                    }else{
                        builder.AppendLine($"        public {型名}_{先頭.Index} {Identifier(観測したグループ.Key)}=>new(this.データベース);");
                    }
                }
                builder.AppendLine("    }");
                foreach(var 観測したグループ in グループ一覧){
                    var 先頭=観測したグループ.First();
                    if(先頭.Path.Length>同時発行数+1){ビューの校正APIを生成する(型名+"_"+先頭.Index,観測したグループ,同時発行数+1);}
                }
            }
        }
        builder.AppendLine("}");
        if(コンテナーの名前空間.Length>0){builder.AppendLine("}");}
        AppendQueryEntries(builder,container,自動入口,schemaTypes);
        return builder.ToString();
    }

    // [入口/自動宣言] ビュー・関数を、Container(スキーマに属するものはそのスキーマ)のメンバーとして自動で宣言する。
    // 表と同じく、読むたびに暗黙の読み取りの中で生成済みの公開クエリ(通常の実行経路)を実行する。
    // 拡張メンバーにすると、別の名前空間・別のプロジェクトから使うときに using が要るので、partial の型のメンバーにする(書き忘れは SDB014)。
    private static void AppendQueryEntries(StringBuilder builder,INamedTypeSymbol container,List<(QueryMember Query,string Kind,string RecordType,string Execute)> entries,
        IReadOnlyDictionary<string,(string Namespace,string Name,INamedTypeSymbol? Symbol)> schemaTypes){
        var containerEntry=(Namespace:NamespaceName(container.ContainingNamespace),Name:container.Name,Symbol:(INamedTypeSymbol?)container);
        foreach(var group in entries.Where(entry=>entry.Query.SchemaPrefix.Length==0||schemaTypes.ContainsKey(entry.Query.SchemaPrefix))
            .GroupBy(static entry=>entry.Query.SchemaPrefix,StringComparer.Ordinal)){
            var owner=group.Key.Length==0?containerEntry:schemaTypes[group.Key];
            var database=group.Key.Length==0?"this":"this.Database";
            var chain=new List<string>();
            for(var outer=owner.Symbol?.ContainingType;outer is not null;outer=outer.ContainingType){chain.Insert(0,outer.Name);}
            chain.Add(owner.Name);
            if(owner.Namespace.Length>0){builder.AppendLine($"namespace {owner.Namespace}{{");}
            foreach(var name in chain){builder.AppendLine($"partial class {Identifier(name)}{{");}
            foreach(var (query,kind,recordType,execute) in group){
                var name=Identifier(query.Member);
                var parameters=string.Join(",",query.Parameters.Select(static parameter=>$"{parameter.CastType} {Identifier(parameter.Name)}"));
                var arguments="["+string.Join(",",query.Parameters.Select(static parameter=>Identifier(parameter.Name)))+"]";
                // 重なる行がありうるものは、集合(ISet)として見せない。並び順は約束しないので、ISet と同じく順序なしの列として印を付ける。
                var rows=$"global::Seamless.Collections.ISet<{recordType}>";
                var entry="new global::Seamless.Database.GeneratedQuerySet";
                var propertyAttribute="";
                var returnAttribute="";
                if(query.AllowsDuplicates){
                    rows=$"global::System.Collections.Generic.IEnumerable<{recordType}>";
                    entry="global::Seamless.Database.GeneratedQueryEntry.Rows";
                    propertyAttribute="[global::Seamless.Linq.UnorderedEnumerable]";
                    returnAttribute="[return:global::Seamless.Linq.UnorderedEnumerable]";
                }
                if(kind=="View"){
                    builder.AppendLine($"    {propertyAttribute}public {rows} {name}=>{entry}<{recordType}>({database},{execute},[]);");
                }else if(kind=="TableFunction"){
                    builder.AppendLine($"    {returnAttribute}public {rows} {name}({parameters})=>{entry}<{recordType}>({database},{execute},{arguments});");
                }else{
                    builder.AppendLine($"    public {query.CSharpReturnType} {name}({parameters})=>global::Seamless.Database.GeneratedQueryEntry.Scalar<{query.CSharpReturnType}>({database},{execute},{arguments});");
                }
            }
            foreach(var _ in chain){builder.AppendLine("}");}
            if(owner.Namespace.Length>0){builder.AppendLine("}");}
        }
    }

    // スキーマの入口の型(道筋 "dbo." → 名前空間・型名・利用者が書いた型)。手書きのプロパティ・Schemas に書いた型・生成するスキーマ型を集める。
    private static Dictionary<string,(string Namespace,string Name,INamedTypeSymbol? Symbol)> SchemaTypeNames(INamedTypeSymbol container,INamedTypeSymbol[] autoSchemas,ImmutableArray<ObjectDeclaration> declaredObjects){
        var names=new Dictionary<string,(string Namespace,string Name,INamedTypeSymbol? Symbol)>(StringComparer.Ordinal);var visited=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        Walk(container,"");
        foreach(var schema in autoSchemas){Add(schema,schema.Name+".");}
        var root=NamespaceName(container.ContainingNamespace);
        foreach(var schema in declaredObjects.Where(static item=>item.Name.Contains('.')).Select(static item=>item.Name.Split('.')[0]).Distinct(StringComparer.Ordinal)){
            if(!names.ContainsKey(schema+".")){names[schema+"."]=(root.Length==0?"Schemas":root+".Schemas",schema,null);}
        }
        return names;
        void Walk(INamedTypeSymbol owner,string prefix){
            if(!visited.Add(owner)){return;}
            foreach(var property in owner.GetMembers().OfType<IPropertySymbol>().Where(static property=>!property.IsStatic&&property.Type is INamedTypeSymbol type&&IsSchema(type))){
                Add((INamedTypeSymbol)property.Type,prefix+property.Name+".");
            }
            visited.Remove(owner);
        }
        void Add(INamedTypeSymbol schema,string path){
            names[path]=(NamespaceName(schema.ContainingNamespace),schema.Name,schema);
            Walk(schema,path);
        }
    }

    private static bool IsPartialType(INamedTypeSymbol symbol)=>symbol.DeclaringSyntaxReferences.Any(static reference=>
        reference.GetSyntax() is TypeDeclarationSyntax declaration&&declaration.Modifiers.Any(SyntaxKind.PartialKeyword));
    private static bool DerivesFrom(INamedTypeSymbol symbol,string baseName){
        for(var baseType=symbol.BaseType;baseType is not null;baseType=baseType.BaseType){if(baseType.ToDisplayString()==baseName){return true;}}
        return false;
    }

    private static bool HasCalibrationEntry(INamedTypeSymbol container){
        for(var baseType=container.BaseType;baseType is not null;baseType=baseType.BaseType){
            if(baseType.ToDisplayString()==ContainerBaseFullName){return baseType.GetMembers("CalibrateGeneratedView").Length!=0;}
        }
        return false;
    }

    private static bool IsContainer(TypeTarget target) {
        var symbol = target.Symbol;
        if(!target.IsPartial||symbol.TypeKind!=TypeKind.Class||symbol.IsGenericType||symbol.ContainingType is not null) {
            return false;
        }
        for(var baseType=symbol.BaseType;baseType is not null;baseType=baseType.BaseType) {
            if(baseType.ToDisplayString()==ContainerBaseFullName) {
                return true;
            }
        }
        return false;
    }

    private static ImmutableArray<ObjectDeclaration> CollectObjects(INamedTypeSymbol symbol,INamedTypeSymbol[]? autoSchemas=null) {
        var builder = ImmutableArray.CreateBuilder<ObjectDeclaration>();
        CollectObjects(symbol,string.Empty,builder,new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default));
        foreach(var schema in autoSchemas??[]){CollectObjects(schema,schema.Name,builder,new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default));}
        return builder
            .OrderBy(static declaration => declaration.Name,StringComparer.Ordinal)
            .ThenBy(static declaration => declaration.Kind,StringComparer.Ordinal)
            .ToImmutableArray();
    }

    private static ImmutableArray<ObjectDeclaration> CollectDeclaredObjects(TypeTarget[] targets,string root){
        var builder = ImmutableArray.CreateBuilder<ObjectDeclaration>();
        var tablePrefix = root.Length == 0 ? "Tables" : root + ".Tables";
        // Views・Functions 名前空間の型はビュー・関数の結果の行型で、ビュー・関数そのものは IReader への拡張メンバー(CollectQueries)。
        var workPrefix = root.Length == 0 ? "Work" : root + ".Work";
        // [宣言/Relation] <root>.Relations(スキーマ別は <root>.Relations.<スキーマ>)の行型は Relation として宣言する。
        var relationPrefix = root.Length == 0 ? "Relations" : root + ".Relations";

        foreach(var target in targets.Where(static t => t.Symbol.TypeKind == TypeKind.Struct && t.Symbol.ContainingType is null)){
            var symbol = target.Symbol;
            var ns = NamespaceName(symbol.ContainingNamespace);
            string? suffix=null;
            var relation=false;
            if(Under(relationPrefix)){suffix=ns.Substring(relationPrefix.Length);relation=true;}
            else if(Under(tablePrefix)){suffix=ns.Substring(tablePrefix.Length);}
            else if(Under(workPrefix)){suffix=ns.Substring(workPrefix.Length);}

            bool Under(string prefix)=>ns==prefix||ns.StartsWith(prefix+".",StringComparison.Ordinal);

            if(suffix is not null){
                // 名前空間の文字列は、予約語に @ を付けて返る。DB の名前には @ を入れない。
                var name=suffix.Length==0?symbol.Name:suffix.Substring(1).Replace("@","")+"."+symbol.Name;
                var keyNs=(root.Length==0?"Keys":root+".Keys")+suffix;
                var recordTypeName = "global::" + symbol.ToDisplayString();
                var keyTypeName = "global::" + keyNs + ".@" + symbol.Name;
                builder.Add(new ObjectDeclaration("Table", name, recordTypeName, "Table", symbol.Locations.FirstOrDefault() ?? Location.None, keyTypeName){PropertyAttributes=CopiedAttributes(symbol),RowSymbol=symbol,DeclaredRelation=relation});
            }
        }
        return builder.ToImmutable();
    }

    // [宣言/属性] 行の型に付けた属性のうち、読む側がコンテナ(スキーマ)の表のプロパティから読むもの(取込の元の形と SQL の名前)を、生成するプロパティへ写す。
    private static readonly string[] CopiedAttributeNames=["Seamless.Database.SqlNameAttribute"];
    private static string CopiedAttributes(INamedTypeSymbol symbol){
        var builder=new StringBuilder();
        foreach(var attribute in symbol.GetAttributes()){
            if(attribute.AttributeClass is not{} type||!CopiedAttributeNames.Contains(type.ToDisplayString(),StringComparer.Ordinal)){continue;}
            var arguments=attribute.ConstructorArguments.Select(static argument=>argument.ToCSharpString())
                .Concat(attribute.NamedArguments.Select(static pair=>pair.Key+"="+pair.Value.ToCSharpString()));
            builder.Append("[global::"+type.ToDisplayString()+"("+string.Join(",",arguments)+")]");
        }
        return builder.ToString();
    }

    private static void CollectObjects(
        INamedTypeSymbol symbol,
        string prefix,
        ImmutableArray<ObjectDeclaration>.Builder builder,
        HashSet<INamedTypeSymbol> visited) {
        if(!visited.Add(symbol)) {
            return;
        }
        foreach(var member in symbol.GetMembers()) {
            if(member.IsStatic||member.IsImplicitlyDeclared) {
                continue;
            }

            var path=prefix.Length==0?member.Name:$"{prefix}.{member.Name}";
            switch(member) {
                case IPropertySymbol property when TryGetKeyedTableRecordType(property.Type,out var keyedTableRecord):
                    builder.Add(CreateObject("Table",path,keyedTableRecord,"Table",property));
                    break;
                case IPropertySymbol property when TryGetRecordType(property.Type,"Table",out var tableRecord):
                    builder.Add(CreateObject("Table",path,tableRecord,"Table",property));
                    break;
                case IPropertySymbol property when TryGetRecordType(property.Type,"Relation",out var relationRecord):
                    builder.Add(CreateObject("Table",path,relationRecord,"Table",property));
                    break;
                // [ビュー・関数/書き方] ビュー・関数はコンテナのメンバーではなく、IReader への拡張メンバーとして書く(CollectQueries)。
                case IMethodSymbol { MethodKind:MethodKind.Ordinary } method
                    when TryGetRecordType(method.ReturnType,"StoredProcedure",out var procedureResult):
                    builder.Add(CreateObject("StoredProcedure",path,procedureResult,null,method));
                    break;
                case IPropertySymbol property when property.Type is INamedTypeSymbol schema&&IsSchema(schema):
                    CollectObjects(schema,path,builder,visited);
                    break;
            }
        }
        visited.Remove(symbol);
    }

    private static bool IsSchema(INamedTypeSymbol symbol) {
        for(var current=symbol;current is not null;current=current.BaseType) {
            if(current.ToDisplayString()==SchemaBaseFullName) {
                return true;
            }
        }
        return false;
    }

    private static ObjectDeclaration CreateObject(
        string kind,string name,ITypeSymbol recordType,string? importKind,ISymbol member) {
        var location = member.Locations.FirstOrDefault(static location => location.IsInSource)??Location.None;
        var typeName = recordType
            .WithNullableAnnotation(NullableAnnotation.None)
            .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string? keyType=null;
        if(member is IPropertySymbol property&&property.Type is INamedTypeSymbol {TypeArguments.Length:2} named){
            keyType=named.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            // まだ生成していない Keys の型は、予約語の名前に @ が付かずに返る。
            if(named.TypeArguments[0] is IErrorTypeSymbol){keyType=MemberAccess(keyType);}
        }
        IPropertySymbol? partial=null;if(member is IPropertySymbol{IsPartialDefinition:true,PartialImplementationPart:null} definition){partial=definition;}
        return new(kind,name,typeName,importKind,location,keyType){PartialProperty=partial,SourceProperty=member as IPropertySymbol,RowSymbol=recordType};
    }

    private static bool TryGetKeyedTableRecordType(ITypeSymbol type,out ITypeSymbol recordType) {
        if(type is INamedTypeSymbol { IsGenericType:true } named
            &&(named.OriginalDefinition.Name is "Table" or "Relation")
            &&named.OriginalDefinition.ContainingNamespace.ToDisplayString()==DatabaseNamespace
            &&named.TypeArguments.Length==2) {
            recordType=named.TypeArguments[1];
            return true;
        }
        recordType=type;
        return false;
    }

    private static bool TryGetRecordType(ITypeSymbol type,string genericName,out ITypeSymbol recordType) {
        if(type is INamedTypeSymbol { IsGenericType: true } named
            &&named.OriginalDefinition.Name==genericName
            &&named.OriginalDefinition.ContainingNamespace.ToDisplayString()==DatabaseNamespace
            &&named.TypeArguments.Length==1) {
            recordType=named.TypeArguments[0];
            return true;
        }
        recordType=type;
        return false;
    }

    private static bool ReportDiagnostics(SourceProductionContext context,ImmutableArray<ObjectDeclaration> declarations) {
        var hasErrors = false;
        foreach(var declaration in declarations.Where(static declaration => declaration.Name==ReservedCatalogName)) {
            context.ReportDiagnostic(Diagnostic.Create(ReservedName,declaration.Location,declaration.Name));
            hasErrors=true;
        }
        foreach(var group in declarations.GroupBy(static declaration => declaration.Name,StringComparer.Ordinal).Where(static group => group.Count()>1)) {
            foreach(var declaration in group) {
                context.ReportDiagnostic(Diagnostic.Create(DuplicateName,declaration.Location,declaration.Name));
            }
            hasErrors=true;
        }
        return hasErrors;
    }

    private static string BuildSource(INamedTypeSymbol symbol,ImmutableArray<ObjectDeclaration> declarations,ImmutableArray<ObjectDeclaration> declaredObjects,ObjectDeclaration[] schemaMarkers,bool namespaceReader,IMethodSymbol[] constraints,INamedTypeSymbol[] autoSchemas,IReadOnlyDictionary<string,(string Namespace,string Name,INamedTypeSymbol? Symbol)> schemaTypes) {
        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine("#nullable enable");
        // スキーマの型は SQL の名前(dbo など小文字だけのこともある)なので、CS8981 を出さない。
        builder.AppendLine("#pragma warning disable CS8981");
        var namespaceName = NamespaceName(symbol.ContainingNamespace);
        var indent = string.Empty;
        if(namespaceName.Length>0) {
            builder.AppendLine($"namespace {namespaceName} {{");
            indent="    ";
        }

        var className = Identifier(symbol.Name);
        var containerType=symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var schemaNamespace=namespaceName.Length==0?"Schemas":namespaceName+".Schemas";
        // [スキーマ/置き場所] スキーマ型は Container の外の <root>.Schemas に置く。同じクラスに同名の入れ子の型とプロパティは置けない(CS0102)。
        var generatedSchemas=new StringBuilder();
        builder.AppendLine($"{indent}partial class {className} {{");
        foreach(var schema in autoSchemas){
            builder.AppendLine($"{indent}    public {schema.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {Identifier(schema.Name)}=>new(this);");
        }
        foreach(var group in declaredObjects.Where(static d => d.Name.Contains('.')).GroupBy(static d => d.Name.Split('.')[0], StringComparer.Ordinal)) {
            var schemaName = group.Key;
            if(symbol.GetMembers(schemaName).OfType<IPropertySymbol>().Any(static property=>property.Type is INamedTypeSymbol type&&IsSchema(type))
                ||autoSchemas.Any(schema=>schema.Name==schemaName)){continue;}
            var schemaClass = Identifier(schemaName);
            generatedSchemas.AppendLine($"    public sealed partial class {schemaClass}(global::Seamless.Database.DatabaseContainer database):global::Seamless.Database.DatabaseSchema(database){{");
            generatedSchemas.AppendLine($"        public new {containerType} Database=>({containerType})base.Database;");
            foreach(var item in group) {
                var propName = Identifier(item.Name.Substring(schemaName.Length + 1));
                generatedSchemas.AppendLine("        "+DeclaredTableProperty(item,propName));
            }
            generatedSchemas.AppendLine("    }");
            builder.AppendLine($"{indent}    public global::{schemaNamespace}.{schemaClass} {schemaClass}=>new(this);");
        }
        foreach(var item in declaredObjects.Where(static d => !d.Name.Contains('.'))) {
            var propName = Identifier(item.Name);
            builder.AppendLine($"{indent}    "+DeclaredTableProperty(item,propName));
        }
        builder.AppendLine($"{indent}    private static readonly global::Seamless.Database.System.SystemTable<global::Seamless.Database.System.Keys.DatabaseObject,global::Seamless.Database.System.Records.DatabaseObject> GeneratedDatabaseObjects=");
        builder.AppendLine($"{indent}        CreateSystemTable<global::Seamless.Database.System.Keys.DatabaseObject,global::Seamless.Database.System.Records.DatabaseObject>(");
        builder.AppendLine($"{indent}            [");
        builder.AppendLine($"{indent}                new(new(\"DatabaseObjects\"),global::Seamless.Database.System.DatabaseObjectKind.SystemTable,typeof(global::Seamless.Database.System.Records.DatabaseObject)),");
        foreach(var declaration in declarations) {
            builder.AppendLine($"{indent}                new(new({Literal(declaration.Name)}),global::Seamless.Database.System.DatabaseObjectKind.{declaration.Kind},typeof({declaration.RecordTypeName})),");
        }
        builder.AppendLine($"{indent}            ],");
        builder.AppendLine($"{indent}            static record=>record.Key);");
        builder.AppendLine($"{indent}    public override global::Seamless.Database.System.SystemTable<global::Seamless.Database.System.Keys.DatabaseObject,global::Seamless.Database.System.Records.DatabaseObject> DatabaseObjects=>GeneratedDatabaseObjects;");

        var tables = declarations.Where(static declaration => declaration.ImportKind is not null).ToImmutableArray();
        builder.AppendLine($"{indent}    public void EnsureTablesCreated() {{");
        foreach(var table in tables) {
            builder.AppendLine($"{indent}        _=this.{MemberAccess(table.Name)};");
        }
        builder.AppendLine($"{indent}    }}");

        builder.AppendLine($"{indent}    public void ImportTables(global::Seamless.Database.IDatabaseImportSource source) {{");
        builder.AppendLine($"{indent}        // [同期取込/互換性] 既存の同期writer内では従来の変更集合へ追加する。取引外のSharedV2だけが取込全体の取引を開始する。");
        builder.AppendLine($"{indent}        if(this.Options.GatewayProfile is null&&!this.IsLegacyWriteTransactionActive){{this.ImportTablesAsync(source).GetAwaiter().GetResult();return;}}");
        builder.AppendLine($"{indent}        using var relationBatch=this.BeginRelationImport();");
        foreach(var table in tables) {
            builder.AppendLine($"{indent}        foreach(var row in source.ReadTable<{table.RecordTypeName}>(new global::Seamless.Database.System.Keys.DatabaseObject({Literal(table.Name)}))) {{");
            if(IsRelation(table)){
                builder.AppendLine($"{indent}            ImportRelationRow(this.{MemberAccess(table.Name)},row);");
            }else{
                builder.AppendLine($"{indent}            ImportTableRow(this.{MemberAccess(table.Name)},row);");
            }
            builder.AppendLine($"{indent}        }}");
        }
        builder.AppendLine($"{indent}        relationBatch?.Commit();");
        builder.AppendLine($"{indent}    }}");
        builder.AppendLine($"{indent}    // [取込/原子性] 全表を同じ取引へ追加。入力を逐次読み、例外/取消時は全体を取消す。");
        builder.AppendLine($"{indent}    public async global::System.Threading.Tasks.Task ImportTablesAsync(global::Seamless.Database.IDatabaseImportSource source,global::System.Threading.CancellationToken cancellationToken=default){{");
        builder.AppendLine($"{indent}        global::System.ArgumentNullException.ThrowIfNull(source);cancellationToken.ThrowIfCancellationRequested();");
        builder.AppendLine($"{indent}        // [寿命/同期] DB入口は独立root。既存取引へ合成するときはTypedTransaction.ImportTablesAsyncを使う。");
        builder.AppendLine($"{indent}        await using var scope=await this.BeginTransactionScopeAsync(cancellationToken);");
        builder.AppendLine($"{indent}        this.__ImportTablesInTransaction(scope,source,cancellationToken);");
        builder.AppendLine($"{indent}        await scope.CommitAsync(global::System.ReadOnlyMemory<byte>.Empty,cancellationToken);");
        builder.AppendLine($"{indent}    }}");
        builder.AppendLine($"{indent}    private void __ImportTablesInTransaction(global::Seamless.Transactions.TransactionScope scope,global::Seamless.Database.IDatabaseImportSource source,global::System.Threading.CancellationToken cancellationToken){{");
        for(var index=0;index<tables.Length;index++){
            var table=tables[index];
            builder.AppendLine($"{indent}        var import{index}=this.GetTransactionCollection(scope,this.{MemberAccess(table.Name)});");
            builder.AppendLine($"{indent}        // [資源] 入力を全件保持せず、私有変更の予算/退避を共通runtimeへ委譲。既存キーはAddと同じ扱い。");
            var insert=IsRelation(table)?$"import{index}.Insert(row)":$"ImportTableRow(import{index},row)";
            builder.AppendLine($"{indent}        foreach(var row in source.ReadTable<{table.RecordTypeName}>(new global::Seamless.Database.System.Keys.DatabaseObject({Literal(table.Name)}))){{cancellationToken.ThrowIfCancellationRequested();{insert};}}");
        }
        builder.AppendLine($"{indent}    }}");
        var readerItems=declarations.Where(static item=>item.ImportKind=="Table").Concat(schemaMarkers).ToArray();
        var readerNamespace=namespaceReader&&namespaceName.Length>0?"global::"+namespaceName+".":null;
        AppendTransactions(builder,indent,className,declarations,readerItems,readerNamespace,containerType);
        AppendReferentialActions(builder,indent,declarations);
        if(constraints.Length>0){
            builder.AppendLine($"{indent}    protected override global::System.Action<global::Seamless.Transactions.TransactionScope?> DatabaseConstraintValidator=>this.__ValidateDatabaseConstraints;");
            builder.AppendLine($"{indent}    private void __ValidateDatabaseConstraints(global::Seamless.Transactions.TransactionScope? scope){{");
            builder.AppendLine($"{indent}        IReader rows=new __ProcedureScope(this,()=>scope,static (_,write)=>{{if(write)throw new global::System.InvalidOperationException(\"A database constraint cannot write to the database.\");}},table=>this.DatabaseConstraintReadScope(scope,table));");
            foreach(var constraint in constraints){
                builder.AppendLine($"{indent}        if(!((global::System.Func<IReader,bool>){Identifier(constraint.Name)})(rows))throw new global::Seamless.Database.DatabaseConstraintViolationException({Literal(constraint.Name)});");
            }
            builder.AppendLine($"{indent}    }}");
        }
        builder.AppendLine($"{indent}}}");

        if(readerNamespace is not null){
            var access=symbol.DeclaredAccessibility==Accessibility.Public?"public":"internal";
            var scopedTypes=new HashSet<string>(schemaTypes.Where(pair=>pair.Value.Symbol is not null&&pair.Value.Namespace==namespaceName&&
                pair.Key==pair.Value.Name+".").Select(pair=>pair.Key),StringComparer.Ordinal);
            AppendReaderInterfaces(builder,indent,readerItems,"",readerNamespace+className+".",namespaceInterface:true,access:access,scopedTypes:scopedTypes);
        }
        AppendForeignKeyExtensions(builder,indent,symbol,declarations);

        if(namespaceName.Length>0) {
            builder.AppendLine("}");
        }
        if(generatedSchemas.Length>0){
            builder.AppendLine($"namespace {schemaNamespace}{{");
            builder.Append(generatedSchemas);
            builder.AppendLine("}");
        }
        foreach(var group in declaredObjects.Where(static item=>item.Name.Contains('.')).GroupBy(static item=>item.Name.Split('.')[0],StringComparer.Ordinal)){
            var schema=symbol.GetMembers(group.Key).OfType<IPropertySymbol>().SingleOrDefault()?.Type as INamedTypeSymbol
                ??autoSchemas.FirstOrDefault(candidate=>candidate.Name==group.Key);
            if(schema is null||!IsSchema(schema)){continue;}
            var ownerNamespace=NamespaceName(schema.ContainingNamespace);
            if(ownerNamespace.Length>0){builder.AppendLine($"namespace {ownerNamespace}{{");}
            builder.AppendLine($"partial class {Identifier(schema.Name)}{{");
            foreach(var item in group){
                var propertyName=Identifier(item.Name.Substring(group.Key.Length+1));
                builder.AppendLine(DeclaredTableProperty(item,propertyName));
            }
            builder.AppendLine("}");
            if(ownerNamespace.Length>0){builder.AppendLine("}");}
        }
        AppendPartialTableImplementations(builder,declarations);
        return builder.ToString();
    }

    private static void AppendReferentialActions(StringBuilder builder,string indent,ImmutableArray<ObjectDeclaration> objects){
        var tables=objects.Where(table=>table.ImportKind=="Table"&&table.RowSymbol is not null).ToArray();
        var rules=tables.SelectMany(child=>DatabaseSqlNames.ForeignKeys((INamedTypeSymbol)child.RowSymbol!).Keys
            .Where(key=>key.OnDelete!=0||key.OnUpdate!=0)
            .Select(key=>(Child:child,Key:key,Parent:tables.Single(item=>SymbolEqualityComparer.Default.Equals(item.RowSymbol,key.Referenced))))).ToArray();
        foreach(var operation in new[]{"Delete","Update"}){
            var update=operation=="Update";
            var selected=rules.Where(rule=>(update?rule.Key.OnUpdate:rule.Key.OnDelete)!=0).ToArray();
            if(selected.Length==0){continue;}
            void Line(string text)=>builder.AppendLine(indent+"    "+text);
            Line($"protected override global::System.Action<global::Seamless.Database.RowChanges<TRow>>? GetTableAfter{operation}<TRow>(string tableName){{");
            Line($"    var next=base.GetTableAfter{operation}<TRow>(tableName);");
            foreach(var (child,key,parent) in selected){
                var action=update?key.OnUpdate:key.OnDelete;
                var childRow=(INamedTypeSymbol)child.RowSymbol!;
                var childKeys=DatabaseSqlNames.KeyColumns(childRow);
                var others=childRow.GetMembers().OfType<IPropertySymbol>().Where(column=>column.IsPartialDefinition&&!column.IsStatic&&!column.IsIndexer&&!childKeys.Contains(column,SymbolEqualityComparer.Default)).ToArray();
                string Value(IPropertySymbol column){
                    var index=Array.FindIndex(key.Columns.ToArray(),item=>SymbolEqualityComparer.Default.Equals(item,column));
                    if(index<0){return "row."+Identifier(column.Name);}
                    return action==2?"null":"mapped."+Identifier(key.ReferencedColumns[index].Name);
                }
                var newKey="new "+child.KeyTypeName+"("+string.Join(",",childKeys.Select(Value))+")";
                var arguments=string.Join(",",new[]{newKey}.Concat(others.Select(Value)));
                var nullable=key.Columns.Where(column=>column.Type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T||column.NullableAnnotation==NullableAnnotation.Annotated);
                var missing=string.Join("||",nullable.Select(column=>"row."+Identifier(column.Name)+" is null"));
                var lookup=string.Join(",",key.Columns.Select(column=>"row."+Identifier(column.Name)+(column.Type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T?".Value":"")));
                Line($"    if(tableName=={Literal(parent.Name)}&&typeof(TRow)==typeof({parent.RecordTypeName})){{");
                Line($"        global::System.Action<global::Seamless.Database.RowChanges<{parent.RecordTypeName}>> apply=changes=>{{");
                Line($"            var parent=this.{MemberAccess(parent.Name)};");
                Line($"            var changed=new global::System.Collections.Generic.Dictionary<{parent.KeyTypeName},{parent.RecordTypeName}>();");
                Line("            for(var i=0;i<changes.Deleted.Count;i++){");
                Line("                var key=parent.GetKey(changes.Deleted[i]);");
                if(update){Line("                if(changed.Comparer.Equals(key,parent.GetKey(changes.Inserted[i])))continue;");}
                Line("                changed.Add(key,"+(update?"changes.Inserted[i]":"changes.Deleted[i]")+");");
                Line("            }");
                Line("            if(changed.Count==0)return;");
                Line($"            var child=this.{MemberAccess(child.Name)};");
                Line($"            var targets=new global::System.Collections.Generic.Dictionary<{child.KeyTypeName},{parent.RecordTypeName}>();");
                Line("            foreach(var row in child){");
                if(missing.Length>0){Line($"                if({missing})continue;");}
                Line($"                if(changed.TryGetValue(new {parent.KeyTypeName}({lookup}),out var match))targets.Add(child.GetKey(row),match);");
                Line("            }");
                Line("            if(targets.Count==0)return;");
                if(!update&&action==1){Line("            child.DeleteRange(targets.Keys);");}
                else{
                    Line("            child.UpdateRange(targets.Keys,row=>{");
                    if(action==1){Line("                var mapped=targets[child.GetKey(row)];");}
                    Line($"                return new {child.RecordTypeName}({arguments});");
                    Line("            });");
                }
                Line("        };");
                Line("        next=(global::System.Action<global::Seamless.Database.RowChanges<TRow>>)(object)apply+next;");
                Line("    }");
            }
            Line("    return next;");
            Line("}");
        }
    }
    private static void AppendForeignKeyExtensions(StringBuilder builder,string indent,INamedTypeSymbol database,ImmutableArray<ObjectDeclaration> objects){
        var tables=objects.Where(table=>table.ImportKind=="Table").ToDictionary(table=>table.Name,StringComparer.Ordinal);
        var methods=new StringBuilder();
        var used=new HashSet<(string Name,string Receiver)>();
        var navigation=new HashSet<(string Name,string Receiver)>();
        var extensionClass="Extensions";
        while(database.ContainingNamespace.GetTypeMembers(extensionClass).Length>0||
            database.ContainingNamespace.GetNamespaceMembers().Any(item=>item.Name==extensionClass)){extensionClass+="_";}
        foreach(var child in tables.Values.OrderBy(table=>table.Name,StringComparer.Ordinal)){
            if(child.RowSymbol is not INamedTypeSymbol childRow){continue;}
            // [外部キー/宣言] 行型の列に付けた [ForeignKey<参照先>] から読む。列は参照先のキーの順に並ぶ(束ねられない宣言は SDB015)。
            foreach(var key in DatabaseSqlNames.ForeignKeys(childRow).Keys){
                var parent=tables.Values.FirstOrDefault(table=>SymbolEqualityComparer.Default.Equals(table.RowSymbol,key.Referenced));
                if(parent?.RowSymbol is null){continue;}
                var name=key.Name??DatabaseSqlNames.ForeignKeyName(DatabaseSqlNames.Of(childRow),DatabaseSqlNames.Of(key.Referenced),key.Columns.Select(DatabaseSqlNames.Of));
                var columns=key.Columns.Zip(key.ReferencedColumns,static (left,right)=>(Child:(IPropertySymbol?)left,Parent:(IPropertySymbol?)right)).ToArray();
                var baseName=SyntaxFacts.IsValidIdentifier(name)||SyntaxFacts.GetKeywordKind(name)!=SyntaxKind.None
                    ?name:"FK_"+string.Concat(Encoding.UTF8.GetBytes(name).Select(value=>value.ToString("X2",global::System.Globalization.CultureInfo.InvariantCulture)));
                var same=parent.RecordTypeName==child.RecordTypeName;
                var childrenName=Unique(same?baseName+"_Children":baseName,parent.RecordTypeName);
                var parentName=Unique(same?baseName+"_Parent":baseName,child.RecordTypeName);
                var reader=database.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)+".IReader";
                var childValues=columns.Select((column,index)=>$"var key{index}=row.{Identifier(column.Child!.Name)};");
                var parentValues=columns.Select((column,index)=>$"var key{index}=row.{Identifier(column.Parent!.Name)};");
                var nullChecks=columns.Select((column,index)=>(Column:column.Child!,Index:index))
                    .Where(item=>item.Column.Type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T||item.Column.NullableAnnotation==NullableAnnotation.Annotated)
                    .Select(item=>$"key{item.Index} is null").ToArray();
                string Match(IPropertySymbol field,string left,string right)=>$"global::System.Collections.Generic.EqualityComparer<{field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>.Default.Equals({left},{right})";
                var childrenMatch=string.Join(" && ",columns.Select((column,index)=>Match(column.Child!,$"item.{Identifier(column.Child!.Name)}",$"key{index}")));
                var parentMatch=string.Join(" && ",columns.Select((column,index)=>Match(column.Child!,$"key{index}",$"item.{Identifier(column.Parent!.Name)}")));
                var parentType=parent.RecordTypeName+(nullChecks.Length>0?"?":"");
                var parentProperty=key.Parent??(key.Name is null?key.Referenced.Name:baseName);
                var childrenProperty=key.Children??(key.Name is null?childRow.Name:baseName);
                if(!same||key.Parent is not null&&key.Children is not null){
                    AddNavigation(child.RecordTypeName,parentProperty,parentType,parentName);
                    AddNavigation(parent.RecordTypeName,childrenProperty,$"global::Seamless.Collections.ISet<{child.RecordTypeName}>",childrenName);
                }
                methods.AppendLine($"{indent}    public static global::Seamless.Collections.ISet<{child.RecordTypeName}> {Identifier(childrenName)}(this in {parent.RecordTypeName} row,{reader} q){{");
                foreach(var assignment in parentValues){methods.AppendLine($"{indent}        {assignment}");}
                methods.AppendLine($"{indent}        return global::Seamless.Linq.Set.Where(q.{MemberAccess(child.Name)},item=>{childrenMatch});");
                methods.AppendLine($"{indent}    }}");
                var missing=$"throw new global::System.Collections.Generic.KeyNotFoundException({Literal("Referenced row is unavailable: "+name)});";
                methods.AppendLine($"{indent}    public static {parentType} {Identifier(parentName)}(this in {child.RecordTypeName} row,{reader} q){{");
                foreach(var assignment in childValues){methods.AppendLine($"{indent}        {assignment}");}
                if(nullChecks.Length>0){methods.AppendLine($"{indent}        if({string.Join(" || ",nullChecks)}){{return null;}}");}
                methods.AppendLine($"{indent}        var parents=q.{MemberAccess(parent.Name)};");
                // 列は参照先のキー([Key] を書いた順。生成するキーの型の引数の順)に並んでいる。
                if(parent.KeyTypeName is{} keyType){
                    var keyValues=Enumerable.Range(0,columns.Length).Select(index=>"key"+index+(columns[index].Child!.Type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T?".Value":""));
                    methods.AppendLine($"{indent}        if(parents is global::Seamless.Transactions.Collections.ReadOnlyTransactionCollection<{keyType},{parent.RecordTypeName}> keyed){{");
                    methods.AppendLine($"{indent}            if(keyed.TryGetValue(new {keyType}({string.Join(",",keyValues)}),out var found)){{return found;}}");
                    methods.AppendLine($"{indent}            {missing}");
                    methods.AppendLine($"{indent}        }}");
                }
                methods.AppendLine($"{indent}        foreach(var item in parents){{if({parentMatch}){{return item;}}}}");
                methods.AppendLine($"{indent}        {missing}");
                methods.AppendLine($"{indent}    }}");
            }
        }
        if(methods.Length==0){return;}
        builder.AppendLine($"{indent}public static partial class {extensionClass}{{");
        builder.Append(methods);
        builder.AppendLine($"{indent}}}");

        void AddNavigation(string receiver,string property,string type,string helper){
            if(!navigation.Add((property,receiver))){return;}
            methods.AppendLine($"{indent}    extension({receiver} row){{");
            methods.AppendLine($"{indent}        [global::System.CodeDom.Compiler.GeneratedCode(\"Seamless.ForeignKey\",{Literal(helper)})]public {type} {Identifier(property)}{{get{{throw new global::System.InvalidOperationException(\"Foreign key access requires an intercepted view or function.\");}}}}");
            methods.AppendLine($"{indent}    }}");
        }
        string Unique(string name,string receiver){
            var candidate=name;
            for(var number=2;!used.Add((candidate,receiver));number++){candidate=name+"_"+number.ToString(global::System.Globalization.CultureInfo.InvariantCulture);}
            return candidate;
        }
    }

    // [宣言/partial の表] 利用者が宣言だけを書いた partial の表のプロパティ(属性を付けるときなど)に、get と関係代入の set を作る。
    // 2026-11-17 利用者決定(Document/refactoring-designs/20261117-関係代入.md の決定14)。
    private static void AppendPartialTableImplementations(StringBuilder builder,ImmutableArray<ObjectDeclaration> declarations){
        foreach(var group in declarations.Where(static item=>item.PartialProperty is not null).GroupBy(static item=>item.PartialProperty!.ContainingType,SymbolEqualityComparer.Default)){
            var owner=(INamedTypeSymbol)group.Key!;
            var chain=new List<INamedTypeSymbol>();
            for(var current=owner;current is not null;current=current.ContainingType){chain.Insert(0,current);}
            var ownerNamespace=NamespaceName(owner.ContainingNamespace);
            if(ownerNamespace.Length>0){builder.AppendLine($"namespace {ownerNamespace}{{");}
            foreach(var type in chain){
                var keyword=type.TypeKind==TypeKind.Struct?"struct":"class";
                if(type.IsRecord){keyword="record "+keyword;}
                builder.AppendLine($"partial {keyword} {Identifier(type.Name)}{{");
            }
            foreach(var item in group){
                var property=item.PartialProperty!;
                var name=Identifier(property.Name);
                var type=item.KeyTypeName is null?property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat):TypedTableType(item);
                if(IsRelation(item)){
                    var relation=item.KeyTypeName is null?$"this.Relation<{item.RecordTypeName}>()":$"this.Relation<{item.KeyTypeName},{item.RecordTypeName}>(static row=>row.Key)";
                    builder.AppendLine($"{AccessibilityText(property.DeclaredAccessibility)} partial {type} {name}{{get=>{relation};set=>AssignRelation(this.{name},value);}}");
                    continue;
                }
                var open=$"this.Table<{item.KeyTypeName},{item.RecordTypeName}>(static row=>row.Key)";
                if(item.KeyTypeName is null){open=$"this.Table<{item.RecordTypeName}>()";}
                builder.AppendLine($"{AccessibilityText(property.DeclaredAccessibility)} partial {type} {name}{{get=>{open};}}");
            }
            foreach(var _ in chain){builder.AppendLine("}");}
            if(ownerNamespace.Length>0){builder.AppendLine("}");}
        }
    }

    private static bool IsRelation(ObjectDeclaration table)=>table.DeclaredRelation||table.SourceProperty?.Type is INamedTypeSymbol named
        &&named.OriginalDefinition.Name=="Relation"&&named.OriginalDefinition.ContainingNamespace.ToDisplayString()==DatabaseNamespace;

    // 自動で宣言する表・Relation のプロパティ。Relation は関係代入を受けるので set も作る。
    private static string DeclaredTableProperty(ObjectDeclaration item,string name){
        if(IsRelation(item)){
            return $"{item.PropertyAttributes}public global::Seamless.Database.Relation<{item.KeyTypeName},{item.RecordTypeName}> {name}{{get=>this.Relation<{item.KeyTypeName},{item.RecordTypeName}>(static row=>row.Key);set=>AssignRelation(this.{name},value);}}";
        }
        return $"{item.PropertyAttributes}public global::Seamless.Database.Table<{item.KeyTypeName},{item.RecordTypeName}> {name}=>this.Table<{item.KeyTypeName},{item.RecordTypeName}>(static row=>row.Key);";
    }

    private static string TypedTableType(ObjectDeclaration table){
        if(!IsRelation(table)){return $"global::Seamless.Database.Table<{table.KeyTypeName??table.RecordTypeName},{table.RecordTypeName}>";}
        return table.KeyTypeName is{} key
            ?$"global::Seamless.Database.Relation<{key},{table.RecordTypeName}>"
            :$"global::Seamless.Database.Relation<{table.RecordTypeName}>";
    }

    private static string AccessibilityText(Accessibility accessibility)=>accessibility switch{
        Accessibility.Public=>"public",
        Accessibility.Internal=>"internal",
        Accessibility.Protected=>"protected",
        Accessibility.ProtectedOrInternal=>"protected internal",
        Accessibility.ProtectedAndInternal=>"private protected",
        _=>"private",
    };

    private static string NamespaceName(INamespaceSymbol symbol)=>
        symbol.IsGlobalNamespace ? string.Empty : symbol.ToDisplayString();

    private static string Identifier(string name)=>
        SyntaxFacts.GetKeywordKind(name)==SyntaxKind.None ? name : $"@{name}";

    private static string MemberAccess(string path)=>
        string.Join(".",path.Split('.').Select(Identifier));

    private static string Literal(string value)=>
        Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,quote: true);

    private sealed class TypeTarget(INamedTypeSymbol symbol,bool isPartial) {
        public INamedTypeSymbol Symbol { get; }=symbol;
        public bool IsPartial { get; }=isPartial;
        public ImmutableArray<ExtensionReceiver> Extensions{get;init;}=[];
    }

    /// <summary>入口のインターフェース(受け手)への拡張ブロック1つ。</summary>
    private sealed record ExtensionReceiver(ISymbol? Owner,string InterfaceName,string? SchemaReader,INamedTypeSymbol Extension,string Namespace);

    /// <summary>ビュー・関数として呼ぶ拡張メンバー。</summary>
    private sealed record QueryMember(string Namespace,string Member,bool IsProperty,ImmutableArray<(string Name,string RuntimeType,string CastType,ITypeSymbol? Symbol)> Parameters,string SchemaPrefix,string? OriginalCSharp,string CSharpReturnType){
        /// <summary>重なる行をそのまま返すビュー・テーブル関数(戻り値が IEnumerable&lt;行&gt;)。</summary>
        public bool AllowsDuplicates{get;init;}
        /// <summary>行か戻り値の型。関係言語から訳した問い合わせは、型の名前だけが分かるので null。</summary>
        public ITypeSymbol? ResultSymbol{get;init;}
    }

    private sealed class ObjectDeclaration(
        string kind,string name,string recordTypeName,string? importKind,Location location,string? keyTypeName) {
        public string Kind { get; }=kind;
        public string Name { get; }=name;
        public string RecordTypeName { get; }=recordTypeName;
        public string? ImportKind { get; }=importKind;
        public Location Location { get; }=location;
        public string? KeyTypeName{get;}=keyTypeName;
        /// <summary>生成する表のプロパティへ写す属性(C# の属性の構文)。</summary>
        public string PropertyAttributes{get;init;}=string.Empty;
        public QueryMember? Query{get;private init;}
        public IPropertySymbol? PartialProperty{get;init;}
        public IPropertySymbol? SourceProperty{get;init;}
        /// <summary>&lt;root&gt;.Relations に宣言した行型から自動で宣言する Relation。</summary>
        public bool DeclaredRelation{get;init;}
        public ITypeSymbol? RowSymbol{get;init;}
        public ObjectDeclaration WithQuery(QueryMember query)=>new(this.Kind,this.Name,this.RecordTypeName,this.ImportKind,this.Location,this.KeyTypeName){Query=query,PropertyAttributes=this.PropertyAttributes,PartialProperty=this.PartialProperty};
    }
    private static void AppendTransactions(StringBuilder builder,string indent,string className,ImmutableArray<ObjectDeclaration> declarations,ObjectDeclaration[] readerItems,string? readerNamespace,string containerType){
        var tables=declarations.Where(static d=>d.ImportKind=="Table").ToArray();
        builder.AppendLine($"{indent}    protected override void EnsureTransactionSchema()=>this.EnsureTablesCreated();");
        builder.Append($"{indent}    protected override string TransactionCatalogIdentity=>{Literal(className+"|typed-v2")}");
        foreach(var table in tables){builder.Append($"+\"|\"+this.TransactionCodecIdentity<{table.KeyTypeName??table.RecordTypeName},{table.RecordTypeName}>({Literal(table.Name)})");}
        builder.AppendLine(";");
        AppendTransactionEntry(builder,indent,"BeginTransactionAsync","BeginTransactionScopeAsync");
        AppendTransactionEntry(builder,indent,"BeginReadOnlyTransactionAsync","BeginReadOnlyTransactionScopeAsync");
        AppendTransactionEntry(builder,indent,"BeginTransactionAsync","BeginPlannedTransactionScopeAsync",planned:true);
        builder.AppendLine($"{indent}    // [入口] 読み書きの取引(同期)。usingで囲み、Commitを呼ばずに抜けると取り消す。基底の暗黙の取引(DatabaseTransaction)を隠す。");
        builder.AppendLine($"{indent}    public new TypedTransaction BeginTransaction(global::System.Threading.CancellationToken cancellationToken=default)=>new(this,this.BeginTransactionScopeAsync(cancellationToken).AsTask().GetAwaiter().GetResult());");
        // 入口の形(IReader・Reader・TypedTransaction)には、表の無いスキーマも入れる(ビュー・関数の受け手になるため)。
        AppendReaders(builder,indent,className,readerItems,readerNamespace,containerType);
        var hasRelations=tables.Any(IsRootRelation);
        if(hasRelations){
            builder.AppendLine($"{indent}    public void AssignRelations<TSelection>(global::System.Func<IReader,TSelection> selector)=>throw new global::System.InvalidOperationException(\"AssignRelations requires FLinq expansion.\");");
            builder.AppendLine($"{indent}    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            builder.AppendLine($"{indent}    public void __ApplyPreparedRelations({RelationPreparationCallback} prepare)=>this.ApplyGeneratedRelationAssignments(null,(scope,batch)=>prepare(new Reader(this,scope),new __RelationAssignmentPlan(this,batch,null)));");
        }
        AppendRelationPlans(builder,indent,className,tables,"");
        AppendTransactionInterfaces(builder,indent,readerItems,"");
        AppendProcedureReceiver(builder,indent,className,readerItems,readerNamespace);
        builder.AppendLine("#if DEBUG");
        builder.AppendLine($"{indent}    [global::System.Diagnostics.DebuggerDisplayAttribute(\"Id={{Id}}\")]");
        builder.AppendLine("#endif");
        builder.AppendLine($"{indent}    public sealed class TypedTransaction:ITransaction,__IQueryScopeSource,global::System.IAsyncDisposable,global::System.IDisposable{{");
        builder.AppendLine($"{indent}        // [所有権] owner/scopeを同じ取引の全表ビューで共有。表ごとに独立COMMITや別snapshotを作らない。");
        builder.AppendLine($"{indent}        private readonly {className} owner;");
        builder.AppendLine($"{indent}        private readonly global::Seamless.Transactions.TransactionScope scope;");
        builder.AppendLine($"{indent}        internal TypedTransaction({className} owner,global::Seamless.Transactions.TransactionScope scope){{this.owner=owner;this.scope=scope;}}");
        builder.AppendLine($"{indent}        global::Seamless.Execution.ExecutionScope __IQueryScopeSource.CreateQueryScope()=>this.owner.CreateGeneratedQueryScope(this.scope);");
        if(hasRelations){
            builder.AppendLine($"{indent}        public void AssignRelations<TSelection>(global::System.Func<IReader,TSelection> selector)=>throw new global::System.InvalidOperationException(\"AssignRelations requires FLinq expansion.\");");
            builder.AppendLine($"{indent}        [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            builder.AppendLine($"{indent}        public void __ApplyPreparedRelations({RelationPreparationCallback} prepare)=>this.owner.ApplyGeneratedRelationAssignments(this.scope,(scope,batch)=>prepare(this,new __RelationAssignmentPlan(this.owner,batch,null)));");
        }
        builder.AppendLine($"{indent}        // [入口/ルート] スキーマの中からもこの取引そのものへ戻る。具体的な型で返し、書ける表と FLinq の取引用の経路を保つ。");
        builder.AppendLine($"{indent}        public TypedTransaction {RootAccessName}=>this;");
        builder.AppendLine($"{indent}        IReader IReader.{RootAccessName}=>this;");
        builder.AppendLine($"{indent}        ITransaction ITransaction.{RootAccessName}=>this;");
        builder.AppendLine($"{indent}        // [区分] 開始時に確定したreadonly区分。読取操作だけを行った通常取引をreadonlyへ昇格/変更しない。");
        builder.AppendLine($"{indent}        public bool IsReadOnly=>this.scope.IsReadOnly;");
        builder.AppendLine($"{indent}        public global::System.Guid Id=>this.scope.Id;");
        builder.AppendLine($"{indent}        // [ネスト] 同じID/読取区分/snapshotへ合流。子のCommitは投票であり、WAL投入・設置・公開を行わない。");
        builder.AppendLine($"{indent}        public global::System.Threading.Tasks.ValueTask<TypedTransaction> BeginTransactionAsync()=>global::System.Threading.Tasks.ValueTask.FromResult(new TypedTransaction(this.owner,this.scope.BeginNested()));");
        builder.AppendLine($"{indent}        public TypedTransaction BeginTransaction()=>new(this.owner,this.scope.BeginNested());");
        builder.AppendLine($"{indent}        // [取込/合流] 呼出し元の明示取引へ子として合流。入力失敗/取消は全体を取消し、ここでは公開しない。");
        builder.AppendLine($"{indent}        public async global::System.Threading.Tasks.Task ImportTablesAsync(global::Seamless.Database.IDatabaseImportSource source,global::System.Threading.CancellationToken cancellationToken=default){{");
        builder.AppendLine($"{indent}            global::System.ArgumentNullException.ThrowIfNull(source);cancellationToken.ThrowIfCancellationRequested();await using var child=await this.BeginTransactionAsync();");
        builder.AppendLine($"{indent}            this.owner.__ImportTablesInTransaction(child.scope,source,cancellationToken);await child.CommitAsync(cancellationToken);");
        builder.AppendLine($"{indent}        }}");
        builder.AppendLine($"{indent}        // [確定キュー/同期] 共通coordinatorへ委譲。版付きrootは依存検証・予約・順序受付・全参加先設置・prefix公開を行い、永続構成だけWAL耐久化を待つ。");
        builder.AppendLine($"{indent}        public global::System.Threading.Tasks.ValueTask<global::Seamless.Transactions.TransactionCommitResult> CommitAsync()=>this.scope.CommitAsync();");
        builder.AppendLine($"{indent}        // [取消境界] 受付前の取消は中止。版付き取引ではWAL受付後に取消されても確定結果を撤回せず、業務処理を自動再実行しない。");
        builder.AppendLine($"{indent}        public global::System.Threading.Tasks.ValueTask<global::Seamless.Transactions.TransactionCommitResult> CommitAsync(global::System.Threading.CancellationToken cancellationToken)=>this.scope.CommitAsync(global::System.ReadOnlyMemory<byte>.Empty,cancellationToken);");
        builder.AppendLine($"{indent}        // [取消/所有権] 私有変更を破棄。子の取消はroot全体をrollback-onlyにする。");
        builder.AppendLine($"{indent}        public global::System.Threading.Tasks.ValueTask RollbackAsync()=>this.scope.RollbackAsync();");
        builder.AppendLine($"{indent}        // [解放] 未確定なら取消し、scopeが走査保護・バッファ・私有変更を一度だけ解放する。確定済みデータは取り消さない。");
        builder.AppendLine($"{indent}        public global::System.Threading.Tasks.ValueTask DisposeAsync()=>this.scope.DisposeAsync();");
        builder.AppendLine($"{indent}        // [同期入口] using/Commitを同期で書くための形。確定・解放の処理は非同期版と同じscopeへ委譲する。");
        builder.AppendLine($"{indent}        public global::Seamless.Transactions.TransactionCommitResult Commit()=>this.scope.CommitAsync().AsTask().GetAwaiter().GetResult();");
        builder.AppendLine($"{indent}        // [確定の付随情報] TransactionMetadataConsumerを設定したDBで、確定と同じWALの記録へ付随情報を残す。外側の取引だけが指定できる。");
        builder.AppendLine($"{indent}        public global::Seamless.Transactions.TransactionCommitResult Commit(global::System.ReadOnlyMemory<byte> metadata)=>this.scope.CommitAsync(metadata).AsTask().GetAwaiter().GetResult();");
        builder.AppendLine($"{indent}        public void Rollback()=>this.scope.RollbackAsync().AsTask().GetAwaiter().GetResult();");
        builder.AppendLine($"{indent}        public void Dispose()=>this.scope.DisposeAsync().AsTask().GetAwaiter().GetResult();");
        var number=0;
        AppendTransactionProperties(builder,indent+"        ",className,readerItems,"",ref number,"this");
        builder.AppendLine($"{indent}    }}");
    }
    private static void AppendTransactionEntry(StringBuilder builder,string indent,string method,string begin,bool planned=false){
        var access="更新可能。静的解析で不明な呼出しが残る場合も、この契約を保持";
        if(method=="BeginReadOnlyTransactionAsync"){access="読取専用。書込みを実行時にも拒否し、履歴予算圧迫時の中止候補になる";}
        builder.AppendLine($"{indent}    // [アクセス] {access}。生成された呼出し側のコメントに、取引範囲の解析結果を記録する。");
        builder.AppendLine($"{indent}    // [並行性] root同士はOptions.TransactionConcurrencyに従う。一つの取引への同時公開操作と、一query内部のworker分割は別の指定。");
        var parameters=planned?"string[] reads,string[] writes,":"";
        var arguments=planned?"reads,writes,":"";
        builder.AppendLine($"{indent}    public global::System.Threading.Tasks.ValueTask<TypedTransaction> {method}({parameters}global::System.Threading.CancellationToken cancellationToken=default){{");
        builder.AppendLine($"{indent}        // [同期/キュー] 非asyncの入口でAsyncLocal holderを設定。共通層が排他gateまたはsnapshot登録を行い、回収中は入場を待つ。");
        builder.AppendLine($"{indent}        var operation=this.{begin}({arguments}cancellationToken);");
        builder.AppendLine($"{indent}        // [寿命] 待機結果を型付きビューへ包む。表のhandleやnative epochをこの待機のために保持しない。");
        builder.AppendLine($"{indent}        return Wrap(operation);");
        builder.AppendLine($"{indent}        // [資源] scopeの所有権だけをTypedTransactionへ移す。Dispose/Commit/Rollbackは共通scopeの寿命管理へ戻す。");
        builder.AppendLine($"{indent}        async global::System.Threading.Tasks.ValueTask<TypedTransaction> Wrap(global::System.Threading.Tasks.ValueTask<global::Seamless.Transactions.TransactionScope> pending)=>new(this,await pending.ConfigureAwait(false));");
        builder.AppendLine($"{indent}    }}");
    }
    // 名前空間とコンテナ内の読取口は同じ表を公開し、既存のコンテナ内の入口からも名前空間の入口に変換できる。
    private static string ReaderInterface(string prefix)=>prefix.Length==0?"IReader":"Readers."+ScopedReaderInterface(prefix);
    private static string ScopedReaderInterface(string prefix)=>prefix.Length==0?"IReader":MemberAccess(prefix.TrimEnd('.'))+".IReader";
    private static void AppendReaderInterfaces(StringBuilder builder,string indent,ObjectDeclaration[] tables,string prefix,
        string? readerQualifier,bool namespaceInterface=false,string access="public",string? containerType=null,ISet<string>? scopedTypes=null){
        var scopedNamespace=namespaceInterface&&prefix.Length!=0;
        if(scopedNamespace){
            var declaration=scopedTypes?.Contains(prefix)==true?"partial class ":"namespace ";
            builder.AppendLine($"{indent}{declaration}{MemberAccess(prefix.TrimEnd('.'))}{{");
        }
        var scopedType=!namespaceInterface&&prefix.Length!=0;
        if(scopedType){builder.AppendLine($"{indent}public static partial class {Identifier(prefix.TrimEnd('.').Split('.').Last())}{{");}
        var parent=namespaceInterface||readerQualifier is null?null:readerQualifier+ScopedReaderInterface(prefix);
        var qualifier=namespaceInterface?readerQualifier:containerType+".";
        var interfaceIndent=namespaceInterface&&!scopedNamespace?indent:indent+"    ";
        builder.AppendLine($"{interfaceIndent}{access} interface IReader{(parent is null?"":":"+parent)}{{");
        builder.AppendLine($"{indent}        // [入口/ルート] ルートの入口。スキーマの入口は自分のスキーマの表しか持たないので、他のスキーマの表はここからたどる。");
        AppendMember(qualifier+ReaderInterface(""),RootAccessName);
        foreach(var table in tables.Where(t=>t.Kind!=SchemaMarkerKind&&!t.Name.Substring(prefix.Length).Contains('.'))){
            AppendMember($"global::Seamless.Collections.ISet<{table.RecordTypeName}>",Identifier(table.Name.Substring(prefix.Length)));
        }
        var groups=tables.Where(t=>t.Name.Substring(prefix.Length).Contains('.')).GroupBy(t=>t.Name.Substring(prefix.Length).Split('.')[0],StringComparer.Ordinal).ToArray();
        foreach(var group in groups){AppendMember(qualifier+ReaderInterface(prefix+group.Key+"."),Identifier(group.Key));}
        builder.AppendLine($"{interfaceIndent}}}");
        if(scopedNamespace){builder.AppendLine($"{indent}}}");}
        var readerGroup=!namespaceInterface&&prefix.Length==0&&groups.Length>0;
        if(readerGroup){builder.AppendLine($"{interfaceIndent}public static partial class Readers{{");}
        var childIndent=scopedType||readerGroup?interfaceIndent+(readerGroup?"    ":""):indent;
        foreach(var group in groups){AppendReaderInterfaces(builder,childIndent,group.ToArray(),prefix+group.Key+".",readerQualifier,namespaceInterface,access,containerType,scopedTypes);}
        if(readerGroup){builder.AppendLine($"{interfaceIndent}}}");}
        if(scopedType){builder.AppendLine($"{indent}}}");}

        void AppendMember(string type,string member){
            builder.AppendLine($"{interfaceIndent}    {(parent is null?"":"new ")}{type} {member}{{get;}}");
            if(parent is not null){builder.AppendLine($"{interfaceIndent}    {type} {parent}.{member}=>this.{member};");}
        }
    }
    private static void AppendReaders(StringBuilder builder,string indent,string className,ObjectDeclaration[] tables,string? readerNamespace,string containerType){
        AppendReaderInterfaces(builder,indent,tables,"",readerNamespace,containerType:containerType);
        builder.AppendLine($"{indent}    internal interface __IQueryScopeSource{{global::Seamless.Execution.ExecutionScope CreateQueryScope();}}");
        builder.AppendLine($"{indent}    internal interface __IExpandedPredicateReader{{bool ChooseExpandedPredicate(string 演算箇所);}}");
        builder.AppendLine($"{indent}    internal static bool __ChooseExpandedPredicate(object 読取元,string 演算箇所)=>読取元 is __IExpandedPredicateReader 述語の選択元&&述語の選択元.ChooseExpandedPredicate(演算箇所);");
        builder.AppendLine($"{indent}    internal interface __IReadOnlyQueryReader{{bool HasReadOnlySnapshot{{get;}}}}");
        builder.AppendLine($"{indent}    internal static global::Seamless.Execution.ExecutionScope __CreateQueryScope(IReader reader)=>((__IQueryScopeSource)reader).CreateQueryScope();");
        builder.AppendLine($"{indent}    // [入口] 読み込み専用。開始時点の確定済みの内容(スナップショット)に固定し、書き込みの入口を持たない。");
        builder.AppendLine($"{indent}    public Reader BeginRead(global::System.Threading.CancellationToken cancellationToken=default)=>new(this,this.BeginReadOnlyTransactionScopeAsync(cancellationToken).AsTask().GetAwaiter().GetResult());");
        builder.AppendLine($"{indent}    public async global::System.Threading.Tasks.ValueTask<Reader> BeginReadAsync(global::System.Threading.CancellationToken cancellationToken=default)=>new(this,await this.BeginReadOnlyTransactionScopeAsync(cancellationToken).ConfigureAwait(false));");
        builder.AppendLine($"{indent}    public sealed class Reader:IReader,__IQueryScopeSource,__IReadOnlyQueryReader,__IExpandedPredicateReader,global::System.IAsyncDisposable,global::System.IDisposable{{");
        builder.AppendLine($"{indent}        private readonly {className} owner;");
        builder.AppendLine($"{indent}        private readonly global::Seamless.Transactions.TransactionScope scope;");
        builder.AppendLine($"{indent}        internal Reader({className} owner,global::Seamless.Transactions.TransactionScope scope){{this.owner=owner;this.scope=scope;}}");
        builder.AppendLine($"{indent}        bool __IReadOnlyQueryReader.HasReadOnlySnapshot=>this.scope.IsReadOnly;");
        builder.AppendLine($"{indent}        bool __IExpandedPredicateReader.ChooseExpandedPredicate(string 演算箇所)=>global::Seamless.Database.ExpandedViewPredicateCalibration.Choose(this.owner,this.scope,演算箇所);");
        builder.AppendLine($"{indent}        global::Seamless.Execution.ExecutionScope __IQueryScopeSource.CreateQueryScope()=>this.owner.CreateGeneratedQueryScope(this.scope);");
        builder.AppendLine($"{indent}        public global::System.Threading.Tasks.ValueTask DisposeAsync()=>this.scope.DisposeAsync();");
        builder.AppendLine($"{indent}        public void Dispose()=>this.scope.DisposeAsync().AsTask().GetAwaiter().GetResult();");
        builder.AppendLine($"{indent}        // [入口/ルート] スキーマの中からもこの入口そのものへ戻る。具体的な型で返し、FLinq が表の具体的な型を認識できるようにする。");
        builder.AppendLine($"{indent}        public Reader {RootAccessName}=>this;");
        builder.AppendLine($"{indent}        IReader IReader.{RootAccessName}=>this;");
        var number=0;
        AppendReaderProperties(builder,indent+"        ",className,tables,"",ref number,"this");
        builder.AppendLine($"{indent}    }}");
    }
    // root: 入れ子のスキーマの入口へ渡す、ルートの入口(Reader・TypedTransaction)を指す式。ルートでは this、スキーマの中では this.root。
    private static void AppendReaderProperties(StringBuilder builder,string indent,string className,ObjectDeclaration[] tables,string prefix,ref int number,string root){
        foreach(var table in tables.Where(t=>t.Kind!=SchemaMarkerKind&&!t.Name.Substring(prefix.Length).Contains('.'))){
            var name=Identifier(table.Name.Substring(prefix.Length));
            var key=table.KeyTypeName??table.RecordTypeName;
            var collection=$"this.owner.GetTransactionCollection(this.scope,this.owner.{MemberAccess(table.Name)})";
            if(table.ImportKind=="Table"){collection=$"new global::Seamless.Transactions.Collections.ReadOnlyTransactionCollection<{key},{table.RecordTypeName}>({collection})";}
            builder.AppendLine($"{indent}public global::Seamless.Transactions.Collections.ReadOnlyTransactionCollection<{key},{table.RecordTypeName}> {name}=>{collection};");
            builder.AppendLine($"{indent}global::Seamless.Collections.ISet<{table.RecordTypeName}> {ReaderInterface(prefix)}.{name}=>this.{name};");
        }
        foreach(var group in tables.Where(t=>t.Name.Substring(prefix.Length).Contains('.')).GroupBy(t=>t.Name.Substring(prefix.Length).Split('.')[0],StringComparer.Ordinal)){
            var type="SchemaReader"+(number++).ToString(global::System.Globalization.CultureInfo.InvariantCulture);
            var schemaPrefix=prefix+group.Key+".";
            builder.AppendLine($"{indent}public {type} {Identifier(group.Key)}=>new(this.owner,this.scope,{root});");
            builder.AppendLine($"{indent}{ReaderInterface(schemaPrefix)} {ReaderInterface(prefix)}.{Identifier(group.Key)}=>this.{Identifier(group.Key)};");
            builder.AppendLine($"{indent}public sealed class {type}:{ReaderInterface(schemaPrefix)},__IReadOnlyQueryReader{{");
            builder.AppendLine($"{indent}    private readonly {className} owner;");builder.AppendLine($"{indent}    private readonly global::Seamless.Transactions.TransactionScope scope;");
            builder.AppendLine($"{indent}    private readonly Reader root;");
            builder.AppendLine($"{indent}    internal {type}({className} owner,global::Seamless.Transactions.TransactionScope scope,Reader root){{this.owner=owner;this.scope=scope;this.root=root;}}");
            builder.AppendLine($"{indent}    bool __IReadOnlyQueryReader.HasReadOnlySnapshot=>this.scope.IsReadOnly;");
            builder.AppendLine($"{indent}    public Reader {RootAccessName}=>this.root;");
            builder.AppendLine($"{indent}    {ReaderInterface("")} {ReaderInterface(schemaPrefix)}.{RootAccessName}=>this.root;");
            AppendReaderProperties(builder,indent+"    ",className,group.ToArray(),schemaPrefix,ref number,"this.root");
            builder.AppendLine($"{indent}}}");
        }
    }
    private const string RelationPreparationCallback="global::System.Action<IReader,__RelationAssignmentPlan>";
    private static bool IsRootRelation(ObjectDeclaration table)=>!table.Name.Contains('.')&&IsRelation(table);
    private static bool IsLocalRelation(ObjectDeclaration table,string prefix)=>!table.Name.Substring(prefix.Length).Contains('.')&&IsRelation(table);
    private static string RelationPlanType(string prefix)=>prefix.Length==0?"__RelationAssignmentPlan":"__RelationAssignmentPlan_"+TransactionInterface(prefix);
    private static string RelationCallback(string prefix)=>$"global::System.Action<{ReaderInterface(prefix)},{RelationPlanType(prefix)}>";
    private static void AppendRelationPlans(StringBuilder builder,string indent,string className,ObjectDeclaration[] tables,string prefix){
        var local=tables.Where(table=>IsLocalRelation(table,prefix)).ToArray();
        if(local.Length!=0){
            var plan=RelationPlanType(prefix);
            builder.AppendLine($"{indent}    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            builder.AppendLine($"{indent}    public sealed class {plan}{{");
            builder.AppendLine($"{indent}        private readonly {className} owner;");
            builder.AppendLine($"{indent}        private readonly global::Seamless.Database.DatabaseContainer.PreparedRelationAssignments batch;");
            builder.AppendLine($"{indent}        private readonly global::System.Action<string,bool>? demand;");
            builder.AppendLine($"{indent}        internal {plan}({className} owner,global::Seamless.Database.DatabaseContainer.PreparedRelationAssignments batch,global::System.Action<string,bool>? demand){{this.owner=owner;this.batch=batch;this.demand=demand;}}");
            foreach(var relation in local){
                var name=relation.Name.Substring(prefix.Length);
                builder.AppendLine($"{indent}        public void Prepare_{name}(global::System.Collections.Generic.IEnumerable<{relation.RecordTypeName}> rows){{this.demand?.Invoke({Literal(relation.Name)},true);this.batch.Prepare(this.owner.{MemberAccess(relation.Name)},rows);}}");
            }
            builder.AppendLine($"{indent}    }}");
        }
        foreach(var group in tables.Where(table=>table.Name.Substring(prefix.Length).Contains('.')).GroupBy(table=>table.Name.Substring(prefix.Length).Split('.')[0],StringComparer.Ordinal)){
            AppendRelationPlans(builder,indent,className,group.ToArray(),prefix+group.Key+".");
        }
    }
    private static string TransactionInterface(string prefix)=>prefix.Length==0?"ITransaction":"I"+string.Concat(prefix.TrimEnd('.').Split('.'))+"Transaction";
    private static void AppendProcedureReceiver(StringBuilder builder,string indent,string className,ObjectDeclaration[] tables,string? readerNamespace){
        const string scope="global::Seamless.Transactions.TransactionScope?";
        const string demand="global::System.Action<string,bool>";
        builder.AppendLine($"{indent}    internal object __OpenViewReader(global::System.Type receiver,{scope} scope)=>this.__OpenProcedureReceiver(receiver,scope,static (_,write)=>{{if(write)throw new global::System.InvalidOperationException(\"A view cannot write to the database.\");}});");
        builder.AppendLine($"{indent}    private object __OpenProcedureReceiver(global::System.Type receiver,{scope} scope,{demand} demand)=>new __ProcedureScope(this,()=>scope,demand).Open(receiver);");
        // 文ごとに確定する手続きは、途中で取引が始まり、終わる。表に触るたびに、いまの取引を見る。
        builder.AppendLine($"{indent}    private object __OpenLiveProcedureReceiver(global::System.Type receiver,global::System.Func<{scope}> scope,{demand} demand)=>new __ProcedureScope(this,scope,demand).Open(receiver);");
        builder.AppendLine($"{indent}    private sealed class __ProcedureRows<T>(global::System.Collections.Generic.IEnumerable<T> rows):global::Seamless.Collections.ISet<T>{{");
        builder.AppendLine($"{indent}        public int Count=>global::System.Linq.Enumerable.Count(rows);");
        builder.AppendLine($"{indent}        public bool Contains(T row)=>global::System.Linq.Enumerable.Contains(rows,row);");
        builder.AppendLine($"{indent}        public global::System.Collections.Generic.IEnumerator<T> GetEnumerator()=>rows.GetEnumerator();");
        builder.AppendLine($"{indent}        global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();");
        builder.AppendLine($"{indent}    }}");
        var entries=new List<(string Prefix,string Type)>();
        Emit(tables,"","__ProcedureScope",indent+"    ");
        var readers=entries.Select(item=>ReaderInterface(item.Prefix)).Prepend("IReader").ToArray();
        var candidates=readers.AsEnumerable();
        if(readerNamespace is not null){candidates=candidates.Concat(entries.Select(entry=>readerNamespace+ScopedReaderInterface(entry.Prefix)).Prepend(readerNamespace+"IReader"));}
        var readOnly=string.Join("||",candidates.Select(reader=>$"readerType==typeof({reader})"));
        builder.AppendLine($"{indent}    protected override object? CreateManagementReader(global::System.Type readerType)=>{readOnly}?this.__OpenViewReader(readerType,null):null;");
        void Emit(ObjectDeclaration[] items,string prefix,string type,string level){
            var root=prefix.Length==0;
            var parameters=root?$"{className} owner,global::System.Func<{scope}> scope,{demand} demand,global::System.Func<string,{scope}>? readScope=null":"__ProcedureScope root";
            if(!root){entries.Add((prefix,type));}
            var scopeSource=root?",__IQueryScopeSource,__IExpandedPredicateReader":"";
            builder.AppendLine($"{level}private sealed class {type}({parameters}):{TransactionInterface(prefix)}{scopeSource}{{");
            var parent=root?"this":"root";
            if(root){
                builder.AppendLine($"{level}    internal readonly {className} Owner=owner;");
                builder.AppendLine($"{level}    internal {scope} Scope=>scope();");
                builder.AppendLine($"{level}    internal readonly {demand} Demand=demand;");
                builder.AppendLine($"{level}    internal {scope} ReadScope(string table)=>readScope is null?this.Scope:readScope(table);");
                builder.AppendLine($"{level}    global::Seamless.Execution.ExecutionScope __IQueryScopeSource.CreateQueryScope()=>this.Owner.CreateGeneratedQueryScope(this.Scope);");
                builder.AppendLine($"{level}    bool __IExpandedPredicateReader.ChooseExpandedPredicate(string 演算箇所)=>this.Scope is{{}} 有効な読取スコープ&&readScope is null&&global::Seamless.Database.ExpandedViewPredicateCalibration.Choose(this.Owner,有効な読取スコープ,演算箇所);");
            }
            if(items.Any(表=>IsLocalRelation(表,prefix))){
                var transactionType=TransactionInterface(prefix);
                builder.AppendLine($"{level}    void {transactionType}.AssignRelations<TSelection>(global::System.Func<{ReaderInterface(prefix)},TSelection> selector)=>throw new global::System.InvalidOperationException(\"AssignRelations requires FLinq expansion.\");");
                builder.AppendLine($"{level}    void {transactionType}.__ApplyPreparedRelations({RelationCallback(prefix)} prepare)=>{parent}.Owner.ApplyGeneratedRelationAssignments({parent}.Scope,(_,batch)=>prepare(this,new {RelationPlanType(prefix)}({parent}.Owner,batch,{parent}.Demand)));");
            }
            builder.AppendLine($"{level}    IReader {ReaderInterface(prefix)}.{RootAccessName}=>{parent};");
            builder.AppendLine($"{level}    ITransaction {TransactionInterface(prefix)}.{RootAccessName}=>{parent};");
            foreach(var table in items.Where(t=>t.Kind!=SchemaMarkerKind&&!t.Name.Substring(prefix.Length).Contains('.'))){
                var name=Identifier(table.Name.Substring(prefix.Length));
                var key=table.KeyTypeName??table.RecordTypeName;
                var source=$"{parent}.Owner.{MemberAccess(table.Name)}";
                var transaction=$"{parent}.Owner.GetTransactionCollection({parent}.Scope!,{source})";
                var access=$"{parent}.Demand({Literal(table.Name)},";
                var read=$"{parent}.Owner.GetTransactionCollection(read,{source})";
                var tableType=TypedTableType(table);
                if(IsRelation(table)){
                    transaction=$"{parent}.Owner.GetRelationCollection({parent}.Scope!,{source})";
                    read=$"{parent}.Owner.GetRelationCollection(read,{source})";
                }
                builder.AppendLine($"{level}    private {tableType} {name}Table=>{parent}.Scope is null?{source}:{transaction};");
                builder.AppendLine($"{level}    global::Seamless.Collections.ISet<{table.RecordTypeName}> {ReaderInterface(prefix)}.{name}{{get{{{access}false);var read={parent}.ReadScope({Literal(table.Name)});return new __ProcedureRows<{table.RecordTypeName}>(read is null?{source}:{read});}}}}");
                var setter=string.Empty;
                if(IsRelation(table)){
                    setter=$"set{{{access}true);AssignRelation(this.{name}Table,value);}}";
                }
                builder.AppendLine($"{level}    {tableType} {TransactionInterface(prefix)}.{name}{{get{{{access}true);return this.{name}Table;}}{setter}}}");
            }
            var groups=items.Where(t=>t.Name.Substring(prefix.Length).Contains('.')).GroupBy(t=>t.Name.Substring(prefix.Length).Split('.')[0],StringComparer.Ordinal).ToArray();
            foreach(var group in groups){
                var name=Identifier(group.Key);
                var child=prefix+group.Key+".";
                var childType="__ProcedureSchema"+entries.Count;
                builder.AppendLine($"{level}    {ReaderInterface(child)} {ReaderInterface(prefix)}.{name}=>new {childType}({parent});");
                builder.AppendLine($"{level}    {TransactionInterface(child)} {TransactionInterface(prefix)}.{name}=>new {childType}({parent});");
                Emit(group.ToArray(),child,childType,level+"    ");
            }
            if(root){
                builder.AppendLine($"{level}    internal object Open(global::System.Type receiver){{");
                builder.AppendLine($"{level}        if(receiver==typeof(IReader)||receiver==typeof(ITransaction))return this;");
                if(readerNamespace is not null){builder.AppendLine($"{level}        if(receiver==typeof({readerNamespace}IReader))return this;");}
                foreach(var entry in entries){
                    builder.AppendLine($"{level}        if(receiver==typeof({ReaderInterface(entry.Prefix)})||receiver==typeof({TransactionInterface(entry.Prefix)}))return ((ITransaction)this).{MemberAccess(entry.Prefix.TrimEnd('.'))};");
                    if(readerNamespace is not null){builder.AppendLine($"{level}        if(receiver==typeof({readerNamespace}{ScopedReaderInterface(entry.Prefix)}))return ((ITransaction)this).{MemberAccess(entry.Prefix.TrimEnd('.'))};");}
                }
                builder.AppendLine($"{level}        throw new global::System.InvalidOperationException(\"Unknown procedure receiver.\");");
                builder.AppendLine($"{level}    }}");
            }
            builder.AppendLine($"{level}}}");
        }
    }
    private static void AppendTransactionInterfaces(StringBuilder builder,string indent,ObjectDeclaration[] tables,string prefix){
        builder.AppendLine($"{indent}    public interface {TransactionInterface(prefix)}:{ReaderInterface(prefix)}{{");
        builder.AppendLine($"{indent}        new ITransaction {RootAccessName}{{get;}}");
        if(tables.Any(table=>IsLocalRelation(table,prefix))){
            builder.AppendLine($"{indent}        void AssignRelations<TSelection>(global::System.Func<{ReaderInterface(prefix)},TSelection> selector);");
            builder.AppendLine($"{indent}        [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            builder.AppendLine($"{indent}        void __ApplyPreparedRelations({RelationCallback(prefix)} prepare);");
        }
        foreach(var table in tables.Where(t=>t.Kind!=SchemaMarkerKind&&!t.Name.Substring(prefix.Length).Contains('.'))){
            var name=Identifier(table.Name.Substring(prefix.Length));
            var setter=IsRelation(table)?"set;":string.Empty;
            builder.AppendLine($"{indent}        new {TypedTableType(table)} {name}{{get;{setter}}}");
        }
        var groups=tables.Where(t=>t.Name.Substring(prefix.Length).Contains('.')).GroupBy(t=>t.Name.Substring(prefix.Length).Split('.')[0],StringComparer.Ordinal).ToArray();
        foreach(var group in groups){
            builder.AppendLine($"{indent}        new {TransactionInterface(prefix+group.Key+".")} {Identifier(group.Key)}{{get;}}");
        }
        builder.AppendLine($"{indent}    }}");
        foreach(var group in groups){AppendTransactionInterfaces(builder,indent,group.ToArray(),prefix+group.Key+".");}
    }
    // root: AppendReaderProperties と同じ。ここではルートの入口は TypedTransaction。
    private static void AppendTransactionProperties(StringBuilder builder,string indent,string className,ObjectDeclaration[] tables,string prefix,ref int number,string root){
        foreach(var table in tables.Where(t=>t.Kind!=SchemaMarkerKind&&!t.Name.Substring(prefix.Length).Contains('.'))){
            var name=Identifier(table.Name.Substring(prefix.Length));
            var key=table.KeyTypeName??table.RecordTypeName;
            var open=$"this.owner.GetTransactionCollection(this.scope,this.owner.{MemberAccess(table.Name)})";
            builder.AppendLine($"{indent}// [表アクセス] {table.Name}: 同じscopeの型付きビューを取得。キー・不存在・走査の依存と自己変更の反映は操作時に共通層で扱う。");
            if(IsRelation(table)){
                var relation=$"this.owner.GetRelationCollection(this.scope,this.owner.{MemberAccess(table.Name)})";
                builder.AppendLine($"{indent}public {TypedTableType(table)} {name}{{get=>{relation};set=>AssignRelation({relation},value);}}");
            }else{
                builder.AppendLine($"{indent}public {TypedTableType(table)} {name}=>{open};");
            }
            var readerView=$"new global::Seamless.Transactions.Collections.ReadOnlyTransactionCollection<{key},{table.RecordTypeName}>({open})";
            builder.AppendLine($"{indent}// [読み取りの形] IReader からは読取専用の集合として見せる。書ける表そのものは集合にしない(FLinqの取引用の経路を保つ)。");
            builder.AppendLine($"{indent}global::Seamless.Collections.ISet<{table.RecordTypeName}> {ReaderInterface(prefix)}.{name}=>{readerView};");
        }
        foreach(var group in tables.Where(t=>t.Name.Substring(prefix.Length).Contains('.')).GroupBy(t=>t.Name.Substring(prefix.Length).Split('.')[0],StringComparer.Ordinal)){
            var type="SchemaView"+(number++).ToString(global::System.Globalization.CultureInfo.InvariantCulture);
            var schemaPrefix=prefix+group.Key+".";
            builder.AppendLine($"{indent}public {type} {Identifier(group.Key)}=>new(this.owner,this.scope,{root});");
            builder.AppendLine($"{indent}{ReaderInterface(schemaPrefix)} {ReaderInterface(prefix)}.{Identifier(group.Key)}=>this.{Identifier(group.Key)};");
            builder.AppendLine($"{indent}{TransactionInterface(schemaPrefix)} {TransactionInterface(prefix)}.{Identifier(group.Key)}=>this.{Identifier(group.Key)};");
            builder.AppendLine($"{indent}public sealed class {type}:{TransactionInterface(schemaPrefix)}{{");
            builder.AppendLine($"{indent}    private readonly {className} owner;");builder.AppendLine($"{indent}    private readonly global::Seamless.Transactions.TransactionScope scope;");
            builder.AppendLine($"{indent}    private readonly TypedTransaction root;");
            builder.AppendLine($"{indent}    internal {type}({className} owner,global::Seamless.Transactions.TransactionScope scope,TypedTransaction root){{this.owner=owner;this.scope=scope;this.root=root;}}");
            builder.AppendLine($"{indent}    public TypedTransaction {RootAccessName}=>this.root;");
            builder.AppendLine($"{indent}    {ReaderInterface("")} {ReaderInterface(schemaPrefix)}.{RootAccessName}=>this.root;");
            builder.AppendLine($"{indent}    ITransaction {TransactionInterface(schemaPrefix)}.{RootAccessName}=>this.root;");
            var items=group.ToArray();
            if(items.Any(table=>IsLocalRelation(table,schemaPrefix))){
                builder.AppendLine($"{indent}    public void AssignRelations<TSelection>(global::System.Func<{ReaderInterface(schemaPrefix)},TSelection> selector)=>throw new global::System.InvalidOperationException(\"AssignRelations requires FLinq expansion.\");");
                builder.AppendLine($"{indent}    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                builder.AppendLine($"{indent}    public void __ApplyPreparedRelations({RelationCallback(schemaPrefix)} prepare)=>this.owner.ApplyGeneratedRelationAssignments(this.scope,(_,batch)=>prepare(this,new {RelationPlanType(schemaPrefix)}(this.owner,batch,null)));");
            }
            AppendTransactionProperties(builder,indent+"    ",className,items,schemaPrefix,ref number,"this.root");
            builder.AppendLine($"{indent}}}");
        }
    }
}
