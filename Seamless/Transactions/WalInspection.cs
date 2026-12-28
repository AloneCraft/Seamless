using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
namespace Seamless.Transactions;
/// <summary>
/// 閉じている DB の変更記録を、ファイルを変えずに読む。<see cref="WalFileDevice"/> は、開くだけで切れた末尾を直し、新しい区切りを作る。
/// 設定が分からなくても読めるように、区切りの大きさはファイルの先頭から求める。
/// </summary>
internal static class WalInspection{
    // WalFileDevice.NewSegment が書く先頭
    private const int HeaderPrefixBytes=68;
    private const int MetadataFormat=3;
    /// <summary>区切り1つの先頭に書いてある情報。</summary>
    private readonly record struct Segment(Guid WalId,int SectorBytes,long SegmentBytes,bool HasMetadataConsumer);
    /// <summary>書いた順の全部の記録。最後の区切りの、書き終えていない末尾は確定していないので含めない。フォルダーがなければ空。</summary>
    internal static IEnumerable<WalTransaction> Read(string directory){
        var files=Files(directory);
        foreach(var path in files){
            using var file=Open(path);
            var isLast=path==files[^1];
            if(isLast&&file.Length<HeaderPrefixBytes){
                yield break;
            }else{
            }
            var segment=ReadSegment(file,path);
            file.Position=segment.SectorBytes;
            while(file.Position<file.Length){
                if(ReadFrame(file,segment,isLast,path) is not {} frame){
                    yield break;
                }else if(BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4))!=2){
                    yield return WalFormat.Decode(frame,frame.Length);
                }else{
                }
            }
        }
    }
    /// <summary>監査の転記先を持つ変更記録なら、転記を確かめ終えた位置。転記先を持たなければ null。</summary>
    internal static long? ReadAcknowledged(string directory,string consumer,long lastLsn){
        var path=Files(directory).FirstOrDefault(static path=>new FileInfo(path).Length>=HeaderPrefixBytes);
        if(path is null){
            return null;
        }else{
        }
        using var file=Open(path);
        var segment=ReadSegment(file,path);
        if(!segment.HasMetadataConsumer){
            return null;
        }else if(!File.Exists(WalMetadataAcknowledgement.GetPath(directory))){
            return 0;
        }else{
            return WalMetadataAcknowledgement.Read(directory,segment.WalId,consumer,lastLsn,0);
        }
    }
    private static FileStream Open(string path)=>new(path,FileMode.Open,FileAccess.Read,FileShare.Read);
    private static string[] Files(string directory){
        if(!Directory.Exists(directory)){
            return [];
        }else{
            return [..Directory.EnumerateFiles(directory,"segment-*.wal").Order(StringComparer.Ordinal)];
        }
    }
    private static Segment ReadSegment(FileStream file,string path){
        var header=new byte[HeaderPrefixBytes];
        if(file.ReadAtLeast(header,header.Length,throwOnEndOfStream:false)!=header.Length){
            throw Broken(path);
        }else{
        }
        var span=header.AsSpan();
        var format=BinaryPrimitives.ReadInt32LittleEndian(span[8..]);
        var segment=new Segment(new(span[16..32]),BinaryPrimitives.ReadInt32LittleEndian(span[56..]),BinaryPrimitives.ReadInt64LittleEndian(span[60..]),format==MetadataFormat);
        if(!span[..8].SequenceEqual(Encoding.ASCII.GetBytes("SLWAL"+format.ToString("D3",CultureInfo.InvariantCulture)))||format is not (2 or MetadataFormat)||
            segment.WalId==Guid.Empty||segment.SectorBytes<HeaderPrefixBytes||segment.SectorBytes>file.Length||segment.SegmentBytes<segment.SectorBytes){
            throw Broken(path);
        }else{
            return segment;
        }
    }
    /// <summary>記録1つ。最後の区切りで、書き終えていなければ null。</summary>
    private static byte[]? ReadFrame(FileStream file,Segment segment,bool isLast,string path){
        var header=new byte[WalFormat.HeaderBytes];
        if(file.ReadAtLeast(header,header.Length,throwOnEndOfStream:false)!=header.Length){
            return Unfinished(isLast,path);
        }else{
        }
        var length=WalFormat.ReadHeader(header,(int)Math.Min(int.MaxValue,segment.SegmentBytes)).Length;
        if(length-header.Length>file.Length-file.Position){
            return Unfinished(isLast,path);
        }else{
        }
        var frame=new byte[length];
        header.CopyTo(frame,0);
        file.ReadExactly(frame.AsSpan(header.Length));
        WalFormat.CheckBody(frame);
        return frame;
    }
    private static byte[]? Unfinished(bool isLast,string path){
        if(isLast){
            return null;
        }else{
            throw Broken(path);
        }
    }
    private static InvalidDataException Broken(string path)=>new($"変更記録（WAL）を読めません。場所: {path}");
}
