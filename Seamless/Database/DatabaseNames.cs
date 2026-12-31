using System.Runtime.CompilerServices;
using System.Reflection;
namespace Seamless.Database;

/// <summary>行型に宣言した外部キー1本(実行時)。列は参照先のキーの順に並ぶ。</summary>
internal sealed record DatabaseForeignKey(string? Name,Type Referenced,PropertyInfo[] Columns,PropertyInfo[] ReferencedColumns,ForeignKeyAction OnDelete,ForeignKeyAction OnUpdate);

/// <summary>行型に宣言した副索引1つ(実行時)。</summary>
internal sealed record DatabaseIndex(string? Name,PropertyInfo Column,bool UseColumnCollation,int Order,bool IsUnique,bool IsDescending);

/// <summary>
/// 識別子と <see cref="SqlNameAttribute"/> から SQL の名前を決め、行型の <see cref="ForeignKeyAttribute{TReferenced}"/>・<see cref="IndexAttribute"/> を読む(実行時)。
/// リフレクションを使うので、DDL・目録・制約の組み立てなどのメタ情報の処理だけで使い、速さが必要な経路では使わない。
/// 属性は型ではなく完全名で読む(公開版の DB を別の読み込み先に読んだときも、同じ規則で読めるようにする)。
/// 生成器・コンパイラ側の同じ規則は Shared.Database.Generation.DatabaseSqlNames。
/// </summary>
internal static class DatabaseNames{
    // 公開世代の破棄後に、メタデータから読み込み先を保持しない。
    private static readonly ConditionalWeakTable<MemberInfo,string> 名前=new();
    /// <summary>SQL の名前。<see cref="SqlNameAttribute"/> があればその名前、無ければ識別子。</summary>
    public static string Of(MemberInfo member)=>名前.GetValue(member,static item=>Explicit(item)??item.Name);
    public static string ContainerOf(Type type){
        if(type.Name==nameof(DatabaseContainer)&&type.Namespace is{} ns){return ns[(ns.LastIndexOf('.')+1)..];}
        return type.Name;
    }
    /// <summary>表のスキーマ名。スキーマ型の中の表ならスキーマ型の名前、Container の直下なら空。</summary>
    public static string SchemaOf(DatabaseTableDeclaration table)=>table.Access.Length>1?Of(table.Access[^2].PropertyType):"";
    /// <summary>
    /// 表の名前。表のプロパティの <see cref="SqlNameAttribute"/>、無ければ行型の <see cref="SqlNameAttribute"/>、無ければプロパティ名。
    /// (生成器が作る表のプロパティは行型の SqlName を写す。手で書いた partial の表のプロパティには写らないので行型も見る。)
    /// </summary>
    public static string TableOf(DatabaseTableDeclaration table)=>TableOf(table.Property);
    /// <inheritdoc cref="TableOf(DatabaseTableDeclaration)"/>
    public static string TableOf(PropertyInfo table)=>Explicit(table)
        ??(table.PropertyType.IsGenericType?Explicit(table.PropertyType.GenericTypeArguments[^1]):null)??table.Name;
    private static string? Explicit(MemberInfo member)=>Data(member,"Seamless.Database.SqlNameAttribute").FirstOrDefault()?.ConstructorArguments[0].Value as string;
    private static readonly ConditionalWeakTable<Type,Dictionary<Type,(string Schema,string Name)?>> 表の名前=new();
    /// <summary>行型を持つ表が1つのときだけ SQL の名前を返す。Container の直下は dbo。</summary>
    public static (string Schema,string Name)? SqlTableOf(Type database,Type row)=>
        表の名前.GetValue(database,表名を集める).GetValueOrDefault(row);

    private static Dictionary<Type,(string Schema,string Name)?> 表名を集める(Type database){
        var names=new Dictionary<Type,(string Schema,string Name)?>();
        foreach(var table in DatabaseTableDeclaration.ReadStoredCollections(database)){
            var row=table.Property.PropertyType.GenericTypeArguments[^1];
            if(!names.TryAdd(row,null)){names[row]=null;continue;}
            var schema=SchemaOf(table);
            names[row]=(schema.Length==0?"dbo":schema,TableOf(table));
        }
        return names;
    }
    /// <summary>
    /// 拡張の受け手(生成したスキーマ別 IReader・I&lt;スキーマ&gt;Transaction)が表すスキーマの SQL の名前。
    /// Container の直下の IReader・ITransaction は dbo。受け手の型でなければ null。
    /// </summary>
    public static string? ReceiverSchema(Type receiver){
        if(receiver.Name=="IReader"){
            if(ReaderDatabase(receiver) is not{} database){return null;}
            if(receiver.DeclaringType==database||receiver.DeclaringType is null&&receiver.Namespace==database.Namespace){return "dbo";}
            var schemaPath=new Stack<string>();
            for(var owner=receiver.DeclaringType;owner is not null&&owner.DeclaringType!=database;owner=owner.DeclaringType){schemaPath.Push(owner.Name);}
            if(schemaPath.Count==0&&receiver.Namespace is{} ns){
                var prefix=database.Namespace is{} root?root+".":"";
                if(!ns.StartsWith(prefix,StringComparison.Ordinal)){return null;}
                foreach(var part in ns[prefix.Length..].Split('.').Reverse()){schemaPath.Push(part);}
            }
            var schemaType=database;
            foreach(var part in schemaPath){
                if(schemaType.GetProperty(part,BindingFlags.Public|BindingFlags.Instance) is not{} property){return null;}
                schemaType=property.PropertyType;
            }
            return schemaType==database?null:Of(schemaType);
        }
        if(receiver.DeclaringType is not{} container){return null;}
        string? schema=null;
        foreach(var suffix in new[]{"Reader","Transaction"}){
            if(receiver.Name.Length>suffix.Length&&receiver.Name[0]=='I'&&receiver.Name.EndsWith(suffix,StringComparison.Ordinal)){
                schema=receiver.Name[1..^suffix.Length];
                break;
            }
        }
        if(schema is null){return null;}
        if(schema.Length==0){return "dbo";}
        var type=container.GetProperty(schema,BindingFlags.Public|BindingFlags.Instance)?.PropertyType
            ??container.Assembly.GetType(container.Namespace+".Schemas."+schema);
        return type is null?schema:Of(type);
    }
    internal static Type? ReaderDatabase(Type receiver)=>receiver is{IsInterface:true,Name:"IReader"}&&
        receiver.GetProperty("Database")?.PropertyType is{Name:"IReader",DeclaringType:{} owner}&&typeof(DatabaseContainer).IsAssignableFrom(owner)?owner:null;
    /// <summary>名前を明示していない外部キーの制約名。</summary>
    public static string ForeignKeyName(string child,string referenced,IEnumerable<string> columns)=>"FK_"+child+"_"+referenced+"_"+string.Join("_",columns);
    /// <summary>名前を明示していない索引の名前。</summary>
    public static string IndexName(string table,string column)=>"IX_"+table+"_"+column;
    /// <summary><see cref="KeyAttribute"/> を付けた列。明示位置があるときは位置順。</summary>
    public static PropertyInfo[] KeyColumns(Type row){
        var entries=Columns(row).Select(property=>(Property:property,Attribute:Data(property,"Seamless.Database.KeyAttribute").SingleOrDefault()))
            .Where(static item=>item.Attribute is not null).Select(static item=>(item.Property,
                Order:item.Attribute!.ConstructorArguments.FirstOrDefault().Value as int?)).ToArray();
        if(entries.Any(static item=>item.Order is not null)){
            Array.Sort(entries,static (left,right)=>Nullable.Compare(left.Order,right.Order));
            if(entries.Where((item,index)=>item.Order!=index).Any()){
                throw new InvalidDataException($"{row.FullName} の主キーには、すべての列に 0 から連続する重複しない位置を指定してください。");
            }
        }
        return entries.Select(static item=>item.Property).ToArray();
    }
    /// <summary>行型の <see cref="IndexAttribute"/>。</summary>
    public static DatabaseIndex[] Indexes(Type row)=>Columns(row).SelectMany(static column=>Data(column,"Seamless.Database.IndexAttribute")
        .Select(index=>new DatabaseIndex(Named<string>(index,"Name"),column,Named<bool>(index,"UseColumnCollation"),
            (int)index.ConstructorArguments[0].Value!,Named<bool>(index,"IsUnique"),Named<bool>(index,"IsDescending")))).ToArray();
    /// <summary>行型の外部キー。束ねられない宣言は <see cref="InvalidOperationException"/>(生成器が SDB015 で先に止める)。</summary>
    public static DatabaseForeignKey[] ForeignKeys(Type row){
        var result=new List<DatabaseForeignKey>();
        var entries=Columns(row).SelectMany(static column=>column.GetCustomAttributesData()
            .Where(static data=>data.AttributeType is{IsGenericType:true} type&&type.GetGenericTypeDefinition().FullName=="Seamless.Database.ForeignKeyAttribute`1")
            .Select(data=>(Column:column,Referenced:data.AttributeType.GetGenericArguments()[0],
                Target:data.ConstructorArguments.Count==0?null:data.ConstructorArguments[0].Value as string,Name:Named<string>(data,"Name"),Actions:data.NamedArguments))).ToArray();
        foreach(var byReferenced in entries.GroupBy(static entry=>entry.Referenced)){
            var keys=KeyColumns(byReferenced.Key);
            if(keys.Length==0){throw new InvalidOperationException("The referenced row has no [Key]: "+byReferenced.Key.FullName);}
            var groups=byReferenced.Where(static entry=>entry.Name is not null).GroupBy(static entry=>entry.Name,StringComparer.Ordinal)
                .Select(static group=>(group.Key,Items:group.Select(static entry=>(entry.Column,entry.Target)).ToArray())).ToList();
            var unnamed=byReferenced.Where(static entry=>entry.Name is null).Select(static entry=>(entry.Column,entry.Target)).ToArray();
            if(unnamed.Length>0){
                if(groups.Count>0){throw new InvalidOperationException("Name every foreign key to "+byReferenced.Key.FullName);}
                groups.Add((null,unnamed));
            }
            foreach(var (name,items) in groups){
                if(items.Length!=keys.Length||name is not null&&string.IsNullOrWhiteSpace(name)||items.Select(static item=>item.Column).Distinct().Count()!=items.Length){
                    throw new InvalidOperationException("Invalid foreign key group: "+row.FullName+"."+items[0].Column.Name);
                }
                var targets=items.Select((item,index)=>item.Target is null?keys[index]:keys.FirstOrDefault(key=>key.Name==item.Target)).ToArray();
                if(targets.Any(static target=>target is null)||targets.Distinct().Count()!=targets.Length){
                    throw new InvalidOperationException("The foreign key columns do not match the referenced key: "+row.FullName+"."+items[0].Column.Name);
                }
                var order=keys.Select(key=>Array.IndexOf(targets,key)).ToArray();
                var actions=byReferenced.Where(entry=>entry.Name==name).SelectMany(entry=>entry.Actions).ToArray();
                ForeignKeyAction Action(string member){
                    var values=actions.Where(pair=>pair.MemberName==member).Select(pair=>pair.TypedValue.Value).ToArray();
                    if(values.Length==0){return ForeignKeyAction.NoAction;}
                    if(values.Length!=1||values[0] is not int value||value is <0 or >2){
                        throw new InvalidOperationException("Invalid foreign key action: "+row.FullName+"."+member);
                    }
                    return (ForeignKeyAction)value;
                }
                result.Add(new(name,byReferenced.Key,order.Select(index=>items[index].Column).ToArray(),keys,Action("OnDelete"),Action("OnUpdate")));
            }
        }
        return result.ToArray();
    }
    private static IEnumerable<CustomAttributeData> Data(MemberInfo member,string fullName)=>member.GetCustomAttributesData().Where(data=>data.AttributeType.FullName==fullName);
    private static T? Named<T>(CustomAttributeData data,string name)=>data.NamedArguments.FirstOrDefault(argument=>argument.MemberName==name).TypedValue.Value is T value?value:default;
    private static IEnumerable<PropertyInfo> Columns(Type row)=>row.GetProperties(BindingFlags.Public|BindingFlags.Instance)
        .Where(static property=>property.GetIndexParameters().Length==0).OrderBy(static property=>property.MetadataToken);
}
