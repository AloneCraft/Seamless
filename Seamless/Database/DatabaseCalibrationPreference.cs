namespace Seamless.Database;

/// <summary>対象DBの実行開始時に読む省メモリ選択の設定と保存版。</summary>
internal sealed class DB校正設定{
    internal DB校正設定(long 設定版,double 許容遅延率){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(設定版,"revision");
        if(!double.IsFinite(許容遅延率)||許容遅延率<0){
            throw new ArgumentOutOfRangeException("maximumLowMemoryDelayPercent");
        }
        this.設定版=設定版;
        this.許容遅延率=許容遅延率;
    }

    internal long 設定版{get;}
    internal double 許容遅延率{get;}
}
