namespace Seamless.Database;

/// <summary>
/// DB を公開するとき、新しい版のデータに対して1回だけ呼ばれる処理。初期データの投入や値の補正に使う。
/// </summary>
/// <remarks>
/// 古い版からのデータ移行の後、新しい版を確定する前に呼ばれる。取引はサーバーが開いて確定するので、
/// <see cref="Published"/> の中では DB の表へそのまま書く。例外を出すと公開は失敗し、前の版がそのまま残る。
/// 再起動では呼ばれない。設計：Document/refactoring-designs/20261126-DB定義の複数ファイル化とデータベースイベント.md。
/// </remarks>
public interface IDatabasePublishEvent{
    void Published(DatabasePublishContext context);
}

/// <summary><see cref="IDatabasePublishEvent.Published"/> に渡す、今回の公開の情報。</summary>
public sealed class DatabasePublishContext(long previousVersion,global::System.Threading.CancellationToken cancellationToken){
    /// <summary>移行元の公開版の番号。初めての公開では 0。</summary>
    public long PreviousVersion{get;}=previousVersion>=0?previousVersion:throw new global::System.ArgumentOutOfRangeException(nameof(previousVersion));
    public bool IsFirstPublication=>this.PreviousVersion==0;
    public global::System.Threading.CancellationToken CancellationToken{get;}=cancellationToken;
}
