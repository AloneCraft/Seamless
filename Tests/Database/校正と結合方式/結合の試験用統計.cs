using Seamless.Execution;
namespace Seamless.Database.Tests.校正と結合方式{
    // 試験専用。公開ビューの結合演算へ、既存の登録機構(ResourceBudget.結合校正を公開する)で固定の校正値を登録する。
    // 実測はしない。方式が速いかどうかは別の試験・ベンチマークで扱う。
    internal static class 結合の試験用統計{
        internal sealed record 登録した統計(int 演算ID,string 演算箇所,取り込み結合費用校正 校正);
        // 公開クエリの校正対象の演算(1件)を解決し、固定の校正値を登録する。
        // 読取条件は固定データのメモリ DB に対する固定値。新しく開いたメモリ DB はストアの移動が無いのでデータの版は 0、表は全件メモリ上に常駐する。
        // CPU 数とメモリ上限は計測値ではなく、実行環境と DB 設定の値をそのまま使う。
        internal static 登録した統計 手動設定(DatabaseContainer 対象DB,DatabaseQuery 対象クエリ,long 外側の行数,long 内側の行数,
            double ハッシュ費用,double 主キー探索費用,型付き複合キー結合費用校正? 型付き複合キー=null){
            var (演算ID,演算箇所)=Assert.Single(対象クエリ.GetCalibrationSites!.Invoke());
            return new(演算ID,演算箇所,演算箇所に登録する(対象DB,演算箇所,外側の行数,内側の行数,ハッシュ費用,主キー探索費用,型付き複合キー));
        }
        // 演算箇所をビューの中で文字列として渡す API(Set.LeftJoinPairsWithPrimaryKey など)向け。計画に演算箇所が載らないので、その文字列に登録する。
        internal static 取り込み結合費用校正 演算箇所に登録する(DatabaseContainer 対象DB,string 演算箇所,long 外側の行数,long 内側の行数,
            double ハッシュ費用,double 主キー探索費用,型付き複合キー結合費用校正? 型付き複合キー=null){
            var 予算=対象DB.ExecutionResources.Budget;
            var 読取条件=new 取り込み結合校正入力(
                OuterRows:外側の行数,InnerRows:内側の行数,
                OuterResidency:(ulong)QueryStorageResidency.Resident,InnerResidency:(ulong)QueryStorageResidency.Resident,
                StoreRevision:0,LogicalProcessors:Environment.ProcessorCount,MemoryLimitBytes:予算.MemoryLimitBytes);
            var 識別子=$"manual-hash-{ハッシュ費用}-primary-key-{主キー探索費用}"+(型付き複合キー is null?"":$"-reserved-{型付き複合キー.ReservedMilliseconds}");
            var 校正=new 取り込み結合費用校正(読取条件,ハッシュ費用,主キー探索費用,識別子,DateTimeOffset.UnixEpoch){TypedComposite=型付き複合キー};
            予算.結合校正を公開する(対象DB.GetType().Assembly,演算箇所,校正);
            return 校正;
        }
    }
}
