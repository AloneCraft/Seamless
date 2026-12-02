namespace Seamless.Database;

// 暗黙の取引(DatabaseTransaction)の変更を、版付き方式の共通WALへ書き出すときの1行。
// 旧方式の専用WAL(database.wal)は廃止した。暗黙の取引を廃止するときに合わせて消す。
internal sealed record DatabaseWalOperation(
    string TableName,
    bool Deleted,
    byte[] Key,
    byte[]? Row){
    internal static long MemoryBytes(int keyLength,int rowLength)=>checked(128L+keyLength+rowLength);
}
