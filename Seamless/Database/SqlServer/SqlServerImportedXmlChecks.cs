using System.Reflection;
using System.Runtime.CompilerServices;
using global::System.Xml;
using global::System.Xml.Schema;
using Seamless.Database.Query;

namespace Seamless.Database.SqlServer;

internal static class SqlServerImportedXmlChecks{
    private static readonly ConditionalWeakTable<Assembly,Dictionary<(string Schema,string Name),Lazy<XmlSchemaSet>>> Collections=new();
    private static readonly ConditionalWeakTable<Type,Lazy<XmlSchemaSet>> SchemaValidators=new();

    internal static XmlSchemaSet Compile(string definition){
        var schemas=new XmlSchemaSet{XmlResolver=null};
        using var text=new StringReader(definition);
        using var reader=XmlReader.Create(text,new XmlReaderSettings{
            ConformanceLevel=ConformanceLevel.Fragment,DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null
        });
        while(reader.Read()){
            if(reader.MoveToContent()==XmlNodeType.None){break;}
            if(!reader.IsStartElement("schema",XmlSchema.Namespace)){
                throw new XmlSchemaException("XML スキーマコレクションに xs:schema 以外の内容があります。");
            }
            using var schema=reader.ReadSubtree();
            schemas.Add(XmlSchema.Read(schema,null)!);
        }
        if(schemas.Count==0){throw new XmlSchemaException("XML スキーマコレクションにスキーマがありません。");}
        schemas.Compile();
        return schemas;
    }

    internal static class For<TRow>{
        private static readonly (string Name,Func<TRow,object?> Read,SqlColumnDefinition Column,Type? SchemaType)[] Columns=typeof(TRow)
            .GetProperties(BindingFlags.Public|BindingFlags.Instance)
            .Select(static property=>(Property:property,Column:SqlColumnDeclarations.Read(property)))
            .Where(static entry=>entry.Column?.XmlSchemaCollectionName is not null)
            .Select(static entry=>(DatabaseNames.Of(entry.Property),RowGetters<TRow>.Of(entry.Property.Name),entry.Column!,SchemaXml.Binding(entry.Property.PropertyType)?.Schema)).ToArray();

        internal static Action<TRow>? Connect(string tableName,Action<TRow>? checks){
            if(Columns.Length==0){return checks;}
            return row=>{
                foreach(var (name,read,column,schemaType) in Columns){
                    var value=read(row);
                    if(value is null){continue;}
                    var schema=column.XmlSchemaCollectionSchema??"dbo";
                    var collection=column.XmlSchemaCollectionName!;
                    try{
                        var set=GetValidator(schemaType,schema,collection);
                        var xml=value switch{
                            SqlXmlValue typed=>typed.ToString(),
                            ISchemaXmlValue typed=>typed.Value.ToString(),
                            string text=>text,
                            _=>throw new XmlSchemaException("XML 列の値を読み取れません。")
                        };
                        Validate(xml,set.Value,column.IsXmlDocument);
                    }catch(Exception error)when(error is XmlException or XmlSchemaException){
                        throw new SqlQueryException($"{tableName}.{name}: XML スキーマ {schema}.{collection} による検証に失敗しました。{error.Message}");
                    }
                }
                checks?.Invoke(row);
            };
        }

        private static Lazy<XmlSchemaSet> GetValidator(Type? schemaType,string schema,string collection){
            if(schemaType is not null){
                return SchemaValidators.GetValue(schemaType,static type=>new(()=>Compile(SchemaXml.ReadCollection(type).Definition)));
            }
            var schemas=Collections.GetValue(typeof(TRow).Assembly,static assembly=>
                SchemaXml.ReadCollections(assembly).ToDictionary(
                    static item=>(item.Schema,item.Name),
                    static item=>new Lazy<XmlSchemaSet>(()=>Compile(item.Definition))));
            if(schemas.TryGetValue((schema,collection),out var set)){return set;}
            throw new XmlSchemaException("取り込んだ XML スキーマコレクションの定義がありません。");
        }
    }

    private static void Validate(string xml,XmlSchemaSet schemas,bool document){
        using var text=new StringReader(xml);
        using var reader=XmlReader.Create(text,new XmlReaderSettings{
            ConformanceLevel=document?ConformanceLevel.Document:ConformanceLevel.Fragment,
            DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,ValidationType=ValidationType.Schema,Schemas=schemas
        });
        while(reader.Read()){
            if(reader.Depth==0&&reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA){
                throw new XmlSchemaException("型付き XML の最上位にはテキストを含められません。");
            }
            if(reader.NodeType==XmlNodeType.Element&&reader.Depth==0&&
                !schemas.GlobalElements.Contains(new XmlQualifiedName(reader.LocalName,reader.NamespaceURI))){
                throw new XmlSchemaException($"要素 '{reader.Name}'（名前空間 '{reader.NamespaceURI}'）がスキーマで宣言されていません。");
            }
        }
    }
}
