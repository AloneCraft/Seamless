using Seamless.Database.Rdbms;

namespace Seamless.Database.Transfer;

/// <summary>外の DB から行を読む口。途中で止めたときに、そこまでの行だけを取り込める。</summary>
internal interface IExternalImportSource:IDatabaseImportSource,IDisposable{
    /// <summary>先に写しておいた行の数。</summary>
    long CapturedRows{get;}
    IReadOnlyDictionary<string,long> RowsReadByTable{get;}
    /// <summary>行を接続専用の一時的な場所へ写す。止める指示が来たら、写し終えたところまでを残す。</summary>
    void StageForImport(DatabaseCatalog catalog,Func<bool> stop,Action<string,long> progress,CancellationToken token,Action<string>? completed=null);
    void InterruptCapturedReadWhen(Func<bool> interrupt);
    /// <summary>写した行のうち、すでに読んだ分だけを残す。</summary>
    void KeepReadPrefix(CancellationToken token);
    /// <summary>写した範囲の中に参照先が無い行の数。</summary>
    long MissingReferences(string schema,string table,ForeignKeyCatalog key,CancellationToken token);
    /// <summary>元の DB の読み取りを終える。</summary>
    void Complete();
}
