using System.Collections;
using System.ComponentModel;
namespace Seamless.Database;

/// <summary>
/// 自動で宣言した、重なる行の無いビュー・テーブル関数の入口。表のプロパティと同じく、読むたびに暗黙の読み取りを開き、
/// 生成済みの公開クエリ(通常の実行経路。校正による方式選択を含む)で実行して、読み終えたら閉じる。
/// </summary>
/// <remarks>
/// 生成コードだけが作る。読み取りセッションの中で読むと、そのセッションに加わる。
/// 利用者の指示(2026-12-05「定義したら Container かスキーマに自動で宣言」「表と同じプロパティ」)による。
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class GeneratedQuerySet<T>(DatabaseContainer database,Func<DatabaseContainer,object?[],DatabaseQueryResult> execute,object?[] arguments)
    :global::Seamless.Collections.ISet<T>{
    public int Count{
        get{
            var count=this.GetLongCount();
            return count>int.MaxValue?throw new OverflowException("集合の要素数が Int32 の範囲を超えています。GetLongCount を使ってください。"):(int)count;
        }
    }

    public long GetLongCount(){
        long count=0;
        foreach(var _ in this){count++;}
        return count;
    }

    public bool Contains(T item){
        var comparer=EqualityComparer<T>.Default;
        foreach(var row in this){
            if(comparer.Equals(row,item)){return true;}
        }
        return false;
    }

    public IEnumerator<T> GetEnumerator(){
        using var result=execute(database,arguments);
        foreach(var row in (IEnumerable<T>)result.Value!){yield return row;}
    }

    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
}

/// <summary>自動で宣言した、重なる行を残すビュー・テーブル関数と、スカラー関数の入口。暗黙の読み取りの中で生成済みの公開クエリを実行する。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedQueryEntry{
    /// <summary>重なる行を残して返す。列挙するたびに読み取りを開き、読み終えたら閉じる。集合(ISet)としては見せない。</summary>
    public static IEnumerable<T> Rows<T>(DatabaseContainer database,Func<DatabaseContainer,object?[],DatabaseQueryResult> execute,object?[] arguments){
        using var result=execute(database,arguments);
        foreach(var row in (IEnumerable<T>)result.Value!){yield return row;}
    }

    public static TResult Scalar<TResult>(DatabaseContainer database,Func<DatabaseContainer,object?[],DatabaseQueryResult> execute,object?[] arguments){
        using var result=execute(database,arguments);
        return (TResult)result.Value!;
    }
}
