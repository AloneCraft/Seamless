using System.Collections.Generic;
using System.Runtime.CompilerServices;
namespace Seamless.Linq;

/// <summary>
/// 生成したコードが、グループの最小と最大を1件ずつ求めるときの比べ方。System.Linq の Min と Max に合わせ、null は飛ばし、
/// NaN はどの数よりも小さいとみなす。大小の演算子がない型(文字列など)も比べられる。
/// </summary>
public static class GroupOrder{
    /// <summary>今までの最小を、この値に置き換えるか。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool IsNewMin<T>(T value,T current)=>value is not null&&(current is null||Comparer<T>.Default.Compare(value,current)<0);
    /// <summary>今までの最大を、この値に置き換えるか。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool IsNewMax<T>(T value,T current)=>value is not null&&(current is null||Comparer<T>.Default.Compare(value,current)>0);
}
