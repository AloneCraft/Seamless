namespace Seamless.Collections.Partitioned;
/// <summary>表を守る錠の種類。型引数として渡し、種類ごとの違いはコンパイルのときに決まる。</summary>
public interface ILockStrategy{
    /// <summary>複数の人が同時に使うか。false なら、同時利用のための確認を機械語に残さない。</summary>
    internal static abstract bool IsShared{get;}
}
/// <summary>複数のスレッドから使える錠の種類。</summary>
public interface ISharedLockStrategy:ILockStrategy;
/// <summary>錠なし。同時に使えるのは1スレッドだけ。</summary>
public readonly struct SingleUser:ILockStrategy{
    static bool ILockStrategy.IsShared=>false;
}
/// <summary>表の錠。使用区間の最初に1回だけ取り、行の操作の中では何もしない。読む人は何人でも、書く人は1人。</summary>
public readonly struct TableLock:ISharedLockStrategy{
    static bool ILockStrategy.IsShared=>true;
}
