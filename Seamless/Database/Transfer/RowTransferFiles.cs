using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text.Encodings.Web;
using System.Text.Json;
namespace Seamless.Database.Transfer;
/// <summary>書き出したときの .NET の大きい版と時刻と、どの DB のどの版かを示す文。</summary>
internal sealed record RowTransferSource(int Dotnet,DateTimeOffset SavedAt,string Receipt);
/// <summary>表1つ。<paramref name="Check"/> は、行ごとの検査用の数の和。</summary>
internal sealed record RowTransferTable(string Name,string File,RowTransferColumn[] Columns,long Rows,string Check);
/// <summary>書き出しの目録。人も読める JSON にする。</summary>
internal sealed record RowTransferManifest(int ExportFormat,RowTransferSource Source,RowTransferTable[] Tables){
    internal const string FileName="manifest.json";
    private static readonly JsonSerializerOptions Options=new(JsonSerializerDefaults.Web){
        WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,RespectNullableAnnotations=true,RespectRequiredConstructorParameters=true
    };
    /// <summary>行のファイルの名前。表の名前はファイル名に使えない文字を含むことがあるので、番号にする。</summary>
    internal static string TableFile(int index)=>$"table-{(index+1).ToString("D4",CultureInfo.InvariantCulture)}.rows";
    internal static string CheckText(UInt128 check)=>check.ToString("X32",CultureInfo.InvariantCulture);
    internal void Write(string directory){
        using var file=new FileStream(Path.Combine(directory,FileName),FileMode.CreateNew,FileAccess.Write,FileShare.None);
        JsonSerializer.Serialize(file,this,Options);
        file.Flush(true);
    }
    internal static RowTransferManifest Read(string directory){
        var path=Path.Combine(directory,FileName);
        if(!File.Exists(path)){
            throw new InvalidDataException($"書き出しの目録がありません。書き出しが途中で止まったか、この形で書き出せない古い版の実行ファイルを使っています。場所: {path}");
        }else{
        }
        try{
            using var json=JsonDocument.Parse(File.ReadAllBytes(path));
            // 違う番号の目録は中の形も違うので、番号を先に見る
            if(!json.RootElement.TryGetProperty("exportFormat",out var format)||!format.TryGetInt32(out var number)){
                throw new InvalidDataException($"書き出しの目録に、形式の番号がありません。場所: {path}");
            }else if(number!=RowTransfer.ExportFormat){
                throw new InvalidDataException($"書き出しの形式は {number} ですが、この版が読める形式は {RowTransfer.ExportFormat} です。場所: {path}");
            }else{
            }
            var manifest=json.Deserialize<RowTransferManifest>(Options)!;
            for(var i=0;i<manifest.Tables.Length;i++){
                if(manifest.Tables[i].File!=TableFile(i)){
                    throw new InvalidDataException($"書き出しの目録の、行のファイルの名前が正しくありません。場所: {path}");
                }else{
                }
            }
            return manifest;
        }catch(Exception error) when(error is JsonException or InvalidOperationException){
            throw new InvalidDataException($"書き出しの目録を読めません。場所: {path}",error);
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
internal sealed class RowFileWriter:IDisposable{
    private readonly FileStream file;
    internal long Rows{get;private set;}
    internal UInt128 Check{get;private set;}
    internal RowFileWriter(string path,int index){
        this.file=new(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,1<<16);
        this.file.Write(RowFile.Header(index));
    }
    internal void Write(string table,ReadOnlySpan<byte> row){
        if(row.Length>RowFile.MaximumRowBytes){
            throw new NotSupportedException($"表 {table} に 64 MiB を超える行があります。書き出せる行は 64 MiB までです。");
        }else{
        }
        Span<byte> length=stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length,row.Length);
        this.file.Write(length);
        this.file.Write(row);
        this.Rows++;
        this.Check=RowFile.Add(this.Check,row);
    }
    internal void Complete(){
        Span<byte> end=stackalloc byte[sizeof(int)+RowFile.TrailerBytes];
        BinaryPrimitives.WriteInt32LittleEndian(end,RowFile.EndMark);
        BinaryPrimitives.WriteInt64LittleEndian(end[4..],this.Rows);
        BinaryPrimitives.WriteUInt128LittleEndian(end[12..],this.Check);
        this.file.Write(end);
        this.file.Flush(true);
    }
    public void Dispose()=>this.file.Dispose();
}
/// <summary>行のファイルを先頭から1回読む。ファイルは閉じない。</summary>
internal sealed class RowFileReader{
    private readonly FileStream file;
    private readonly string table;
    private byte[] buffer=[];
    private bool ended;
    private UInt128 check;
    /// <summary>今までに読んだ行の数。</summary>
    internal long Rows{get;private set;}
    internal RowFileReader(FileStream file,string table,int index){
        this.file=file;
        this.table=table;
        file.Position=0;
        if(!this.Take(RowFile.HeaderBytes).SequenceEqual(RowFile.Header(index))){
            throw new InvalidDataException($"表 {table} の行のファイルの先頭が正しくありません。");
        }else{
        }
    }
    /// <summary>次の行の値。中身は、次に読むまで使える。終わりでは、件数と和を確かめて false を返す。</summary>
    internal bool Read(out ReadOnlySpan<byte> row){
        var length=BinaryPrimitives.ReadInt32LittleEndian(this.Take(sizeof(int)));
        if(length==RowFile.EndMark){
            this.End();
            row=default;
            return false;
        }else if(length<0||length>RowFile.MaximumRowBytes){
            throw new InvalidDataException($"表 {this.table} の {this.Rows+1} 行目の長さが正しくありません。");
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
        if(this.file.Position!=this.file.Length){
            throw new InvalidDataException($"表 {this.table} の行のファイルの後ろに、余分なデータがあります。");
        }else{
            this.ended=true;
        }
    }
    /// <summary>終わりまで読んだことと、目録の件数と和を確かめる。</summary>
    internal void CheckEnd(long rows,string check){
        if(!this.ended){
            throw new InvalidOperationException($"表 {this.table} の行を、終わりまで読んでいません。");
        }else{
        }
        this.CheckCount(rows,"目録");
        if(RowTransferManifest.CheckText(this.check)!=check){
            throw this.WrongSum("目録");
        }else{
        }
    }
    private void CheckCount(long rows,string place){
        if(rows!=this.Rows){
            throw new InvalidDataException($"表 {this.table} の件数が違います。{place}では {rows} 行、読んだのは {this.Rows} 行です。");
        }else{
        }
    }
    private void CheckSum(UInt128 sum,string place){
        if(sum!=this.check){
            throw this.WrongSum(place);
        }else{
        }
    }
    private InvalidDataException WrongSum(string place)=>new($"表 {this.table} の検査用の数の和が、{place}と違います。行が壊れています。");
    private ReadOnlySpan<byte> Take(int length){
        if(length>this.file.Length-this.file.Position){
            throw new InvalidDataException($"表 {this.table} の行のファイルが途中で切れています。読めたのは {this.Rows} 行です。");
        }else if(this.buffer.Length<length){
            this.buffer=new byte[Math.Max(length,Math.Min(this.buffer.Length*2,RowFile.MaximumRowBytes))];
        }else{
        }
        this.file.ReadExactly(this.buffer,0,length);
        return this.buffer.AsSpan(0,length);
    }
}
