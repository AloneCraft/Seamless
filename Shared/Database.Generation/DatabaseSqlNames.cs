using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
namespace Shared.Database.Generation;

/// <summary>行型に宣言した外部キー1本。列は参照先のキーの順に並ぶ。</summary>
internal sealed record DeclaredForeignKey(string? Name,INamedTypeSymbol Referenced,ImmutableArray<IPropertySymbol> Columns,ImmutableArray<IPropertySymbol> ReferencedColumns,string? Parent,string? Children,int OnDelete,int OnUpdate);

/// <summary>行型に宣言した副索引1つ。</summary>
internal sealed record DeclaredIndex(string? Name,IPropertySymbol Column,bool UseColumnCollation);

/// <summary>
/// 識別子と <c>[SqlName]</c> から SQL の名前を決め、行型の <c>[ForeignKey&lt;T&gt;]</c>・<c>[Index]</c> を読む(生成器・コンパイラ用)。
/// 実行時の同じ規則は Seamless.Database.DatabaseSqlNames。
/// </summary>
internal static class DatabaseSqlNames{
    public const string SqlTableRulesField="__SqlTableRules";

    public static bool HasSqlTableRules(ITypeSymbol row)=>row.GetMembers(SqlTableRulesField).OfType<IFieldSymbol>()
        .Concat(row.GetMembers("IdentityColumns").OfType<IFieldSymbol>())
        .Concat(row.GetMembers("PrimaryKeyRule").OfType<IFieldSymbol>())
        .Concat(row.GetMembers("ForeignKeyRules").OfType<IFieldSymbol>())
        .Concat(row.GetMembers("UniqueKeyRules").OfType<IFieldSymbol>())
        .Concat(row.GetMembers("DefaultRules").OfType<IFieldSymbol>())
        .Concat(row.GetMembers("CheckRules").OfType<IFieldSymbol>())
        .Concat(row.GetMembers("AfterTriggerRules").OfType<IFieldSymbol>()).Any(static field=>field.IsStatic&&field.IsReadOnly);

    private const string MaxLengthAttribute="System.ComponentModel.DataAnnotations.MaxLengthAttribute";
    private const int MaximumTextLength=4000;

    /// <summary>列に付けた .NET 標準の [MaxLength(n)] の n。付いていなければ null。</summary>
    internal static int? DeclaredTextLength(ISymbol member)=>member.GetAttributes()
        .FirstOrDefault(static attribute=>attribute.AttributeClass?.ToDisplayString()==MaxLengthAttribute) is{} attribute
        ?(attribute.ConstructorArguments.FirstOrDefault().Value as int?)??-1:null;

    /// <summary>行の [MaxLength] の誤り。誤りが無ければ null。</summary>
    internal static string? TextLengthError(INamedTypeSymbol row,Compilation compilation){
        foreach(var property in row.GetMembers().OfType<IPropertySymbol>()){
            if(DeclaredTextLength(property) is not{} length){continue;}
            if(property.Type.SpecialType!=SpecialType.System_String){return $"MaxLength on '{property.Name}' is supported only for string columns.";}
            if(length is <1 or >MaximumTextLength){return $"MaxLength on '{property.Name}' must be between 1 and {MaximumTextLength}. Omit it for unlimited text.";}
#if !NETSTANDARD2_0
            try{
                if(ReadColumnRules(row,compilation).TryGetValue(property.Name,out var rule)&&rule.Length>=0){
                    return $"The length of '{property.Name}' is declared by both MaxLength and ColumnRules.";
                }
            }catch(FormatException error){return error.Message;}
#endif
        }
        return null;
    }

#if !NETSTANDARD2_0
    private sealed record RuleKeyColumn(string Name,bool IsDescending);
    internal sealed record ColumnRule(int Storage,int Length,int Precision,int Scale,bool IsSynthetic,string? XmlSchema,string? XmlCollection,
        bool IsXmlDocument,bool IsComputedPersisted);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Compilation,
        System.Collections.Concurrent.ConcurrentDictionary<ITypeSymbol,IReadOnlyDictionary<string,ColumnRule>>> ColumnRules=new();

    internal static IReadOnlyDictionary<string,ColumnRule> ReadColumnRules(ITypeSymbol row,Compilation compilation)=>
        ColumnRules.GetValue(compilation,static _=>new(SymbolEqualityComparer.Default))
            .GetOrAdd(row,type=>ParseColumnRules(type,compilation));

    private static IReadOnlyDictionary<string,ColumnRule> ParseColumnRules(ITypeSymbol row,Compilation compilation){
        var result=new Dictionary<string,ColumnRule>(StringComparer.Ordinal);
        var field=row.GetMembers("ColumnRules").OfType<IFieldSymbol>().SingleOrDefault(candidate=>candidate.IsStatic&&candidate.IsReadOnly);
        if(field?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax{Initializer.Value:{} initializer}){
            return result;
        }
        var model=compilation.GetSemanticModel(initializer.SyntaxTree);
        foreach(var item in Elements(initializer)){
            if(model.GetOperation(item) is not IObjectCreationOperation{Arguments:[{Value.ConstantValue:{HasValue:true,Value:string column}}]} creation){
                throw new FormatException($"列の規則には nameof(...) で列を指定してください。{row.Name}.{item}");
            }
            var options=new Dictionary<string,object?>(StringComparer.Ordinal);
            foreach(var assignment in creation.Initializer?.Initializers??[]){
                if(assignment is not ISimpleAssignmentOperation{Target:IPropertyReferenceOperation target,Value.ConstantValue:{HasValue:true} constant}){
                    throw new FormatException($"列の規則には C# の定数式を指定してください。{assignment.Syntax}");
                }
                options.Add(target.Property.Name,constant.Value);
            }
            if(!row.GetMembers(column).Any(member=>!member.IsStatic&&member is IPropertySymbol or IFieldSymbol)){
                throw new FormatException($"列の規則が参照する C# メンバーがありません。{row.Name}.{column}");
            }
            if(!result.TryAdd(column,new(Number("Storage",0),Number("Length",-1),Number("Precision",-1),Number("Scale",-1),
                options.GetValueOrDefault("IsSynthetic") is true,options.GetValueOrDefault("XmlSchema") as string,
                options.GetValueOrDefault("XmlCollection") as string,options.GetValueOrDefault("IsXmlDocument") is true,
                options.GetValueOrDefault("IsComputedPersisted") is true))){
                throw new FormatException($"列の規則が重複しています。{row.Name}.{column}");
            }
            int Number(string option,int fallback)=>options.TryGetValue(option,out var value)?Convert.ToInt32(value):fallback;
        }
        return result;
    }

    public static string? SqlTableRules(ITypeSymbol row,Compilation compilation,IEnumerable<IPropertySymbol>? tables=null){
        var rules=new List<object?>();
        var definition=row.GetMembers(SqlTableRulesField).OfType<IFieldSymbol>().SingleOrDefault();
        if(definition?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax
            { Initializer.Value:ArrayCreationExpressionSyntax { Initializer:{} initializer } }){
            rules.AddRange(initializer.Expressions.Select(ReadValue));
        }
        if(Initializer("IdentityColumns") is{} identities){
            foreach(var item in Elements(identities)){
                var fields=Fields(item);
                var column=Column(fields["Column"]);
                var seed=fields.TryGetValue("Seed",out var seedValue)?Convert.ToDecimal(Constant(seedValue)):1m;
                var increment=fields.TryGetValue("Increment",out var incrementValue)?Convert.ToDecimal(Constant(incrementValue)):1m;
                if(increment==0){throw new FormatException($"採番の増分には 0 を指定できません。{row.Name}.{column}");}
                var replication=fields.TryGetValue("NotForReplication",out var replicate)&&Constant(replicate) is true;
                rules.Add(new{Kind="Identity",Name=column,IdentitySeed=seed,IdentityIncrement=increment,IsIdentityNotForReplication=replication});
            }
        }
        if(tables is not null&&Initializer("ForeignKeyRules") is{} foreignKeys){
            var foreignKeyType=compilation.GetTypeByMetadataName("Seamless.Database.TableForeignKey`1");
            foreach(var item in Elements(foreignKeys)){
                var fields=Fields(item);
                if(foreignKeyType is null||compilation.GetSemanticModel(item.SyntaxTree).GetTypeInfo(item).Type is not INamedTypeSymbol
                    {TypeArguments:[var parentRow]} declared||!SymbolEqualityComparer.Default.Equals(declared.OriginalDefinition,foreignKeyType)){
                    throw new FormatException("外部キーには TableForeignKey<TReferencedRow> の型引数で参照先の行型を指定してください。");
                }
                var matches=tables.Where(table=>table.Type is INamedTypeSymbol type&&type.TypeArguments.Length>0
                    &&SymbolEqualityComparer.Default.Equals(type.TypeArguments[^1],parentRow)).Take(2).ToArray();
                if(matches.Length!=1){throw new FormatException($"外部キーの参照先 {parentRow.ToDisplayString()} を一意に決められません。");}
                var parent=matches[0];
                var columns=Elements(fields["Columns"]).Select(pair=>
                    pair is BaseObjectCreationExpressionSyntax{ArgumentList.Arguments:[var child,var parentColumn]}
                    ?new{Column=Column(child.Expression),ReferencedColumn=Column(parentColumn.Expression,parentRow)}
                    :throw new FormatException("外部キーに列と参照先の列が必要です。"));
                rules.Add(new{Kind="ForeignKey",Definition=new{
                    Name=Constant(fields["Name"]),ReferencedSchema=SchemaOf(parent),ReferencedTable=TableName(parent),Columns=columns,
                    DeleteAction=Action(fields.GetValueOrDefault("Delete")),UpdateAction=Action(fields.GetValueOrDefault("Update")),
                    IsSystemNamed=Flag("IsSystemNamed"),IsDisabled=Flag("IsDisabled"),IsNotTrusted=Flag("IsNotTrusted")
                }});
                bool Flag(string name)=>fields.TryGetValue(name,out var value)&&Constant(value) is true;
            }
        }
        if(Initializer("PrimaryKeyRule") is{} primary){
            var fields=Fields(primary);
            byte? indexType=EnumValue(fields.GetValueOrDefault("Layout")) switch{
                0=>null,1=>1,2=>2,7=>7,
                _=>throw new FormatException("主キーの索引方式が正しくありません。")
            };
            byte? compression=EnumValue(fields.GetValueOrDefault("Compression")) switch{
                0=>null,1=>1,2=>2,
                _=>throw new FormatException("主キーの圧縮方式が正しくありません。")
            };
            var columns=fields.TryGetValue("Columns",out var specified)?KeyColumns(specified):DatabaseSqlNames.KeyColumns((INamedTypeSymbol)row)
                .Select(static column=>new RuleKeyColumn(Of(column),false)).ToArray();
            if(columns.Length==0){throw new FormatException($"{row.Name} の主キーに列がありません。");}
            rules.Add(new{Kind="PrimaryKey",Definition=new{Name=Constant(fields["Name"]),Columns=columns,IndexType=indexType,Compression=compression,
                IsSystemNamed=fields.TryGetValue("IsSystemNamed",out var named)&&Constant(named) is true}});
        }
        if(Initializer("UniqueKeyRules") is{} uniqueKeys){
            foreach(var item in Elements(uniqueKeys)){
                var fields=Fields(item);
                rules.Add(new{Kind="UniqueKey",Definition=new{Name=Constant(fields["Name"]),Columns=KeyColumns(fields["Columns"]),
                    IsSystemNamed=fields.TryGetValue("IsSystemNamed",out var named)&&Constant(named) is true}});
            }
        }
        if(Initializer("DefaultRules") is{} defaults){
            foreach(var item in Elements(defaults)){
                var arguments=RuleArguments(item,3);
                rules.Add(new{Kind="Default",Name=ColumnName(arguments[0],row),
                    DefaultConstraintName=arguments[1],IsDefaultSystemNamed=arguments[2] is true,
                    UsesPublishedDefaultRule=true});
            }
        }
        if(Initializer("CheckRules") is{} checks){
            foreach(var item in Elements(checks)){
                var arguments=RuleArguments(item,3);
                var parent=arguments[1] is null?null:ColumnName(arguments[1],row);
                rules.Add(new{Kind="AuthoredCheck",Name=arguments[0],
                    ParentColumn=parent,IsSystemNamed=arguments[2] is true,UsesPublishedCheckRule=true});
            }
        }
        if(Initializer("AfterTriggerRules") is{} triggers){
            foreach(var item in Elements(triggers)){
                var arguments=RuleArguments(item,2);
                rules.Add(new{Kind="Trigger",Definition=new{Name=arguments[0],
                    IsDisabled=arguments[1] is true,UsesPublishedTriggerRule=true}});
            }
        }
        return rules.Count==0?null:global::System.Text.Json.JsonSerializer.Serialize(rules);

        ExpressionSyntax? Initializer(string name){
            var declaration=row.GetMembers(name).OfType<IFieldSymbol>().SingleOrDefault(field=>field.IsStatic&&field.IsReadOnly);
            return (declaration?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax)?.Initializer?.Value;
        }

        object? Constant(ExpressionSyntax expression){
            var value=compilation.GetSemanticModel(expression.SyntaxTree).GetConstantValue(expression);
            return value.HasValue?value.Value:throw new FormatException($"表の定義には C# の定数式を指定してください。{expression}");
        }

        object?[] RuleArguments(ExpressionSyntax item,int parameterCount){
            if(compilation.GetSemanticModel(item.SyntaxTree).GetOperation(item) is not IObjectCreationOperation operation){
                throw new FormatException("表の規則を構築する C# の式が正しくありません。");
            }
            var values=new object?[parameterCount];
            foreach(var argument in operation.Arguments){
                if(argument.Parameter is not{} parameter||parameter.Ordinal>=values.Length||!argument.Value.ConstantValue.HasValue){
                    throw new FormatException($"表の規則の引数には C# の定数式を指定してください。{argument.Syntax}");
                }
                values[parameter.Ordinal]=argument.Value.ConstantValue.Value;
            }
            return values;
        }

        string Column(ExpressionSyntax expression,ITypeSymbol? owner=null)=>ColumnName(Constant(expression),owner??row);

        string ColumnName(object? value,ITypeSymbol owner){
            if(value is string member&&owner.GetMembers(member).OfType<IPropertySymbol>()
                .FirstOrDefault(property=>!property.IsStatic&&property.DeclaredAccessibility==Accessibility.Public&&property.PartialDefinitionPart is null) is{} column){
                return Of(column);
            }
            throw new FormatException($"表の規則が参照する C# プロパティがありません。{owner.Name}.{value}");
        }

        RuleKeyColumn[] KeyColumns(ExpressionSyntax expression)=>Elements(expression)
            .Select(column=>(column as BaseObjectCreationExpressionSyntax)?.ArgumentList?.Arguments switch{
                [var name]=>new RuleKeyColumn(Column(name.Expression),false),
                [var name,var direction]=>new RuleKeyColumn(Column(name.Expression),Constant(direction.Expression) is true),
                _=>throw new FormatException("キーの列と並び順の宣言が正しくありません。")
            }).ToArray();

        int EnumValue(ExpressionSyntax? expression)=>expression is null?0:Convert.ToInt32(Constant(expression));

        string Action(ExpressionSyntax? expression)=>EnumValue(expression) switch{
            0=>"NO_ACTION",1=>"CASCADE",2=>"SET_NULL",3=>"SET_DEFAULT",
            _=>throw new FormatException("外部キーの参照動作が正しくありません。")
        };
    }

    private static string SchemaOf(IPropertySymbol table){
        for(var type=table.ContainingType.BaseType;type is not null;type=type.BaseType){
            if(type.ToDisplayString()=="Seamless.Database.DatabaseSchema"){return Of(table.ContainingType);}
        }
        return "dbo";
    }


    private static object? ReadValue(ExpressionSyntax expression)=>expression switch{
        LiteralExpressionSyntax literal when literal.RawKind==(int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.TrueLiteralExpression=>true,
        LiteralExpressionSyntax literal when literal.RawKind==(int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.FalseLiteralExpression=>false,
        LiteralExpressionSyntax literal=>literal.Token.Value,
        CastExpressionSyntax { Expression:LiteralExpressionSyntax { Token.Value:null } }=>null,
        PrefixUnaryExpressionSyntax negative when negative.OperatorToken.ValueText=="-"&&negative.Operand is LiteralExpressionSyntax literal
            =>literal.Token.Value switch{
                int number=>-number,long number=>-number,decimal number=>-number,double number=>-number,
                _=>throw new FormatException("表の定義に未対応の数値があります。")
            },
        ArrayCreationExpressionSyntax { Initializer:{} array }=>array.Expressions.Select(ReadValue).ToArray(),
        AnonymousObjectCreationExpressionSyntax values=>values.Initializers.ToDictionary(
            field=>field.NameEquals?.Name.Identifier.ValueText??throw new FormatException("表の定義にはフィールド名が必要です。"),
            field=>ReadValue(field.Expression),StringComparer.Ordinal),
        ObjectCreationExpressionSyntax { Type:PredefinedTypeSyntax,ArgumentList.Arguments.Count:0 }=>new object(),
        _=>throw new FormatException("表の定義には値のリテラル、配列、名前付きフィールドを使用してください。")
    };
#endif

    /// <summary>取り込んだ外部キー(ForeignKeyRules)の、参照先の行の型と列の組。C# のプロパティ名で返す。</summary>
    public static IEnumerable<(ITypeSymbol Referenced,(string Column,string ReferencedColumn)[] Columns)> ImportedForeignKeys(ITypeSymbol row,Compilation compilation){
        var declaration=row.GetMembers("ForeignKeyRules").OfType<IFieldSymbol>().SingleOrDefault(static field=>field.IsStatic&&field.IsReadOnly);
        if((declaration?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax)?.Initializer?.Value is not{} rules){yield break;}
        var model=compilation.GetSemanticModel(rules.SyntaxTree);
        foreach(var item in Elements(rules)){
            if(model.GetTypeInfo(item).Type is not INamedTypeSymbol{TypeArguments.Length:1} rule){continue;}
            var columns=Elements(Fields(item)["Columns"]).Select(pair=>pair is BaseObjectCreationExpressionSyntax{ArgumentList.Arguments:{Count:2} names}
                &&model.GetConstantValue(names[0].Expression).Value is string column&&model.GetConstantValue(names[1].Expression).Value is string referencedColumn
                ?(column,referencedColumn):throw new FormatException("外部キーに列と参照先の列が必要です。")).ToArray();
            yield return (rule.TypeArguments[0],columns);
        }
    }

    private static Dictionary<string,ExpressionSyntax> Fields(ExpressionSyntax expression)=>
        (expression as BaseObjectCreationExpressionSyntax)?.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>()
            .ToDictionary(field=>field.Left.ToString(),field=>field.Right,StringComparer.Ordinal)
        ??throw new FormatException("表の定義には型付きのオブジェクト初期化子を指定してください。");

    private static IEnumerable<ExpressionSyntax> Elements(ExpressionSyntax expression)=>expression switch{
        ArrayCreationExpressionSyntax{Initializer:{} initializer}=>initializer.Expressions,
        ImplicitArrayCreationExpressionSyntax{Initializer:{} initializer}=>initializer.Expressions,
        CollectionExpressionSyntax collection=>collection.Elements.Select(element=>element is ExpressionElementSyntax item
            ?item.Expression:throw new FormatException("表の定義のコレクション式には要素を直接指定してください。")),
        _=>throw new FormatException("表の定義には配列またはコレクション式を指定してください。")
    };
    public const string SqlNameAttribute="Seamless.Database.SqlNameAttribute";
    public const string KeyAttribute="Seamless.Database.KeyAttribute";
    public const string ForeignKeyAttribute="Seamless.Database.ForeignKeyAttribute";
    public const string IndexAttribute="Seamless.Database.IndexAttribute";
    /// <summary>SQL の名前。<c>[SqlName]</c> があればその名前、無ければ識別子。</summary>
    public static string Of(ISymbol symbol)=>symbol.GetAttributes().FirstOrDefault(static attribute=>attribute.AttributeClass?.ToDisplayString()==SqlNameAttribute)
        ?.ConstructorArguments.FirstOrDefault().Value as string??symbol.Name;
    /// <summary>
    /// 拡張の受け手(生成したスキーマ別 IReader・I&lt;スキーマ&gt;Transaction)が表すスキーマの SQL の名前。
    /// Container の直下の IReader・ITransaction は dbo。受け手の型でなければ null。
    /// </summary>
    public static string? ReceiverSchema(ITypeSymbol receiver){
        if(receiver is INamedTypeSymbol{Name:"IReader",TypeKind:TypeKind.Interface} reader&&
            reader.GetMembers("Database").OfType<IPropertySymbol>().SingleOrDefault()?.Type is INamedTypeSymbol{Name:"IReader",ContainingType:{} database}){
            if(SymbolEqualityComparer.Default.Equals(reader.ContainingType,database)||reader.ContainingType is null&&
                SymbolEqualityComparer.Default.Equals(reader.ContainingNamespace,database.ContainingNamespace)){return "dbo";}
            var path=new Stack<string>();
            for(var owner=reader.ContainingType;owner is not null&&!SymbolEqualityComparer.Default.Equals(owner.ContainingType,database);owner=owner.ContainingType){path.Push(owner.Name);}
            if(path.Count==0){
                for(var ns=reader.ContainingNamespace;!SymbolEqualityComparer.Default.Equals(ns,database.ContainingNamespace);ns=ns.ContainingNamespace){
                    if(ns.IsGlobalNamespace){return null;}
                    path.Push(ns.Name);
                }
            }
            INamedTypeSymbol schemaType=database;
            foreach(var part in path){
                if(schemaType.GetMembers(part).OfType<IPropertySymbol>().SingleOrDefault()?.Type is not INamedTypeSymbol resolved){return null;}
                schemaType=resolved;
            }
            return SymbolEqualityComparer.Default.Equals(schemaType,database)?null:Of(schemaType);
        }
        if(receiver is not INamedTypeSymbol{ContainingType:{} container} named){return null;}
        string? schema=null;
        foreach(var suffix in new[]{"Reader","Transaction"}){
            if(named.Name.Length>suffix.Length&&named.Name[0]=='I'&&named.Name.EndsWith(suffix,StringComparison.Ordinal)){
                schema=named.Name.Substring(1,named.Name.Length-1-suffix.Length);
                break;
            }
        }
        if(schema is null){return null;}
        if(schema.Length==0){return "dbo";}
        var type=container.GetMembers(schema).OfType<IPropertySymbol>().Select(static property=>property.Type).FirstOrDefault()
            ??container.ContainingNamespace.GetNamespaceMembers().FirstOrDefault(static item=>item.Name=="Schemas")?.GetTypeMembers(schema).FirstOrDefault();
        return type is null?schema:Of(type);
    }
    /// <summary>
    /// 表の SQL の名前。表のプロパティの <c>[SqlName]</c>、無ければ行型の <c>[SqlName]</c>、無ければプロパティ名。
    /// (生成器が作る表のプロパティは行型の <c>[SqlName]</c> を写す。手で書いた partial の表のプロパティには写らないので行型も見る。)
    /// </summary>
    public static string TableName(IPropertySymbol table){
        if(Explicit(table) is{} own){return own;}
        return table.Type is INamedTypeSymbol{TypeArguments.Length:>0} type&&Explicit(type.TypeArguments[type.TypeArguments.Length-1]) is{} row?row:table.Name;
    }
    private static string? Explicit(ISymbol symbol)=>symbol.GetAttributes().FirstOrDefault(static attribute=>attribute.AttributeClass?.ToDisplayString()==SqlNameAttribute)
        ?.ConstructorArguments.FirstOrDefault().Value as string;
    /// <summary>名前を明示していない外部キーの制約名。</summary>
    public static string ForeignKeyName(string child,string referenced,IEnumerable<string> columns)=>"FK_"+child+"_"+referenced+"_"+string.Join("_",columns);
    /// <summary>名前を明示していない索引の名前。</summary>
    public static string IndexName(string table,string column)=>"IX_"+table+"_"+column;
    /// <summary><c>[Key]</c> を付けた列。明示位置があるときは位置順。</summary>
    public static ImmutableArray<IPropertySymbol> KeyColumns(INamedTypeSymbol row)=>
        TryOrderKeys(Columns(row),out var keys)?keys:[];

    internal static bool TryOrderKeys(IEnumerable<IPropertySymbol> properties,out ImmutableArray<IPropertySymbol> keys){
        var entries=properties.Select(property=>(Property:property,Attribute:property.GetAttributes().FirstOrDefault(static attribute=>
            attribute.AttributeClass?.ToDisplayString()==KeyAttribute))).Where(static item=>item.Attribute is not null)
            .Select(static item=>(item.Property,Order:item.Attribute!.ConstructorArguments.FirstOrDefault().Value as int?)).ToArray();
        if(entries.All(static item=>item.Order is null)){
            keys=entries.Select(static item=>item.Property).ToImmutableArray();
            return true;
        }
        Array.Sort(entries,static (left,right)=>Nullable.Compare(left.Order,right.Order));
        if(entries.Where((item,index)=>item.Order!=index).Any()){
            keys=[];
            return false;
        }
        keys=entries.Select(static item=>item.Property).ToImmutableArray();
        return true;
    }
    /// <summary>行型の <c>[Index]</c>。</summary>
    public static ImmutableArray<DeclaredIndex> Indexes(INamedTypeSymbol row)=>Columns(row).SelectMany(static column=>column.GetAttributes()
        .Where(static attribute=>attribute.AttributeClass?.ToDisplayString()==IndexAttribute)
        .Select(attribute=>new DeclaredIndex(Named<string>(attribute,"Name"),column,Named<bool>(attribute,"UseColumnCollation")))).ToImmutableArray();
    /// <summary>行型の <c>[ForeignKey&lt;T&gt;]</c> を外部キーごとに束ねる。束ねられないものは誤りとして返す。</summary>
    public static (ImmutableArray<DeclaredForeignKey> Keys,ImmutableArray<(IPropertySymbol Column,string Message)> Errors) ForeignKeys(INamedTypeSymbol row){
        var keys=ImmutableArray.CreateBuilder<DeclaredForeignKey>();
        var errors=ImmutableArray.CreateBuilder<(IPropertySymbol,string)>();
        var entries=Columns(row).SelectMany(static column=>column.GetAttributes()
            .Where(static attribute=>attribute.AttributeClass is{IsGenericType:true} type&&type.OriginalDefinition.ToDisplayString()==ForeignKeyAttribute+"<TReferenced>")
            .Select(attribute=>(Column:column,Referenced:(INamedTypeSymbol)attribute.AttributeClass!.TypeArguments[0],
                Target:attribute.ConstructorArguments.FirstOrDefault().Value as string,Name:Named<string>(attribute,"Name"),Parent:Named<string>(attribute,"Parent"),Children:Named<string>(attribute,"Children"),Actions:attribute.NamedArguments))).ToArray();
        foreach(var byReferenced in entries.GroupBy(static entry=>entry.Referenced,SymbolEqualityComparer.Default)){
            var referenced=(INamedTypeSymbol)byReferenced.Key!;
            var referencedKeys=KeyColumns(referenced);
            if(referencedKeys.Length==0){
                foreach(var entry in byReferenced){errors.Add((entry.Column,$"参照先 {referenced.Name} に [Key] がありません。"));}
                continue;
            }
            var groups=new List<(string? Name,(IPropertySymbol Column,string? Target)[] Items)>();
            foreach(var named in byReferenced.Where(static entry=>entry.Name is not null).GroupBy(static entry=>entry.Name,StringComparer.Ordinal)){
                groups.Add((named.Key,named.Select(static entry=>(entry.Column,entry.Target)).ToArray()));
            }
            var unnamed=byReferenced.Where(static entry=>entry.Name is null).Select(static entry=>(entry.Column,entry.Target)).ToArray();
            if(unnamed.Length>0){
                if(groups.Count>0){
                    errors.Add((unnamed[0].Column,$"参照先 {referenced.Name} への外部キーが複数あります。全ての組に Name= を指定してください。"));
                    continue;
                }
                groups.Add((null,unnamed));
            }
            foreach(var (name,items) in groups){
                if(name is not null&&string.IsNullOrWhiteSpace(name)||items.Select(static item=>item.Column).Distinct(SymbolEqualityComparer.Default).Count()!=items.Length){
                    errors.Add((items[0].Column,"外部キーの名前を空にしたり、同じ組に同じ列を2回指定したりできません。"));
                    continue;
                }
                if(items.Length!=referencedKeys.Length){
                    errors.Add((items[0].Column,referencedKeys.Length==1
                        ?$"参照先 {referenced.Name} のキーは1列です。Name= で組を分けてください。"
                        :$"参照先 {referenced.Name} のキーは{referencedKeys.Length}列です。外部キー1本の列をそろえ、2組以上なら Name= で組を分けてください。"));
                    continue;
                }
                var targets=items.Select((item,index)=>item.Target is null?referencedKeys[index]
                    :referencedKeys.FirstOrDefault(key=>key.Name==item.Target)).ToArray();
                var missing=Array.FindIndex(targets,static target=>target is null);
                if(missing>=0){
                    errors.Add((items[missing].Column,$"{items[missing].Target} は参照先 {referenced.Name} のキーの列ではありません。"));
                    continue;
                }
                if(targets.Distinct(SymbolEqualityComparer.Default).Count()!=targets.Length){
                    errors.Add((items[0].Column,$"参照先 {referenced.Name} の同じキーの列を2回指しています。Name= で組を分けてください。"));
                    continue;
                }
                var order=referencedKeys.Select(key=>Array.FindIndex(targets,target=>SymbolEqualityComparer.Default.Equals(target,key))).ToArray();
                var group=byReferenced.Where(entry=>entry.Name==name).ToArray();
                var parents=group.Select(entry=>entry.Parent).OfType<string>().ToArray();
                var children=group.Select(entry=>entry.Children).OfType<string>().ToArray();
                if(parents.Length>1||children.Length>1||parents.Concat(children).Any(value=>!Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(value))){
                    errors.Add((items[0].Column,"Parent と Children は各組に一度ずつ、有効な識別子で指定してください。"));
                    continue;
                }
                var actions=group.SelectMany(entry=>entry.Actions).Where(pair=>pair.Key is "OnDelete" or "OnUpdate").ToArray();
                if(actions.GroupBy(pair=>pair.Key).Any(entries=>entries.Count()>1)||actions.Any(pair=>pair.Value.Value is not (0 or 1 or 2))){
                    errors.Add((items[0].Column,"OnDelete と OnUpdate には各組一度ずつ NoAction、Cascade、SetNull を指定してください。"));
                    continue;
                }
                if(actions.Any(pair=>pair.Value.Value is 2)&&items.Any(item=>item.Column.Type.OriginalDefinition.SpecialType!=SpecialType.System_Nullable_T&&item.Column.NullableAnnotation!=NullableAnnotation.Annotated)){
                    errors.Add((items[0].Column,"SetNull は外部キーの全列が NULL を許す場合だけ指定できます。"));
                    continue;
                }
                int Action(string key)=>(int?)actions.FirstOrDefault(pair=>pair.Key==key).Value.Value??0;
                keys.Add(new(name,referenced,order.Select(index=>items[index].Column).ToImmutableArray(),referencedKeys,parents.FirstOrDefault(),children.FirstOrDefault(),Action("OnDelete"),Action("OnUpdate")));
            }
        }
        return (keys.ToImmutable(),errors.ToImmutable());
    }
    private static IEnumerable<IPropertySymbol> Columns(INamedTypeSymbol row)=>row.GetMembers().OfType<IPropertySymbol>()
        .Where(static property=>!property.IsStatic&&!property.IsIndexer&&property.PartialDefinitionPart is null);
    private static T? Named<T>(AttributeData attribute,string name)=>attribute.NamedArguments.FirstOrDefault(argument=>argument.Key==name).Value.Value is T value?value:default;
}
