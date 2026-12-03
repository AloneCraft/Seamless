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
internal interface IImportedJoinWorkload{
    TransactionScope? Scope{get;}
    (long Rows,ulong Residency)? TryGetJoinWorkload();
}
/// <summary>実体化ビューと、IReader から見た表の読取専用取引ビュー(読取専用の集合)。操作は同じ取引の所有権・寿命に従う。</summary>
public sealed class ReadOnlyTransactionCollection<TKey,TRecord>(TransactionCollection<TKey,TRecord> collection):global::Seamless.Collections.ISet<TRecord>,IImportedJoinWorkload where TKey:notnull{
    internal TransactionCollection<TKey,TRecord> Collection=>collection;
    public TransactionRows<TKey,TRecord> Rows=>collection.Rows;
    public TRecord this[TKey key]=>collection[key];
    public bool TryGetValue(TKey key,[global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TRecord row)=>collection.TryGetValue(key,out row);
    /// <summary>生成器が同じ等値性を証明した整数主キーを、読み取り専用スナップショットの既定符号化で直接探索できるか。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public bool SupportsCanonicalPrimaryKeyLookup=>collection.SupportsCanonicalPrimaryKeyLookup;
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Execution.ImportedJoinComparisonMode? ImportedJoinPin(string site,global::System.Reflection.Assembly queryAssembly)=>
        collection.Scope.ImportedJoinPin(site,queryAssembly);
    TransactionScope IImportedJoinWorkload.Scope=>collection.Scope;
    (long Rows,ulong Residency)? IImportedJoinWorkload.TryGetJoinWorkload()=>collection.TryGetJoinWorkload();

    /// <summary>生成された一意キー結合の作業領域を、内側を読み始める前に予約する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? TryReserveImportedHash(string site,out ImportedJoinLookupRoute route)=>
        this.TryReserveImportedHashCore(site,collection.KeyOf,ImportedJoinLookupRoute.HashReserved,ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied,
            ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable,out route);

    /// <summary>校正が選んだ型付き複合キーの作業領域を確保する。失敗時は型付き主キー探索に切り替える。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? TryReserveCalibratedTypedHash(string site,out ImportedJoinLookupRoute route)=>
        this.TryReserveImportedHashCore(site,collection.KeyOf,ImportedJoinLookupRoute.HashReservedTypedCalibrated,
            ImportedJoinLookupRoute.PrimaryKeyTypedHashReservationDenied,ImportedJoinLookupRoute.PrimaryKeyTypedHashWorkspaceUnavailable,out route);

    /// <summary>生成側が等値性を証明した32ビット整数を一時探索表のキーに使う。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<int,TRecord>? TryReserveImportedInt32Hash(string site,Func<TRecord,int> keyOf,out ImportedJoinLookupRoute route)=>
        this.TryReserveImportedHashCore(site,keyOf,ImportedJoinLookupRoute.HashReservedInt32,ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied,
            ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable,out route);

    private global::Seamless.Linq.ReservedPrimaryKeyLookup<TLookupKey,TRecord>? TryReserveImportedHashCore<TLookupKey>(string site,Func<TRecord,TLookupKey> keyOf,
        ImportedJoinLookupRoute reserved,ImportedJoinLookupRoute rejected,ImportedJoinLookupRoute unavailable,out ImportedJoinLookupRoute route) where TLookupKey:notnull{
        route=unavailable;
        if(!this.SupportsCanonicalPrimaryKeyLookup){throw new NotSupportedException("The join does not support the canonical primary key.");}
        if(collection.Scope.QueryMemoryBudget is not{} budget||collection.TryGetJoinWorkload() is not{} workload){return null;}
        var lookup=global::Seamless.Linq.ReservedPrimaryKeyLookup<TLookupKey,TRecord>.TryCreate(keyOf,workload.Rows,budget,out var denied);
        if(lookup is not null){
            route=reserved;
            ImportedJoinComparison.RecordReservedHashBytes(site,lookup.ReservedBytes);
        }else if(denied){
            route=rejected;
        }
        return lookup;
    }

    /// <summary>開発比較の常駐モデルが選んだ方式に従い、必要な場合だけ作業領域を予約する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? SelectResidentModelHash(string site,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,out ImportedJoinLookupRoute route)=>
        this.SelectResidentModelHashCore(site,outer,null,null,out _,out route);

    /// <summary>生成結合のキー型に合う基礎測定で方式を選び、必要な場合だけ作業領域を予約する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? SelectResidentModelHash(string site,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,bool nullLiftedKey,out ImportedJoinLookupRoute route)=>
        this.SelectResidentModelHashCore(site,outer,nullLiftedKey,null,out _,out route);

    /// <summary>単一整数の等値性を証明した生成結合では、整数の一時探索表も選択に含める。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? SelectResidentModelHash(string site,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,bool nullLiftedKey,Func<TRecord,int> int32KeyOf,
        out global::Seamless.Linq.ReservedPrimaryKeyLookup<int,TRecord>? int32Hash,out ImportedJoinLookupRoute route)=>
        this.SelectResidentModelHashCore(site,outer,nullLiftedKey,int32KeyOf,out int32Hash,out route);

    private global::Seamless.Linq.ReservedPrimaryKeyLookup<TKey,TRecord>? SelectResidentModelHashCore(string site,
        [global::Seamless.Linq.UnorderedEnumerable]object? outer,bool? nullLiftedKey,Func<TRecord,int>? int32KeyOf,
        out global::Seamless.Linq.ReservedPrimaryKeyLookup<int,TRecord>? int32Hash,out ImportedJoinLookupRoute route){
        var input=this.SupportsCanonicalPrimaryKeyLookup&&Unsafe.SizeOf<TKey>()==sizeof(int)&&Unsafe.SizeOf<TRecord>()==2*sizeof(int)
            &&!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&!RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()
            ?this.ReadCalibrationInput(outer,collection.Scope):null;
        int32Hash=null;
        var decision=ImportedJoinComparison.ChooseResident(site,input,nullLiftedKey,int32KeyOf is not null);
        if(decision.SelectedRoute=="ReservedHashInt32"&&int32KeyOf is not null){
            int32Hash=this.TryReserveImportedInt32Hash(site,int32KeyOf,out route);
            return null;
        }
        if(decision.SelectedRoute=="ReservedHash"){return this.TryReserveImportedHash(site,out route);}
        route=decision.SelectedRoute switch{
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
        var scope=collection.Scope;
        var dedicatedCalibration=ImportedJoinComparison.DedicatedCalibration(site,scope,queryAssembly);
        var calibration=dedicatedCalibration??scope.ImportedJoinCalibration(site,queryAssembly);
        var input=calibration is not null||ImportedJoinComparison.ShouldReadCalibrationInput(site)
            ?this.ReadCalibrationInput(outer,scope):null;
        ImportedJoinComparison.ObserveCalibrationInput(site,input,scope,queryAssembly);
        var pin=dedicatedCalibration is null?scope.ImportedJoinPin(site,queryAssembly):null;
        var policy=typedCompositeEligible&&pin is null&&calibration is{TypedComposite:not null}&&input==calibration.Input
            ?scope.ImportedJoinCalibrationPolicy:default;
        return ImportedJoinComparison.SelectRoute(site,pin,this.SupportsCanonicalPrimaryKeyLookup,calibration,input,typedCompositeEligible,
            policy.DelayPercent,policy.Revision);
    }

    private ImportedJoinCalibrationInput? ReadCalibrationInput([global::Seamless.Linq.UnorderedEnumerable]object? outer,TransactionScope scope){
        if(outer is not IImportedJoinWorkload left||!ReferenceEquals(left.Scope,scope)
            ||left.TryGetJoinWorkload() is not{} outerWorkload||collection.TryGetJoinWorkload() is not{} innerWorkload){return null;}
        return new(outerWorkload.Rows,innerWorkload.Rows,outerWorkload.Residency,innerWorkload.Residency,
            scope.ImportedJoinStoreRevision,Environment.ProcessorCount,scope.ImportedJoinMemoryLimit);
    }
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public void RecordImportedJoinRoute(string site,global::System.Reflection.Assembly queryAssembly,ImportedJoinLookupRoute route)=>
        this.RecordImportedJoinRoute(site,queryAssembly,route,null);
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public void RecordImportedJoinRoute(string site,global::System.Reflection.Assembly queryAssembly,ImportedJoinLookupRoute route,int operatorId)=>
        this.RecordImportedJoinRoute(site,queryAssembly,route,(int?)operatorId);
    private void RecordImportedJoinRoute(string site,global::System.Reflection.Assembly queryAssembly,ImportedJoinLookupRoute route,int? operatorId){
        var calibration=route is ImportedJoinLookupRoute.PrimaryKeyCalibrated or ImportedJoinLookupRoute.HashCalibrated
            or ImportedJoinLookupRoute.HashCalibrationMismatch or ImportedJoinLookupRoute.HashReservedTypedCalibrated
            or ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated or ImportedJoinLookupRoute.PrimaryKeyTypedHashReservationDenied
            or ImportedJoinLookupRoute.PrimaryKeyTypedHashWorkspaceUnavailable
                ?ImportedJoinComparison.DedicatedCalibration(site,collection.Scope,queryAssembly)
                    ??collection.Scope.ImportedJoinCalibration(site,queryAssembly):null;
        QueryProfiler.RecordImportedJoinDecision(site,route,calibration,operatorId,
            calibration?.TypedComposite is not null&&route!=ImportedJoinLookupRoute.HashCalibrationMismatch
                ?collection.Scope.ImportedJoinCalibrationPolicy:null);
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
