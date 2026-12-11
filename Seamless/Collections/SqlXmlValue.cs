using System.IO;
using System.Xml;
using MemoryPack;

namespace Seamless.Database;

/// <summary>SQL の XML 文書または断片を表す値。</summary>
public readonly record struct SqlXmlValue:IMemoryPackable<SqlXmlValue>{
    static SqlXmlValue()=>MemoryPackFormatterProvider.Register<SqlXmlValue>();

    public SqlXmlValue(string value){
        using var text=new StringReader(value);
        using var reader=XmlReader.Create(text,new XmlReaderSettings{
            ConformanceLevel=ConformanceLevel.Auto,DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null
        });
        while(reader.Read()){}
        this.Value=value;
    }

    public string Value{get;}
    public static SqlXmlValue? FromText(string? value)=>value is null?null:new SqlXmlValue(value);
    public static string? ToText(SqlXmlValue? value)=>value.HasValue?value.Value.Value??"":null;
    public override string ToString()=>this.Value??"";

    static void IMemoryPackFormatterRegister.RegisterFormatter(){
        if(!MemoryPackFormatterProvider.IsRegistered<SqlXmlValue>()){
            MemoryPackFormatterProvider.Register(new global::MemoryPack.Formatters.MemoryPackableFormatter<SqlXmlValue>());
        }
    }

    static void IMemoryPackable<SqlXmlValue>.Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer,scoped ref SqlXmlValue value)
        =>writer.WriteString(value.Value);

    static void IMemoryPackable<SqlXmlValue>.Deserialize(ref MemoryPackReader reader,scoped ref SqlXmlValue value)
        =>value=reader.ReadString() is{} text?new(text):default;
}
