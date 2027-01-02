using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

/*
JoinBase は Join/GroupJoin/LeftJoin/RightJoin 系の lookup 構築を共有する基底。

入力例:
  outer.Join(inner, o => o.Id, i => i.ParentId, (o, i) => ...)

生成例:
  var lookup = BuildLookup(inner, comparer);
  while(outer.TryGetNext(out var v)) {
      var outerKey = outerKeySelector(v);
      if(lookup.TryGetValue(outerKey, out var group)) {
          foreach(var innerItem in group) {
              current = resultSelector(v, innerItem);
              return true;
          }
      }
  }

バリエーション:
  - Join は inner lookup の一致要素を順に返す。
  - GroupJoin は一致 group 全体を resultSelector に渡す。
  - LeftJoin/RightJoin は一致しない側の default/null 相当も状態機械で返す。
  - resultSelector が匿名型を返す場合は TResult factory か delegate 保持に寄せる。
*/
internal abstract class JoinBase(int 番号,Enumerable outer,Enumerable inner,KeySelector outerKeySelector,KeySelector innerKeySelector,FuncFragment resultSelector,string comparer):Enumerable(番号) {
    internal Enumerable TransactionOuter=>this.outerSource;
    internal Enumerable TransactionInner=>this.innerSource;
    internal FuncFragment TransactionOuterKey=>this.outerKey;
    internal FuncFragment TransactionInnerKey=>this.innerKey;
    internal FuncFragment TransactionResult=>this.resultSelector;
    internal string TransactionComparer=>this.comparerExpression;
    internal int TransactionNumber=>番号;
    /// <summary>検索表へしまう列。null なら行の全部をしまう。</summary>
    internal JoinColumns? Columns{get;set;}
    // Explicit Fragment child visitor
    protected override IEnumerable<Fragment> GetChildFragments() {
        foreach(var child in base.GetChildFragments()) {
                yield return child;
        }
        if(this.outerSource is { } __visitorChild_outer) {
            yield return __visitorChild_outer;
        }
        if(this.innerSource is { } __visitorChild_inner) {
            yield return __visitorChild_inner;
        }
    }
    protected override IEnumerable<FuncFragment> GetChildFunctions() {
        foreach(var function in base.GetChildFunctions()) {
                yield return function;
        }
        if(this.outerKey is { } __visitorChild_outerKeySelector) {
            yield return __visitorChild_outerKeySelector;
        }
        if(this.innerKey is { } __visitorChild_innerKeySelector) {
            yield return __visitorChild_innerKeySelector;
        }
        if(this.resultSelector is { } __visitorChild_resultSelector) {
            yield return __visitorChild_resultSelector;
        }
    }

    protected readonly Enumerable outerSource = outer;
    protected readonly Enumerable innerSource = inner;
    protected readonly FuncFragment outerKey = outerKeySelector.Function;
    protected readonly FuncFragment innerKey = innerKeySelector.Function;
    protected readonly FuncFragment resultSelector = resultSelector;
    protected readonly bool UsesDefaultJoinComparer=comparer=="null";
    protected readonly string comparerExpression = RenderJoinComparer(comparer,innerKeySelector.Function);
    private static string RenderJoinComparer(string comparer,FuncFragment key){
        if(comparer!="null"||key.TupleHashMembers.Length==0){
            return comparer;
        }
        var parts=string.Join("",key.TupleHashMembers.Select(static member=>$"hash.Add(value.{member});"));
        return $"global::System.Collections.Generic.EqualityComparer<{key.ReturnTypeName}>.Create(static (left,right)=>left.Equals(right),static value=>{{var hash=new global::System.HashCode();{parts}return hash.ToHashCode();}})";
    }
    protected override Enumerable PrimarySource => this.outerSource;
    protected bool UseResultTypeParam => this.resultSelector.RequiresResultTypeParameter;
    protected string InnerKeyType => FuncReturnTypeName(this.innerKey);
    protected string InnerElementType => this.innerSource.ElementType;
    protected string OuterElementType => this.outerSource.ElementType;
    // skipNullKeys: null キーの内側を探索表に入れない(System.Linq の Join / GroupJoin / LeftJoin と同じ。null キーは何とも一致しない)。
    // true にするときは、呼び出し側の構造体に IsNullKey を置く。
    protected string BuildLookupBody(bool skipNullKeys,string logicalInnerCounterMethod) => skipNullKeys ? $$"""
        private static global::Seamless.Linq.Lookup<{{this.InnerKeyType}},{{this.InnerElementType}}> BuildLookup(TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{this.InnerKeyType}}>? comparer{{this.ClosureParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}}){
            var __hasCnt=inner.TryGetNonEnumeratedCount(out var __cnt);
            if(__hasCnt) global::Seamless.Linq.LinqCounterScope.IncrementHashCapacityHintUsed();
            var __lookupBuilder=new global::Seamless.Linq.LookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}>(__hasCnt ? __cnt : 0,comparer,true);
            using var {{this.innerEnumerator}}=inner;
            while({{this.innerEnumerator}}.TryGetNext(out var __mn102)){
                {{this.CounterCall(logicalInnerCounterMethod)}}
                var {{this.item}}=__mn102;
                {{this.InnerKeyType}} {{this.key}}=default!;
                {{this.FuncAssignStaticIndented("        ",this.innerKey,nameof(this.innerKey),this.key,this.item)}}
                if(IsNullKey({{this.key}})){
                    continue;
                }
                {{this.CounterCall("IncrementHashBuild")}}
                {{this.CounterCall("IncrementBufferAdd")}}
                __lookupBuilder.Add({{this.key}},{{this.item}});
            }
            return __lookupBuilder.BuildPooledAndClear();
        }
        """ : $$"""
        private static global::Seamless.Linq.Lookup<{{this.InnerKeyType}},{{this.InnerElementType}}> BuildLookup(TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{this.InnerKeyType}}>? comparer{{this.ClosureParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}}){
            var __hasCnt=inner.TryGetNonEnumeratedCount(out var __cnt);
            if(__hasCnt) global::Seamless.Linq.LinqCounterScope.IncrementHashCapacityHintUsed();
            var __lookupBuilder=new global::Seamless.Linq.LookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}>(__hasCnt ? __cnt : 0,comparer,true);
            using var {{this.innerEnumerator}}=inner;
            while({{this.innerEnumerator}}.TryGetNext(out var __mn103)){
                {{this.CounterCall(logicalInnerCounterMethod)}}
                var {{this.item}}=__mn103;
                {{this.InnerKeyType}} {{this.key}}=default!;
                {{this.FuncAssignStaticIndented("        ",this.innerKey,nameof(this.innerKey),this.key,this.item)}}
                {{this.CounterCall("IncrementHashBuild")}}
                {{this.CounterCall("IncrementBufferAdd")}}
                __lookupBuilder.Add({{this.key}},{{this.item}});
            }
            return __lookupBuilder.BuildPooledAndClear();
        }
        """;
    protected static string BuildFactorySource(string structName,string factoryMethodName,string outerTypeName,string innerTypeName,string resultTypeName,string comparerTypeName,string outerCtorSuffix,string innerCtorSuffix,string resultCtorSuffix,string outerFactoryArgsSuffix,string innerFactoryArgsSuffix,string resultFactoryArgsSuffix,bool useResultTypeParam) => !useResultTypeParam ? string.Empty : $$"""
        {{AggressiveInliningAttribute}}
        private static global::Seamless.Linq.ValueEnumerable<{{structName}}<TOuterEnum,TInnerEnum,TResult>,TResult> {{factoryMethodName}}<TOuterEnum,TInnerEnum,TResult>(TOuterEnum outer,TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{comparerTypeName}}>? comparer{{outerCtorSuffix}}{{innerCtorSuffix}}{{resultCtorSuffix}})
            where TOuterEnum : struct, global::Seamless.Linq.IValueEnumerator<{{outerTypeName}}>
            where TInnerEnum : struct, global::Seamless.Linq.IValueEnumerator<{{innerTypeName}}>
            => new(new {{structName}}<TOuterEnum,TInnerEnum,TResult>(outer,inner,comparer{{outerFactoryArgsSuffix}}{{innerFactoryArgsSuffix}}{{resultFactoryArgsSuffix}}));
        """;
}
