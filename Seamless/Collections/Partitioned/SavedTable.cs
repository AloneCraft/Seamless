using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>一覧に書く、1つの塊の情報。</summary>
/// <param name="Rows">不要な行を除いた行の数。</param>
/// <param name="File">行のファイルの番号。</param>
/// <param name="At">行のファイルの中の位置。</param>
/// <param name="Dead">不要な行の印。1つもなければ空。次の塊を読むまで使える。</param>
internal readonly record struct SavedBlock(int Partition,int Used,int Rows,long File,long At,ulong Hash,ReadOnlyMemory<ulong> Dead);
/// <summary>
/// 1つの表の、保存したファイルのフォルダー。行のファイル（rows-番号.dat）に塊を続けて置き、一覧のファイル（list-番号.dat）に、使う塊の場所と検査用の数を書く。
/// 保存するたびに新しい番号のファイルを作り、保存済みのファイルは書き換えない。新しい行のファイルには変わった塊だけを書き、一覧は前の行のファイルの塊も指す。
/// どの一覧を使うかは、ストアの目録に入る状態で決まる。
/// </summary>
/// <remarks>
/// 一覧は [先頭][塊の情報…][行のファイルの番号と長さ…][数と検査用の数] の順。1つの一覧から、番号の違う行のファイルを何本でも指せる。数はすべて下の桁から書く。
/// </remarks>
internal sealed class SavedTable(string directory,string kind,ResourceBudget budget,BlockFiles files):IDisposable{
    /// <summary>行のファイルと一覧の形式の番号。形を変えたら増やす。</summary>
    internal const int Format=1;
    private const string StateMark="seamless-partitioned";
    private const string RowsPrefix="rows-";
    private const string ListPrefix="list-";
    private const string Extension=".dat";
    private const int ListHeaderBytes=40;
    private const int EntryBytes=40;
    private const int FileEntryBytes=16;
    private const int TailBytes=32;
    private static ReadOnlySpan<byte> ListMark=>"SeamList"u8;
    /// <summary>ストアの目録に入る、1回の保存の状態。</summary>
    /// <param name="Length">一覧の長さ。</param>
    /// <param name="Hash">一覧の検査用の数。</param>
    /// <param name="Rows">表の件数。</param>
    /// <param name="Mixing">キーの混ぜ方の番号。</param>
    private sealed record State(string Mark,int Format,string Kind,string List,long Length,string Hash,long Rows,int Mixing);
    /// <summary>1回の保存。</summary>
    internal sealed class Save(string state,long number,ResourceReservation disk):IDisposable{
        /// <summary>ストアの目録に入る状態。</summary>
        internal readonly string State=state;
        internal readonly long Number=number;
        internal readonly System.Collections.Generic.Dictionary<long,RowsFile> Files=[];
        /// <summary>一覧の分の、ディスクの予約。</summary>
        internal readonly ResourceReservation Disk=disk;
        internal long Rows;
        internal int Mixing;
        internal long Blocks;
        public void Dispose()=>this.Disk.Dispose();
    }
    /// <summary>ファイルを置くフォルダー。</summary>
    internal string Place=>directory;
    /// <summary>表の番号。最初の保存で決め、開き直しても変えない。</summary>
    private Guid table;
    private long last=-1;
    /// <summary>確定した保存。まだなければ null。</summary>
    private Save? current;
    internal Save? Current=>this.current;
    /// <summary>試験のとき、保存の途中に割り込んで、止めたり例外を出したりする。場所と一緒に呼ぶ。</summary>
    internal static Action<SaveStep,string>? BeforeStep{get;set;}
    internal enum SaveStep{Block,List,Sync,Delete}
    // ---- 例外 ----
    internal static InvalidDataException Broken(string path,string reason)=>new($"保存したファイルが、保存したときの内容と違います。{reason} ファイルは変更していません。場所: {path}");
    internal static InvalidDataException Missing(string path,Exception inner)=>new($"保存したファイルがありません。ほかのファイルは変更していません。場所: {path}",inner);
    internal static InvalidDataException WrongFormat(string path,int format)=>
        new($"このファイルの形式の番号は {format} で、今の Seamless の番号は {Format} です。ファイルは変更していません。開くには、保存したときの Seamless を使ってください。{SavedFormat.NoTool} 場所: {path}");
    // ---- 名前と番号 ----
    private static string NameOf(string prefix,long number)=>prefix+number.ToString("x16",CultureInfo.InvariantCulture)+Extension;
    private string PathOf(string prefix,long number)=>Path.Combine(directory,NameOf(prefix,number));
    /// <summary>名前が、このフォルダーに作るファイルの形なら、番号を返す。</summary>
    private static bool TryParse(string name,string prefix,out long number){
        number=0;
        return name.StartsWith(prefix,StringComparison.Ordinal)&&name.EndsWith(Extension,StringComparison.Ordinal)&&name.Length==prefix.Length+16+Extension.Length&&
            long.TryParse(name.AsSpan(prefix.Length,16),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out number)&&number>0&&name==NameOf(prefix,number);
    }
    /// <summary>次の保存の番号。残っているファイルとも重ならない番号にする。</summary>
    private long NextNumber(){
        if(this.last<0){
            this.last=0;
            foreach(var path in Directory.EnumerateFiles(directory)){
                var name=Path.GetFileName(path);
                if(TryParse(name,RowsPrefix,out var number)||TryParse(name,ListPrefix,out number)){
                    this.last=Math.Max(this.last,number);
                }else{
                }
            }
        }else{
        }
        return this.last=checked(this.last+1);
    }
    /// <summary>ほかのプログラムが開いているなどで消せなければ false。</summary>
    internal static bool TryDelete(string path){
        try{
            File.Delete(path);
            return true;
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
            return false;
        }
    }
    // ---- 書く ----
    /// <summary>新しい保存を書く。<see cref="Accept"/> に渡すまで、前の保存は変わらない。</summary>
    internal sealed class Writer:IDisposable{
        private readonly SavedTable owner;
        private readonly long number;
        private readonly string listPath;
        private readonly ResourceReservation disk;
        private readonly XxHash3 hash=new();
        /// <summary>一覧が指す、行のファイル。</summary>
        private readonly SortedDictionary<long,RowsFile> files=[];
        private SafeFileHandle? list;
        /// <summary>まだ書いていない一覧の続き。自分で持つので、捨てるときに書こうとしない。</summary>
        private readonly byte[] buffer=new byte[1<<16];
        private int buffered;
        private RowsFile? rowsFile;
        private long length;
        private long blocks;
        private long rows;
        private bool completed;
        internal Writer(SavedTable owner){
            this.owner=owner;
            if(owner.table==Guid.Empty){
                owner.table=Guid.NewGuid();
            }else{
            }
            this.number=owner.NextNumber();
            this.listPath=owner.PathOf(ListPrefix,this.number);
            this.disk=owner.NewReservation();
            try{
                this.disk.Add(ListHeaderBytes+TailBytes);
                this.list=File.OpenHandle(this.listPath,FileMode.CreateNew,FileAccess.Write,FileShare.Read|FileShare.Delete);
                this.Put(HeaderOf(owner.table,this.number));
            }catch{
                this.Dispose();
                throw;
            }
        }
        private void Put(ReadOnlySpan<byte> data){
            this.hash.Append(data);
            this.Write(data);
        }
        private void Write(ReadOnlySpan<byte> data){
            while(!data.IsEmpty){
                if(this.buffered==this.buffer.Length){
                    this.WriteOut();
                }else{
                }
                var part=data[..Math.Min(data.Length,this.buffer.Length-this.buffered)];
                part.CopyTo(this.buffer.AsSpan(this.buffered));
                this.buffered+=part.Length;
                this.length+=part.Length;
                data=data[part.Length..];
            }
        }
        private void WriteOut(){
            BeforeStep?.Invoke(SaveStep.List,this.listPath);
            RandomAccess.Write(this.list!,this.buffer.AsSpan(0,this.buffered),this.length-this.buffered);
            this.buffered=0;
        }
        /// <summary>塊の中身を新しい行のファイルに書き、一覧に載せる。</summary>
        /// <returns>行のファイルの中の位置と、検査用の数。</returns>
        internal (long At,ulong Hash) Add(int partition,int rows,ReadOnlySpan<byte> data,ReadOnlySpan<ulong> dead){
            BeforeStep?.Invoke(SaveStep.Block,this.listPath);
            this.rowsFile??=RowsFile.Create(this.owner.PathOf(RowsPrefix,this.number),this.owner.table,this.number,this.owner.Budget);
            var at=this.rowsFile.Append(data);
            var hash=XxHash3.HashToUInt64(data);
            this.files[this.number]=this.rowsFile;
            this.List(partition,data.Length,rows,this.number,at,hash,dead);
            return (at,hash);
        }
        /// <summary>前の保存で書いた塊を、そのまま一覧に載せる。</summary>
        internal void Keep(int partition,int used,int rows,RowsFile file,long at,ulong hash,ReadOnlySpan<ulong> dead){
            this.files[file.Number]=file;
            this.List(partition,used,rows,file.Number,at,hash,dead);
        }
        private void List(int partition,int used,int rows,long file,long at,ulong hash,ReadOnlySpan<ulong> dead){
            this.disk.Add(EntryBytes+dead.Length*8L);
            Span<byte> entry=stackalloc byte[EntryBytes];
            BinaryPrimitives.WriteInt32LittleEndian(entry,partition);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..],used);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..],rows);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..],dead.Length);
            BinaryPrimitives.WriteInt64LittleEndian(entry[16..],file);
            BinaryPrimitives.WriteInt64LittleEndian(entry[24..],at);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[32..],hash);
            this.Put(entry);
            this.Put(MemoryMarshal.AsBytes(dead));
            this.blocks++;
            this.rows+=rows;
        }
        /// <summary>一覧を書き終える。</summary>
        /// <param name="count">表の件数。書いた行の数と違えば例外。</param>
        internal Save Complete(long count,int mixing){
            if(count!=this.rows){
                throw new InvalidOperationException($"The table counts {count} rows, but {this.rows} rows were written.");
            }else{
            }
            this.disk.Add(this.files.Count*(long)FileEntryBytes);
            Span<byte> tail=stackalloc byte[TailBytes];
            foreach(var (file,rowsFile) in this.files){
                BinaryPrimitives.WriteInt64LittleEndian(tail,file);
                BinaryPrimitives.WriteInt64LittleEndian(tail[8..],rowsFile.Length);
                this.Put(tail[..FileEntryBytes]);
            }
            BinaryPrimitives.WriteInt64LittleEndian(tail,this.blocks);
            BinaryPrimitives.WriteInt64LittleEndian(tail[8..],this.rows);
            BinaryPrimitives.WriteInt64LittleEndian(tail[16..],this.files.Count);
            this.Put(tail[..24]);
            var total=this.hash.GetCurrentHashAsUInt64();
            BinaryPrimitives.WriteUInt64LittleEndian(tail,total);
            this.Write(tail[..8]);
            this.WriteOut();
            var state=JsonSerializer.Serialize(new State(StateMark,Format,this.owner.Kind,NameOf(ListPrefix,this.number),this.length,total.ToString("x16",CultureInfo.InvariantCulture),this.rows,mixing));
            var save=new Save(state,this.number,this.disk){Rows=this.rows,Mixing=mixing,Blocks=this.blocks};
            foreach(var (file,rowsFile) in this.files){
                save.Files.Add(file,rowsFile);
            }
            this.completed=true;
            return save;
        }
        /// <summary>電源が落ちても残るように書き出す。</summary>
        internal void Sync(){
            BeforeStep?.Invoke(SaveStep.Sync,this.listPath);
            this.rowsFile?.Sync();
            RandomAccess.FlushToDisk(this.list!);
        }
        /// <summary>書いたファイルを消す。消せなくても、どの保存からも指されないので、後の片付けで消える。</summary>
        internal void Discard(){
            this.list?.Dispose();
            if(this.list is not null){
                TryDelete(this.listPath);
            }else{
            }
            this.rowsFile?.TryDelete();
            this.rowsFile?.Dispose();
            this.disk.Dispose();
        }
        /// <summary>書き終えていなければ、書いたファイルを消す。</summary>
        public void Dispose(){
            if(this.completed){
                this.list!.Dispose();
            }else{
                this.Discard();
            }
        }
    }
    private ResourceBudget Budget=>budget;
    private string Kind=>kind;
    private ResourceReservation NewReservation()=>budget.ReserveTemporaryStorage(0);
    private static byte[] HeaderOf(Guid table,long number){
        var header=new byte[ListHeaderBytes];
        ListMark.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8),Format);
        table.TryWriteBytes(header.AsSpan(16));
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32),number);
        return header;
    }
    // ---- 読む ----
    /// <summary>状態が指す保存を開く。一覧の全体と、行のファイルの長さと先頭を確かめる。塊の中身は <see cref="Read"/> で確かめる。ファイルは変えない。</summary>
    internal Save Open(string state){
        var saved=this.Parse(state,out var number);
        var path=this.PathOf(ListPrefix,number);
        var disk=this.NewReservation();
        var save=new Save(state,number,disk){Rows=saved.Rows,Mixing=saved.Mixing};
        var opened=new List<RowsFile>();
        try{
            disk.Add(saved.Length);
            using var list=OpenList(path);
            this.Verify(list,path,saved);
            Span<byte> header=stackalloc byte[ListHeaderBytes];
            list.Position=0;
            list.ReadExactly(header);
            if(!header[..ListMark.Length].SequenceEqual(ListMark)){
                throw Broken(path,"先頭の印が違います。");
            }else if(BinaryPrimitives.ReadInt32LittleEndian(header[8..]) is var format and not Format){
                throw WrongFormat(path,format);
            }else if(BinaryPrimitives.ReadInt64LittleEndian(header[32..])!=number){
                throw Broken(path,"一覧の番号が違います。");
            }else{
            }
            var owner=new Guid(header[16..32]);
            Span<byte> tail=stackalloc byte[TailBytes];
            list.Position=saved.Length-TailBytes;
            list.ReadExactly(tail);
            save.Blocks=BinaryPrimitives.ReadInt64LittleEndian(tail);
            var count=BinaryPrimitives.ReadInt64LittleEndian(tail[16..]);
            if(BinaryPrimitives.ReadInt64LittleEndian(tail[8..])!=saved.Rows||save.Blocks<0||count<0||count>(saved.Length-TailBytes-ListHeaderBytes)/FileEntryBytes){
                throw Broken(path,"一覧の数が合いません。");
            }else{
            }
            list.Position=saved.Length-TailBytes-count*FileEntryBytes;
            for(var i=0L;i<count;i++){
                list.ReadExactly(tail[..FileEntryBytes]);
                var file=BinaryPrimitives.ReadInt64LittleEndian(tail);
                var length=BinaryPrimitives.ReadInt64LittleEndian(tail[8..]);
                // 同じ表を読み直すときは、もう開いているファイルを使う
                if(files.Find(file) is {} known){
                    if(known.Length!=length){
                        throw Broken(path,"行のファイルの長さが違います。");
                    }else{
                    }
                    save.Files.Add(file,known);
                }else{
                    var rows=RowsFile.Open(this.PathOf(RowsPrefix,file),owner,file,length,budget);
                    opened.Add(rows);
                    save.Files.Add(file,rows);
                }
            }
            foreach(var rows in opened){
                files.Add(rows);
            }
            this.table=owner;
            return save;
        }catch{
            foreach(var rows in opened){
                rows.Dispose();
            }
            disk.Dispose();
            throw;
        }
    }
    private State Parse(string state,out long number){
        State? saved;
        try{
            saved=JsonSerializer.Deserialize<State>(state);
        }catch(JsonException error){
            throw new InvalidDataException($"独自の保存先の表の保存ではありません。ファイルは変更していません。場所: {directory}",error);
        }
        number=0;
        if(saved is null||saved.Mark!=StateMark){
            throw new InvalidDataException($"独自の保存先の表の保存ではありません。ファイルは変更していません。場所: {directory}");
        }else if(saved.Format!=Format){
            throw WrongFormat(directory,saved.Format);
        }else if(saved.Kind!=kind){
            throw new InvalidDataException($"この表は {saved.Kind} として保存されています。{kind} としては開けません。ファイルは変更していません。場所: {directory}");
        }else if(saved.List is null||!TryParse(saved.List,ListPrefix,out number)||saved.Length<ListHeaderBytes+TailBytes||saved.Rows<0){
            throw Broken(directory,"目録の状態が読めません。");
        }else{
            return saved;
        }
    }
    private static FileStream OpenList(string path){
        try{
            return new(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,1<<16);
        }catch(Exception error) when(error is FileNotFoundException or DirectoryNotFoundException){
            throw Missing(path,error);
        }
    }
    /// <summary>一覧の長さと、全体の検査用の数を確かめる。</summary>
    private void Verify(FileStream list,string path,State saved){
        if(list.Length!=saved.Length){
            throw Broken(path,$"長さは {saved.Length} バイトのはずですが、{list.Length} バイトです。");
        }else{
        }
        var hash=new XxHash3();
        var buffer=new byte[1<<16];
        for(var left=saved.Length-8;left!=0;){
            var part=buffer.AsSpan(0,(int)Math.Min(left,buffer.Length));
            list.ReadExactly(part);
            hash.Append(part);
            left-=part.Length;
        }
        list.ReadExactly(buffer.AsSpan(0,8));
        var total=hash.GetCurrentHashAsUInt64();
        if(total!=BinaryPrimitives.ReadUInt64LittleEndian(buffer)||total.ToString("x16",CultureInfo.InvariantCulture)!=saved.Hash){
            throw Broken(path,"検査用の数が合いません。");
        }else{
        }
    }
    /// <summary>一覧にある塊を、書いた順に返す。</summary>
    internal IEnumerable<SavedBlock> Blocks(Save save){
        var path=this.PathOf(ListPrefix,save.Number);
        using var list=OpenList(path);
        list.Position=ListHeaderBytes;
        var entry=new byte[EntryBytes];
        var marks=new ulong[RowBlocks.DeadWords(RowBlocks.BlockBytes)];
        for(var i=0L;i<save.Blocks;i++){
            list.ReadExactly(entry);
            var partition=BinaryPrimitives.ReadInt32LittleEndian(entry);
            var used=BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(4));
            var rows=BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(8));
            var words=BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(12));
            var file=BinaryPrimitives.ReadInt64LittleEndian(entry.AsSpan(16));
            var at=BinaryPrimitives.ReadInt64LittleEndian(entry.AsSpan(24));
            if(partition<0||partition>=RowBlocks.PartitionCount||used<=0||used%8!=0||rows<0||words!=0&&words!=RowBlocks.DeadWords(used)){
                throw Broken(path,"塊の情報が正しくありません。");
            }else if(!save.Files.TryGetValue(file,out var rowsFile)||at<RowsFile.HeaderBytes||at>rowsFile.Length-used){
                throw Broken(path,"塊の場所が、行のファイルの中にありません。");
            }else{
            }
            var dead=marks.AsMemory(0,words);
            list.ReadExactly(MemoryMarshal.AsBytes(dead.Span));
            yield return new(partition,used,rows,file,at,BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(32)),dead);
        }
    }
    /// <summary>塊の中身を読み、検査用の数を確かめる。</summary>
    internal void Read(Save save,SavedBlock block,Span<byte> to){
        var file=save.Files[block.File];
        file.Read(to,block.At);
        if(XxHash3.HashToUInt64(to)!=block.Hash){
            throw Broken(this.PathOf(RowsPrefix,block.File),$"位置 {block.At} の塊の検査用の数が合いません。");
        }else{
        }
    }
    // ---- 詰め直し ----
    /// <summary>
    /// 残りの行を新しいファイルへ写して、使うのをやめる行のファイルを選ぶ。
    /// 不要な行が半分以上のファイルは、いつも選ぶ。残りは、小さい順に並べて、自分より前の合計を超えないファイルがなくなるように選ぶ。
    /// 残るファイルは、どれも自分より小さいファイルの合計より大きいので、数は全体の大きさの対数で済み、1つの行を写す回数も対数で済む。
    /// </summary>
    /// <param name="unsaved">次の保存で新しく書く量。</param>
    /// <param name="files">行のファイルの番号、使っている行の量、塊の量の合計。</param>
    internal static System.Collections.Generic.HashSet<long> ChooseRewrites(long unsaved,IEnumerable<(long Number,long Live,long Length)> files){
        var chosen=new System.Collections.Generic.HashSet<long>();
        var others=new List<(long Number,long Live)>();
        var total=unsaved;
        foreach(var (number,live,length) in files){
            if(live*2<=length){
                chosen.Add(number);
                total+=live;
            }else{
                others.Add((number,live));
            }
        }
        others.Sort(static (left,right)=>left.Live.CompareTo(right.Live));
        var count=0;
        for(var i=0;i<others.Count;i++){
            if(others[i].Live<=total){
                count=i+1;
            }else{
            }
            total+=others[i].Live;
        }
        foreach(var (number,_) in others[..count]){
            chosen.Add(number);
        }
        return chosen;
    }
    // ---- 確定と片付け ----
    /// <summary>開いた保存を使うのをやめる。ファイルは消さない。</summary>
    internal void Cancel(Save save){
        foreach(var file in save.Files.Values){
            if(this.current?.Files.ContainsValue(file)!=true){
                files.Close(file);
            }else{
            }
        }
        save.Dispose();
    }
    /// <summary>確定した保存にする。前の保存だけが使っていたファイルは、<see cref="DeleteUnused"/> で消える。</summary>
    internal void Accept(Save save){
        this.current?.Dispose();
        this.current=save;
    }
    /// <summary>
    /// 確定した保存にないファイルを消す。消せなければ、次の機会にやり直す。
    /// 確定した保存がなければ、行と一覧のファイルには触らない。目録だけを失ったときに、残った行まで消さないため。
    /// </summary>
    internal void DeleteUnused(){
        if(this.current is null){
            return;
        }else{
        }
        BeforeStep?.Invoke(SaveStep.Delete,this.PathOf(ListPrefix,this.current.Number));
        var kept=new System.Collections.Generic.HashSet<long>(this.current.Files.Keys);
        files.DeleteUnused(kept);
        foreach(var path in Directory.EnumerateFiles(directory)){
            var name=Path.GetFileName(path);
            if(TryParse(name,RowsPrefix,out var number)){
                // まだ読んでいる人がいるファイルは、使い終わった後の片付けで消す
                if(!kept.Contains(number)&&files.Find(number) is null){
                    TryDelete(path);
                }else{
                }
            }else if(TryParse(name,ListPrefix,out number)&&number!=this.current.Number){
                TryDelete(path);
            }else{
            }
        }
    }
    public void Dispose()=>this.current?.Dispose();
}
