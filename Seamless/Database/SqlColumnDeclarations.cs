using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Shared.Database.Generation;

namespace Seamless.Database;

/// <summary>C# の値型だけでは決まらない SQL Server の列の表現。</summary>
public enum SqlColumnStorage{
    Inferred,Bit,TinyInt,SmallInt,Int,BigInt,Decimal,Numeric,Money,SmallMoney,Real,Float,
    Char,VarChar,Text,NChar,NVarChar,NText,SysName,Binary,VarBinary,Image,Timestamp,RowVersion,
    Geometry,Geography,HierarchyId,UniqueIdentifier,Date,Time,DateTime,SmallDateTime,DateTime2,DateTimeOffset,Xml
}

/// <summary>列の型から導けない幅・精度・保存方式を指定する。</summary>
public sealed record TableColumnRule(string Column){
    public SqlColumnStorage Storage{get;init;}
    public int Length{get;init;}=-1;
    public int Precision{get;init;}=-1;
    public int Scale{get;init;}=-1;
    public bool IsSynthetic{get;init;}
    public bool IsComputedPersisted{get;init;}
    public string? XmlSchema{get;init;}
    public string? XmlCollection{get;init;}
    public bool IsXmlDocument{get;init;}
}

// 行型の SQL 固有の列定義。通常の型と照合順序は行のプロパティから読む。
internal static class SqlColumnDeclarations{
    internal const string Field="ColumnRules";
    private static readonly ConditionalWeakTable<Type,Dictionary<string,TableColumnRule>> Rules=new();

    internal static SqlColumnDefinition? Read(MemberInfo member){
        if(member is PropertyInfo property&&SchemaXml.Binding(property.PropertyType) is{} xml){
            return new(SqlTypeName:"xml"){
                XmlSchemaCollectionSchema=SchemaXml.SchemaName(xml.Schema),
                XmlSchemaCollectionName=DatabaseNames.Of(xml.Schema),
                IsXmlDocument=xml.IsDocument
            };
        }
        if(member.DeclaringType is not{} row){return null;}
        var declaredLength=member.GetCustomAttribute<MaxLengthAttribute>()?.Length;
        var values=Rules.GetValue(row,static type=>{
            const BindingFlags flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.DeclaredOnly;
            if(type.GetField(Field,flags) is not{IsInitOnly:true} field||field.GetValue(null) is not TableColumnRule[] rules){return new(StringComparer.Ordinal);}
            return rules.ToDictionary(rule=>rule.Column,StringComparer.Ordinal);
        });
        if(!values.TryGetValue(member.Name,out var rule)){
            return declaredLength is{} length?new(length,Collation:member.GetCustomAttribute<CollationAttribute>()?.Name):null;
        }
        return new(declaredLength??rule.Length,StorageName(rule.Storage),member.GetCustomAttribute<CollationAttribute>()?.Name){
            Precision=rule.Precision,Scale=rule.Scale,IsSynthetic=rule.IsSynthetic,IsComputedPersisted=rule.IsComputedPersisted,
            XmlSchemaCollectionSchema=rule.XmlSchema,XmlSchemaCollectionName=rule.XmlCollection,IsXmlDocument=rule.IsXmlDocument
        };
    }

    internal static SqlColumnDefinition? Read(ISymbol? member,Microsoft.CodeAnalysis.Compilation compilation){
        if(member is null){return null;}
        if(member is IPropertySymbol property&&SchemaXml.Binding(property.Type) is{} xml){
            return new(SqlTypeName:"xml"){
                XmlSchemaCollectionSchema=xml.Schema.ContainingType is{} owner?DatabaseSqlNames.Of(owner):"dbo",
                XmlSchemaCollectionName=DatabaseSqlNames.Of(xml.Schema),
                IsXmlDocument=xml.IsDocument
            };
        }
        var collation=member.GetAttributes().FirstOrDefault(attribute=>attribute.AttributeClass?.ToDisplayString()==typeof(CollationAttribute).FullName)
            ?.ConstructorArguments[0].Value as string;
        var declaredLength=DatabaseSqlNames.DeclaredTextLength(member);
        if(member.ContainingType is{} row&&DatabaseSqlNames.ReadColumnRules(row,compilation).TryGetValue(member.Name,out var rule)){
            return new(declaredLength??rule.Length,StorageName((SqlColumnStorage)rule.Storage),collation){
                Precision=rule.Precision,Scale=rule.Scale,IsSynthetic=rule.IsSynthetic,IsComputedPersisted=rule.IsComputedPersisted,
                XmlSchemaCollectionSchema=rule.XmlSchema,XmlSchemaCollectionName=rule.XmlCollection,IsXmlDocument=rule.IsXmlDocument
            };
        }
        if(declaredLength is null&&collation is null){return null;}
        return new(declaredLength??-1,Collation:collation);
    }

    internal static void Append(StringBuilder builder,string name,SqlColumnDefinition column,string indent){
        var fields=new List<string>();
        if(column.SqlTypeName is{} storage){
            if(!Enum.TryParse<SqlColumnStorage>(storage,true,out var kind)||!Enum.IsDefined(kind)||kind==SqlColumnStorage.Inferred){
                throw new NotSupportedException($"列 {name} の型 {storage} を C# の列宣言に変換できません。");
            }
            fields.Add("Storage=global::Seamless.Database.SqlColumnStorage."+kind);
        }
        if(column.MaximumLength>=0){fields.Add("Length="+column.MaximumLength.ToString(CultureInfo.InvariantCulture));}
        if(column.Precision>=0){fields.Add("Precision="+column.Precision.ToString(CultureInfo.InvariantCulture));}
        if(column.Scale>=0){fields.Add("Scale="+column.Scale.ToString(CultureInfo.InvariantCulture));}
        if(column.IsSynthetic){fields.Add("IsSynthetic=true");}
        if(column.IsComputedPersisted){fields.Add("IsComputedPersisted=true");}
        if(column.XmlSchemaCollectionSchema is{} schema){fields.Add("XmlSchema="+Literal(schema));}
        if(column.XmlSchemaCollectionName is{} collection){fields.Add("XmlCollection="+Literal(collection));}
        if(column.IsXmlDocument){fields.Add("IsXmlDocument=true");}
        var options=fields.Count==0?string.Empty:$"{{{string.Join(",",fields)}}}";
        builder.AppendLine($"{indent}new(nameof({name})){options},");
    }

    private static string? StorageName(SqlColumnStorage storage){
        if(!Enum.IsDefined(storage)){throw new InvalidDataException("列の保存方式が正しくありません。");}
        return storage==SqlColumnStorage.Inferred?null:storage.ToString().ToLowerInvariant();
    }

    private static string Literal(string value)=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value,true);
}

internal sealed record SqlColumnDefinition(int MaximumLength=-1,string? SqlTypeName=null,string? Collation=null){
    internal int Precision{get;init;}=-1;
    internal int Scale{get;init;}=-1;
    internal bool IsSynthetic{get;init;}
    internal bool IsComputedPersisted{get;init;}
    internal string? XmlSchemaCollectionSchema{get;init;}
    internal string? XmlSchemaCollectionName{get;init;}
    internal bool IsXmlDocument{get;init;}
}
