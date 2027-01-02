using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal class Join(int 番号,Enumerable outer,Enumerable inner,KeySelector outerKeySelector,KeySelector innerKeySelector,FuncFragment resultSelector,string comparer):JoinBase(番号,outer,inner,outerKeySelector,innerKeySelector,resultSelector,comparer) {
    private JoinConsumptionPlan? consumptionPlan;
    internal bool 段階の入出力を計測するか{get;set;}
    internal bool 段階の探索経路を計測するか{get;set;}
    private 取り込み表の主キー探索の証明? 取り込み表の主キーの証明{get;set;}
    internal string? 判断する演算箇所=>this.ConsumptionPlan.Lookup==JoinLookupKind.Elements&&this.取り込み表の主キーの証明?.演算箇所の識別子 is{} origin
        ?origin+":"+this.FragmentIndex.ToString(global::System.Globalization.CultureInfo.InvariantCulture):null;
    internal bool 方式を比較できるか=>this.取り込み表の主キーの証明?.固定方式を比較できるか==true;
    internal bool 方式を固定できるか=>this.取り込み表の主キーの証明?.固定方式を使えるか==true&&this.判断する演算箇所 is not null;
    internal bool 費用校正を使用できるか=>this.方式を固定できるか&&this.取り込み表の主キーの証明?.費用校正を使えるか==true
        &&this.校正の外側入力 is not null;
    // 絞り込みは再評価せず、実際の列挙器が保持する同じ読取表から校正条件を得る。
    private Root? 校正の外側入力=>this.outerSource switch{
        Root{ProvidesRemainingEnumerator:true} root=>root,
        Where_predicate{Source:Root{ProvidesRemainingEnumerator:true} root}=>root,
        PipelineEnumerable{Source:Root{ProvidesRemainingEnumerator:true} root} pipeline
            when pipeline.Stages.All(static stage=>stage.Kind==PipelineStageKind.Where)=>root,
        _=>null
    };
    internal bool 予約付きハッシュを使えるか=>this.費用校正を使用できるか&&this.取り込み表の主キーの証明?.予約付きハッシュを使えるか==true;
    internal bool 整数キーの予約付きハッシュを使えるか=>this.予約付きハッシュを使えるか&&this.取り込み表の主キーの証明?.整数キーの列 is not null;
    internal bool 常駐モデルを使えるか=>this.予約付きハッシュを使えるか&&this.取り込み表の主キーの証明?.常駐モデルを使えるか==true;
    internal bool 常駐モデルで整数キーのハッシュを選べるか=>this.常駐モデルを使えるか&&this.整数キーの予約付きハッシュを使えるか&&this.取り込み表の主キーの証明?.常駐モデルで整数キーのハッシュを選べるか==true;
    private 取り込み表の結合キー成分[]? 型付き複合キーの成分=>this.予約付きハッシュを使えるか&&
        this.取り込み表の主キーの証明 is {型付き複合キーで探索できるか:true,複合キーの成分:{} parts}&&parts.All(part=>part.探索側の列 is not null)?parts:null;
    internal bool 型付き複合キーの校正を使えるか=>this.型付き複合キーの成分 is not null&&this.取り込み表の主キーの証明?.型付き複合キーの校正を使えるか==true;
    internal int? 判断対象の演算ID=>this.取り込み表の主キーの証明?.演算IDを渡せるか==true&&this.判断する演算箇所 is not null
        ?this.FragmentIndex:null;
    internal string? 校正判定型=>this.費用校正を使用できるか&&this.判断対象の演算ID is not null
        ?this.取り込み表の主キーの証明?.校正判定型:null;
    private string 探索経路を記録する(string 経路){
        if(this.判断する演算箇所 is not{} 演算箇所){return string.Empty;}
        var 演算IDの実引数=this.判断対象の演算ID is{} 演算ID?FormattableString.Invariant($",{演算ID}"):string.Empty;
        var 記録=$"global::Seamless.Execution.QueryProfiler.RecordImportedJoinDecision(\"{演算箇所}\",{経路}{演算IDの実引数});";
        if(this.費用校正を使用できるか){
            記録=$"if(__結合対象表 is null){{{記録}}}else{{__結合対象表.RecordImportedJoinRoute(\"{演算箇所}\",typeof({this.Struct}{this.StructTypeParameters}).Assembly,{経路}{演算IDの実引数});}}";
        }
        return 記録;
    }
    private const string 探索経路の型名="global::Seamless.Execution.ImportedJoinLookupRoute";
    internal void 取り込み表の主キー探索を使う(取り込み表の主キー探索の証明? キー探索の証明){
        if(キー探索の証明 is not null&&this.innerSource is Root{ProvidesRemainingEnumerator:true} ルート&&this.UsesDefaultJoinComparer
            &&!ルート.TreeContainsNoHoist()&&!this.outerKey.ContainsNoHoist&&!this.innerKey.ContainsNoHoist){
            this.取り込み表の主キーの証明=キー探索の証明;
            ルート.ExposeImportedJoinSource=true;
            if(キー探索の証明.費用校正を使えるか&&this.校正の外側入力 is{} 外側の入力起点){
                外側の入力起点.ExposeImportedJoinSource=true;
                if(this.outerSource is Where_predicate where){where.ExposeImportedJoinSource=true;}
                if(this.outerSource is PipelineEnumerable pipeline){pipeline.ExposeImportedJoinSource=true;}
            }
        }
    }
    private const string 段階計測器の型名="global::Seamless.Linq.JoinStageMeasurement.GeneratedCounter";
    private bool 列挙を計測するか=>this.段階の入出力を計測するか&&!this.ProbesInnerRange()
        &&this.ConsumptionPlan.Lookup is not (JoinLookupKind.Empty or JoinLookupKind.Singleton);
    private string 段階の件数を記録する(string 段階の記録先,string 値="")=>this.列挙を計測するか?$"__結合段階の計測器?.{段階の記録先}({値});":string.Empty;
    private string 段階計測の仮引数=>this.列挙を計測するか?$",{段階計測器の型名}? __結合段階の計測器":string.Empty;
    private string 段階計測の実引数=>this.列挙を計測するか?",this.__結合段階の計測器":string.Empty;
    private string 消費段階の計測器=>$"__結合の消費段階の計測器{番号}";
    private string 消費段階の開始=>this.段階の入出力を計測するか
        ?$"var {this.消費段階の計測器}=global::Seamless.Linq.JoinStageMeasurement.EnterGenerated(\"consume:{this.Struct}\");"
        :string.Empty;
    private string 消費段階の件数を記録する(string 入出力,string 値="")=>this.段階の入出力を計測するか
        ?$"{this.消費段階の計測器}?.{入出力}({値});":string.Empty;
    private JoinConsumptionPlan ConsumptionPlan=>this.consumptionPlan??=this.CreateConsumptionPlan(new(DemandWindow.Unknown,true,true,0));
    private JoinConsumptionPlan CreateConsumptionPlan(Demand demand){
        var range=this.CanProbeInnerRange();
        var counts=!this.UseResultTypeParam&&!range&&this.resultSelector.CanInlineAssign
            &&!this.resultSelector.CanInvokeAsDelegate&&!this.resultSelector.RequiresStatementInlining
            &&GroupBySupport.ResultIgnoresGroup(this.resultSelector);
        return JoinConsumptionPlan.Create(demand,range,counts,this.outerKey.ContainsNoHoist||this.innerKey.ContainsNoHoist||this.resultSelector.ContainsNoHoist,this.GetFixedInnerLookup());
    }
    internal void PlanConsumption(Demand demand,OptimizationTraceCollector? trace){
        this.consumptionPlan=this.CreateConsumptionPlan(demand);
        if(trace is not null){
            var run=trace.BeginRun(OptimizationLayer.Pipeline);
            trace.RecordPipeline(run,"SemanticPlan","JoinConsumptionPlan",1,1,1,0,"Join→Count",this.consumptionPlan.ToString());
            trace.EndRun(run,OptimizationLayer.Pipeline,1,OptimizationTermination.FixedPoint);
        }
    }
    public override string ElementType => this.UseResultTypeParam ? "TResult" : FuncReturnTypeName(this.resultSelector);
    protected override string StructTypeParameters => this.UseResultTypeParam
        ? this.StructTypeParametersWithOuter("TOuterEnum","TInnerEnum","TResult")
        : this.StructTypeParametersWithOuter("TOuterEnum","TInnerEnum");
    protected override string StructTypeConstraints =>
        $"where TOuterEnum:struct,global::Seamless.Linq.IValueEnumerator<{this.outerSource.ElementType}>\n    where TInnerEnum:struct,global::Seamless.Linq.IValueEnumerator<{this.innerSource.ElementType}>";
    public override string EnumeratorTypeName => this.UseResultTypeParam
        ? this.EnumeratorTypeNameWithOuter(this.outerSource.EnumeratorTypeName,this.innerSource.EnumeratorTypeName,"TResult")
        : this.EnumeratorTypeNameWithOuter(this.outerSource.EnumeratorTypeName,this.innerSource.EnumeratorTypeName);
    private string FactorySource => !this.UseResultTypeParam ? string.Empty : $$"""
        {{AggressiveInliningAttribute}}
        private static global::Seamless.Linq.ValueEnumerable<{{this.Struct}}<TOuterEnum,TInnerEnum,TResult>,TResult> {{this.FactoryMethodName}}<TOuterEnum,TInnerEnum,TResult>(TOuterEnum outer,TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{FuncReturnTypeName(this.innerKey)}}>? comparer{{this.ClosureParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}})
            where TOuterEnum:struct,global::Seamless.Linq.IValueEnumerator<{{this.outerSource.ElementType}}>
            where TInnerEnum:struct,global::Seamless.Linq.IValueEnumerator<{{this.innerSource.ElementType}}>
            => new(new {{this.Struct}}<TOuterEnum,TInnerEnum,TResult>(outer,inner,comparer{{this.ClosureArgsSuffixForFactory(this.outerKey,this.innerKey,this.resultSelector)}}));
        """;
    public override string StructMethod => JoinStaticMethods(JoinStaticMethods(JoinStaticMethods(
        this.outerKey.SupportingMemberSources,
        this.innerKey.SupportingMemberSources),
        this.resultSelector.SupportingMemberSources),
        this.FactorySource);
    public override string GetEnumeratorStruct => $$"""
        {{this.outerSource.GetEnumeratorStruct}}
        {{this.innerSource.GetEnumeratorStruct}}
        {{base.GetEnumeratorStruct}}
        """;
    public override string GetEnumeratorExpression => RenderEnumeratorExpressionWithClosure(this.EnumeratorTypeName,new[] { this.outerKey,this.innerKey,this.resultSelector },this.outerSource.GetEnumeratorExpression,this.innerSource.GetEnumeratorExpression,this.comparerExpression);
    public override string GetEnumeratorPrimaryConstructorParameters => $"TOuterEnum {this.e},TInnerEnum {this.innerEnumerator},global::System.Collections.Generic.IEqualityComparer<{FuncReturnTypeName(this.innerKey)}>? comparer{this.ClosureParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}";
    public override string GetEnumerableExpression => this.UseResultTypeParam ? $"{this.FactoryMethodName}({this.outerSource.GetEnumeratorExpression},{this.innerSource.GetEnumeratorExpression},{this.comparerExpression}{this.ClosureArgsSuffix(this.outerKey,this.innerKey,this.resultSelector)})" : base.GetEnumerableExpression;
    // 内側の探索表は、外側の最初の要素を得てから作る(System.Linq と同じ。外側が空・列を使わない終端なら、内側のキー選択子を評価しない)。
    public override string GetEnumeratorConstructor => this.CountsOnly()
        ? string.Empty
        : this.ProbesInnerRange()
        ? $$"""
            // 内側は Range で恒等キーなので、探索表を作らず区間 [始点,始点+個数) で一致を判定する(各キーに一致する内側は自身1つ)。
            this.{{this.innerEnumerator}}.TryGetNonEnumeratedCount(out var __内側入力の件数);
            this.{{this.innerLow}}=__内側入力の件数>0&&this.{{this.innerEnumerator}}.TryGetNext(out var __内側入力の先頭) ? __内側入力の先頭 : 0L;
            this.{{this.innerHigh}}=this.{{this.innerLow}}+__内側入力の件数;
            """
        : string.Empty;
    private string built=>this.費用校正を使用できるか?$"__探索経路を準備したか{番号}":$"__built{番号}";
    private string 探索表を構築する関数名=>this.費用校正を使用できるか?"探索表を構築する":"BuildLookup";
    // 最初の外側の要素を得た直後に、内側の探索表を作る文(2回目以降は何もしない)。
    private string LazyBuildStatement => this.CountsOnly()
        ? $"if(!this.{this.built}){{\n    this.{this.built}=true;\n    this.{this.lookup}=BuildCounts(this.{this.innerEnumerator},this.comparer{this.ClosureArgsSuffixForCtorBody(this.outerKey,this.innerKey,this.resultSelector)}{this.段階計測の実引数});\n}}"
        : $$"""
        if(!this.{{this.built}}){
            this.{{this.built}}=true;
            {{this.取り込み結合の探索を初期化する()}}
            {
                {{this.結合の探索表を構築するコード()}}
            }
            {{this.型付き複合キー探索を選ぶ()}}
        }
        """;
    private string 結合の探索表を構築するコード(){
        var record=this.探索経路を記録する(this.方式を固定できるか?"__結合経路":$"__主キー探索を使うか?{探索経路の型名}.HashReadOnlyCanonicalUnavailable:{探索経路の型名}.HashSwitchDisabled");
        var standard=$$"""
            {{record}}
            this.{{this.lookup}}={{this.探索表を構築する関数名}}(this.{{this.innerEnumerator}},this.comparer{{this.ClosureArgsSuffixForCtorBody(this.outerKey,this.innerKey,this.resultSelector)}}{{this.段階計測の実引数}});
            this.{{this.arranged}}=this.{{this.lookup}}.Arranged;
            {{this.探索表構築の終了を記録する($"in this.{this.lookup}")}}
            """;
        if(!this.予約付きハッシュを使えるか){return standard;}
        var reserved=this.予約付きハッシュを構築するコード("__予約付き探索表","予約付き探索表",record);
        if(this.整数キーの予約付きハッシュを使えるか){reserved+="\n"+this.予約付きハッシュを構築するコード("__整数キーの予約付き探索表","整数キーの予約付き探索表",record);}
        return $$"""
            {{reserved}}
            {
                {{standard}}
            }
            """;
    }

    private string 探索表構築の終了を記録する(string 探索表){
        if(this.予約付きハッシュを使えるか&&this.取り込み表の主キーの証明 is {探索表の構築を計測できるか:true} proof&&this.判断する演算箇所 is{} site){
            var argument=proof.探索表の領域を計測できるか?","+探索表:string.Empty;
            return $"global::Seamless.Execution.ImportedJoinComparison.RecordLookupBuildComplete(\"{site}\"{argument});";
        }
        return string.Empty;
    }

    private string 予約付きハッシュを構築するコード(string 探索表フィールド,string 探索表の変数名,string 経路を記録するコード)=>
        $$"""
            if(this.{{探索表フィールド}} is {} {{探索表の変数名}}){
                try{
                    {{経路を記録するコード}}
                    using var 右入力=this.{{this.innerEnumerator}};
                    while(右入力.TryGetNext(out var 右行)){
                        {{this.段階の件数を記録する("Right","右行")}}
                        {{this.CounterCall("IncrementLogicalJoinInner")}}
                        {{this.CounterCall("IncrementHashBuild")}}
                        {{this.CounterCall("IncrementBufferAdd")}}
                        {{探索表の変数名}}.Add(右行);
                    }
                    {{this.探索表構築の終了を記録する(探索表の変数名)}}
                }catch{
                    this.{{探索表フィールド}}=null;
                    {{探索表の変数名}}.Dispose();
                    throw;
                }
            }else
            """;
    private string 取り込み結合の探索を初期化する(){
        if(this.取り込み表の主キーの証明 is not{} 主キーの証明)
            return string.Empty;
        string 初期化コード,主キー探索条件,右入力が空の経路,主キー探索経路;
        if(this.方式を固定できるか){
            var 公開アセンブリ=$"typeof({this.Struct}{this.StructTypeParameters}).Assembly";
            var 方式選択式=$"global::Seamless.Execution.ImportedJoinComparison.SelectRoute(\"{this.判断する演算箇所}\",__結合対象表?.ImportedJoinPin(\"{this.判断する演算箇所}\",{公開アセンブリ}),__結合対象表?.SupportsCanonicalPrimaryKeyLookup==true)";
            string 外側入力の宣言=string.Empty;
            if(this.費用校正を使用できるか){
                var 外側入力=$"this.{this.e} is {this.outerSource.EnumeratorTypeName} __外側の入力起点?__外側の入力起点.ImportedJoinSource:null";
                外側入力の宣言=$"var __結合の外側入力={外側入力};";
                var 型付き複合キー引数=this.型付き複合キーの校正を使えるか?",true":string.Empty;
                方式選択式=$"__結合対象表?.SelectImportedJoinRoute(\"{this.判断する演算箇所}\",{公開アセンブリ},__結合の外側入力{型付き複合キー引数})??global::Seamless.Execution.ImportedJoinComparison.SelectRoute(\"{this.判断する演算箇所}\",null,false)";
                if(this.校正判定型 is{} 判定型&&this.判断対象の演算ID is{} 演算ID){
                    方式選択式=FormattableString.Invariant($"__結合対象表 is null?global::Seamless.Execution.ImportedJoinComparison.SelectRoute(\"{this.判断する演算箇所}\",null,false):{判定型}.SelectStrategy(__結合対象表.GetPlanCalibrationSnapshot({公開アセンブリ}),{演算ID},__結合対象表.CreateStrategySelectionInput(__結合の外側入力))");
                }
            }
            初期化コード=$$"""
                var __結合対象表=this.{{this.innerEnumerator}} is {{this.innerSource.EnumeratorTypeName}} __内側の入力起点
                    ?__内側の入力起点.ImportedJoinSource as {{主キーの証明.コレクションの型}}:null;
                {{外側入力の宣言}}
                var __結合経路={{方式選択式}};
                """;
            var 追加の経路条件=this.予約付きハッシュを使えるか
                ?$" or {探索経路の型名}.PrimaryKeyHashReservationDenied or {探索経路の型名}.PrimaryKeyHashWorkspaceUnavailable":string.Empty;
            if(this.型付き複合キーの校正を使えるか){
                var 型付き主キー探索経路=$"{探索経路の型名}.PrimaryKeyTypedCalibrated or {探索経路の型名}.PrimaryKeyTypedHashReservationDenied or {探索経路の型名}.PrimaryKeyTypedHashWorkspaceUnavailable";
                追加の経路条件+=" or "+型付き主キー探索経路;
                初期化コード+="\n"+$$"""
                    if(__結合経路=={{探索経路の型名}}.HashReservedTypedCalibrated){
                        this.__予約付き探索表=__結合対象表!.TryReserveCalibratedTypedHash("{{this.判断する演算箇所}}",out __結合経路);
                    }
                    this.__型付き複合キー探索=__結合経路 is {{探索経路の型名}}.HashReservedTypedCalibrated or {{型付き主キー探索経路}};
                    """;
            }
            if(this.常駐モデルを使えるか){追加の経路条件+=$" or {探索経路の型名}.PrimaryKeyResidentModel";}
            if(this.整数キーの予約付きハッシュを使えるか){追加の経路条件+=$" or {探索経路の型名}.PrimaryKeyInt32HashReservationDenied or {探索経路の型名}.PrimaryKeyInt32HashWorkspaceUnavailable";}
            主キー探索条件=$"__結合経路 is ({探索経路の型名}.PrimaryKey or {探索経路の型名}.PrimaryKeyPinned or {探索経路の型名}.PrimaryKeyCalibrated{追加の経路条件})&&__結合対象表 is {{}} __主キー探索の候補表";
            if(this.常駐モデルを使えるか){
                var 整数ハッシュの選択条件=string.Empty;
                if(this.常駐モデルで整数キーのハッシュを選べるか){整数ハッシュの選択条件=$"static __入力行=>__入力行.@{主キーの証明.整数キーの列},out this.__整数キーの予約付き探索表,";}
                初期化コード+="\n"+$$"""
                    if(global::Seamless.Execution.ImportedJoinComparison.IsResidentModelRequested("{{this.判断する演算箇所}}")){
                        if(__結合対象表 is null){throw new global::System.NotSupportedException("The resident join input is unavailable.");}
                        this.__予約付き探索表=__結合対象表.SelectResidentModelHash("{{this.判断する演算箇所}}",__結合の外側入力,{{(主キーの証明.NULL許容に変換したか?"true":"false")}},{{整数ハッシュの選択条件}}out __結合経路);
                    }
                    """;
            }
            if(this.予約付きハッシュを使えるか){
                初期化コード+="\n"+$$"""
                    if(global::Seamless.Execution.ImportedJoinComparison.IsReservedHashRequested("{{this.判断する演算箇所}}")){
                        if(__結合対象表 is null){throw new global::System.NotSupportedException("The reserved hash input is unavailable.");}
                        this.__予約付き探索表=__結合対象表.TryReserveImportedHash("{{this.判断する演算箇所}}",out __結合経路);
                    }
                    """;
            }
            if(this.整数キーの予約付きハッシュを使えるか){
                初期化コード+="\n"+$$"""
                    if(global::Seamless.Execution.ImportedJoinComparison.IsReservedInt32HashRequested("{{this.判断する演算箇所}}")){
                        if(__結合対象表 is null){throw new global::System.NotSupportedException("The reserved Int32 hash input is unavailable.");}
                        this.__整数キーの予約付き探索表=__結合対象表.TryReserveImportedInt32Hash("{{this.判断する演算箇所}}",static __入力行=>__入力行.@{{主キーの証明.整数キーの列}},out __結合経路);
                    }
                    """;
            }
            右入力が空の経路=$"__結合経路=={探索経路の型名}.PrimaryKeyPinned?{探索経路の型名}.EmptyRightPinned:{探索経路の型名}.EmptyRight";
            主キー探索経路="__結合経路";
        }else{
            初期化コード=$"var __主キー探索を使うか={this.主キー探索を使用する条件(主キーの証明)};";
            主キー探索条件=$$"""
                __主キー探索を使うか&&this.{{this.innerEnumerator}} is {{this.innerSource.EnumeratorTypeName}} __内側の入力起点
                    &&__内側の入力起点.ImportedJoinSource is {{主キーの証明.コレクションの型}} {SupportsCanonicalPrimaryKeyLookup:true} __主キー探索の候補表
                """;
            右入力が空の経路=探索経路の型名+".EmptyRight";
            主キー探索経路=探索経路の型名+".PrimaryKey";
        }
        return $$"""
        {{初期化コード}}
        if({{主キー探索条件}}){
            {{(主キーの証明.行の有無を取得できるか?string.Empty:"using var __件数確認用の列挙子=__主キー探索の候補表.GetEnumerator();")}}
            if(!{{(主キーの証明.行の有無を取得できるか?"__主キー探索の候補表.HasRowsForPrimaryKeyLookup()":"__件数確認用の列挙子.MoveNext()")}}){
                {{this.探索経路を記録する(右入力が空の経路)}}
                this.__主キー探索の右入力が空=true;
                {{this.段階の件数を記録する("Complete")}}
                current=default!;
                return false;
            }
            this.__主キー探索の対象表=__主キー探索の候補表;
            {{this.探索経路を記録する(主キー探索経路)}}
        }else
        """;
    }
    private string 主キー探索を使用する条件(取り込み表の主キー探索の証明 キー探索の証明){
        if(キー探索の証明.固定方式を比較できるか&&this.判断する演算箇所 is {} 演算箇所){return $"global::Seamless.Execution.ImportedJoinComparison.IsPrimaryKeyEnabled(\"{演算箇所}\")";}
        return "global::System.AppContext.TryGetSwitch(\"Seamless.FLinq.CompareImportedJoinPrimaryKey\",out var __主キー探索を有効にするか)&&__主キー探索を有効にするか";
    }
    private string 型付き複合キー探索を選ぶ(){
        if(this.型付き複合キーの成分 is null||this.判断する演算箇所 is not{} 演算箇所){return string.Empty;}
        return $$"""
            this.__型付き複合キー探索=(this.__主キー探索の対象表 is not null||this.__予約付き探索表 is not null)
                &&(this.__型付き複合キー探索||global::Seamless.Execution.ImportedJoinComparison.TrySelectTypedCompositeProbe("{{演算箇所}}"));
            """;
    }

    private string 型付き複合キーで探索する(){
        if(this.型付き複合キーの成分 is not{} 構成要素){return string.Empty;}
        string 複合キー成分の変数名を取得する(取り込み表の結合キー成分 観測した構成要素)=>"__複合キー成分"+観測した構成要素.成分番号.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        var 読取一覧=string.Join("\n",構成要素.OrderBy(比較する構成要素=>比較する構成要素.成分番号).Select(比較する構成要素=>$"var {複合キー成分の変数名を取得する(比較する構成要素)}={this.outerValue}.@{比較する構成要素.探索側の列};"));
        var NULLの値=string.Join("||",構成要素.Where(比較する構成要素=>比較する構成要素.探索側の列がNULLを許容するか).Select(比較する構成要素=>$"!{複合キー成分の変数名を取得する(比較する構成要素)}.HasValue"));
        var ガード=NULLの値.Length==0?string.Empty:$"if({NULLの値}){{goto {this.Start};}}";
        var 引数一覧=string.Join(",",構成要素.Select(比較する構成要素=>複合キー成分の変数名を取得する(比較する構成要素)+(比較する構成要素.探索側の列がNULLを許容するか?".GetValueOrDefault()":string.Empty)));
        return $$"""
            if(this.__型付き複合キー探索){
                {{読取一覧}}
                {{ガード}}
                var __型付きキー=new {{this.取り込み表の主キーの証明!.キーの型}}({{引数一覧}});
                {{this.取り込み表のキーを探索する("__型付きキー")}}
                goto {{this.Start}};
            }
            """;
    }

    private string 取り込み表のキーを探索する(string? 型付きキー=null){
        if(this.取り込み表の主キーの証明 is not{} 主キーの証明){return string.Empty;}
        var 実引数=this.取り込み表のキーの実引数(主キーの証明);
        var キー=型付きキー??$"new {主キーの証明.キーの型}({実引数})";
        return $$"""
        {{this.予約付きハッシュを探索する(キー,実引数)}}
        if(this.__主キー探索の対象表 is {} __主キー探索表){
            if(!__主キー探索表.TryGetValue({{キー}},out var __主キー探索結果)){
                goto {{this.Start}};
            }
            {{this.段階の件数を記録する("Right","__主キー探索結果")}}
            {{this.FuncAssignCurrentIndented("    ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,"__主キー探索結果")}}
            {{this.段階の件数を記録する("Output","current")}}
            return true;
        }
        """;
    }
    private string 予約付きハッシュを探索する(string キー,string スカラー式){
        if(!this.予約付きハッシュを使えるか){return string.Empty;}
        var 読取処理=this.予約付き探索表で照合する("__予約付き探索表",キー);
        if(this.整数キーの予約付きハッシュを使えるか){読取処理+="\n"+this.予約付き探索表で照合する("__整数キーの予約付き探索表",スカラー式);}
        return 読取処理;
    }

    private string 取り込み表のキーの実引数(取り込み表の主キー探索の証明 キー探索の証明){
        if(キー探索の証明.複合キーの成分 is not{} 構成要素){
            return this.key+(キー探索の証明.NULL許容に変換したか?".GetValueOrDefault()":string.Empty);
        }
        if(キー探索の証明.組からキーを読む){
            return string.Join(",",構成要素.Select(part=>FormattableString.Invariant($"{this.key}.Item{part.成分番号+1}")));
        }
        return string.Join(",",構成要素.Select(part=>FormattableString.Invariant(
            $"global::Seamless.Database.SqlServer.Functions.SqlJoinKey.ReadPart<{part.成分の型}>({this.key}!,{part.成分番号})")));
    }
    private string 予約付き探索表で照合する(string 探索表フィールド,string キー)=>$$"""
        if(this.{{探索表フィールド}} is {} {{探索表フィールド}}の照合用参照){
            {{this.CounterCall("IncrementHashProbe")}}
            if(!{{探索表フィールド}}の照合用参照.TryGetValue({{キー}},out var __予約付きハッシュの一致行)){
                goto {{this.Start}};
            }
            {{this.FuncAssignCurrentIndented("    ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,"__予約付きハッシュの一致行")}}
            {{this.段階の件数を記録する("Output","current")}}
            return true;
        }
        """;
    private string arranged => $"__ar{番号}";
    private string groupEnd => $"__ge{番号}";
    private string innerLow => $"__innerLow{番号}";
    private string innerHigh => $"__innerHigh{番号}";
    private bool HasFixedInner=>this.ConsumptionPlan.Lookup is JoinLookupKind.Empty or JoinLookupKind.Singleton;
    private JoinLookupKind? GetFixedInnerLookup(){
        if(this.innerSource is EmptyRoot){
            return JoinLookupKind.Empty;
        }
        if(this.innerSource is RepeatRoot {CountExpression:"1"}&&this.comparerExpression=="null"
            &&this.InnerKeyType is "int" or "global::System.Nullable<int>"
            &&!this.innerSource.TreeContainsNoHoist()){
            return JoinLookupKind.Singleton;
        }
        return null;
    }
    // 内側が .NoHoist の無い Range そのもので、両キーが int(内側は恒等)・比較子が既定なら、内側の要素はキーと等しく一意。
    // 外側のキーが区間に入るかだけで一致が決まるので、内側を列挙せず探索表も作らない(FLinq の契約: Range の列挙は観測されない)。
    private bool ProbesInnerRange()=>this.ConsumptionPlan.Lookup==JoinLookupKind.Range;
    private bool CanProbeInnerRange() =>
        this.comparerExpression=="null"
        &&this.innerSource is RangeRoot
        &&!this.innerSource.TreeContainsNoHoist()
        &&this.innerKey.IsIdentity
        &&!this.innerKey.ContainsNoHoist
        &&FuncReturnTypeName(this.outerKey)=="int"
        &&FuncReturnTypeName(this.innerKey)=="int";
    // 結果選択子が内側の要素を使わない(第2引数が本体に現れない)なら、一致の件数だけが結果を決める。
    // 内側の要素を溜めず、キーごとの件数だけを数える(内側の列挙・キー選択子の評価の回数と順は変わらない)。
    private bool CountsOnly()=>this.ConsumptionPlan.Lookup==JoinLookupKind.KeyCounts;
    private (int Minimum,int Maximum)? BoundedKeys=>this.comparerExpression=="null"?this.innerKey.SmallIntKeyRange:null;
    private string CountsType => this.BoundedKeys is not null?"int[]":$"global::System.Collections.Generic.Dictionary<{this.InnerKeyType},int>";
    private string NewCounts(string rowCapacity,string comparer)=>this.BoundedKeys is{} range
        ?$"/* [Join/件数配列] キー範囲 {range.Minimum}..{range.Maximum}。行を保持せず、内側を走査するスレッドが件数を加算する。 */ new int[{range.Maximum-range.Minimum+1}]"
        :$"new {this.CountsType}({rowCapacity},{comparer})";
    private string IncrementCount(string counts,string key)=>this.BoundedKeys is{} range
        ?$"{counts}[{key}-({range.Minimum})]++;"
        :$"global::System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault({counts},{key},out _)++;";
    private string ReadCount(string counts,string key,string target,bool declare=false)=>this.BoundedKeys is{} range
        ?$"{(declare?"var ":"")}{target}={key}>=({range.Minimum})&&{key}<=({range.Maximum})?{counts}[{key}-({range.Minimum})]:0;"
        :$"{counts}.TryGetValue({key},out {(declare?"var ":"")}{target});";
    private string GroupCapacity(string rowCapacity)=>this.BoundedKeys is{} range
        ?$"/* [Join/キー容量] キー範囲 {range.Minimum}..{range.Maximum} でグループ数の初期容量を抑える。 */ global::System.Math.Min({rowCapacity},{range.Maximum-range.Minimum+1})"
        :rowCapacity;
    private string BuildCountsBody() => $$"""
        private static {{this.CountsType}} BuildCounts(TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{this.InnerKeyType}}>? comparer{{this.ClosureParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}}{{this.段階計測の仮引数}}){
            var __hasCnt=inner.TryGetNonEnumeratedCount(out var __cnt);
            if(__hasCnt) global::Seamless.Linq.LinqCounterScope.IncrementHashCapacityHintUsed();
            var __counts={{this.NewCounts("__hasCnt ? __cnt : 0","comparer")}};
            using var {{this.innerEnumerator}}=inner;
            while({{this.innerEnumerator}}.TryGetNext(out var __mn102)){
                {{this.段階の件数を記録する("Right","__mn102")}}
                {{this.CounterCall("IncrementLogicalJoinInner")}}
                var {{this.item}}=__mn102;
                {{this.InnerKeyType}} {{this.key}}=default!;
                {{this.FuncAssignStaticIndented("        ",this.innerKey,nameof(this.innerKey),this.key,this.item)}}
                if(IsNullKey({{this.key}})){
                    continue;
                }
                {{(this.BoundedKeys is null?this.CounterCall("IncrementHashBuild"):string.Empty)}}
                {{this.IncrementCount("__counts",this.key)}}
            }
            return __counts;
        }
        """;
    public override string GetEnumeratorFields => (this.列挙を計測するか?$"private readonly {段階計測器の型名}? __結合段階の計測器=global::Seamless.Linq.JoinStageMeasurement.EnterGenerated(\"enumerator:{this.Struct}\");\n":string.Empty)+this.EnumeratorFields;
    private string EnumeratorFields => this.ConsumptionPlan.Lookup==JoinLookupKind.Empty
        ? $"private bool {this.built};"
        : this.ConsumptionPlan.Lookup==JoinLookupKind.Singleton
        ? $$"""
            private bool {{this.built}};
            private bool __単一行が一致したか;
            private {{this.InnerKeyType}} __単一行のキー;
            private {{this.InnerElementType}} __単一の一致行;
            """
        : this.CountsOnly()
        ? $$"""
            private {{this.CountsType}} {{this.lookup}};
            private bool {{this.built}};
            private int {{this.groupIndex}};
            private {{this.outerSource.ElementType}} {{this.outerValue}};
            private static bool IsNullKey<TKey>(TKey key){
                return key is null;
            }
            {{this.BuildCountsBody()}}
            """
        : this.ProbesInnerRange()
        ? $$"""
            private long {{this.innerLow}};
            private long {{this.innerHigh}};
            private bool __空範囲を確認済み;
            """
        : $$"""
        private global::Seamless.Linq.ContiguousLookupBuilder<{{FuncReturnTypeName(this.innerKey)}},{{this.innerSource.ElementType}}> {{this.lookup}};
        {{(this.取り込み表の主キーの証明 is {} proof?$"private {proof.コレクションの型}? __主キー探索の対象表;\nprivate bool __主キー探索の右入力が空;":string.Empty)}}
        {{(this.予約付きハッシュを使えるか?$"private global::Seamless.Linq.ReservedPrimaryKeyLookup<{this.取り込み表の主キーの証明!.キーの型},{this.InnerElementType}>? __予約付き探索表;":string.Empty)}}
        {{(this.整数キーの予約付きハッシュを使えるか?$"private global::Seamless.Linq.ReservedPrimaryKeyLookup<int,{this.InnerElementType}>? __整数キーの予約付き探索表;":string.Empty)}}
        {{(this.型付き複合キーの成分 is not null?"private bool __型付き複合キー探索;":string.Empty)}}
        private bool {{this.built}};
        private {{this.innerSource.ElementType}}[] {{this.arranged}};
        private int {{this.groupIndex}};
        private int {{this.groupEnd}};
        private {{this.outerSource.ElementType}} {{this.outerValue}};
        private static bool IsNullKey<TKey>(TKey key){
            return key is null;
        }
        {{this.BuildContiguousLookupBody()}}
        """;
    // 内側の探索表: キーへ初出順のグループ番号を振ってから、内側の要素を1本の配列へグループ順に並べる(グループごとに伸びる配列を作らない)。
    // null キーの内側は結合しない(System.Linq と同じ)。
    private string BuildContiguousLookupBody() => $$"""
        private static global::Seamless.Linq.ContiguousLookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}> {{this.探索表を構築する関数名}}(TInnerEnum 内側入力,global::System.Collections.Generic.IEqualityComparer<{{this.InnerKeyType}}>? comparer{{this.ClosureParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}}{{this.段階計測の仮引数}}){
            var __hasCnt=内側入力.TryGetNonEnumeratedCount(out var __cnt);
            if(__hasCnt) global::Seamless.Linq.LinqCounterScope.IncrementHashCapacityHintUsed();
            var __探索表の構築器=new global::Seamless.Linq.ContiguousLookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}>(__hasCnt ? __cnt : 0,{{this.GroupCapacity("__hasCnt ? __cnt : 0")}},comparer);
            using var {{this.innerEnumerator}}=内側入力;
            while({{this.innerEnumerator}}.TryGetNext(out var __mn102)){
                {{this.段階の件数を記録する("Right","__mn102")}}
                {{this.CounterCall("IncrementLogicalJoinInner")}}
                var {{this.item}}=__mn102;
                {{this.InnerKeyType}} {{this.key}}=default!;
                {{this.FuncAssignStaticIndented("        ",this.innerKey,nameof(this.innerKey),this.key,this.item)}}
                if(IsNullKey({{this.key}})){
                    continue;
                }
                {{this.CounterCall("IncrementHashBuild")}}
                {{this.CounterCall("IncrementBufferAdd")}}
                __探索表の構築器.Add({{this.key}},{{this.item}});
            }
            __探索表の構築器.PrepareProbe();
            return __探索表の構築器;
        }
        """;
    public override string GetTryGetNextBody => this.ConsumptionPlan.Lookup==JoinLookupKind.Empty
        ? $$"""
        if(!this.{{this.built}}){
            this.{{this.built}}=true;
            {{this.AdvanceOuterForEmptyInner()}}
        }
        current=default!;
        return false;
        """
        : this.ConsumptionPlan.Lookup==JoinLookupKind.Singleton
        ? this.RenderSingletonJoin()
        : this.CountsOnly()
        ? $$"""
        {{this.Start}}:
        if({{this.groupIndex}}>0){
            {{this.groupIndex}}--;
            {{this.FuncAssignCurrentIndented("    ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,$"default({this.InnerElementType})!")}}
            {{this.段階の件数を記録する("Output","current")}}
            return true;
        }
        if(!{{this.e}}.TryGetNext(out var __mn38)){
            {{this.段階の件数を記録する("Complete")}}
            current=default!;
            return false;
        }
        {{this.CounterCall("IncrementLogicalJoinOuter")}}
        {{this.段階の件数を記録する("Left","__mn38")}}
        {{this.outerValue}}=__mn38;
        {{this.LazyBuildStatement}}
        {{FuncReturnTypeName(this.outerKey)}} {{this.key}}=default!;
        {{this.FuncAssignIndented("",this.outerKey,nameof(this.outerKey),this.key,this.outerValue)}}
        if(IsNullKey({{this.key}})){
            goto {{this.Start}};
        }
        {{(this.BoundedKeys is null?this.CounterCall("IncrementHashProbe"):string.Empty)}}
        {{this.ReadCount(this.lookup,this.key,this.groupIndex)}}
        goto {{this.Start}};
        """
        : this.ProbesInnerRange()
        ? $$"""
        if(this.{{this.innerLow}}==this.{{this.innerHigh}}){
            if(!this.__空範囲を確認済み){
                this.__空範囲を確認済み=true;
                {{this.AdvanceOuterForEmptyInner()}}
            }
            current=default!;
            return false;
        }
        while({{this.e}}.TryGetNext(out var __mn38)){
            {{this.CounterCall("IncrementLogicalJoinOuter")}}
            var {{this.outerValue}}=__mn38;
            int {{this.key}}=default!;
            {{this.FuncAssignIndented("    ",this.outerKey,nameof(this.outerKey),this.key,this.outerValue)}}
            if({{this.key}}>=this.{{this.innerLow}}&&{{this.key}}<this.{{this.innerHigh}}){
                {{this.FuncAssignCurrentIndented("        ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,this.key)}}
                return true;
            }
        }
        current=default!;
        return false;
        """
        : $$"""
        {{(this.取り込み表の主キーの証明 is not null?"if(this.__主キー探索の右入力が空){current=default!;return false;}":string.Empty)}}
        {{this.Start}}:
        if({{this.groupIndex}}<{{this.groupEnd}}){
            var {{this.item}}={{this.arranged}}[{{this.groupIndex}}++];
            {{this.FuncAssignCurrentIndented("    ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,this.item)}}
            {{this.段階の件数を記録する("Output","current")}}
            return true;
        }
        if(!{{this.e}}.TryGetNext(out var __mn38)){
            {{this.段階の件数を記録する("Complete")}}
            current=default!;
            return false;
        }
        {{this.CounterCall("IncrementLogicalJoinOuter")}}
        {{this.段階の件数を記録する("Left","__mn38")}}
        {{this.outerValue}}=__mn38;
        {{this.LazyBuildStatement}}
        {{this.型付き複合キーで探索する()}}
        {{(this.型付き複合キーの成分 is null?string.Empty:"{")}}
        {{FuncReturnTypeName(this.outerKey)}} {{this.key}}=default!;
        {{this.FuncAssignIndented("",this.outerKey,nameof(this.outerKey),this.key,this.outerValue)}}
        if(IsNullKey({{this.key}})){
            goto {{this.Start}};
        }
        {{this.取り込み表のキーを探索する()}}
        {{this.CounterCall("IncrementHashProbe")}}
        {{this.lookup}}.TryGetRange({{this.key}},out {{this.groupIndex}},out {{this.groupEnd}});
        goto {{this.Start}};
        {{(this.型付き複合キーの成分 is null?string.Empty:"}")}}
        """;
    // LINQ は内側を調べる前に外側の最初の行を取得する。
    private string AdvanceOuterForEmptyInner()=>this.CounterInstrumentationEnabled
        ? $"if({this.e}.TryGetNext(out _)){{{this.CounterCall("IncrementLogicalJoinOuter")}}}"
        : $"{this.e}.TryGetNext(out _);";
    private string RenderSingletonJoin()=>$$"""
        if(this.{{this.built}}&&!this.__単一行が一致したか){
            current=default!;
            return false;
        }
        while({{this.e}}.TryGetNext(out var {{this.outerValue}})){
            {{this.CounterCall("IncrementLogicalJoinOuter")}}
            if(!this.{{this.built}}){
                this.{{this.built}}=true;
                if(!this.{{this.innerEnumerator}}.TryGetNext(out this.__単一の一致行)){break;}
                {{this.CounterCall("IncrementLogicalJoinInner")}}
                {{this.FuncAssignIndented("        ",this.innerKey,nameof(this.innerKey),"this.__単一行のキー","this.__単一の一致行")}}
                {{(this.InnerKeyType=="int"?string.Empty:"if(!this.__単一行のキー.HasValue){break;}")}}
                this.__単一行が一致したか=true;
            }
            {{this.InnerKeyType}} {{this.key}}=default!;
            {{this.FuncAssignIndented("    ",this.outerKey,nameof(this.outerKey),this.key,this.outerValue)}}
            if({{this.key}}==this.__単一行のキー){
                {{this.FuncAssignCurrentIndented("        ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,"this.__単一の一致行")}}
                return true;
            }
        }
        current=default!;
        return false;
        """;
    public override string GetConsumeExecutionStatement(string consumerName) {
        if(this.HasFixedInner){
            return base.GetConsumeExecutionStatement(consumerName);
        }
        if(this.RenderRangeOverlapConsume(consumerName) is { } overlapConsume) {
            return overlapConsume;
        }
        if(this.RenderFilteredRootsConsume(consumerName) is { } filteredConsume) {
            return filteredConsume;
        }
        if(this.UseResultTypeParam
            ||this.outerSource.DirectArrayExpression is not { } outerArrayExpression
            ||this.innerSource.DirectArrayExpression is not { } innerArrayExpression) {
            return base.GetConsumeExecutionStatement(consumerName);
        }

        if(this.CountsOnly()) {
            return this.RenderCountsOnlyArrayConsume(consumerName,outerArrayExpression,innerArrayExpression);
        }
        var outerArrayName = $"__joinOuterArray{番号}";
        var innerArrayName = $"__joinInnerArray{番号}";
        var lookupBuilderName = $"__joinLookupBuilder{番号}";
        var arrangedName = $"__joinArranged{番号}";
        var groupEndName = $"__joinGroupEnd{番号}";
        var outerIndexName = $"__joinOuterIndex{番号}";
        var innerIndexName = $"__joinInnerIndex{番号}";
        var groupIndexName = $"__joinGroupIndex{番号}";
        var outerItemName = GeneratedNames.PreferLocal($"__joinOuterItem{番号}",this.outerKey);
        var innerItemName = GeneratedNames.PreferLocal($"__joinInnerItem{番号}",this.innerKey);
        var innerKeyName = $"__joinInnerKey{番号}";
        var outerKeyName = $"__joinOuterKey{番号}";
        var resultName = $"__joinResult{番号}";
        var hasKeyName = $"__joinHasKey{番号}";
        var localDeclarations = string.Join("\n",new[]{
            this.HoistedLocalDeclarations(this.outerKey,this.innerKey,this.resultSelector),
            this.StaticDelegateLocalDeclarations(this.outerKey,this.innerKey,this.resultSelector),
        }.Where(static text => !string.IsNullOrEmpty(text)));
        var localDeclarationBlock = string.IsNullOrEmpty(localDeclarations) ? string.Empty : localDeclarations+"\n";

        return $$"""
            {{localDeclarationBlock}}
            static bool {{hasKeyName}}<TKey>(TKey key) => key is not null;
            var {{outerArrayName}}={{outerArrayExpression}};
            var {{innerArrayName}}={{innerArrayExpression}};
            {{this.消費段階の開始}}
            {{PlanSourceLocation.JoinMethodMarker(番号,JoinPlanMethod.Hash,lookupBuilderName)}}
            var {{lookupBuilderName}}=new global::Seamless.Linq.ContiguousLookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}>({{innerArrayName}}.Length,{{this.GroupCapacity($"{innerArrayName}.Length")}},{{this.comparerExpression}});
            try {
            // 外側が空なら、内側のキー選択子を評価しない(System.Linq と同じ)。
            if({{outerArrayName}}.Length!=0){
                for(var {{innerIndexName}}=0;{{innerIndexName}}<{{innerArrayName}}.Length;{{innerIndexName}}++){
                    var {{innerItemName}}={{innerArrayName}}[{{innerIndexName}}];
                    {{this.消費段階の件数を記録する("Right",innerItemName)}}
                    {{this.InnerKeyType}} {{innerKeyName}}=default!;
                    {{this.FuncAssignStaticIndented("        ",this.innerKey,nameof(this.innerKey),innerKeyName,innerItemName)}}
                    if({{hasKeyName}}({{innerKeyName}})){
                        {{lookupBuilderName}}.Add({{innerKeyName}},{{innerItemName}});
                    }
                }
                {{lookupBuilderName}}.PrepareProbe();
            }
            var {{arrangedName}}={{lookupBuilderName}}.Arranged;
            for(var {{outerIndexName}}=0;{{outerIndexName}}<{{outerArrayName}}.Length;{{outerIndexName}}++){
                var {{outerItemName}}={{outerArrayName}}[{{outerIndexName}}];
                {{this.消費段階の件数を記録する("Left",outerItemName)}}
                {{this.InnerKeyType}} {{outerKeyName}}=default!;
                {{this.FuncAssignStaticIndented("    ",this.outerKey,nameof(this.outerKey),outerKeyName,outerItemName)}}
                if(!{{hasKeyName}}({{outerKeyName}})) continue;
                if(!{{lookupBuilderName}}.TryGetRange({{outerKeyName}},out var {{groupIndexName}},out var {{groupEndName}})) continue;
                for(;{{groupIndexName}}<{{groupEndName}};{{groupIndexName}}++){
                    var {{innerItemName}}={{arrangedName}}[{{groupIndexName}}];
                    {{this.ElementType}} {{resultName}}=default!;
                    {{this.FuncAssignStaticIndented("        ",this.resultSelector,nameof(this.resultSelector),resultName,outerItemName,innerItemName)}}
                    {{this.消費段階の件数を記録する("Output",resultName)}}
                    {{consumerName}}.Consume({{resultName}});
                }
            }
            {{this.消費段階の件数を記録する("Complete")}}
            } finally {
                {{lookupBuilderName}}.Dispose();
            }
            """;
    }
    // 外側・内側が「根(span を出せる配列・List、または IEnumerable)の上に添字の無い Where が0個以上並ぶ」形なら、
    // Join の列挙子の構造体や Where の構造体を作らずに、差し替えメソッドの中で根を直接回して述語をその場に展開する
    // (構造体→Where の構造体→根の構造体の入れ子は、参照型の共有ジェネリックコードで内側がインライン化されない)。
    // 評価の順は従来と同じ(外側・内側のソース式、内側を最後まで、外側の順)。
    private string? RenderFilteredRootsConsume(string consumerName) {
        if(this.UseResultTypeParam
            ||this.ProbesInnerRange()
            ||!TryPeelWheres(this.outerSource,out var outerRoot,out var outerPredicates)
            ||!TryPeelWheres(this.innerSource,out var innerRoot,out var innerPredicates)) {
            return null;
        }
        string outerExpression;
        string innerExpression;
        try {
            outerExpression=outerRoot.GetEnumeratorExpression;
            innerExpression=innerRoot.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        var outerName = $"__joinOuterRoot{番号}";
        var innerName = $"__joinInnerRoot{番号}";
        var outerItemName = GeneratedNames.PreferLocal($"__joinOuterItem{番号}",this.outerKey);
        var innerItemName = GeneratedNames.PreferLocal($"__joinInnerItem{番号}",this.innerKey);
        var innerKeyName = $"__joinInnerKey{番号}";
        var outerKeyName = $"__joinOuterKey{番号}";
        var builderName = $"__joinLookup{番号}";
        var arrangedName = $"__joinArranged{番号}";
        var startName = $"__joinStart{番号}";
        var endName = $"__joinEnd{番号}";
        var countName = $"__結合索引の容量{番号}";
        var resultName = $"__joinResult{番号}";
        var hasKeyName = $"__joinHasKey{番号}";
        var functions = outerPredicates.Concat(innerPredicates).Concat(new[] { this.outerKey,this.innerKey,this.resultSelector }).ToArray();
        var localDeclarations = string.Join("\n",new[]{
            this.HoistedLocalDeclarations(functions),
            this.StaticDelegateLocalDeclarations(functions),
        }.Where(static text => !string.IsNullOrEmpty(text)));
        var countsOnly = this.CountsOnly();
        var innerAdd = countsOnly
            ? this.IncrementCount(builderName,innerKeyName)
            : $"{builderName}.Add({innerKeyName},{innerItemName});";
        var innerBody = $"{this.消費段階の件数を記録する("Right",innerItemName)}\n{this.InnerKeyType} {innerKeyName}=default!;\n{this.FuncAssignStatic(this.innerKey,nameof(this.innerKey),innerKeyName,innerItemName)}\nif({hasKeyName}({innerKeyName})){{\n    {innerAdd}\n}}";
        var matchedInner = countsOnly ? $"default({this.InnerElementType})!" : $"{arrangedName}[{startName}]";
        var emit = $"{this.ElementType} {resultName}=default!;\n{this.FuncAssignStatic(this.resultSelector,nameof(this.resultSelector),resultName,outerItemName,matchedInner)}\n{this.消費段階の件数を記録する("Output",resultName)}\n{consumerName}.Consume({resultName});";
        var probe = countsOnly
            ? $"{this.ReadCount(builderName,outerKeyName,endName,declare:true)}\nfor(var {startName}=0;{startName}<{endName};{startName}++){{\n{IndentGeneratedStatement(emit,"    ")}\n}}"
            : $"if(!{builderName}.TryGetRange({outerKeyName},out var {startName},out var {endName})) continue;\nfor(;{startName}<{endName};{startName}++){{\n{IndentGeneratedStatement(emit,"    ")}\n}}";
        var outerBody = $"{this.消費段階の件数を記録する("Left",outerItemName)}\n{this.InnerKeyType} {outerKeyName}=default!;\n{this.FuncAssignStatic(this.outerKey,nameof(this.outerKey),outerKeyName,outerItemName)}\nif(!{hasKeyName}({outerKeyName})) continue;\n{probe}";
        var builderDeclaration = countsOnly
            ? $"var {builderName}={this.NewCounts(countName,this.comparerExpression)};"
            : $"{PlanSourceLocation.JoinMethodMarker(番号,JoinPlanMethod.Hash,builderName)}\nvar {builderName}=new global::Seamless.Linq.ContiguousLookupBuilder<{this.InnerKeyType},{this.InnerElementType}>({countName},{this.GroupCapacity(countName)},{this.comparerExpression});";
        var prepare = countsOnly ? string.Empty : $"{builderName}.PrepareProbe();\n{arrangedName}={builderName}.Arranged;";
        var dispose = countsOnly ? string.Empty : $"{builderName}.Dispose();";
        // 外側の最初の要素を得てから、内側の探索表を作る(外側が空なら、内側のキー選択子を評価しない。System.Linq と同じ)。
        var builtName = $"__結合索引の構築済み{番号}";
        var arrangedDeclaration = countsOnly ? string.Empty : $"var {arrangedName}=default({this.InnerElementType}[])!;";
        var buildLookup = this.RenderRootLoop(innerRoot,innerPredicates,innerName,innerItemName,innerBody)+"\n"+prepare;
        // span の外側は、最初の要素を探すループと残りのループに分けて、外側の要素ごとの確認をしない。それ以外は旗で確かめる。
        var outerLoop = this.RenderRootLoopWithFirst(outerRoot,outerPredicates,outerName,outerItemName,buildLookup,outerBody,null)
            ??this.RenderRootLoop(outerRoot,outerPredicates,outerName,outerItemName,$"if(!{builtName}){{\n    {builtName}=true;\n{IndentGeneratedStatement(buildLookup,"    ")}\n}}\n{outerBody}");
        var builtDeclaration = outerLoop.Contains(builtName) ? $"var {builtName}=false;" : string.Empty;
        return $$"""
            {{localDeclarations}}
            static bool {{hasKeyName}}<TKey>(TKey key) => key is not null;
            using var {{outerName}}={{outerExpression}};
            using var {{innerName}}={{innerExpression}};
            var {{countName}}={{innerName}}.TryGetNonEnumeratedCount(out var {{countName}}Value) ? {{countName}}Value : 0;
            {{builderDeclaration}}
            {{builtDeclaration}}
            {{arrangedDeclaration}}
            {{this.消費段階の開始}}
            try {
            {{outerLoop}}
            {{this.消費段階の件数を記録する("Complete")}}
            } finally {
                {{dispose}}
            }
            """;
    }

    private string RenderCountsOnlyArrayConsume(string consumerName,string outerArrayExpression,string innerArrayExpression) {
        var outerArrayName = $"__joinOuterArray{番号}";
        var innerArrayName = $"__joinInnerArray{番号}";
        var countsName = $"__結合キーごとの件数{番号}";
        var outerIndexName = $"__joinOuterIndex{番号}";
        var innerIndexName = $"__joinInnerIndex{番号}";
        var matchName = $"__joinMatch{番号}";
        var matchCountName = $"__joinMatchCount{番号}";
        var outerItemName = GeneratedNames.PreferLocal($"__joinOuterItem{番号}",this.outerKey);
        var innerItemName = GeneratedNames.PreferLocal($"__joinInnerItem{番号}",this.innerKey);
        var innerKeyName = $"__joinInnerKey{番号}";
        var outerKeyName = $"__joinOuterKey{番号}";
        var resultName = $"__joinResult{番号}";
        var hasKeyName = $"__joinHasKey{番号}";
        var localDeclarations = string.Join("\n",new[]{
            this.HoistedLocalDeclarations(this.outerKey,this.innerKey,this.resultSelector),
            this.StaticDelegateLocalDeclarations(this.outerKey,this.innerKey,this.resultSelector),
        }.Where(static text => !string.IsNullOrEmpty(text)));
        return $$"""
            {{localDeclarations}}
            static bool {{hasKeyName}}<TKey>(TKey key) => key is not null;
            var {{outerArrayName}}={{outerArrayExpression}};
            var {{innerArrayName}}={{innerArrayExpression}};
            {{this.消費段階の開始}}
            var {{countsName}}={{this.NewCounts($"{innerArrayName}.Length",this.comparerExpression)}};
            // 外側が空なら、内側のキー選択子を評価しない(System.Linq と同じ)。
            if({{outerArrayName}}.Length!=0){
                for(var {{innerIndexName}}=0;{{innerIndexName}}<{{innerArrayName}}.Length;{{innerIndexName}}++){
                    var {{innerItemName}}={{innerArrayName}}[{{innerIndexName}}];
                    {{this.消費段階の件数を記録する("Right",innerItemName)}}
                    {{this.InnerKeyType}} {{innerKeyName}}=default!;
                    {{this.FuncAssignStaticIndented("        ",this.innerKey,nameof(this.innerKey),innerKeyName,innerItemName)}}
                    if({{hasKeyName}}({{innerKeyName}})){
                        {{this.IncrementCount(countsName,innerKeyName)}}
                    }
                }
            }
            for(var {{outerIndexName}}=0;{{outerIndexName}}<{{outerArrayName}}.Length;{{outerIndexName}}++){
                var {{outerItemName}}={{outerArrayName}}[{{outerIndexName}}];
                {{this.消費段階の件数を記録する("Left",outerItemName)}}
                {{this.InnerKeyType}} {{outerKeyName}}=default!;
                {{this.FuncAssignStaticIndented("    ",this.outerKey,nameof(this.outerKey),outerKeyName,outerItemName)}}
                if(!{{hasKeyName}}({{outerKeyName}})) continue;
                {{this.ReadCount(countsName,outerKeyName,matchCountName,declare:true)}}
                for(var {{matchName}}=0;{{matchName}}<{{matchCountName}};{{matchName}}++){
                    {{this.ElementType}} {{resultName}}=default!;
                    {{this.FuncAssignStaticIndented("        ",this.resultSelector,nameof(this.resultSelector),resultName,outerItemName,$"default({this.InnerElementType})!")}}
                    {{this.消費段階の件数を記録する("Output",resultName)}}
                    {{consumerName}}.Consume({{resultName}});
                }
            }
            {{this.消費段階の件数を記録する("Complete")}}
            """;
    }

    // 外側も .NoHoist の無い Range で外側のキーが恒等なら、一致するのは2つの区間の重なりの値だけで、内側の要素も外側の要素と等しい。
    // 外側を全部回して区間の内外を調べず、重なりだけを回す(引数の検査は両方の Range について行う)。
    private string? RenderRangeOverlapConsume(string consumerName) {
        if(this.UseResultTypeParam
            ||!this.ProbesInnerRange()
            ||this.outerSource is not RangeRoot outerRange
            ||this.innerSource is not RangeRoot innerRange
            ||this.outerSource.TreeContainsNoHoist()
            ||!this.outerKey.IsIdentity
            ||this.outerKey.ContainsNoHoist
            ||this.resultSelector.ContainsNoHoist) {
            return null;
        }
        var outerStart = $"__joinOuterStart{番号}";
        var outerCount = $"__joinOuterCount{番号}";
        var innerStart = $"__joinInnerStart{番号}";
        var innerCount = $"__joinInnerCount{番号}";
        var low = $"__joinOverlapLow{番号}";
        var high = $"__joinOverlapHigh{番号}";
        var value = $"__joinOverlapValue{番号}";
        var itemName = $"__joinOverlapItem{番号}";
        var resultName = $"__joinOverlapResult{番号}";
        var localDeclarations = string.Join("\n",new[]{
            this.HoistedLocalDeclarations(this.resultSelector),
            this.StaticDelegateLocalDeclarations(this.resultSelector),
        }.Where(static text => !string.IsNullOrEmpty(text)));
        var assign = $"{this.ElementType} {resultName}=default!;\n{this.FuncAssignStatic(this.resultSelector,nameof(this.resultSelector),resultName,itemName,itemName)}\n{consumerName}.Consume({resultName});";
        return $$"""
            {{localDeclarations}}
            {{outerRange.RenderArgumentPreparation(outerStart,outerCount)}}
            {{innerRange.RenderArgumentPreparation(innerStart,innerCount)}}
            var {{low}}=global::System.Math.Max((long){{outerStart}},(long){{innerStart}});
            var {{high}}=global::System.Math.Min((long){{outerStart}}+{{outerCount}},(long){{innerStart}}+{{innerCount}});
            for(var {{value}}={{low}};{{value}}<{{high}};{{value}}++){
                var {{itemName}}=(int){{value}};
                {{IndentGeneratedStatement(assign,"    ")}}
            }
            """;
    }
    public string? RenderDirectFirstInline(string destVar,string destType,bool orDefault){
        if(this.UseResultTypeParam||this.HasFixedInner){
            return null;
        }
        string notFoundBlock;
        if(orDefault){
            notFoundBlock=$"{destVar}=default!;";
        }else{
            notFoundBlock="throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();";
        }

        if(this.ProbesInnerRange()
            &&this.outerSource is RangeRoot outerRange
            &&this.innerSource is RangeRoot innerRange
            &&!this.outerSource.TreeContainsNoHoist()
            &&this.outerKey.IsIdentity
            &&!this.outerKey.ContainsNoHoist
            &&!this.resultSelector.ContainsNoHoist){
            var outerStart=$"__joinOuterStart{番号}";
            var outerCount=$"__joinOuterCount{番号}";
            var innerStart=$"__joinInnerStart{番号}";
            var innerCount=$"__joinInnerCount{番号}";
            var low=$"__joinOverlapLow{番号}";
            var high=$"__joinOverlapHigh{番号}";
            var itemName=$"__joinOverlapItem{番号}";
            var localDeclarations=string.Join("\n",new[]{
                this.HoistedLocalDeclarations(this.resultSelector),
                this.StaticDelegateLocalDeclarations(this.resultSelector),
            }.Where(static text => !string.IsNullOrEmpty(text)));
            string localDeclBlock;
            if(string.IsNullOrEmpty(localDeclarations)){
                localDeclBlock=string.Empty;
            }else{
                localDeclBlock=localDeclarations+"\n";
            }
            var assign=this.FuncAssignStatic(this.resultSelector,nameof(this.resultSelector),destVar,itemName,itemName);
            return $$"""
                {{localDeclBlock}}{{destType}} {{destVar}}=default!;
                {{outerRange.RenderArgumentPreparation(outerStart,outerCount)}}
                {{innerRange.RenderArgumentPreparation(innerStart,innerCount)}}
                var {{low}}=global::System.Math.Max((long){{outerStart}},(long){{innerStart}});
                var {{high}}=global::System.Math.Min((long){{outerStart}}+{{outerCount}},(long){{innerStart}}+{{innerCount}});
                if({{low}}<{{high}}){
                    var {{itemName}}=(int){{low}};
                    {{assign}}
                }else{
                    {{notFoundBlock}}
                }
                """;
        }

        if(!TryPeelWheres(this.outerSource,out var outerRoot,out var outerPredicates)
            ||!TryPeelWheres(this.innerSource,out var innerRoot,out var innerPredicates)){
            return null;
        }
        string outerExpression;
        string innerExpression;
        try{
            outerExpression=outerRoot.GetEnumeratorExpression;
            innerExpression=innerRoot.GetEnumeratorExpression;
        }catch(NotSupportedException){
            return null;
        }

        var outerName=$"__joinOuterRoot{番号}";
        var innerName=$"__joinInnerRoot{番号}";
        var outerItemName=$"__joinOuterItem{番号}";
        var innerItemName=$"__joinInnerItem{番号}";
        var innerKeyName=$"__joinInnerKey{番号}";
        var outerKeyName=$"__joinOuterKey{番号}";
        var builderName=$"__joinLookup{番号}";
        var arrangedName=$"__joinArranged{番号}";
        var startName=$"__joinStart{番号}";
        var endName=$"__joinEnd{番号}";
        var countName=$"__結合索引の容量{番号}";
        var hasKeyName=$"__joinHasKey{番号}";
        var foundName=$"__joinFound{番号}";
        var functions=outerPredicates.Concat(innerPredicates).Concat(new[]{ this.outerKey,this.innerKey,this.resultSelector }).ToArray();
        var localDeclarationsGeneral=string.Join("\n",new[]{
            this.HoistedLocalDeclarations(functions),
            this.StaticDelegateLocalDeclarations(functions),
        }.Where(static text => !string.IsNullOrEmpty(text)));
        string localDeclBlockGeneral;
        if(string.IsNullOrEmpty(localDeclarationsGeneral)){
            localDeclBlockGeneral=string.Empty;
        }else{
            localDeclBlockGeneral=localDeclarationsGeneral+"\n";
        }
        var countsOnly=this.CountsOnly();
        var innerAdd=countsOnly
            ? this.IncrementCount(builderName,innerKeyName)
            : $"{builderName}.Add({innerKeyName},{innerItemName});";
        var innerBody=$"{this.InnerKeyType} {innerKeyName}=default!;\n{this.FuncAssignStatic(this.innerKey,nameof(this.innerKey),innerKeyName,innerItemName)}\nif({hasKeyName}({innerKeyName})){{\n    {innerAdd}\n}}";
        var matchedInner=countsOnly ? $"default({this.InnerElementType})!" : $"{arrangedName}[{startName}]";
        var assignGeneral=this.FuncAssignStatic(this.resultSelector,nameof(this.resultSelector),destVar,outerItemName,matchedInner);
        var probe=countsOnly
            ? $"{this.ReadCount(builderName,outerKeyName,endName,declare:true)}\nif({endName}<=0) continue;\n{assignGeneral}\n{foundName}=true;\nbreak;"
            : $"if(!{builderName}.TryGetRange({outerKeyName},out var {startName},out var {endName})) continue;\n{assignGeneral}\n{foundName}=true;\nbreak;";
        var outerBody=$"{this.InnerKeyType} {outerKeyName}=default!;\n{this.FuncAssignStatic(this.outerKey,nameof(this.outerKey),outerKeyName,outerItemName)}\nif(!{hasKeyName}({outerKeyName})) continue;\n{probe}";
        var builderDeclaration=countsOnly
            ? $"var {builderName}={this.NewCounts(countName,this.comparerExpression)};"
            : $"{PlanSourceLocation.JoinMethodMarker(番号,JoinPlanMethod.Hash,builderName)}\nvar {builderName}=new global::Seamless.Linq.ContiguousLookupBuilder<{this.InnerKeyType},{this.InnerElementType}>({countName},{this.GroupCapacity(countName)},{this.comparerExpression});";
        var prepare=countsOnly ? string.Empty : $"{builderName}.PrepareProbe();\n{arrangedName}={builderName}.Arranged;";
        var dispose=countsOnly ? string.Empty : $"{builderName}.Dispose();";
        var builtName=$"__結合索引の構築済み{番号}";
        var arrangedDeclaration=countsOnly ? string.Empty : $"var {arrangedName}=default({this.InnerElementType}[])!;";
        var buildLookup=this.RenderRootLoop(innerRoot,innerPredicates,innerName,innerItemName,innerBody)+"\n"+prepare;
        var outerLoop=this.RenderRootLoopWithFirst(outerRoot,outerPredicates,outerName,outerItemName,buildLookup,outerBody,$"!{foundName}")
            ??this.RenderRootLoop(outerRoot,outerPredicates,outerName,outerItemName,$"if(!{builtName}){{\n    {builtName}=true;\n{IndentGeneratedStatement(buildLookup,"    ")}\n}}\n{outerBody}");
        var builtDeclaration=outerLoop.Contains(builtName) ? $"var {builtName}=false;" : string.Empty;

        return $$"""
            {{localDeclBlockGeneral}}{{destType}} {{destVar}}=default!;
            static bool {{hasKeyName}}<TKey>(TKey key) => key is not null;
            using var {{outerName}}={{outerExpression}};
            using var {{innerName}}={{innerExpression}};
            var {{countName}}={{innerName}}.TryGetNonEnumeratedCount(out var {{countName}}Value) ? {{countName}}Value : 0;
            {{builderDeclaration}}
            {{builtDeclaration}}
            {{arrangedDeclaration}}
            try {
            var {{foundName}}=false;
            {{outerLoop}}
            if(!{{foundName}}){
                {{notFoundBlock}}
            }else{
            }
            } finally {
                {{dispose}}
            }
            """;
    }
    // 探索表を作る前に捨てるときは、内側の列挙子を探索表の構築が閉じていないので、ここで閉じる。
    protected override string GetEnumeratorDisposeBody => this.CountsOnly()
        ? $"{this.e}.Dispose(); if(!this.{this.built}) {{ this.{this.innerEnumerator}.Dispose(); }}"
        : this.ProbesInnerRange()||this.HasFixedInner
        ? $"{this.e}.Dispose(); {this.innerEnumerator}.Dispose();"
        : $"{(this.予約付きハッシュを使えるか?"this.__予約付き探索表?.Dispose(); ":string.Empty)}{(this.整数キーの予約付きハッシュを使えるか?"this.__整数キーの予約付き探索表?.Dispose(); ":string.Empty)}{this.lookup}.Dispose(); {this.e}.Dispose(); if(!this.{this.built}) {{ this.{this.innerEnumerator}.Dispose(); }}";
}
