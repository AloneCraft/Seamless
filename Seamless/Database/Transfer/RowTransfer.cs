using Seamless.Collections.Serializers;
using Seamless.Database.SqlServer.Functions;
using Seamless.Execution.Codecs;
namespace Seamless.Database.Transfer;
/// <summary>
/// 版をまたいで DB を移すための、行の受け渡し。JSON の目録と、表ごとの行を、フォルダーかパイプで渡す。
/// 行は CanonicalV1 の値の形で書く。値の形は、書き出しの形式 1 から変わっていない。
/// 設計：Document/refactoring-designs/20261226-版が変わったときのDBの移行.md の5章「受け渡す形」
/// </summary>
internal sealed class RowTransfer:IDisposable{
    /// <summary>書き出しの形式の番号。目録、行のファイル、値のどれかの形を変えたら増やす。DB の保存形式の番号とは別。</summary>
    internal const int ExportFormat=2;
    /// <summary>受け渡しが途中で切れた表を、最初からやり直す回数の上限。最初の1回も数える。</summary>
    private const int MaximumAttempts=3;
    private readonly RowSource source;
    /// <summary>この受け渡しで、表を最初からやり直した回数。</summary>
    internal int Retries{get;private set;}
    /// <param name="receipt">書き出す側と取り込む側が、同じ DB の同じ版を指していることを確かめる文。</param>
    internal RowTransfer(RowSource source,string receipt){
        this.source=source;
        if(source.Manifest.Source.Receipt!=receipt){
            source.Dispose();
            throw new InvalidDataException($"書き出した DB が、取り込む対象と一致しません。書き出し: {source.Manifest.Source.Receipt}。対象: {receipt}。");
        }else{
        }
    }
    internal RowTransfer(string directory,string receipt):this(new RowFolder(directory),receipt){
    }
    /// <summary>全部の表を、新しいフォルダーへ書き出す。目録は最後に書くので、途中で止まった書き出しには目録がない。</summary>
    internal static void Export(DatabaseContainer database,string directory,string receipt){
        // 書けない型は、何も作る前に見つける
        var declarations=RowTransferDeclaration.Read(database.GetType());
        var columns=Describe(declarations);
        if(Directory.Exists(directory)||File.Exists(directory)){
            throw new IOException($"書き出し先がすでにあります。新しいフォルダーを指定してください。場所: {directory}");
        }else{
        }
        using var read=database.BeginReadSession();
        var parts=Open(database,declarations);
        Directory.CreateDirectory(directory);
        var tables=new RowTransferTable[declarations.Length];
        for(var i=0;i<tables.Length;i++){
            var file=RowTransferManifest.TableFile(i);
            using var output=new FileStream(Path.Combine(directory,file),FileMode.CreateNew,FileAccess.Write,FileShare.None,1<<16);
            var writer=new RowFileWriter(output,i);
            parts[i].Export(writer);
            writer.Complete();
            output.Flush(true);
            tables[i]=new(declarations[i].Name,declarations[i].Kind,file,columns[i],writer.Rows,RowTransferManifest.CheckText(writer.Check));
        }
        CreateManifest(database,receipt,tables).Write(directory);
    }
    /// <summary>書き出す形が決まっていない型の表と、その理由。</summary>
    internal static string[] FindUnsupported(Type database){
        var reasons=new List<string>();
        foreach(var table in RowTransferDeclaration.Read(database)){
            try{
                _=RowTransferColumn.Describe(table.Name,table.Row);
            }catch(NotSupportedException error){
                reasons.Add(error.Message);
            }
        }
        return [..reasons];
    }
    internal static RowTransferColumn[][] Describe(RowTransferDeclaration[] tables)=>Array.ConvertAll(tables,static table=>RowTransferColumn.Describe(table.Name,table.Row));
    internal static RowTransferManifest CreateManifest(DatabaseContainer database,string receipt,RowTransferTable[] tables)=>
        new(ExportFormat,new(Environment.Version.Major,DateTimeOffset.UtcNow,receipt),tables,ReadIdentities(database));
    /// <summary>行を持つ表を全部開く。宣言から見つからない表があれば、行を黙って落とさないように断る。</summary>
    internal static RowTransferPart[] Open(DatabaseContainer database,RowTransferDeclaration[] tables){
        var parts=Array.ConvertAll(tables,table=>table.Open(database));
        var declared=parts.Select(static part=>part.Source).OfType<object>().ToHashSet(ReferenceEqualityComparer.Instance);
        var undeclared=database.FindUndeclaredTables(declared).Except(tables.Where(static table=>table.Property is null).Select(static table=>table.Name)).ToArray();
        if(undeclared.Length!=0){
            throw new NotSupportedException($"DB の型のプロパティにない表があるので、行を全部は受け渡せません。表: {string.Join("、",undeclared)}");
        }else{
            return parts;
        }
    }
    private static RowTransferIdentity[] ReadIdentities(DatabaseContainer database){
        if(!database.HasImportedIdentities){
            return [];
        }else{
            return [..
                from schema in SeamlessCatalogReader.Read(database).Catalog.Schemas
                from table in schema.Tables
                from column in table.Columns
                where column.IsIdentity
                select new RowTransferIdentity(schema.Name,table.Name,column.Name,column.InitialIdentityValue)
            ];
        }
    }
    /// <summary>まだ公開していない新しい DB へ、全部の表を入れる。</summary>
    internal void Import(DatabaseContainer database,CancellationToken cancellation){
        var tables=this.Check(database);
        var parts=Array.ConvertAll(tables,table=>table.Open(database));
        var stored=tables.Count(static table=>table.IsSnapshot);
        using(var snapshot=database.BeginUnpublishedSnapshot(requiresCanonical:false)){
            for(var i=0;i<stored;i++){
                var part=parts[i];
                this.Read(i,reader=>part.Import(reader,snapshot,cancellation),()=>part.Clear(snapshot),cancellation);
            }
            snapshot.Complete();
        }
        for(var i=stored;i<parts.Length;i++){
            var part=parts[i];
            this.Read(i,reader=>part.Import(reader,null,cancellation),()=>part.Clear(null),cancellation);
        }
        foreach(var identity in this.source.Manifest.Identities){
            if(identity.Last is {} last){
                database.SetImportedIdentityInitialValue(identity.Schema,identity.Table,identity.Column,last);
            }else{
            }
        }
    }
    /// <summary>保存して開き直した DB の全部の行を、書き出す側の行と比べる。パイプなら、もう一度古い DB から読む。</summary>
    internal void Verify(DatabaseContainer database,CancellationToken cancellation){
        var tables=this.Check(database);
        using(var read=database.BeginReadSession(cancellation)){
            var parts=Open(database,tables);
            for(var i=0;i<parts.Length;i++){
                var part=parts[i];
                this.Read(i,reader=>part.Verify(reader,cancellation),static ()=>{},cancellation);
            }
            database.ValidateRelations();
        }
        if(!ReadIdentities(database).SequenceEqual(this.source.Manifest.Identities)){
            throw new InvalidDataException("番号の列で最後に採番した番号が、書き出した DB と一致しません。");
        }else{
        }
        this.source.Finish();
    }
    /// <summary>書き出す側にある表。行の数を含む。</summary>
    internal RowTransferTable[] Tables=>this.source.Manifest.Tables;
    /// <summary>計算して保存した列を持つ表だけを読み、この版で計算し直した値と比べる。どちらの DB も変えない。</summary>
    /// <param name="database">この版でビルドした、行のない DB。型と計算式だけを使う。</param>
    /// <param name="configure">計算式を、行の型ごとの評価器（<see cref="GeneratedRowExpression{TRow}"/>）に設定する。できなければ、その理由を返す。</param>
    internal ComputedColumnResult[] CompareComputed(DatabaseContainer database,Func<DatabaseContainer,string?> configure,CancellationToken cancellation){
        var tables=this.Check(database);
        var computed=tables.Where(ComputedColumnCheck.Applies).ToArray();
        if(computed.Length==0){
            return [];
        }else{
        }
        var results=new List<ComputedColumnResult>();
        try{
            var problem=configure(database);
            foreach(var table in computed){
                var index=Array.IndexOf(tables,table);
                if(problem is not null){
                    results.AddRange(ComputedColumnCheck.Skip(this.Tables[index],table.Row,problem));
                }else if(!ComputedColumnCheck.IsConfigured(table)){
                    results.AddRange(ComputedColumnCheck.Skip(this.Tables[index],table.Row,"計算式が DB の宣言にありません。"));
                }else{
                    ComputedColumnResult[] compared=[];
                    this.Read(index,reader=>compared=ComputedColumnCheck.Compare(table,reader,cancellation),static ()=>{},cancellation);
                    results.AddRange(compared);
                }
            }
        }finally{
            foreach(var table in computed){
                ComputedColumnCheck.Clear(table);
            }
        }
        return [..results];
    }
    /// <summary>もう読まないことを書き出す側に伝え、正しく終わったことを確かめる。</summary>
    internal void Finish()=>this.source.Finish();
    /// <summary>形の違いを、1行も入れる前に全部の表で確かめる。</summary>
    private RowTransferDeclaration[] Check(DatabaseContainer database){
        var tables=RowTransferDeclaration.Read(database.GetType());
        var saved=this.source.Manifest.Tables;
        if(!saved.Select(static table=>(table.Name,table.Kind)).SequenceEqual(tables.Select(static table=>(table.Name,table.Kind)))){
            throw new InvalidDataException("書き出した表と、取り込む DB の表が一致しません。");
        }else{
        }
        for(var i=0;i<tables.Length;i++){
            RowTransferColumn.Check(tables[i].Name,tables[i].Row,saved[i].Columns);
        }
        return tables;
    }
    /// <summary>表1つを読む。受け渡しが途中で切れたときだけ、その表を最初からやり直す。</summary>
    private void Read(int index,Action<RowFileReader> read,Action clear,CancellationToken cancellation){
        for(var attempt=1;;attempt++){
            cancellation.ThrowIfCancellationRequested();
            var reader=this.source.Open(index);
            try{
                read(reader);
                reader.CheckEnd(this.source.Manifest.Tables[index]);
                return;
            }catch(Exception error) when(this.source.CanReconnect&&reader.IsBroken&&error is IOException or InvalidDataException&&attempt<MaximumAttempts&&!cancellation.IsCancellationRequested){
                this.source.Reconnect();
                clear();
                this.Retries++;
            }
        }
    }
    public void Dispose()=>this.source.Dispose();
    /// <summary>行の値。列の型は目録に書くので、行ごとの型の指紋は付けない。</summary>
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
