namespace Seamless.Collections.Partitioned;
/// <summary>表を守る錠の種類。型引数として渡し、種類ごとの違いはコンパイルのときに決まる。</summary>
public interface ILockStrategy{
    /// <summary>複数の人が同時に使うか。false なら、同時利用のための確認を機械語に残さない。</summary>
    internal static abstract bool IsShared{get;}
    /// <summary>コンテナーが守るので、表だけでは使えない。</summary>
    internal static abstract bool IsGuardedOutside{get;}
    /// <summary>表を分ける範囲の数。64以上65,536以下の2のべき乗。範囲の錠でなければ0。</summary>
    internal static abstract int Ranges{get;}
}
/// <summary>コンテナー全体の錠の種類。</summary>
public interface IContainerLock{
    /// <summary>全部の表を1つの錠で守るか。</summary>
    internal static abstract bool IsDatabase{get;}
}
/// <summary>コンテナーの錠が <typeparamref name="TContainer"/> のときに使える、表の錠。合わない組み合わせはコンパイルできない。</summary>
public interface ILockIn<TContainer>:ILockStrategy where TContainer:struct,IContainerLock;
/// <summary>錠なし。同時に使えるのは1人だけ。2人目は例外になる。コンテナーに指定すると、全部の表が錠なしになる。</summary>
public readonly struct SingleUser:ILockIn<SingleUser>,IContainerLock{
    static bool ILockStrategy.IsShared=>false;
    static bool ILockStrategy.IsGuardedOutside=>false;
    static int ILockStrategy.Ranges=>0;
    static bool IContainerLock.IsDatabase=>false;
}
/// <summary>表の錠。使用区間の最初に1回だけ取り、行の操作の中では何もしない。読む人は何人でも、書く人は1人。</summary>
public readonly struct TableLock:ILockIn<SeparateLocks>{
    static bool ILockStrategy.IsShared=>true;
    static bool ILockStrategy.IsGuardedOutside=>false;
    static int ILockStrategy.Ranges=>0;
}
/// <summary>
/// ハッシュの範囲の錠。1つの行の操作ごとに、その行の範囲だけを押さえる。範囲が違えば、書く人も同時に動ける。
/// 使用区間の途中でも、ほかの人の変更が見える。複数の行を1つのまとまりとして読み書きするときや、大量に変えるときは、表全体を押さえて始める。
/// </summary>
public readonly struct RangeLock:ILockIn<SeparateLocks>{
    static bool ILockStrategy.IsShared=>true;
    static bool ILockStrategy.IsGuardedOutside=>false;
    static int ILockStrategy.Ranges=>4096;
}
/// <summary>表は錠を持たない。コンテナーのDB全体の錠が守る。</summary>
public readonly struct GuardedByDatabase:ILockIn<DatabaseLock>{
    static bool ILockStrategy.IsShared=>true;
    static bool ILockStrategy.IsGuardedOutside=>true;
    static int ILockStrategy.Ranges=>0;
}
/// <summary>コンテナー全体の錠は持たず、表ごとの錠で守る。</summary>
public readonly struct SeparateLocks:IContainerLock{
    static bool IContainerLock.IsDatabase=>false;
}
/// <summary>DB全体の錠。使用区間の最初に1回だけ取る。書く使用区間は、どの表を書くときも、ほかの全員を待たせる。</summary>
public readonly struct DatabaseLock:IContainerLock{
    static bool IContainerLock.IsDatabase=>true;
}
