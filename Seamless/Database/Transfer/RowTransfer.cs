using System.Reflection;
using Seamless.Collections;
using Seamless.Collections.Serializers;
using Seamless.Database.SqlServer.Functions;
using Seamless.Execution.Codecs;
namespace Seamless.Database.Transfer;
/// <summary>
/// 版をまたいで DB を移すための、行の受け渡し。フォルダーに、JSON の目録と、表ごとの行のファイルを置く。
/// 行は CanonicalV1 の値の形で書く。これを書き出しの形式 1 として固定する。
/// 設計：Document/refactoring-designs/20261226-版が変わったときのDBの移行.md の5章「受け渡す形」
/// </summary>
internal sealed class RowTransfer:IDisposable{
    /// <summary>書き出しの形式の番号。目録、行のファイル、値のどれかの形を変えたら増やす。DB の保存形式の番号とは別。</summary>
    internal const int ExportFormat=1;
    private readonly RowTransferManifest manifest;
    private readonly FileStream[] files;
    /// <summary>書き出したものを開く。閉じるまで、行のファイルを変えられないようにする。</summary>
    /// <param name="receipt">書き出す側と取り込む側が、同じ DB の同じ版を指していることを確かめる文。</param>
    internal RowTransfer(string directory,string receipt){
        this.manifest=RowTransferManifest.Read(directory);
        if(this.manifest.Source.Receipt!=receipt){
            throw new InvalidDataException($"書き出した DB が、取り込む対象と一致しません。書き出し: {this.manifest.Source.Receipt}。対象: {receipt}。");
        }else{
        }
        var expected=this.manifest.Tables.Select(static table=>table.File).Append(RowTransferManifest.FileName).Order(StringComparer.Ordinal);
        if(!Directory.EnumerateFileSystemEntries(directory).Select(static path=>Path.GetFileName(path)).Order(StringComparer.Ordinal).SequenceEqual(expected)){
            throw new InvalidDataException("書き出しのフォルダーのファイルが、目録と一致しません。");
        }else{
        }
        var opened=new List<FileStream>();
        try{
            foreach(var table in this.manifest.Tables){
                opened.Add(new(Path.Combine(directory,table.File),FileMode.Open,FileAccess.Read,FileShare.Read));
            }
        }catch{
            foreach(var file in opened){
                file.Dispose();
            }
            throw;
        }
        this.files=[..opened];
    }
    /// <summary>全部の表を、新しいフォルダーへ書き出す。目録は最後に書くので、途中で止まった書き出しには目録がない。</summary>
    internal static void Export(DatabaseContainer database,string directory,string receipt){
        // 書けない型は、何も作る前に見つける
        var declarations=Tables(database);
        var columns=Array.ConvertAll(declarations,static table=>RowTransferColumn.Describe(table.Path,Row(table)));
        if(Directory.Exists(directory)||File.Exists(directory)){
            throw new IOException($"書き出し先がすでにあります。新しいフォルダーを指定してください。場所: {directory}");
        }else{
            Directory.CreateDirectory(directory);
        }
        using var read=database.BeginReadSession();
        var tables=new RowTransferTable[declarations.Length];
        for(var i=0;i<tables.Length;i++){
            var declaration=declarations[i];
            var file=RowTransferManifest.TableFile(i);
            using var writer=new RowFileWriter(Path.Combine(directory,file),i);
            Handler<Action<string,object,RowFileWriter>>(declaration,nameof(ExportTable))(declaration.Path,declaration.GetTable(database),writer);
            writer.Complete();
            tables[i]=new(declaration.Path,file,columns[i],writer.Rows,RowTransferManifest.CheckText(writer.Check));
        }
        new RowTransferManifest(ExportFormat,new(Environment.Version.Major,DateTimeOffset.UtcNow,receipt),tables).Write(directory);
    }
    /// <summary>まだ公開していない新しい DB へ、全部の表を入れる。</summary>
    internal void Import(DatabaseContainer database,CancellationToken cancellation){
        using var snapshot=database.BeginUnpublishedSnapshot();
        this.Read(database,(declaration,reader)=>
            Handler<Action<string,object,RowFileReader,DatabaseContainer.UnpublishedSnapshotBuilder,CancellationToken>>(declaration,nameof(ImportTable))
                (declaration.Path,declaration.GetTable(database),reader,snapshot,cancellation),cancellation);
        snapshot.Complete();
    }
    /// <summary>保存して開き直した DB の全部の行を、書き出した行と比べる。</summary>
    internal void Verify(DatabaseContainer database,CancellationToken cancellation){
        using var read=database.BeginReadSession(cancellation);
        this.Read(database,(declaration,reader)=>
            Handler<Action<string,object,RowFileReader,CancellationToken>>(declaration,nameof(VerifyTable))(declaration.Path,declaration.GetTable(database),reader,cancellation),cancellation);
        database.ValidateRelations();
    }
    private void Read(DatabaseContainer database,Action<DatabaseTableDeclaration,RowFileReader> readTable,CancellationToken cancellation){
        var declarations=Tables(database);
        if(!this.manifest.Tables.Select(static table=>table.Name).SequenceEqual(declarations.Select(static table=>table.Path))){
            throw new InvalidDataException("書き出した表と、取り込む DB の表が一致しません。");
        }else{
        }
        // 形の違いは、1行も入れる前に全部の表で確かめる
        for(var i=0;i<declarations.Length;i++){
            RowTransferColumn.Check(declarations[i].Path,Row(declarations[i]),this.manifest.Tables[i].Columns);
        }
        for(var i=0;i<declarations.Length;i++){
            cancellation.ThrowIfCancellationRequested();
            var table=this.manifest.Tables[i];
            var reader=new RowFileReader(this.files[i],table.Name,i);
            readTable(declarations[i],reader);
            reader.CheckEnd(table.Rows,table.Check);
        }
    }
    private static DatabaseTableDeclaration[] Tables(DatabaseContainer database){
        var type=database.GetType();
        var declarations=DatabaseTableDeclaration.Read(type);
        if(declarations.Any(static table=>table.Property.PropertyType.GetGenericTypeDefinition()!=typeof(Table<,>))||DatabaseTableDeclaration.ReadDirectSets(type).Length!=0){
            throw new NotSupportedException("行を受け渡せるのは、主キー付きの通常表だけを持つ DB です。");
        }else{
            return [..declarations.OrderBy(static table=>table.Path,StringComparer.Ordinal)];
        }
    }
    private static Type Row(DatabaseTableDeclaration table)=>table.Property.PropertyType.GenericTypeArguments[^1];
    private static T Handler<T>(DatabaseTableDeclaration table,string method) where T:Delegate=>
        typeof(RowTransfer).GetMethod(method,BindingFlags.NonPublic|BindingFlags.Static)!.MakeGenericMethod(table.Property.PropertyType.GenericTypeArguments).CreateDelegate<T>();
    private static void ExportTable<TKey,TRecord>(string name,object source,RowFileWriter writer) where TKey:struct where TRecord:struct{
        var table=(StoredTable<TKey,TRecord>)source;
        var count=table.LongCount;
        foreach(var row in table){
            var value=row;
            writer.Write(name,Serializer<TRecord>.Serialize(ref value));
        }
        if(writer.Rows!=count){
            throw new InvalidDataException($"表 {name} の行数は {count} ですが、{writer.Rows} 行を読み出しました。");
        }else{
        }
    }
    private static void ImportTable<TKey,TRecord>(string name,object target,RowFileReader reader,DatabaseContainer.UnpublishedSnapshotBuilder snapshot,CancellationToken cancellation) where TKey:struct where TRecord:struct{
        var table=(StoredTable<TKey,TRecord>)target;
        while(reader.Read(out var bytes)){
            cancellation.ThrowIfCancellationRequested();
            snapshot.Insert(table,Decode<TRecord>(name,reader.Rows,bytes));
        }
    }
    private static void VerifyTable<TKey,TRecord>(string name,object target,RowFileReader reader,CancellationToken cancellation) where TKey:struct where TRecord:struct{
        var table=(StoredTable<TKey,TRecord>)target;
        while(reader.Read(out var bytes)){
            cancellation.ThrowIfCancellationRequested();
            // 取り込むときに表が値をそろえるので、同じ形にして比べる
            var row=StoredValue<TRecord>.Normalize(Decode<TRecord>(name,reader.Rows,bytes));
            if(!table.TryGetValue(table.RecordKey(row),out var actual)||!Serializer<TRecord>.Serialize(ref actual).SequenceEqual(Serializer<TRecord>.Serialize(ref row))){
                throw new InvalidDataException($"表 {name} の {reader.Rows} 行目が、開き直した DB の行と一致しません。");
            }else{
            }
        }
        if(reader.Rows!=table.LongCount){
            throw new InvalidDataException($"表 {name} の書き出した行数は {reader.Rows} ですが、開き直した DB の行数は {table.LongCount} です。");
        }else{
        }
    }
    private static TRecord Decode<TRecord>(string name,long number,ReadOnlySpan<byte> bytes){
        try{
            return Serializer<TRecord>.Deserialize(bytes);
        }catch(Exception error) when(error is not OutOfMemoryException){
            // 壊れたバイトは、日時の範囲外など、型ごとに違う例外になる
            throw new InvalidDataException($"表 {name} の {number} 行目を読めません。",error);
        }
    }
    public void Dispose(){
        foreach(var file in this.files){
            file.Dispose();
        }
    }
    /// <summary>書き出しの形式 1 の値。列の型は目録に書くので、行ごとの型の指紋は付けない。</summary>
    internal readonly struct Serializer<T>:IStrategy<T>{
        private static readonly IAdapter<T> Codec=SqlServerUdtBinary.CreateRegistry().GetValue<T>();
        public static ReadOnlySpan<byte> Serialize(ref T value){
            var bytes=new byte[Codec.GetEncodedLength(value)];
            Codec.Encode(value,bytes);
            return bytes;
        }
        public static T Deserialize(ReadOnlySpan<byte> bytes)=>Codec.Decode(bytes);
    }
}
