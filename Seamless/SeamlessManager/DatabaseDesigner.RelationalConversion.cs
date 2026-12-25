using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shared.Database.Generation;

namespace Seamless.Management;

internal sealed record RelationalTableConversion(string Source,string[] Relations,string[] Notes,string? UnsupportedReason){
    internal string[] RetainedColumns{get;init;}=[];
    internal string[] KeyColumns{get;init;}=[];
    internal IReadOnlyDictionary<string,string> OptionalRelations{get;init;}=new Dictionary<string,string>();
    internal string? QueryProjection{get;init;}
}
internal sealed record RelationalConversionDraft(Definition Definition,RelationalTableConversion[] Tables);

public static partial class DatabaseDesigner{
    private sealed record RelationColumn(string Name,string SqlName,ITypeSymbol Type,bool Key,bool Optional);
    private sealed record ConvertedRelation(string Schema,string Name,string SqlName,RelationColumn[] Columns,string? Parent=null);
    private const string EmployeeDepartmentView="HumanResources.vEmployeeDepartment";
    private const string EmployeeTable="HumanResources.Employee";

    // 定義のシンボルだけを使い、元 DB を開かずに空の変換先を作る。
    internal static RelationalConversionDraft ConvertRelations(Definition source,string targetId,string targetName){
        var target=EmptyManagedDatabase(targetId,targetName);
        var compilation=Compilation(source);
        // Manager の SDK ビルドと同じ NULL 注釈の既定値を使う。個別の #nullable 指定は優先される。
        compilation=compilation.WithOptions(compilation.Options.WithNullableContextOptions(NullableContextOptions.Enable));
        var properties=TableProperties(Container(compilation,source),includeKeyless:true);
        var needsEmployeeProjection=QueryMembers(compilation,Container(compilation,source),Schemas(source)).Any(query=>query.Path==EmployeeDepartmentView);
        var names=properties.SelectMany(item=>new[]{item.Key,QualifyRelation(SplitRelation(item.Key).Schema,DatabaseSqlNames.TableName(item.Value))})
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var output=new List<ConvertedRelation>();
        var report=new List<RelationalTableConversion>();
        foreach(var (path,property) in properties.OrderBy(item=>item.Key,StringComparer.Ordinal)){
            var (schema,name)=SplitRelation(path);
            var row=(INamedTypeSymbol)((INamedTypeSymbol)property.Type).TypeArguments[^1];
            var columns=Columns(row).Select(column=>ReadRelationColumn(compilation,column)).ToArray();
            var problem=RelationTableProblem(compilation,property,row,columns,schema,name);
            if(problem is not null){
                if(needsEmployeeProjection&&path==EmployeeTable&&
                    columns.Where(column=>column.Key).Select(column=>column.Name).SequenceEqual(["BusinessEntityID"])&&
                    columns.Where(column=>column.Name is "BusinessEntityID" or "JobTitle").ToArray() is {Length:2} projection&&
                    RelationTableProblem(compilation,property,row,projection,schema,name) is null){
                    var projectedName=ReserveRelationName(names,schema,name+"_vEmployeeDepartment_Source");
                    var projectedPath=QualifyRelation(schema,projectedName);
                    output.Add(new(schema,projectedName,projectedName,projection));
                    report.Add(new(path,[projectedPath],["vEmployeeDepartment が使う社員IDと職名をリレーションに射影"],problem){
                        QueryProjection=projectedPath,KeyColumns=["BusinessEntityID"],
                        RetainedColumns=projection.Select(column=>column.Name).ToArray()
                    });
                }else{
                    report.Add(new(path,[],[],problem));
                }
                continue;
            }

            var notes=new List<string>();
            var relations=new List<string>{path};
            var keys=columns.Where(column=>column.Key).ToArray();
            var optionalRelations=new Dictionary<string,string>(StringComparer.Ordinal);
            output.Add(new(schema,name,DatabaseSqlNames.TableName(property),columns.Where(column=>!column.Optional).ToArray()));
            foreach(var column in columns.Where(column=>column.Optional)){
                var auxiliary=ReserveRelationName(names,schema,name+"_"+column.Name);
                output.Add(new(schema,auxiliary,auxiliary,[..keys,column with{Optional=false}],name));
                relations.Add(QualifyRelation(schema,auxiliary));
                optionalRelations.Add(column.Name,relations[^1]);
                notes.Add($"NULL 許容列 {column.SqlName} は {relations[^1]} に分離");
            }
            AddPlainTypeNotes(row,notes);
            var features=ReadRelationConversionFeatures(compilation,row,properties.Values);
            if(features.Count>0){notes.Add("変換先で外す元の表の機能: "+string.Join("、",features));}
            report.Add(new(path,relations.ToArray(),notes.ToArray(),null){
                RetainedColumns=columns.Where(column=>!column.Optional).Select(column=>column.Name).ToArray(),
                KeyColumns=keys.Select(column=>column.Name).ToArray(),OptionalRelations=optionalRelations
            });
        }
        if(output.Count>0){
            var file=target.Source.Files[0];
            var database=SyntaxFactory.ParseCompilationUnit(file.Text).Members.OfType<NamespaceDeclarationSyntax>().Single();
            var edit=AppendMember(database,FormatCompactSource(WriteRelations(output)));
            var content="#nullable enable\n"+file.Text.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text);
            target=target with{Source=target.Source with{Files=[file with{Text=content}]}};
        }
        return new(target,report.ToArray());
    }

    private static RelationColumn ReadRelationColumn(Compilation compilation,IPropertySymbol column){
        var type=column.Type;
        var optional=column.NullableAnnotation==NullableAnnotation.Annotated;
        if(type is INamedTypeSymbol named&&type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){
            optional=true;
            type=named.TypeArguments[0];
        }
        if(type.ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit"){type=compilation.GetSpecialType(SpecialType.System_Boolean);}
        // 長さや桁を決めた型は、元 DB 固有の型を型引数に持つ。変換先は標準の型で持つ。
        if(IsFixedText(type)||IsSchemaXml(type)){type=compilation.GetSpecialType(SpecialType.System_String);}
        if(IsFixedDecimal(type)){type=compilation.GetSpecialType(SpecialType.System_Decimal);}
        var key=column.GetAttributes().Any(attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.KeyAttribute");
        return new(column.Name,DatabaseSqlNames.Of(column),type.WithNullableAnnotation(NullableAnnotation.NotAnnotated),key,optional);
    }

    private static string? RelationTableProblem(Compilation compilation,IPropertySymbol property,INamedTypeSymbol row,RelationColumn[] columns,string schema,string name){
        if(schema.Contains('.')||name=="Database"||schema=="Database"){return "生成できないスキーマ名または表名です。";}
        if(!columns.Any(column=>column.Key)){return "列で宣言した主キーを確認できません。";}
        if(columns.Any(column=>column.Key&&column.Optional)){return "元の主キーに NULL 許容列があります。";}
        if(!IsGeneratedTable(property)&&property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax syntax&&
            !PartialTableDeclaration(syntax)&&(TableGetter(syntax)?.ArgumentList.Arguments.FirstOrDefault()?.Expression is not Microsoft.CodeAnalysis.CSharp.Syntax.SimpleLambdaExpressionSyntax selector||
                !IsKeySelector(selector,columns.Where(column=>column.Key).Select(column=>column.Name).ToArray()))){
            return "表のキー選択を宣言上の主キーと照合できません。";
        }
        var incompatible=columns.FirstOrDefault(column=>!RelationColumnType(compilation,column.Type));
        if(incompatible is not null){return $"列 {incompatible.SqlName} の型 {TypeName(incompatible.Type)} は変換先の Relation に使えません。";}
        if(Columns(row).Any(column=>column.Type.SpecialType==SpecialType.System_String&&column.NullableAnnotation==NullableAnnotation.None)){
            return "文字列列の NULL 許容性を確認できません。";
        }
        return null;
    }

    private static bool IsFixedText(ITypeSymbol? type)=>type?.OriginalDefinition.ToDisplayString()=="Seamless.Collections.FixedText<TBuffer>";
    private static bool IsFixedDecimal(ITypeSymbol? type)=>type?.OriginalDefinition.ToDisplayString()=="Seamless.Database.SqlServer.Types.FixedDecimal<TFormat>";

    private static bool IsSchemaXml(ITypeSymbol? type)=>type?.OriginalDefinition.ToDisplayString()
        is "Seamless.Database.SqlXmlContent<TSchema>" or "Seamless.Database.SqlXmlDocument<TSchema>";

    // 標準の型で持つと外れる検査を、変更点として出す。
    private static void AddPlainTypeNotes(INamedTypeSymbol row,List<string> notes){
        var columns=Columns(row).Select(column=>(Name:DatabaseSqlNames.Of(column),Type:ValueType(column.Type),Length:DatabaseSqlNames.DeclaredTextLength(column))).ToArray();
        var sized=columns.Where(column=>column.Length is not null||IsFixedText(column.Type)||IsFixedDecimal(column.Type)).Select(column=>column.Name).ToArray();
        if(sized.Length>0){notes.Add("長さと桁の上限を外す列: "+string.Join("、",sized));}
        var xml=columns.Where(column=>IsSchemaXml(column.Type)).Select(column=>column.Name).ToArray();
        if(xml.Length>0){notes.Add("XML を文字列で持ち、XML の検査を外す列: "+string.Join("、",xml));}
    }

    private static bool RelationColumnType(Compilation compilation,ITypeSymbol type){
        if(type.SpecialType==SpecialType.System_String){return true;}
        if(type is not INamedTypeSymbol named||!type.IsUnmanagedType||named.IsGenericType){return false;}
        // 新しい DB の参照に含まれない元 DB 固有型を持ち込まない。
        return !SymbolEqualityComparer.Default.Equals(compilation.Assembly,named.ContainingAssembly)&&
            (named.SpecialType!=SpecialType.None||named.ContainingNamespace.ToDisplayString() is "System" or "Seamless.Database.SqlServer.Types");
    }

    private static SortedSet<string> ReadRelationConversionFeatures(Compilation compilation,INamedTypeSymbol row,IEnumerable<IPropertySymbol> tables){
        var features=new SortedSet<string>(StringComparer.Ordinal);
        if(DatabaseSqlNames.SqlTableRules(row,compilation,tables) is{} json){
            using var document=global::System.Text.Json.JsonDocument.Parse(json);
            foreach(var item in document.RootElement.EnumerateArray()){
                var kind=item.GetProperty("Kind").GetString();
                if(kind is not null and not "PrimaryKey"){features.Add(kind);}
            }
        }
        if(DatabaseSqlNames.ForeignKeys(row).Keys.Length>0){features.Add("外部キー");}
        return features;
    }

    private static string WriteRelations(IEnumerable<ConvertedRelation> tables){
        var code=new StringBuilder("namespace Relations{\n");
        foreach(var group in tables.GroupBy(table=>table.Schema,StringComparer.Ordinal)){
            if(group.Key.Length>0){code.Append("namespace @").Append(group.Key).AppendLine("{");}
            foreach(var table in group){
                WriteRelationSqlName(code,table.Name,table.SqlName);
                code.Append("    public partial struct @").Append(table.Name).AppendLine("{");
                foreach(var column in table.Columns){
                    code.Append("        ");
                    if(column.Key){code.Append("[global::Seamless.Database.Key] ");}
                    if(column.Key&&table.Parent is{} parent){
                        code.Append("[global::Seamless.Database.ForeignKey<@").Append(parent).Append(">(nameof(@")
                            .Append(parent).Append(".@").Append(column.Name).Append("))] ");
                    }
                    WriteRelationSqlName(code,column.Name,column.SqlName);
                    code.Append("public partial ").Append(TypeName(column.Type)).Append(" @").Append(column.Name).AppendLine("{get;}");
                }
                code.AppendLine("    }");
            }
            if(group.Key.Length>0){code.AppendLine("}");}
        }
        code.AppendLine("}");
        return code.ToString();
    }

    private static void WriteRelationSqlName(StringBuilder code,string name,string sqlName){
        if(name!=sqlName){code.Append("[global::Seamless.Database.SqlName(").Append(Literal(sqlName)).Append(")] ");}
    }

    private static string ReserveRelationName(HashSet<string> names,string schema,string basis){
        var name=basis;
        for(var suffix=2;!names.Add(QualifyRelation(schema,name));suffix++){name=basis+"_"+suffix.ToString(global::System.Globalization.CultureInfo.InvariantCulture);}
        return name;
    }

    private static (string Schema,string Name) SplitRelation(string path){
        var index=path.LastIndexOf('.');
        if(index<0){return ("",path);}
        return (path[..index],path[(index+1)..]);
    }

    private static string QualifyRelation(string schema,string name)=>schema.Length==0?name:schema+"."+name;
}
