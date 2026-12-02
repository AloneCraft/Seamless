namespace Seamless.Database;

/// <summary>対象DBの実行開始時に読む省メモリ選択の設定と保存版。</summary>
internal sealed class DatabaseCalibrationPreference{
    internal DatabaseCalibrationPreference(long revision,double maximumLowMemoryDelayPercent){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        if(!double.IsFinite(maximumLowMemoryDelayPercent)||maximumLowMemoryDelayPercent<0){
            throw new ArgumentOutOfRangeException(nameof(maximumLowMemoryDelayPercent));
        }
        this.Revision=revision;
        this.MaximumLowMemoryDelayPercent=maximumLowMemoryDelayPercent;
    }

    internal long Revision{get;}
    internal double MaximumLowMemoryDelayPercent{get;}
}
