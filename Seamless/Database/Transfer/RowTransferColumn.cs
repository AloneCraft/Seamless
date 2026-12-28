using System.Text.Json.Serialization;
using Seamless.Collections;
using Seamless.Database.SqlServer.Functions;
using Seamless.Execution;
namespace Seamless.Database.Transfer;
/// <summary>
/// 書き出しの目録の、列1つ。番号は宣言した順に1から数え、行の中もこの順に書く。値1つだけの行（<c>Set&lt;string&gt;</c> など）は、名前が空の列1つになる。
/// 集合（<see cref="FieldSet{T}"/>）の要素のように、中のバイトがまだ .NET の並びに頼る列があるので、型の説明のほかに、決まった値を書いた見本も比べる。
/// </summary>
/// <param name="Samples">見本の値を書いたバイト。書けない値は null。登録した変換で書く型（SQL Server 固有の型など）を含む列は、形が変換の名前で決まるので、見本を持たない。</param>
internal sealed record RowTransferColumn(int Id,string Name,string Type,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]string?[]? Samples=null){
    /// <summary>行の型の列。書き出す形が決まっていない型があれば <see cref="NotSupportedException"/>。</summary>
    internal static RowTransferColumn[] Describe(string table,Type row){
        var codecs=SqlServerUdtBinary.CreateRegistry();
        if(IsValue(codecs,row)){
            return [Describe(codecs,"",row,1,Refuse(()=>codecs.DescribeValue(row),$"表 {table}"))];
        }else{
        }
        var fields=RowSamples.Fields(row).ToArray();
        var columns=new RowTransferColumn[fields.Length];
        for(var i=0;i<fields.Length;i++){
            var name=RowSamples.ColumnName(fields[i]);
            columns[i]=Describe(codecs,name,fields[i].FieldType,i+1,Refuse(()=>codecs.DescribeValue(fields[i].FieldType),$"表 {table} の列 {name}"));
        }
        // 列どうしの組み合わせや、行の型そのものが理由のときは、ここで見つかる
        _=Refuse(()=>codecs.DescribeValue(row),$"表 {table}");
        return columns;
    }
    /// <summary>行の全体が1つの値か。列に分けて書かないので、中の列を目録に並べない。</summary>
    private static bool IsValue(CodecRegistry codecs,Type row)=>
        codecs.HasCodec(row)||!row.IsValueType||row.IsEnum||FieldTypes.IsSystem(row)&&!RowSamples.IsTuple(row);
    private static string Refuse(Func<string> describe,string place){
        try{
            return describe();
        }catch(CodecUnavailableException error){
            throw new NotSupportedException($"{place} には、書き出す形が決まっていない型があります。{error.Message}",error);
        }
    }
    private static RowTransferColumn Describe(CodecRegistry codecs,string name,Type value,int id,string type){
        var column=new RowTransferColumn(id,name,type);
        if(type.Contains("|custom:",StringComparison.Ordinal)){
            return column;
        }else{
        }
        var samples=new string?[RowSamples.Count];
        for(var i=0;i<samples.Length;i++){
            try{
                samples[i]=Convert.ToHexString(codecs.EncodeValue(value,RowSamples.Create(value,i)));
            }catch(Exception error) when(error is not OutOfMemoryException){
                // 利用者の変換が受け付けない値は、「書き出せない」と記録する。別の版で書き出せるようになっても、違いとして見つかる
                samples[i]=null;
            }
        }
        return column with{Samples=samples};
    }
    /// <summary>書き出した列と、取り込む表の列が同じかを確かめる。版と定義を同時に変えないので、名前の違いも断る。</summary>
    internal static void Check(string table,Type row,RowTransferColumn[] saved){
        var current=Describe(table,row);
        if(saved.Length!=current.Length){
            throw new InvalidDataException($"表 {table} の列の数が違います。書き出しは {saved.Length} 列、取り込む表は {current.Length} 列です。");
        }else{
        }
        var codecs=SqlServerUdtBinary.CreateRegistry();
        Type[] types=[row];
        if(!IsValue(codecs,row)){
            types=[..RowSamples.Fields(row).Select(static field=>field.FieldType)];
        }else{
        }
        for(var i=0;i<saved.Length;i++){
            if(saved[i] with{Samples=null}!=current[i] with{Samples=null}){
                throw new InvalidDataException($"表 {table} の列が違います。書き出しは {saved[i].Id} 番の {saved[i].Name}（{saved[i].Type}）、取り込む表は {current[i].Id} 番の {current[i].Name}（{current[i].Type}）です。");
            }else if(!SameSamples(codecs,types[i],saved[i].Samples,current[i].Samples)){
                throw new InvalidDataException($"表 {table} の列 {current[i].Name} の値を書く形が、書き出したときと違います。書き出した版と同じ Seamless と .NET で取り込んでください。");
            }else{
            }
        }
    }
    private static bool SameSamples(CodecRegistry codecs,Type type,string?[]? saved,string?[]? current){
        if(saved is null||current is null){
            return saved is null&&current is null;
        }else{
            return saved.Length==current.Length&&saved.Zip(current).All(pair=>SameSample(codecs,type,pair.First,pair.Second));
        }
    }
    private static bool SameSample(CodecRegistry codecs,Type type,string? saved,string? current){
        if(saved==current){
            return true;
        }else if(saved is null||current is null||saved.Length!=current.Length){
            return false;
        }else{
        }
        try{
            // MemoryPack で書く集合の要素は、構造体のすき間も書く。すき間の中身は決まっていないので、読んだ値が同じなら同じ形とみなす
            return RowSamples.Same(codecs.DecodeValue(type,Convert.FromHexString(saved)),codecs.DecodeValue(type,Convert.FromHexString(current)));
        }catch(Exception error) when(error is not OutOfMemoryException){
            return false;
        }
    }
}
