using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Seamless.Database.Transfer;
/// <summary>書き出したときの .NET の大きい版と時刻と、どの DB のどの版かを示す文。</summary>
internal sealed record RowTransferSource(int Dotnet,DateTimeOffset SavedAt,string Receipt);
/// <summary>行を持つ物の種類。キーの有無と、取引を通すかどうかが違う表は、同じ表とみなさない。</summary>
internal enum RowTransferKind{KeyedTable,Table,KeyedSet,Set,RuntimeCatalog,RuntimeRows}
/// <summary>表1つ。<paramref name="Check"/> は、行ごとの検査用の数の和。パイプでは、行を読むまで分からないので null で、行の終わりの和だけを使う。</summary>
internal sealed record RowTransferTable(string Name,RowTransferKind Kind,string File,RowTransferColumn[] Columns,long Rows,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]string? Check=null);
/// <summary>番号の列で、いちばん後に採番した番号。取り消した取引で使った番号も含むので、行からは求められない。1度も採番していなければ null。</summary>
internal sealed record RowTransferIdentity(string Schema,string Table,string Column,decimal? Last);
/// <summary>書き出しの目録。人も読める JSON にする。</summary>
internal sealed record RowTransferManifest(int ExportFormat,RowTransferSource Source,RowTransferTable[] Tables,RowTransferIdentity[] Identities){
    internal const string FileName="manifest.json";
    private static readonly JsonSerializerOptions Options=new(JsonSerializerDefaults.Web){
        WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,RespectNullableAnnotations=true,RespectRequiredConstructorParameters=true,
        Converters={new JsonStringEnumConverter(JsonNamingPolicy.CamelCase,allowIntegerValues:false)}
    };
    /// <summary>行のファイルの名前。表の名前はファイル名に使えない文字を含むことがあるので、番号にする。</summary>
    internal static string TableFile(int index)=>$"table-{(index+1).ToString("D4",CultureInfo.InvariantCulture)}.rows";
    internal static string CheckText(UInt128 check)=>check.ToString("X32",CultureInfo.InvariantCulture);
    internal void Write(string directory){
        using var file=new FileStream(Path.Combine(directory,FileName),FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(this.ToBytes());
        file.Flush(true);
    }
    internal byte[] ToBytes()=>JsonSerializer.SerializeToUtf8Bytes(this,Options);
    /// <summary>書き出した時刻のほかが同じか。書き出す側を起動し直したときに、同じ DB を読んでいることを確かめる。</summary>
    internal bool IsSameSource(RowTransferManifest other)=>
        (this with{Source=this.Source with{SavedAt=default}}).ToBytes().AsSpan().SequenceEqual((other with{Source=other.Source with{SavedAt=default}}).ToBytes());
    internal static RowTransferManifest Read(string directory){
        var path=Path.Combine(directory,FileName);
        if(!File.Exists(path)){
            throw new InvalidDataException($"書き出しの目録がありません。書き出しが途中で止まったか、この形で書き出せない古い版の実行ファイルを使っています。場所: {path}");
        }else{
        }
        var manifest=Parse(File.ReadAllBytes(path),path);
        if(manifest.Tables.Any(static table=>table.Check is null)){
            throw new InvalidDataException($"書き出しの目録に、行の検査用の数の和がありません。場所: {path}");
        }else{
            return manifest;
        }
    }
    internal static RowTransferManifest Parse(byte[] bytes,string place){
        try{
            using var json=JsonDocument.Parse(bytes);
            // 違う番号の目録は中の形も違うので、番号を先に見る
            if(!json.RootElement.TryGetProperty("exportFormat",out var format)||!format.TryGetInt32(out var number)){
                throw new InvalidDataException($"書き出しの目録に、形式の番号がありません。場所: {place}");
            }else if(number!=RowTransfer.ExportFormat){
                throw new InvalidDataException($"書き出しの形式は {number} ですが、この版が読める形式は {RowTransfer.ExportFormat} です。場所: {place}");
            }else{
            }
            var manifest=json.Deserialize<RowTransferManifest>(Options)!;
            for(var i=0;i<manifest.Tables.Length;i++){
                if(manifest.Tables[i].File!=TableFile(i)){
                    throw new InvalidDataException($"書き出しの目録の、行のファイルの名前が正しくありません。場所: {place}");
                }else{
                }
            }
            return manifest;
        }catch(Exception error) when(error is JsonException or InvalidOperationException){
            throw new InvalidDataException($"書き出しの目録を読めません。場所: {place}",error);
        }
    }
}
/// <summary>
/// 表1つの行のファイル。先頭16バイトに、印、書き出しの形式の番号、表の番号。次に、行ごとの長さ（4バイト）と値。
/// 終わりは、長さの代わりの -1、件数（8バイト）、検査用の数の和（16バイト）。数はどれも下の桁から書く。
/// 検査用の数は、値のバイトの XxHash128。足し算なので、行の順番が変わっても和は同じになる。
/// </summary>
internal static class RowFile{
    internal const int HeaderBytes=16;
    internal const int TrailerBytes=24;
    internal const int EndMark=-1;
    internal const int MaximumRowBytes=64*1024*1024;
    internal static byte[] Header(int index){
        var header=new byte[HeaderBytes];
        "SEAMROWS"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8),RowTransfer.ExportFormat);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12),index+1);
        return header;
    }
    internal static UInt128 Add(UInt128 check,ReadOnlySpan<byte> row)=>unchecked(check+XxHash128.HashToUInt128(row));
}
/// <summary>表1つの行を書く。渡された先は閉じない。</summary>
internal sealed class RowFileWriter{
    private readonly Stream output;
    internal long Rows{get;private set;}
    internal UInt128 Check{get;private set;}
    internal RowFileWriter(Stream output,int index){
        this.output=output;
        output.Write(RowFile.Header(index));
    }
    internal void Write(string table,ReadOnlySpan<byte> row){
        if(row.Length>RowFile.MaximumRowBytes){
            throw new NotSupportedException($"表 {table} に 64 MiB を超える行があります。書き出せる行は 64 MiB までです。");
        }else{
        }
        Span<byte> length=stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length,row.Length);
        this.output.Write(length);
        this.output.Write(row);
        this.Rows++;
        this.Check=RowFile.Add(this.Check,row);
    }
    internal void Complete(){
        Span<byte> end=stackalloc byte[sizeof(int)+RowFile.TrailerBytes];
        BinaryPrimitives.WriteInt32LittleEndian(end,RowFile.EndMark);
        BinaryPrimitives.WriteInt64LittleEndian(end[4..],this.Rows);
        BinaryPrimitives.WriteUInt128LittleEndian(end[12..],this.Check);
        this.output.Write(end);
        this.output.Flush();
    }
}
/// <summary>表1つの行を先頭から1回読む。渡された元は閉じない。</summary>
/// <param name="isFile">表1つだけのファイルか。後ろに余分なデータがあれば断る。パイプでは、後ろに次の表が続く。</param>
internal sealed class RowFileReader(Stream input,string table,int index,bool isFile){
    private byte[] buffer=[];
    private bool started;
    private bool ended;
    private UInt128 check;
    /// <summary>今までに読んだ行の数。</summary>
    internal long Rows{get;private set;}
    /// <summary>受け取ったバイトが途中で切れたか、壊れていたか。行の値や、入れる側の理由で失敗したときは false。</summary>
    internal bool IsBroken{get;private set;}
    /// <summary>次の行の値。中身は、次に読むまで使える。終わりでは、件数と和を確かめて false を返す。</summary>
    internal bool Read(out ReadOnlySpan<byte> row){
        try{
            return this.ReadNext(out row);
        }catch{
            this.IsBroken=true;
            throw;
        }
    }
    private bool ReadNext(out ReadOnlySpan<byte> row){
        if(!this.started){
            if(!this.Take(RowFile.HeaderBytes).SequenceEqual(RowFile.Header(index))){
                throw new InvalidDataException($"表 {table} の行のファイルの先頭が正しくありません。");
            }else{
                this.started=true;
            }
        }else{
        }
        var length=BinaryPrimitives.ReadInt32LittleEndian(this.Take(sizeof(int)));
        if(length==RowFile.EndMark){
            this.End();
            row=default;
            return false;
        }else if(length<0||length>RowFile.MaximumRowBytes){
            throw new InvalidDataException($"表 {table} の {this.Rows+1} 行目の長さが正しくありません。");
        }else{
            row=this.Take(length);
            this.Rows++;
            this.check=RowFile.Add(this.check,row);
            return true;
        }
    }
    private void End(){
        var end=this.Take(RowFile.TrailerBytes);
        this.CheckCount(BinaryPrimitives.ReadInt64LittleEndian(end),"行のファイルの終わり");
        this.CheckSum(BinaryPrimitives.ReadUInt128LittleEndian(end[8..]),"行のファイルの終わり");
        if(isFile&&input.ReadByte()!=-1){
            throw new InvalidDataException($"表 {table} の行のファイルの後ろに、余分なデータがあります。");
        }else{
            this.ended=true;
        }
    }
    /// <summary>終わりまで読んだことと、目録の件数と和を確かめる。</summary>
    internal void CheckEnd(RowTransferTable expected){
        if(!this.ended){
            throw new InvalidOperationException($"表 {table} の行を、終わりまで読んでいません。");
        }else{
        }
        this.CheckCount(expected.Rows,"目録");
        if(expected.Check is not null&&RowTransferManifest.CheckText(this.check)!=expected.Check){
            throw this.WrongSum("目録");
        }else{
        }
    }
    private void CheckCount(long rows,string place){
        if(rows!=this.Rows){
            throw new InvalidDataException($"表 {table} の件数が違います。{place}では {rows} 行、読んだのは {this.Rows} 行です。");
        }else{
        }
    }
    private void CheckSum(UInt128 sum,string place){
        if(sum!=this.check){
            throw this.WrongSum(place);
        }else{
        }
    }
    private InvalidDataException WrongSum(string place)=>new($"表 {table} の検査用の数の和が、{place}と違います。行が壊れています。");
    private ReadOnlySpan<byte> Take(int length){
        if(this.buffer.Length<length){
            this.buffer=new byte[Math.Max(length,Math.Min(this.buffer.Length*2,RowFile.MaximumRowBytes))];
        }else{
        }
        if(input.ReadAtLeast(this.buffer.AsSpan(0,length),length,throwOnEndOfStream:false)!=length){
            throw new InvalidDataException($"表 {table} の行のファイルが途中で切れています。読めたのは {this.Rows} 行です。");
        }else{
            return this.buffer.AsSpan(0,length);
        }
    }
}
