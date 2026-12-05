using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
namespace Shared.Database.Generation;

/// <summary>行型に宣言した外部キー1本。列は参照先のキーの順に並ぶ。</summary>
internal sealed record DeclaredForeignKey(string? Name,INamedTypeSymbol Referenced,ImmutableArray<IPropertySymbol> Columns,ImmutableArray<IPropertySymbol> ReferencedColumns);

/// <summary>行型に宣言した副索引1つ。</summary>
internal sealed record DeclaredIndex(string? Name,IPropertySymbol Column,bool UseColumnCollation);

/// <summary>
/// 識別子と <c>[SqlName]</c> から SQL の名前を決め、行型の <c>[ForeignKey&lt;T&gt;]</c>・<c>[Index]</c> を読む(生成器・コンパイラ用)。
/// 実行時の同じ規則は Seamless.Database.DatabaseSqlNames。
/// </summary>
internal static class DatabaseSqlNames{
    public const string SqlNameAttribute="Seamless.Database.SqlNameAttribute";
    public const string KeyAttribute="Seamless.Database.KeyAttribute";
    public const string ForeignKeyAttribute="Seamless.Database.ForeignKeyAttribute";
    public const string IndexAttribute="Seamless.Database.IndexAttribute";
    /// <summary>SQL の名前。<c>[SqlName]</c> があればその名前、無ければ識別子。</summary>
    public static string Of(ISymbol symbol)=>symbol.GetAttributes().FirstOrDefault(static attribute=>attribute.AttributeClass?.ToDisplayString()==SqlNameAttribute)
        ?.ConstructorArguments.FirstOrDefault().Value as string??symbol.Name;
    /// <summary>
    /// 拡張の受け手(生成した I&lt;スキーマ&gt;Reader・I&lt;スキーマ&gt;Transaction)が表すスキーマの SQL の名前。
    /// Container の直下の IReader・ITransaction は dbo。受け手の型でなければ null。
    /// </summary>
    public static string? ReceiverSchema(ITypeSymbol receiver){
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
    /// <summary><c>[Key]</c> を付けた列。書いた順。</summary>
    public static ImmutableArray<IPropertySymbol> KeyColumns(INamedTypeSymbol row)=>Columns(row)
        .Where(static property=>property.GetAttributes().Any(static attribute=>attribute.AttributeClass?.ToDisplayString()==KeyAttribute)).ToImmutableArray();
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
                Target:attribute.ConstructorArguments.FirstOrDefault().Value as string,Name:Named<string>(attribute,"Name")))).ToArray();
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
            if(referencedKeys.Length==1){groups.AddRange(unnamed.Select(static item=>((string?)null,new[]{item})));}
            else if(unnamed.Length>0){groups.Add((null,unnamed));}
            foreach(var (name,items) in groups){
                if(items.Length!=referencedKeys.Length){
                    errors.Add((items[0].Column,referencedKeys.Length==1
                        ?$"参照先 {referenced.Name} のキーは1列です。同じ Name の列は1本だけにしてください。"
                        :$"参照先 {referenced.Name} のキーは{referencedKeys.Length}列です。外部キー1本の列をそろえ、2組以上なら Name= で組を分けてください。"));
                    continue;
                }
                var targets=items.Select(item=>item.Target is null&&referencedKeys.Length==1?referencedKeys[0]
                    :referencedKeys.FirstOrDefault(key=>key.Name==item.Target)).ToArray();
                var missing=Array.FindIndex(targets,static target=>target is null);
                if(missing>=0){
                    errors.Add((items[missing].Column,items[missing].Target is null
                        ?$"参照先 {referenced.Name} のキーは複数列です。指す列を nameof({referenced.Name}.列) で書いてください。"
                        :$"{items[missing].Target} は参照先 {referenced.Name} のキーの列ではありません。"));
                    continue;
                }
                if(targets.Distinct(SymbolEqualityComparer.Default).Count()!=targets.Length){
                    errors.Add((items[0].Column,$"参照先 {referenced.Name} の同じキーの列を2回指しています。Name= で組を分けてください。"));
                    continue;
                }
                var order=referencedKeys.Select(key=>Array.FindIndex(targets,target=>SymbolEqualityComparer.Default.Equals(target,key))).ToArray();
                keys.Add(new(name,referenced,order.Select(index=>items[index].Column).ToImmutableArray(),referencedKeys));
            }
        }
        return (keys.ToImmutable(),errors.ToImmutable());
    }
    private static IEnumerable<IPropertySymbol> Columns(INamedTypeSymbol row)=>row.GetMembers().OfType<IPropertySymbol>()
        .Where(static property=>!property.IsStatic&&!property.IsIndexer&&property.PartialDefinitionPart is null);
    private static T? Named<T>(AttributeData attribute,string name)=>attribute.NamedArguments.FirstOrDefault(argument=>argument.Key==name).Value.Value is T value?value:default;
}
