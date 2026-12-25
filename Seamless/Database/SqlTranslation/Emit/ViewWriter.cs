using System.Text;
namespace Seamless.Database.SqlTranslation;
/// <summary>訳したビューの列。</summary>
public sealed record ViewColumn(string Name,string CSharpName,SqlTypeDescriptor Type,string CSharpType);
/// <summary>
/// 1つのビューを訳した結果。訳せたときは、行の型(<see cref="RowTypeSource"/>)と、
/// 読み取りの入口への拡張プロパティ(<see cref="MemberSource"/>)を持つ。訳せなければ診断だけを持つ。
/// </summary>
public sealed record ViewTranslation(string Schema,string Name,string? RowType,string? RowTypeSource,string? MemberSource,IReadOnlyList<ViewColumn> Columns,IReadOnlyList<TranslationDiagnostic> Diagnostics){
    /// <summary>訳せたか(未対応の診断が無いか)。</summary>
    public bool Succeeded=>this.MemberSource is not null&&this.Diagnostics.All(static diagnostic=>diagnostic.Severity!=TranslationSeverity.Unsupported);
}
/// <summary>ビューの行の型と、読み取りの入口の決まった形。</summary>
internal sealed record ViewShape(string Schema,string Name,string TypeName,string RowType,string RowTypeSource,IReadOnlyList<ViewColumn> Columns);
/// <summary>束縛済みのビューから、行の型と読み取りの入口の C# を書く。どの製品の SQL から訳したビューでも同じ。</summary>
internal sealed class ViewWriter(TranslationCatalog catalog){
    /// <summary>行の型(record struct)が持つメンバーと重なるため、列の名前に使えない名前。</summary>
    internal static IReadOnlyList<string> RowMembers{get;}=["Equals","GetHashCode","ToString","PrintMembers","Deconstruct",SqlColumnDeclarations.Field];
    /// <param name="columnNames">ビューの列の名前。空の名前は、呼び出す側が先に断る。</param>
    internal ViewShape Shape(string schema,string name,BoundQuery bound,IReadOnlyList<string> columnNames,bool useClrResultTypes){
        var items=bound.Items;
        // 名前は取込の生成器と同じ規則で付ける。目録にこのビューがあれば、その名前と行の型を使う。
        var schemaName=catalog.SchemaIdentifier(schema);
        var typeName=CSharpNames.Identifier(name);
        var rowType=$"global::{catalog.RootNamespace}.Views.{schemaName}.{typeName}";
        // ほかの定義は、目録の列の名前でこのビューの行を読む。行の型にも同じ名前を付ける。
        var known=catalog.Find(schema,name) is{IsView:true} relation?relation:null;
        if(known is not null){
            typeName=known.Access[(known.Access.LastIndexOf('.')+1)..];
            rowType=known.RowType;
        }
        var names=new CSharpNameScope();
        names.Reserve(typeName);
        foreach(var member in RowMembers){names.Reserve(member);}
        var declared=known?.Columns.ToDictionary(static column=>column.Name,static column=>column.CSharpName,StringComparer.OrdinalIgnoreCase);
        var columns=new List<ViewColumn>();
        for(var index=0;index<items.Count;index++){
            var columnName=columnNames[index];
            var unique=declared?.GetValueOrDefault(columnName)??names.Get(columnName);
            var type=items[index].Expression.Type;
            if(SqlTypeRules.IsNull(type)){
                type=SqlTypeRules.Int;
            }
            var csharpType=useClrResultTypes?type.Name switch{
                "xml"=>"global::Seamless.Database.SqlXmlValue?",
                "money"=>"global::Seamless.Database.SqlServer.Types.Money?",
                "smallmoney"=>"global::Seamless.Database.SqlServer.Types.SmallMoney?",
                _=>CSharpEmitter.OutputType(type)
            }:CSharpEmitter.OutputType(type);
            columns.Add(new(columnName,unique,type,csharpType));
        }
        var declarations=new StringBuilder();
        for(var index=0;index<columns.Count;index++){
            var column=columns[index];
            if(column.Type.Name is "smallint" or "tinyint" or "int" or "bigint" or "uniqueidentifier" or "hierarchyid" or "geometry" or "geography"){continue;}
            if(useClrResultTypes&&(UsesClrResultType(column.Type)||bound is BoundSelect&&items[index].Expression is BoundCall{
                Method:"global::Seamless.Database.SqlServer.Functions.XmlFunctions.DecimalValue"})){continue;}
            SqlColumnDeclarations.Append(declarations,column.CSharpName,new(column.Type.Length??-1,column.Type.Name){
                Precision=column.Type.Precision??-1,Scale=column.Type.Scale??-1
            },"    ");
        }
        var rowSource=$"public readonly record struct {typeName}({string.Join(",",columns.Select(static column=>
            // [名前] 列の SQL の名前は識別子。違うときだけ SqlName で持つ。
            (column.CSharpName.TrimStart('@')==column.Name?"":$"[property:global::Seamless.Database.SqlName({CSharpNames.String(column.Name)})]")+
            (column.Type.Collation is{} collation&&SqlTypeRules.IsString(column.Type)
                ?$"[property:global::Seamless.Database.Collation({CSharpNames.String(collation)})]":"")+
            $"{column.CSharpType} {column.CSharpName}"))})"+
            (declarations.Length==0?";":$"{{\ninternal static readonly global::Seamless.Database.TableColumnRule[] {SqlColumnDeclarations.Field}=[\n{declarations}];\n}}");
        return new(schema,name,typeName,rowType,rowSource,columns);
    }
    /// <param name="asSet">行が重ならないと証明できて、ISet を返すか。重なりうるときは IEnumerable を返す。</param>
    internal ViewTranslation Write(ViewShape shape,string expression,bool asSet,IReadOnlyList<TranslationDiagnostic> diagnostics){
        // [名前] ビューの名前はプロパティ名、スキーマは受け手(<スキーマ>.IReader)。SQL の名前が違うときだけ SqlName で持つ。
        var sqlName=shape.TypeName.TrimStart('@')==shape.Name?"":$"[global::Seamless.Database.SqlName({CSharpNames.String(shape.Name)})]";
        var rows="global::System.Collections.Generic.IEnumerable";
        if(asSet){rows="global::Seamless.Collections.ISet";}
        var member=$"{sqlName}public {rows}<{shape.RowType}> {shape.TypeName}=>{expression};";
        return new(shape.Schema,shape.Name,shape.RowType,shape.RowTypeSource,member,shape.Columns,diagnostics);
    }
    private static bool UsesClrResultType(SqlTypeDescriptor type)=>type.Name switch{
        "bit" or "date" or "real" or "nchar" or "nvarchar" or "datetime" or "smalldatetime" or "xml" or "money" or "smallmoney"=>true,
        "float"=>type.Precision is null or 53,
        "time" or "datetime2" or "datetimeoffset"=>type.Scale is null or 7,
        "varbinary"=>type.Length is null or -1,
        _=>false
    };
    /// <summary>訳したビューをまとめて1つの C# ファイルにする。訳せなかったものは含めない。</summary>
    /// <param name="textRules">文字の比べ方の型も、このファイルに入れるか。ビューだけを組み立てるときに使う。</param>
    public string SourceFile(IEnumerable<ViewTranslation> translations,bool textRules=false){
        var succeeded=translations.Where(static translation=>translation.Succeeded).ToList();
        var builder=new StringBuilder();
        builder.Append("#nullable enable\n#pragma warning disable CS8981\n");
        foreach(var schema in succeeded.GroupBy(translation=>catalog.SchemaIdentifier(translation.Schema))){
            builder.Append($"\nnamespace {catalog.RootNamespace}.Views.{schema.Key}{{\n");
            foreach(var translation in schema){
                builder.Append("    ").Append(translation.RowTypeSource).Append('\n');
            }
            builder.Append("}\n");
        }
        var extensionNamespace=catalog.UseNamespaceReaders?"Extensions":"Queries";
        builder.Append($"\nnamespace {catalog.RootNamespace}.{extensionNamespace}{{\n    using global::Seamless.Linq;\n");
        if(catalog.UseNamespaceReaders){builder.Append("    using global::System.Linq;\n");}
        if(!catalog.UseNamespaceReaders&&catalog.ScalarRoutines.Count!=0){
            builder.Append($"    using global::{catalog.RootNamespace}.Functions;\n");
        }
        foreach(var schema in succeeded.GroupBy(static translation=>translation.Schema,StringComparer.OrdinalIgnoreCase)){
            var extensionClass=catalog.SchemaIdentifier(schema.Key)+(catalog.UseNamespaceReaders?"":"Views");
            builder.Append($"    public static partial class {extensionClass}{{\n");
            builder.Append($"        extension({catalog.ReaderType(schema.Key)} q){{\n");
            foreach(var translation in schema){
                builder.Append("            ").Append(translation.MemberSource).Append('\n');
            }
            builder.Append("        }\n    }\n");
        }
        builder.Append("}\n");
        if(textRules){builder.Append(TextRuleSource.Create(catalog.RootNamespace,catalog.DatabaseCollation,[builder.ToString()]));}
        return builder.ToString();
    }
}
