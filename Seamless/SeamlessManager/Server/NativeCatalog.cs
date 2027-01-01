extern alias DatabaseModel;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Seamless.Database;
using DatabaseRowCollections=DatabaseModel::Shared.Database.Generation.DatabaseRowCollections;

namespace Seamless.Management.Server;

/// <summary>型の形だけを調べる。コンストラクター、getter、関数、属性のコードを呼び出さない。</summary>
internal static class NativeCatalog{
    /// <summary>目録の1件。AllowsDuplicates は、重なる行をそのまま返すビュー・テーブル関数(戻り値が IEnumerable&lt;行&gt;)。</summary>
    internal sealed record Item(CatalogObjectDetails Details,MethodInfo? QueryMethod=null,bool AllowsDuplicates=false);
    internal static IEnumerable<string> Schemas(Type type)=>SchemaPaths(type,"",new HashSet<Type>());
    private static IEnumerable<string> SchemaPaths(Type type,string prefix,HashSet<Type> ancestors){
        if(!ancestors.Add(type)){yield break;}try{
            foreach(var property in type.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(property=>property.GetIndexParameters().Length==0&&typeof(DatabaseSchema).IsAssignableFrom(property.PropertyType))){
                var path=prefix+property.Name;yield return path;foreach(var child in SchemaPaths(property.PropertyType,path+".",ancestors)){yield return child;}
            }
        }finally{ancestors.Remove(type);}
    }
    /// <summary>procedures が真なら、管理画面の一覧に出す手続きも返す。手続きは画面のクエリからは呼べないので、呼べる物だけを探す側では偽のままにする。</summary>
    internal static IEnumerable<Item> Read(Type type,DefinitionVersion? version,bool procedures=false){
        CSharpCompilation? source=null;
        if(version is not null){source=CSharpCompilation.Create("CatalogSource",version.Definition.Source.Files.Where(SourceEditor.IsCSharp).Select(file=>CSharpSyntaxTree.ParseText(file.Text,path:file.Path)),SourceEditor.PlatformReferences());}
        var tables=DatabaseTableDeclaration.ReadStoredCollections(type).GroupBy(static table=>table.Property.PropertyType.GetGenericArguments()[^1])
            .Where(static group=>group.Count()==1).ToDictionary(static group=>group.Key,static group=>group.Single());
        var items=Walk(type,"","",new HashSet<Type>(),source?.GetTypeByMetadataName(type.FullName!),version,tables).Concat(Queries(type,source,version,procedures));
        if(version is null){return items;}
        var files=version.Definition.Source.Files.Select((file,index)=>(file.Path,index)).ToDictionary(item=>item.Path,item=>item.index,StringComparer.Ordinal);
        return items.OrderBy(item=>item.Details.Source.Path is{} path?files.GetValueOrDefault(path,int.MaxValue):int.MaxValue)
            .ThenBy(item=>item.Details.Source.Start);
    }
    // ビュー・関数は、生成されたルートまたはスキーマの IReader への拡張メンバー。
    // 拡張メンバーは、受け手を先頭の引数にとる静的メソッド(プロパティは get_名前)として静的クラスへコンパイルされるので、その形から読む(呼び出さない)。
    // 種類の決め方は DB生成器(Shared/Database.Generation の CollectQueries)と同じで、行の集まりかは DatabaseRowCollections が決める。
    private static IEnumerable<Item> Queries(Type container,CSharpCompilation? source,DefinitionVersion? version,bool procedures){
        var prefixes=SchemaPaths(container,"",new HashSet<Type>()).Prepend("").ToArray();
        var interfaces=new Dictionary<Type,string>();
        // 書き込む手続きの受け手。コンテナの入れ子の ITransaction と I<スキーマ>Transaction で、名前の決め方は DB生成器の TransactionInterface と同じ。
        var transactions=new Dictionary<Type,string>();
        foreach(var prefix in prefixes){
            if(procedures&&container.GetNestedType("I"+prefix.Replace(".","",StringComparison.Ordinal)+"Transaction",BindingFlags.Public) is{IsInterface:true} transaction){
                transactions[transaction]=prefix.Length==0?"":prefix+".";
            }
            Type? owner=container;
            if(prefix.Length>0){
                owner=container.GetNestedType("Readers",BindingFlags.Public);
                foreach(var part in prefix.Split('.')){owner=owner?.GetNestedType(part,BindingFlags.Public);}
            }
            if(owner?.GetNestedType("IReader",BindingFlags.Public) is not{IsInterface:true} reader){continue;}
            var path=prefix.Length==0?"":prefix+".";
            interfaces[reader]=path;
            // コンテナ内の入口が継承している名前空間の入口を、同じスキーマに登録する。
            foreach(var sharedReader in reader.GetInterfaces().Where(item=>item.Name=="IReader")){interfaces[sharedReader]=path;}
        }
        if(interfaces.Count==0&&transactions.Count==0){yield break;}
        var extensions=source?.SyntaxTrees.SelectMany(tree=>tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Select(declaration=>source.GetSemanticModel(tree).GetDeclaredSymbol(declaration)))
            .OfType<INamedTypeSymbol>().SelectMany(type=>type.GetTypeMembers().Where(member=>member.IsExtension)).ToArray()??[];
        foreach(var type in container.Assembly.GetTypes().Where(type=>type.IsAbstract&&type.IsSealed&&!type.IsNested).OrderBy(type=>type.FullName,StringComparer.Ordinal)){
            foreach(var method in type.GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly).OrderBy(method=>method.Name,StringComparer.Ordinal)){
                var parameters=method.GetParameters();
                if(method.IsDefined(typeof(ProcedureAttribute),false)){
                    if(procedures&&ReadProcedure(type,method,parameters) is{} procedure){yield return procedure;}
                    continue;
                }
                if(method.ContainsGenericParameters||method.ReturnType==typeof(void)||parameters.Length==0||!interfaces.TryGetValue(parameters[0].ParameterType,out var prefix)){continue;}
                // 拡張プロパティの getter の実装は get_名前 という静的メソッドになる(特別な名前の印は付かない)。
                // 同じ静的クラスの拡張ブロックの印の型(入れ子の型)にその名前のプロパティがあるかで、プロパティの実装だと判断する。
                var property=method.Name.StartsWith("get_",StringComparison.Ordinal)&&parameters.Length==1
                    &&type.GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic).Any(nested=>nested.GetProperty(method.Name["get_".Length..],BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly) is not null);
                var memberName=property?method.Name["get_".Length..]:method.Name;
                var rows=DatabaseRowCollections.Read(method.ReturnType);
                string kind;
                if(property){kind=rows is null?"Property":"View";}
                else if(method.IsSpecialName||method.Name.StartsWith("get_",StringComparison.Ordinal)||method.Name.StartsWith("set_",StringComparison.Ordinal)){continue;}
                else{kind=rows is null?"ScalarFunction":"TableFunction";}
                var record=rows?.Row??method.ReturnType;
                var schema=prefix.TrimEnd('.');var id=prefix+memberName;
                var memberSymbol=extensions.Where(extension=>extension.ContainingType.ToDisplayString()==type.FullName?.Replace('+','.'))
                    .SelectMany(extension=>extension.GetMembers(memberName)).FirstOrDefault(member=>member is IPropertySymbol==property);
                var location=memberSymbol?.Locations.FirstOrDefault(item=>item.IsInSource);
                var catalogSource=new CatalogSource(version?.Definition.Id??"",version?.Version??0,version?.ArtifactHash??"",location?.SourceTree?.FilePath,location?.SourceSpan.Start??0,location?.SourceSpan.Length??0,location is not null);
                // [関係代数言語] .rel から訳したビュー・関数の目印。メソッドは実装の静的メソッドに、プロパティは印の型のプロパティに残る。
                var relational=method.IsDefined(typeof(RelationalDefinitionAttribute),false);
                if(property){
                    relational=type.GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic).Any(nested=>nested.GetProperty(memberName,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly)?.IsDefined(typeof(RelationalDefinitionAttribute),false)==true);
                }
                var descriptor=new CatalogObject(id,memberName,schema,kind,Display(record),null){UsesRelation=relational};
                if(kind is "ScalarFunction" or "TableFunction"){descriptor=descriptor with{ReturnType=Signature(method.ReturnParameter,new NullabilityInfoContext().Create(method.ReturnParameter))};}
                yield return new(new(descriptor,kind=="ScalarFunction"?[]:Fields(record),[],parameters.Skip(1).Select(parameter=>new CatalogField(parameter.Name??"",Display(parameter.ParameterType))).ToArray(),kind=="View"?null:Display(record),catalogSource,[]),method,rows?.AllowsDuplicates==true);
            }
        }
        // 手続きは、受け手を先頭の引数にとる静的メソッド。取り込んだ手続きは this 引数、手で書いた手続きは拡張ブロックで宣言する。
        Item? ReadProcedure(Type type,MethodInfo method,ParameterInfo[] parameters){
            if(method.ContainsGenericParameters||parameters.Length==0){return null;}
            if(!interfaces.TryGetValue(parameters[0].ParameterType,out var prefix)&&!transactions.TryGetValue(parameters[0].ParameterType,out prefix)){return null;}
            var symbol=source?.GetTypeByMetadataName(type.FullName!);
            var declaration=symbol?.GetTypeMembers().Where(static member=>member.IsExtension).Append(symbol).SelectMany(owner=>owner.GetMembers(method.Name)).OfType<IMethodSymbol>()
                .FirstOrDefault(member=>member.Locations.Any(static item=>item.IsInSource)&&member.GetAttributes().Any(static attribute=>attribute.AttributeClass?.Name is "ProcedureAttribute" or "Procedure"));
            var location=declaration?.Locations.FirstOrDefault(static item=>item.IsInSource);
            var catalogSource=new CatalogSource(version?.Definition.Id??"",version?.Version??0,version?.ArtifactHash??"",location?.SourceTree?.FilePath,location?.SourceSpan.Start??0,location?.SourceSpan.Length??0,location is not null);
            string? returned=null;
            var nullability=new NullabilityInfoContext();
            if(method.ReturnType!=typeof(void)){returned=Signature(method.ReturnParameter,nullability.Create(method.ReturnParameter));}
            CatalogViewSource? text=null;
            if(declaration?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is{} syntax){text=new(syntax.ToString(),null,null);}
            // 結果や取引を受け渡すための引数は、呼び出す側が渡す値ではない。
            var arguments=parameters.Skip(1).Where(static parameter=>!typeof(IProcedureOutput).IsAssignableFrom(parameter.ParameterType)&&!typeof(ISqlProcedureOutput).IsAssignableFrom(parameter.ParameterType))
                .Select(parameter=>new CatalogField(parameter.Name??"",Signature(parameter,nullability.Create(parameter))){
                    IsNullable=Nullable.GetUnderlyingType(parameter.ParameterType) is not null||!parameter.ParameterType.IsValueType&&nullability.Create(parameter).ReadState==NullabilityState.Nullable
                }).ToArray();
            return new(new(new CatalogObject(prefix+method.Name,DatabaseNames.Of(method),prefix.TrimEnd('.'),"StoredProcedure",""),[],[],arguments,returned,catalogSource,[]){ViewSource=text});
        }
    }
    private static IEnumerable<Item> Walk(Type type,string path,string schema,HashSet<Type> ancestors,INamedTypeSymbol? symbol,DefinitionVersion? version,IReadOnlyDictionary<Type,DatabaseTableDeclaration> tables){
        if(!ancestors.Add(type)){yield break;}
        try{
            foreach(var member in type.GetMembers(BindingFlags.Public|BindingFlags.Instance|BindingFlags.NonPublic).OrderBy(member=>member.Name,StringComparer.Ordinal)){
                Type? value=null;ParameterInfo[] parameters=[];
                if(member is PropertyInfo property&&property.GetIndexParameters().Length==0&&property.GetMethod is{} getter&&(getter.IsPublic||typeof(ManagementDatabase).IsAssignableFrom(type))){value=property.PropertyType;}
                else if(member is MethodInfo{IsPublic:true,IsSpecialName:false,ContainsGenericParameters:false} method){value=method.ReturnType;parameters=method.GetParameters();}
                if(value is null){continue;}
                var id=path+member.Name;var memberSymbol=symbol?.GetMembers(member.Name).FirstOrDefault();
                if(typeof(DatabaseSchema).IsAssignableFrom(value)){
                    foreach(var nested in Walk(value,id+".",id,ancestors,(memberSymbol as IPropertySymbol)?.Type as INamedTypeSymbol,version,tables)){yield return nested;}continue;
                }
                if(!value.IsGenericType){continue;}var generic=value.GetGenericTypeDefinition();string? kind=null;
                var usesRelation=generic==typeof(Relation<,>)||generic==typeof(Relation<>);
                if(generic==typeof(Table<,>)||generic==typeof(Table<>)||usesRelation){kind="Table";if(typeof(ManagementDatabase).IsAssignableFrom(type)){kind="SystemTable";}}
                else if(generic==typeof(StoredProcedure<>)){kind="StoredProcedure";}
                else if(generic.FullName=="Seamless.Database.System.SystemTable`2"){kind="SystemTable";}
                // 取引を通さない表(db.X)。行の一覧と編集はできるが、衝突は値の比較だけで見つける。
                else if(generic==typeof(Set<,>)||generic==typeof(Set<>)){kind="Set";}
                if(kind is null){continue;}
                // [名前] スキーマはスキーマ型、表は表のプロパティ(行型の SqlName を写したもの)の SQL の名前。
                var actualSchema=path.Length==0?schema:DatabaseNames.Of(type);var name=member is PropertyInfo table?DatabaseNames.TableOf(table):DatabaseNames.Of(member);
                var arguments=value.GetGenericArguments();var record=arguments[^1];var key=arguments.Length==2?arguments[0]:null;
                var location=memberSymbol?.Locations.FirstOrDefault(item=>item.IsInSource);
                if(location is null&&kind=="Table"&&record.FullName is{} recordName){
                    location=symbol?.ContainingAssembly.GetTypeByMetadataName(recordName)?.Locations.FirstOrDefault(item=>item.IsInSource);
                }
                var source=new CatalogSource(version?.Definition.Id??"",version?.Version??0,version?.ArtifactHash??"",location?.SourceTree?.FilePath,location?.SourceSpan.Start??0,location?.SourceSpan.Length??0,location is not null);
                var descriptor=new CatalogObject(id,name,actualSchema,kind,Display(record),key is null?null:Display(key)){UsesRelation=kind=="Table"&&usesRelation};
                // [外部キー/宣言] 行型の列に付けた [ForeignKey<参照先>]。設計器が書き換えるので、相手の表は C# の経路、列は C# のメンバー名で持つ。
                var relations=kind=="Table"?DatabaseNames.ForeignKeys(record).Where(relation=>tables.ContainsKey(relation.Referenced)).Select(relation=>new ForeignKeyDesign(
                    relation.Name??DatabaseNames.ForeignKeyName(name,DatabaseNames.TableOf(tables[relation.Referenced]),relation.Columns.Select(DatabaseNames.Of)),
                    tables[relation.Referenced].Path,relation.Columns.Select(static column=>column.Name).ToArray(),relation.ReferencedColumns.Select(static column=>column.Name).ToArray())).ToArray():[];
                yield return new(new(descriptor,kind is "ScalarFunction" or "StoredProcedure"?[]:Fields(record),key is null?[]:Fields(key),parameters.Select(parameter=>new CatalogField(parameter.Name??"",Display(parameter.ParameterType))).ToArray(),kind is "TableFunction" or "ScalarFunction" or "StoredProcedure"?Display(record):null,source,relations){
                    UsesRelation=kind=="Table"?usesRelation:null
                });
            }
        }finally{ancestors.Remove(type);}
    }
    // Tables と [Key] で書いた行の生成された Key(IRecord<キーの型> の Key)は列ではない(キーの型の列は行の同じ名前の列として並ぶ)。
    // 手で書いた IRecord<TKey> の行(取引を通さない表の行など)の Key は本物の列なので残す(判定は値の JSON 化と同じ)。
    private static bool IsRecordKey(Type type,PropertyInfo property)=>property.Name=="Key"&&GeneratedRecordShape.IsDeclaredRecord(type);
    // 空の値を持てるかは、値の JSON 化(RuntimeValueJson)と同じ規則で決める。
    private static CatalogField[] Fields(Type type){
        var nullability=new NullabilityInfoContext();
        return type.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(property=>property.GetIndexParameters().Length==0&&!IsRecordKey(type,property))
            .Select(property=>Field(property.Name,property.PropertyType,()=>nullability.Create(property)))
            .Concat(type.GetFields(BindingFlags.Public|BindingFlags.Instance).Select(field=>Field(field.Name,field.FieldType,()=>nullability.Create(field)))).ToArray();
        static CatalogField Field(string name,Type type,Func<System.Reflection.NullabilityInfo> read)=>new(name,Display(type)){
            IsNullable=type.IsValueType?Nullable.GetUnderlyingType(type) is not null:read().ReadState!=NullabilityState.NotNull
        };
    }
    private static string Display(Type type)=>type.FullName??type.ToString();
    // 一覧にそのまま出す型は、C# の書き方にする。名前空間は画面の側で落とす。
    private static string Signature(ParameterInfo parameter,System.Reflection.NullabilityInfo nullability){
        var type=parameter.ParameterType;
        if(!type.IsByRef){return Written(type,nullability);}
        return (parameter.IsOut?"out ":"ref ")+Written(type.GetElementType()!,nullability);
        static string Written(Type type,System.Reflection.NullabilityInfo? nullability){
            if(Nullable.GetUnderlyingType(type) is{} value){return Written(value,null)+"?";}
            var mark=!type.IsValueType&&nullability?.ReadState==NullabilityState.Nullable?"?":"";
            if(type.IsArray){return Written(type.GetElementType()!,nullability?.ElementType)+"[]"+mark;}
            if(!type.IsGenericType){return Display(type).Replace('+','.')+mark;}
            var name=Display(type.GetGenericTypeDefinition()).Replace('+','.');
            var arguments=type.GetGenericArguments().Select((argument,index)=>Written(argument,nullability?.GenericTypeArguments.ElementAtOrDefault(index)));
            return name[..name.IndexOf('`')]+"<"+string.Join(", ",arguments)+">"+mark;
        }
    }
}
