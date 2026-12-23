namespace Seamless.Database;
/// <summary>運用中の表から新しい表への対応を示す。Migration プロジェクトで継承して使う。</summary>
/// <remarks>
/// 値の指定が要る列は、<c>public static void Migration(in TOld from,out 列の型 列名)</c> の out 引数に書く。
/// 名前も型も同じ列は自動で写す。表の改名だけなら中身は空でよい。インスタンスは作られない。
/// </remarks>
/// <typeparam name="TOld">運用中の行の型。Migration プロジェクトでは previous 別名で参照する。</typeparam>
/// <typeparam name="TNew">新しい行の型。</typeparam>
public abstract class BaseMigration<TOld,TNew> where TOld:struct where TNew:struct{}
