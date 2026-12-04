namespace Seamless.Execution;

internal readonly record struct 取り込み結合の方式選択入力(string 演算箇所,ImportedJoinComparisonMode? 固定方式,
    bool 主キー探索が可能か,取り込み結合校正入力? 校正入力=null,bool 型付き複合キーを使用できるか=false,
    double 許容遅延率=0,long? 設定版=null);
