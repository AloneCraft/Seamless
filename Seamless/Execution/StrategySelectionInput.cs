using System.Collections.Generic;
using System.Linq;
using Seamless.Transactions;
using Seamless.Transactions.Collections;

namespace Seamless.Execution;

/// <summary>生成済みの演算が方式判定に渡す、現在の読み取り入力。</summary>
[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
public readonly struct StrategySelectionInput{
    private readonly 取り込み結合の校正入力元? 外側入力;
    internal 取り込み結合の校正入力元 内側入力{get;}
    internal bool 主キー探索を使えるか{get;}

    internal StrategySelectionInput(object? 外側入力,取り込み結合の校正入力元 右入力元,bool 主キー探索が適格か){
        this.外側入力=外側入力 as 取り込み結合の校正入力元;
        this.内側入力=右入力元;
        this.主キー探索を使えるか=主キー探索が適格か;
    }

    internal 取り込み結合校正入力? 結合の校正入力を取得する(TransactionScope 読取スコープ){
        if(this.外側入力 is null||!ReferenceEquals(this.外側入力.読取スコープ,読取スコープ)
            ||this.外側入力.結合の入力条件を取得する() is not{} 外側||this.内側入力.結合の入力条件を取得する() is not{} 内側)
            return null;
        return new(外側.Rows,内側.Rows,外側.Residency,内側.Residency,読取スコープ.取り込み結合のストア世代,
            global::System.Environment.ProcessorCount,読取スコープ.取り込み結合のメモリ上限);
    }

    internal (JoinStorageTableId[]? Outer,JoinStorageTableId[]? Inner) 校正対象ストアを取得する(TransactionScope 読取スコープ)=>
        (対象表を集める(this.外側入力,読取スコープ),対象表を集める(this.内側入力,読取スコープ));

    private static JoinStorageTableId[]? 対象表を集める(取り込み結合の校正入力元? 入力元,TransactionScope 読取スコープ){
        if(入力元 is null||!ReferenceEquals(入力元.読取スコープ,読取スコープ)){return null;}
        var 表一覧=new HashSet<JoinStorageTableId>();
        if(!入力元.結合のストアを集める(表一覧)){return null;}
        return 表一覧.OrderBy(表=>表.Partition).ThenBy(表=>表.TableId).ToArray();
    }
}
