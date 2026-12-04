using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Seamless.Execution;
namespace Seamless.Transactions.Collections;
internal interface 取り込み結合の校正入力元{
    TransactionScope? 読取スコープ{get;}
    (long Rows,ulong Residency)? 結合の入力条件を取得する();
    bool 結合のストアを集める(HashSet<JoinStorageTableId> 表一覧);
}
/// <summary>実体化ビューと、IReader から見た表の読取専用取引ビュー(読取専用の集合)。操作は同じ取引の所有権・寿命に従う。</summary>
public sealed class ReadOnlyTransactionCollection<TKey,TRecord>(TransactionCollection<TKey,TRecord> collection):global::Seamless.Collections.ISet<TRecord>,取り込み結合の校正入力元 where TKey:notnull{
    internal TransactionCollection<TKey,TRecord> Collection=>collection;
    public TransactionRows<TKey,TRecord> Rows=>collection.Rows;
    public TRecord this[TKey key]=>collection[key];
    public bool TryGetValue(TKey key,[global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TRecord row)=>collection.TryGetValue(key,out row);
    /// <summary>生成器が同じ等値性を証明した整数主キーを、読み取り専用スナップショットの既定符号化で直接探索できるか。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public bool SupportsCanonicalPrimaryKeyLookup=>collection.SupportsCanonicalPrimaryKeyLookup;
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Execution.ImportedJoinComparisonMode? ImportedJoinPin(string site,global::System.Reflection.Assembly queryAssembly)=>
        collection.Scope.取り込み結合の固定方式を取得する(site,queryAssembly);
    TransactionScope 取り込み結合の校正入力元.読取スコープ=>collection.Scope;
    (long Rows,ulong Residency)? 取り込み結合の校正入力元.結合の入力条件を取得する()=>collection.結合の入力条件を取得する();
    bool 取り込み結合の校正入力元.結合のストアを集める(HashSet<JoinStorageTableId> 表一覧){
        表一覧.Add(collection.JoinStorageTableId);
        return true;
    }

    /// <summary>生成された一意キー結合の作業領域を、内側を読み始める前に予約する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? TryReserveImportedHash(string site,out ImportedJoinLookupRoute route)=>
        this.取り込み結合の探索表を予約する(site,collection.KeyOf,ImportedJoinLookupRoute.HashReserved,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,
            ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable,out route);

    /// <summary>校正が選んだ型付き複合キーの作業領域を確保する。失敗時は型付き主キー探索に切り替える。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? TryReserveCalibratedTypedHash(string site,out ImportedJoinLookupRoute route)=>
        this.取り込み結合の探索表を予約する(site,collection.KeyOf,ImportedJoinLookupRoute.HashReservedTypedCalibrated,
            ImportedJoinLookupRoute.PrimaryKeyTypedHashReservationDenied,ImportedJoinLookupRoute.PrimaryKeyTypedHashWorkspaceUnavailable,out route);

    /// <summary>生成側が等値性を証明した32ビット整数を一時探索表のキーに使う。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<int,TRecord>? TryReserveImportedInt32Hash(string site,Func<TRecord,int> keyOf,out ImportedJoinLookupRoute route)=>
        this.取り込み結合の探索表を予約する(site,keyOf,ImportedJoinLookupRoute.HashReservedInt32,ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied,
            ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable,out route);

    private global::Seamless.Linq.ReservedPrimaryKeyLookup<TLookupKey,TRecord>? 取り込み結合の探索表を予約する<TLookupKey>(string 演算箇所,Func<TRecord,TLookupKey> キーを取得する,
        ImportedJoinLookupRoute 予約済みか,ImportedJoinLookupRoute 不採用の結果,ImportedJoinLookupRoute 利用不能の理由,out ImportedJoinLookupRoute 経路) where TLookupKey:notnull{
        経路=利用不能の理由;
        if(!this.SupportsCanonicalPrimaryKeyLookup){throw new NotSupportedException("The join does not support the canonical primary key.");}
        if(collection.Scope.QueryMemoryBudget is not{} 予算||collection.結合の入力条件を取得する() is not{} 校正入力)
            return null;
        var 探索表=global::Seamless.Linq.ReservedPrimaryKeyLookup<TLookupKey,TRecord>.TryCreate(キーを取得する,校正入力.Rows,予算,out var 予約を拒否されたか);
        if(探索表 is not null){
            経路=予約済みか;
            ImportedJoinComparison.予約付きハッシュのバイト数を記録する(演算箇所,探索表.ReservedBytes);
        }else if(予約を拒否されたか){
            経路=不採用の結果;
        }
        return 探索表;
    }

    /// <summary>開発比較の常駐モデルが選んだ方式に従い、必要な場合だけ作業領域を予約する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? SelectResidentModelHash(string site,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,out ImportedJoinLookupRoute route)=>
        this.常駐モデルのハッシュ方式を選ぶ(site,outer,null,null,out _,out route);

    /// <summary>生成結合のキー型に合う基礎測定で方式を選び、必要な場合だけ作業領域を予約する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? SelectResidentModelHash(string site,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,bool nullLiftedKey,out ImportedJoinLookupRoute route)=>
        this.常駐モデルのハッシュ方式を選ぶ(site,outer,nullLiftedKey,null,out _,out route);

    /// <summary>単一整数の等値性を証明した生成結合では、整数の一時探索表も選択に含める。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? SelectResidentModelHash(string site,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,bool nullLiftedKey,Func<TRecord,int> int32KeyOf,
        out global::Seamless.Linq.ReservedPrimaryKeyLookup<int,TRecord>? int32Hash,out ImportedJoinLookupRoute route)=>
        this.常駐モデルのハッシュ方式を選ぶ(site,outer,nullLiftedKey,int32KeyOf,out int32Hash,out route);

    private global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? 常駐モデルのハッシュ方式を選ぶ(string 演算箇所,
        [global::Seamless.Linq.UnorderedEnumerable]object? 外側入力,bool? NULL許容キーか,Func<TRecord,int>? 整数キーを取得する,
        out global::Seamless.Linq.ReservedPrimaryKeyLookup<int,TRecord>? 整数の探索表,out ImportedJoinLookupRoute 経路){
        var 校正入力=this.SupportsCanonicalPrimaryKeyLookup&&Unsafe.SizeOf<TKey>()==sizeof(int)&&Unsafe.SizeOf<TRecord>()==2*sizeof(int)
            &&!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&!RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()
            ?this.校正入力を取得する(外側入力,collection.Scope):null;
        整数の探索表=null;
        var 判断=ImportedJoinComparison.常駐結合方式を選択する(演算箇所,校正入力,NULL許容キーか,整数キーを取得する is not null);
        if(判断.SelectedRoute=="ReservedHashInt32"&&整数キーを取得する is not null){
            整数の探索表=this.TryReserveImportedInt32Hash(演算箇所,整数キーを取得する,out 経路);
            return null;
        }
        if(判断.SelectedRoute=="ReservedHash"){return this.TryReserveImportedHash(演算箇所,out 経路);}
        経路=判断.SelectedRoute switch{
            "PrimaryKey"=>ImportedJoinLookupRoute.PrimaryKeyResidentModel,
            "Hash"=>ImportedJoinLookupRoute.HashResidentModel,
            _=>ImportedJoinLookupRoute.HashResidentModelUnavailable
        };
        return null;
    }

    /// <summary>生成結合の明示指定と、同じ読み取り条件で計測した費用を適用する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public ImportedJoinLookupRoute SelectImportedJoinRoute(string site,global::System.Reflection.Assembly queryAssembly,[global::Seamless.Linq.UnorderedEnumerable]object? outer)=>
        this.SelectImportedJoinRoute(site,queryAssembly,outer,typedCompositeEligible:false);

    /// <summary>生成側が型付き複合キーを証明した結合の校正候補を選ぶ。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public ImportedJoinLookupRoute SelectImportedJoinRoute(string site,global::System.Reflection.Assembly queryAssembly,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,bool typedCompositeEligible){
        var 選択入力=this.CreateStrategySelectionInput(outer);
        return this.GetPlanCalibrationSnapshot(queryAssembly).SelectImportedJoinStrategy(site,typedCompositeEligible,in 選択入力);
    }

    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public PlanCalibrationSnapshot GetPlanCalibrationSnapshot(global::System.Reflection.Assembly queryAssembly)=>new(collection.Scope,queryAssembly);

    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public StrategySelectionInput CreateStrategySelectionInput([global::Seamless.Linq.UnorderedEnumerable]object? outer)=>
        new(outer,this,this.SupportsCanonicalPrimaryKeyLookup);

    private 取り込み結合校正入力? 校正入力を取得する([global::Seamless.Linq.UnorderedEnumerable]object? 外側入力,TransactionScope 読取スコープ)=>
        new StrategySelectionInput(外側入力,this,false).結合の校正入力を取得する(読取スコープ);
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public void RecordImportedJoinRoute(string site,global::System.Reflection.Assembly queryAssembly,ImportedJoinLookupRoute route)=>
        this.取り込み結合の経路を記録する(site,queryAssembly,route,null);
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public void RecordImportedJoinRoute(string site,global::System.Reflection.Assembly queryAssembly,ImportedJoinLookupRoute route,int operatorId)=>
        this.取り込み結合の経路を記録する(site,queryAssembly,route,(int?)operatorId);
    private void 取り込み結合の経路を記録する(string 演算箇所,global::System.Reflection.Assembly クエリのアセンブリ,ImportedJoinLookupRoute 経路,int? 演算ID){
        if(QueryProfiler.Current is null){
            // ベンチマークは詳細診断を使わずに実経路と演算IDを照合する。
            ImportedJoinComparison.実行した経路を記録する(演算箇所,経路,演算ID);
            return;
        }
        var 校正=経路 is ImportedJoinLookupRoute.PrimaryKeyCalibrated or ImportedJoinLookupRoute.HashCalibrated
            or ImportedJoinLookupRoute.HashCalibrationMismatch or ImportedJoinLookupRoute.HashReservedTypedCalibrated
            or ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated or ImportedJoinLookupRoute.PrimaryKeyTypedHashReservationDenied
            or ImportedJoinLookupRoute.PrimaryKeyTypedHashWorkspaceUnavailable
                ?ImportedJoinComparison.専用校正を取得する(演算箇所,collection.Scope,クエリのアセンブリ)
                    ??collection.Scope.取り込み結合校正を取得する(演算箇所,クエリのアセンブリ):null;
        QueryProfiler.取り込み結合の判断を記録する(演算箇所,経路,校正,演算ID,
            校正?.TypedComposite is not null&&経路!=ImportedJoinLookupRoute.HashCalibrationMismatch
                ?collection.Scope.取り込み結合の校正設定:null);
    }

    /// <summary>生成した主キー結合で、外側キーの評価前に右側の可視行の有無を調べる。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public bool HasRowsForPrimaryKeyLookup(){
        if(collection.TryGetKnownRowPresence() is{} known){return known;}
        using var rows=this.GetEnumerator();
        return rows.MoveNext();
    }
    public bool ContainsKey(TKey key)=>collection.ContainsKey(key);
    public bool Contains(TRecord row)=>collection.Contains(row);
    // [件数] 走査で数える(O(n))。
    public int Count{get{var count=collection.CountRows();return count>int.MaxValue?throw new OverflowException("行数が Int32 の範囲を超えています。GetLongCount を使ってください。"):(int)count;}}
    public long GetLongCount()=>collection.CountRows();
    public IEnumerator<TRecord> GetEnumerator()=>collection.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
}
