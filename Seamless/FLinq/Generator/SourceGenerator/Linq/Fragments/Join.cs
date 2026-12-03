using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal class Join(int 番号,Enumerable outer,Enumerable inner,FuncFragment outerKeySelector,FuncFragment innerKeySelector,FuncFragment resultSelector,string comparer):JoinBase(番号,outer,inner,outerKeySelector,innerKeySelector,resultSelector,comparer) {
    private JoinConsumptionPlan? consumptionPlan;
    internal bool MeasureStageInputs{get;set;}
    internal bool MeasureStageLookupRoutes{get;set;}
    private ImportedJoinPrimaryKey? ImportedPrimaryKey{get;set;}
    internal string? DecisionSite=>this.ConsumptionPlan.Lookup==JoinLookupKind.Elements&&this.ImportedPrimaryKey?.DecisionOrigin is{} origin
        ?origin+":"+this.FragmentIndex.ToString(global::System.Globalization.CultureInfo.InvariantCulture):null;
    internal bool SupportsDecisionComparison=>this.ImportedPrimaryKey?.SupportsComparison==true;
    internal bool SupportsDecisionPinning=>this.ImportedPrimaryKey?.SupportsPinning==true&&this.DecisionSite is not null;
    internal bool SupportsCostCalibration=>this.SupportsDecisionPinning&&this.ImportedPrimaryKey?.SupportsCalibration==true
        &&this.outerSource is Root{ProvidesRemainingEnumerator:true};
    internal bool SupportsReservedHash=>this.SupportsCostCalibration&&this.ImportedPrimaryKey?.SupportsReservedHash==true;
    internal bool SupportsReservedInt32Hash=>this.SupportsReservedHash&&this.ImportedPrimaryKey?.Int32KeyColumn is not null;
    internal bool SupportsResidentModel=>this.SupportsReservedHash&&this.ImportedPrimaryKey?.SupportsResidentModel==true;
    internal bool SupportsResidentInt32HashChoice=>this.SupportsResidentModel&&this.SupportsReservedInt32Hash&&this.ImportedPrimaryKey?.SupportsResidentInt32HashChoice==true;
    private ImportedJoinKeyPart[]? TypedCompositeParts=>this.SupportsReservedHash&&
        this.ImportedPrimaryKey is {SupportsTypedCompositeProbe:true,KeyParts:{} parts}&&parts.All(part=>part.ProbeColumn is not null)?parts:null;
    internal bool SupportsCalibratedTypedComposite=>this.TypedCompositeParts is not null&&this.ImportedPrimaryKey?.SupportsCalibratedTypedComposite==true;
    internal int? DecisionOperatorId=>this.ImportedPrimaryKey?.SupportsOperatorIdentity==true&&this.DecisionSite is not null
        ?this.FragmentIndex:null;
    private string RecordLookupRoute(string route){
        if(this.DecisionSite is not{} site){return string.Empty;}
        var operatorArgument=this.DecisionOperatorId is{} operatorId?FormattableString.Invariant($",{operatorId}"):string.Empty;
        var record=$"global::Seamless.Execution.QueryProfiler.RecordImportedJoinDecision(\"{site}\",{route}{operatorArgument});";
        if(this.SupportsCostCalibration){
            record=$"if(__joinTable is null){{{record}}}else{{__joinTable.RecordImportedJoinRoute(\"{site}\",typeof({this.Struct}{this.StructTypeParameters}).Assembly,{route}{operatorArgument});}}";
        }
        return record;
    }
    private const string LookupRouteType="global::Seamless.Execution.ImportedJoinLookupRoute";
    internal void UseImportedPrimaryKey(ImportedJoinPrimaryKey? proof){
        if(proof is not null&&this.innerSource is Root{ProvidesRemainingEnumerator:true} root&&this.comparerExpression=="null"
            &&!root.TreeContainsNoHoist()&&!this.outerKey.ContainsNoHoist&&!this.innerKey.ContainsNoHoist){
            this.ImportedPrimaryKey=proof;
            root.ExposeImportedJoinSource=true;
            if(proof.SupportsCalibration&&this.outerSource is Root{ProvidesRemainingEnumerator:true} outerRoot){
                outerRoot.ExposeImportedJoinSource=true;
            }
        }
    }
    private const string StageCounterType="global::Seamless.Linq.JoinStageMeasurement.GeneratedCounter";
    private bool MeasureEnumerator=>this.MeasureStageInputs&&!this.ProbesInnerRange()
        &&this.ConsumptionPlan.Lookup is not (JoinLookupKind.Empty or JoinLookupKind.Singleton);
    private string StageCount(string port,string value="")=>this.MeasureEnumerator?$"__stageJoin?.{port}({value});":string.Empty;
    private string StageCounterParameter=>this.MeasureEnumerator?$",{StageCounterType}? __stageJoin":string.Empty;
    private string StageCounterArgument=>this.MeasureEnumerator?",this.__stageJoin":string.Empty;
    private string ConsumeStageCounter=>$"__stageJoinConsume{番号}";
    private string ConsumeStageStart=>this.MeasureStageInputs
        ?$"var {this.ConsumeStageCounter}=global::Seamless.Linq.JoinStageMeasurement.EnterGenerated(\"consume:{this.Struct}\");"
        :string.Empty;
    private string ConsumeStageCount(string port,string value="")=>this.MeasureStageInputs
        ?$"{this.ConsumeStageCounter}?.{port}({value});":string.Empty;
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
        private static global::Seamless.Linq.ValueEnumerable<{{this.Struct}}<TOuterEnum,TInnerEnum,TResult>,TResult> {{this.FactoryMethodName}}<TOuterEnum,TInnerEnum,TResult>(TOuterEnum outer,TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{FuncReturnTypeName(this.innerKey)}}>? comparer{{this.ClosurePrimaryCtorSuffix(this.outerKey,this.innerKey,this.resultSelector)}})
            where TOuterEnum:struct,global::Seamless.Linq.IValueEnumerator<{{this.outerSource.ElementType}}>
            where TInnerEnum:struct,global::Seamless.Linq.IValueEnumerator<{{this.innerSource.ElementType}}>
            => new(new {{this.Struct}}<TOuterEnum,TInnerEnum,TResult>(outer,inner,comparer{{this.ClosureArgsSuffixForFactory(this.outerKey,this.innerKey,this.resultSelector)}}));
        """;
    public override string StructMethod => JoinStaticMethods(JoinStaticMethods(JoinStaticMethods(
        this.FuncSupport(this.outerKey,nameof(this.outerKey)),
        this.FuncSupport(this.innerKey,nameof(this.innerKey))),
        this.FuncSupport(this.resultSelector,nameof(this.resultSelector))),
        this.FactorySource);
    public override string GetEnumeratorStruct => $$"""
        {{this.outerSource.GetEnumeratorStruct}}
        {{this.innerSource.GetEnumeratorStruct}}
        {{base.GetEnumeratorStruct}}
        """;
    public override string GetEnumeratorExpression => RenderEnumeratorExpressionWithClosure(this.EnumeratorTypeName,new[] { this.outerKey,this.innerKey,this.resultSelector },this.outerSource.GetEnumeratorExpression,this.innerSource.GetEnumeratorExpression,this.comparerExpression);
    public override string GetEnumeratorPrimaryConstructorParameters => $"TOuterEnum {this.e},TInnerEnum {this.innerEnumerator},global::System.Collections.Generic.IEqualityComparer<{FuncReturnTypeName(this.innerKey)}>? comparer{this.ClosurePrimaryCtorSuffix(this.outerKey,this.innerKey,this.resultSelector)}";
    public override string GetEnumerableExpression => this.UseResultTypeParam ? $"{this.FactoryMethodName}({this.outerSource.GetEnumeratorExpression},{this.innerSource.GetEnumeratorExpression},{this.comparerExpression}{this.ClosureArgsSuffix(this.outerKey,this.innerKey,this.resultSelector)})" : base.GetEnumerableExpression;
    // 内側の探索表は、外側の最初の要素を得てから作る(System.Linq と同じ。外側が空・列を使わない終端なら、内側のキー選択子を評価しない)。
    public override string GetEnumeratorConstructor => this.CountsOnly()
        ? string.Empty
        : this.ProbesInnerRange()
        ? $$"""
            // 内側は Range で恒等キーなので、探索表を作らず区間 [始点,始点+個数) で一致を判定する(各キーに一致する内側は自身1つ)。
            this.{{this.innerEnumerator}}.TryGetNonEnumeratedCount(out var __innerCount);
            this.{{this.innerLow}}=__innerCount>0&&this.{{this.innerEnumerator}}.TryGetNext(out var __innerFirst) ? __innerFirst : 0L;
            this.{{this.innerHigh}}=this.{{this.innerLow}}+__innerCount;
            """
        : string.Empty;
    private string built => $"__built{番号}";
    // 最初の外側の要素を得た直後に、内側の探索表を作る文(2回目以降は何もしない)。
    private string LazyBuildStatement => this.CountsOnly()
        ? $"if(!this.{this.built}){{\n    this.{this.built}=true;\n    this.{this.lookup}=BuildCounts(this.{this.innerEnumerator},this.comparer{this.ClosureArgsSuffixForCtorBody(this.outerKey,this.innerKey,this.resultSelector)}{this.StageCounterArgument});\n}}"
        : $$"""
        if(!this.{{this.built}}){
            this.{{this.built}}=true;
            {{this.InitializeImportedProbe()}}
            {
                {{this.FillJoinLookup()}}
            }
            {{this.SelectTypedCompositeProbe()}}
        }
        """;
    private string FillJoinLookup(){
        var record=this.RecordLookupRoute(this.SupportsDecisionPinning?"__joinRoute":$"__enablePointLookup?{LookupRouteType}.HashReadOnlyCanonicalUnavailable:{LookupRouteType}.HashSwitchDisabled");
        var standard=$$"""
            {{record}}
            this.{{this.lookup}}=BuildLookup(this.{{this.innerEnumerator}},this.comparer{{this.ClosureArgsSuffixForCtorBody(this.outerKey,this.innerKey,this.resultSelector)}}{{this.StageCounterArgument}});
            this.{{this.arranged}}=this.{{this.lookup}}.Arranged;
            {{this.RecordLookupBuildComplete($"in this.{this.lookup}")}}
            """;
        if(!this.SupportsReservedHash){return standard;}
        var reserved=this.FillReservedHash("__reservedHash",record);
        if(this.SupportsReservedInt32Hash){reserved+="\n"+this.FillReservedHash("__reservedInt32Hash",record);}
        return $$"""
            {{reserved}}
            {
                {{standard}}
            }
            """;
    }

    private string RecordLookupBuildComplete(string lookup){
        if(this.SupportsReservedHash&&this.ImportedPrimaryKey is {SupportsLookupBuildObservation:true} proof&&this.DecisionSite is{} site){
            var argument=proof.SupportsLookupWorkspaceObservation?","+lookup:string.Empty;
            return $"global::Seamless.Execution.ImportedJoinComparison.RecordLookupBuildComplete(\"{site}\"{argument});";
        }
        return string.Empty;
    }

    private string FillReservedHash(string field,string record)=>
        $$"""
            if(this.{{field}} is {} {{field}}ForBuild){
                try{
                    {{record}}
                    using var __reservedInner=this.{{this.innerEnumerator}};
                    while(__reservedInner.TryGetNext(out var __reservedRow)){
                        {{this.StageCount("Right","__reservedRow")}}
                        {{this.CounterCall("IncrementLogicalJoinInner")}}
                        {{this.CounterCall("IncrementHashBuild")}}
                        {{this.CounterCall("IncrementBufferAdd")}}
                        {{field}}ForBuild.Add(__reservedRow);
                    }
                    {{this.RecordLookupBuildComplete(field+"ForBuild")}}
                }catch{
                    this.{{field}}=null;
                    {{field}}ForBuild.Dispose();
                    throw;
                }
            }else
            """;
    private string InitializeImportedProbe(){
        if(this.ImportedPrimaryKey is not {} proof){return string.Empty;}
        string setup,condition,emptyRoute,pointRoute;
        if(this.SupportsDecisionPinning){
            var assembly=$"typeof({this.Struct}{this.StructTypeParameters}).Assembly";
            var select=$"global::Seamless.Execution.ImportedJoinComparison.SelectRoute(\"{this.DecisionSite}\",__joinTable?.ImportedJoinPin(\"{this.DecisionSite}\",{assembly}),__joinTable?.SupportsCanonicalPrimaryKeyLookup==true)";
            string outerSource=string.Empty;
            if(this.SupportsCostCalibration){
                var outer=$"this.{this.e} is {this.outerSource.EnumeratorTypeName} __outerRoot?__outerRoot.ImportedJoinSource:null";
                outerSource=$"var __joinOuterSource={outer};";
                var typedArgument=this.SupportsCalibratedTypedComposite?",true":string.Empty;
                select=$"__joinTable?.SelectImportedJoinRoute(\"{this.DecisionSite}\",{assembly},__joinOuterSource{typedArgument})??global::Seamless.Execution.ImportedJoinComparison.SelectRoute(\"{this.DecisionSite}\",null,false)";
            }
            setup=$$"""
                var __joinTable=this.{{this.innerEnumerator}} is {{this.innerSource.EnumeratorTypeName}} __tableRoot
                    ?__tableRoot.ImportedJoinSource as {{proof.CollectionType}}:null;
                {{outerSource}}
                var __joinRoute={{select}};
                """;
            var additional=this.SupportsReservedHash
                ?$" or {LookupRouteType}.PrimaryKeyHashReservationDenied or {LookupRouteType}.PrimaryKeyHashWorkspaceUnavailable":string.Empty;
            if(this.SupportsCalibratedTypedComposite){
                var typedPoint=$"{LookupRouteType}.PrimaryKeyTypedCalibrated or {LookupRouteType}.PrimaryKeyTypedHashReservationDenied or {LookupRouteType}.PrimaryKeyTypedHashWorkspaceUnavailable";
                additional+=" or "+typedPoint;
                setup+="\n"+$$"""
                    if(__joinRoute=={{LookupRouteType}}.HashReservedTypedCalibrated){
                        this.__reservedHash=__joinTable!.TryReserveCalibratedTypedHash("{{this.DecisionSite}}",out __joinRoute);
                    }
                    this.__typedCompositeProbe=__joinRoute is {{LookupRouteType}}.HashReservedTypedCalibrated or {{typedPoint}};
                    """;
            }
            if(this.SupportsResidentModel){additional+=$" or {LookupRouteType}.PrimaryKeyResidentModel";}
            if(this.SupportsReservedInt32Hash){additional+=$" or {LookupRouteType}.PrimaryKeyInt32HashReservationDenied or {LookupRouteType}.PrimaryKeyInt32HashWorkspaceUnavailable";}
            condition=$"__joinRoute is ({LookupRouteType}.PrimaryKey or {LookupRouteType}.PrimaryKeyPinned or {LookupRouteType}.PrimaryKeyCalibrated{additional})&&__joinTable is {{}} __candidatePointTable";
            if(this.SupportsResidentModel){
                var int32Choice=string.Empty;
                if(this.SupportsResidentInt32HashChoice){int32Choice=$"static __row=>__row.@{proof.Int32KeyColumn},out this.__reservedInt32Hash,";}
                setup+="\n"+$$"""
                    if(global::Seamless.Execution.ImportedJoinComparison.IsResidentModelRequested("{{this.DecisionSite}}")){
                        if(__joinTable is null){throw new global::System.NotSupportedException("The resident join input is unavailable.");}
                        this.__reservedHash=__joinTable.SelectResidentModelHash("{{this.DecisionSite}}",__joinOuterSource,{{(proof.Lifted?"true":"false")}},{{int32Choice}}out __joinRoute);
                    }
                    """;
            }
            if(this.SupportsReservedHash){
                setup+="\n"+$$"""
                    if(global::Seamless.Execution.ImportedJoinComparison.IsReservedHashRequested("{{this.DecisionSite}}")){
                        if(__joinTable is null){throw new global::System.NotSupportedException("The reserved hash input is unavailable.");}
                        this.__reservedHash=__joinTable.TryReserveImportedHash("{{this.DecisionSite}}",out __joinRoute);
                    }
                    """;
            }
            if(this.SupportsReservedInt32Hash){
                setup+="\n"+$$"""
                    if(global::Seamless.Execution.ImportedJoinComparison.IsReservedInt32HashRequested("{{this.DecisionSite}}")){
                        if(__joinTable is null){throw new global::System.NotSupportedException("The reserved Int32 hash input is unavailable.");}
                        this.__reservedInt32Hash=__joinTable.TryReserveImportedInt32Hash("{{this.DecisionSite}}",static __row=>__row.@{{proof.Int32KeyColumn}},out __joinRoute);
                    }
                    """;
            }
            emptyRoute=$"__joinRoute=={LookupRouteType}.PrimaryKeyPinned?{LookupRouteType}.EmptyRightPinned:{LookupRouteType}.EmptyRight";
            pointRoute="__joinRoute";
        }else{
            setup=$"var __enablePointLookup={this.ImportedPointLookupCondition(proof)};";
            condition=$$"""
                __enablePointLookup&&this.{{this.innerEnumerator}} is {{this.innerSource.EnumeratorTypeName}} __tableRoot
                    &&__tableRoot.ImportedJoinSource is {{proof.CollectionType}} {SupportsCanonicalPrimaryKeyLookup:true} __candidatePointTable
                """;
            emptyRoute=LookupRouteType+".EmptyRight";
            pointRoute=LookupRouteType+".PrimaryKey";
        }
        return $$"""
        {{setup}}
        if({{condition}}){
            {{(proof.SupportsKnownRowPresence?string.Empty:"using var __first=__candidatePointTable.GetEnumerator();")}}
            if(!{{(proof.SupportsKnownRowPresence?"__candidatePointTable.HasRowsForPrimaryKeyLookup()":"__first.MoveNext()")}}){
                {{this.RecordLookupRoute(emptyRoute)}}
                this.__pointJoinEmpty=true;
                {{this.StageCount("Complete")}}
                current=default!;
                return false;
            }
            this.__pointJoinTable=__candidatePointTable;
            {{this.RecordLookupRoute(pointRoute)}}
        }else
        """;
    }
    private string ImportedPointLookupCondition(ImportedJoinPrimaryKey proof){
        if(proof.SupportsComparison&&this.DecisionSite is {} site){return $"global::Seamless.Execution.ImportedJoinComparison.IsPrimaryKeyEnabled(\"{site}\")";}
        return "global::System.AppContext.TryGetSwitch(\"Seamless.FLinq.CompareImportedJoinPrimaryKey\",out var __pointSwitch)&&__pointSwitch";
    }
    private string SelectTypedCompositeProbe(){
        if(this.TypedCompositeParts is null||this.DecisionSite is not{} site){return string.Empty;}
        return $$"""
            this.__typedCompositeProbe=(this.__pointJoinTable is not null||this.__reservedHash is not null)
                &&(this.__typedCompositeProbe||global::Seamless.Execution.ImportedJoinComparison.TrySelectTypedCompositeProbe("{{site}}"));
            """;
    }

    private string ReadTypedCompositeProbe(){
        if(this.TypedCompositeParts is not{} parts){return string.Empty;}
        string Local(ImportedJoinKeyPart part)=>"__joinPart"+part.Ordinal.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        var reads=string.Join("\n",parts.OrderBy(part=>part.Ordinal).Select(part=>$"var {Local(part)}={this.outerValue}.@{part.ProbeColumn};"));
        var nulls=string.Join("||",parts.Where(part=>part.ProbeNullable).Select(part=>$"!{Local(part)}.HasValue"));
        var guard=nulls.Length==0?string.Empty:$"if({nulls}){{goto {this.Start};}}";
        var args=string.Join(",",parts.Select(part=>Local(part)+(part.ProbeNullable?".GetValueOrDefault()":string.Empty)));
        return $$"""
            if(this.__typedCompositeProbe){
                {{reads}}
                {{guard}}
                var __typedKey=new {{this.ImportedPrimaryKey!.KeyType}}({{args}});
                {{this.ReadImportedProbe("__typedKey")}}
                goto {{this.Start}};
            }
            """;
    }

    private string ReadImportedProbe(string? typedKey=null){
        if(this.ImportedPrimaryKey is not{} proof){return string.Empty;}
        var arguments=this.ImportedKeyArguments(proof);
        var key=typedKey??$"new {proof.KeyType}({arguments})";
        return $$"""
        {{this.ReadReservedHash(key,arguments)}}
        if(this.__pointJoinTable is {} __activePointTable){
            if(!__activePointTable.TryGetValue({{key}},out var __pointRow)){
                goto {{this.Start}};
            }
            {{this.StageCount("Right","__pointRow")}}
            {{this.FuncAssignCurrentIndented("    ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,"__pointRow")}}
            {{this.StageCount("Output","current")}}
            return true;
        }
        """;
    }
    private string ReadReservedHash(string key,string scalar){
        if(!this.SupportsReservedHash){return string.Empty;}
        var read=this.ProbeReservedHash("__reservedHash",key);
        if(this.SupportsReservedInt32Hash){read+="\n"+this.ProbeReservedHash("__reservedInt32Hash",scalar);}
        return read;
    }

    private string ImportedKeyArguments(ImportedJoinPrimaryKey proof){
        if(proof.KeyParts is not{} parts){
            return this.key+(proof.Lifted?".GetValueOrDefault()":string.Empty);
        }
        return string.Join(",",parts.Select(part=>FormattableString.Invariant(
            $"global::Seamless.Database.SqlServer.Functions.SqlJoinKey.ReadPart<{part.Type}>({this.key}!,{part.Ordinal})")));
    }
    private string ProbeReservedHash(string field,string key)=>$$"""
        if(this.{{field}} is {} {{field}}ForProbe){
            {{this.CounterCall("IncrementHashProbe")}}
            if(!{{field}}ForProbe.TryGetValue({{key}},out var __reservedMatch)){
                goto {{this.Start}};
            }
            {{this.FuncAssignCurrentIndented("    ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,"__reservedMatch")}}
            {{this.StageCount("Output","current")}}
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
        private static {{this.CountsType}} BuildCounts(TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{this.InnerKeyType}}>? comparer{{this.ClosureMethodParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}}{{this.StageCounterParameter}}){
            var __hasCnt=inner.TryGetNonEnumeratedCount(out var __cnt);
            if(__hasCnt) global::Seamless.Linq.LinqCounterScope.IncrementHashCapacityHintUsed();
            var __counts={{this.NewCounts("__hasCnt ? __cnt : 0","comparer")}};
            using var {{this.innerEnumerator}}=inner;
            while({{this.innerEnumerator}}.TryGetNext(out var __mn102)){
                {{this.StageCount("Right","__mn102")}}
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
    public override string GetEnumeratorFields => (this.MeasureEnumerator?$"private readonly {StageCounterType}? __stageJoin=global::Seamless.Linq.JoinStageMeasurement.EnterGenerated(\"enumerator:{this.Struct}\");\n":string.Empty)+this.EnumeratorFields;
    private string EnumeratorFields => this.ConsumptionPlan.Lookup==JoinLookupKind.Empty
        ? $"private bool {this.built};"
        : this.ConsumptionPlan.Lookup==JoinLookupKind.Singleton
        ? $$"""
            private bool {{this.built}};
            private bool __hasSingletonMatch;
            private {{this.InnerKeyType}} __singletonKey;
            private {{this.InnerElementType}} __singletonItem;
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
            private bool __emptyRangeProbed;
            """
        : $$"""
        private global::Seamless.Linq.ContiguousLookupBuilder<{{FuncReturnTypeName(this.innerKey)}},{{this.innerSource.ElementType}}> {{this.lookup}};
        {{(this.ImportedPrimaryKey is {} proof?$"private {proof.CollectionType}? __pointJoinTable;\nprivate bool __pointJoinEmpty;":string.Empty)}}
        {{(this.SupportsReservedHash?$"private global::Seamless.Linq.ReservedPrimaryKeyLookup<{this.ImportedPrimaryKey!.KeyType},{this.InnerElementType}>? __reservedHash;":string.Empty)}}
        {{(this.SupportsReservedInt32Hash?$"private global::Seamless.Linq.ReservedPrimaryKeyLookup<int,{this.InnerElementType}>? __reservedInt32Hash;":string.Empty)}}
        {{(this.TypedCompositeParts is not null?"private bool __typedCompositeProbe;":string.Empty)}}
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
        private static global::Seamless.Linq.ContiguousLookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}> BuildLookup(TInnerEnum inner,global::System.Collections.Generic.IEqualityComparer<{{this.InnerKeyType}}>? comparer{{this.ClosureMethodParameterSuffix(this.outerKey,this.innerKey,this.resultSelector)}}{{this.StageCounterParameter}}){
            var __hasCnt=inner.TryGetNonEnumeratedCount(out var __cnt);
            if(__hasCnt) global::Seamless.Linq.LinqCounterScope.IncrementHashCapacityHintUsed();
            var __lookupBuilder=new global::Seamless.Linq.ContiguousLookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}>(__hasCnt ? __cnt : 0,{{this.GroupCapacity("__hasCnt ? __cnt : 0")}},comparer);
            using var {{this.innerEnumerator}}=inner;
            while({{this.innerEnumerator}}.TryGetNext(out var __mn102)){
                {{this.StageCount("Right","__mn102")}}
                {{this.CounterCall("IncrementLogicalJoinInner")}}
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
            __lookupBuilder.PrepareProbe();
            return __lookupBuilder;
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
            {{this.StageCount("Output","current")}}
            return true;
        }
        if(!{{this.e}}.TryGetNext(out var __mn38)){
            {{this.StageCount("Complete")}}
            current=default!;
            return false;
        }
        {{this.CounterCall("IncrementLogicalJoinOuter")}}
        {{this.StageCount("Left","__mn38")}}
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
            if(!this.__emptyRangeProbed){
                this.__emptyRangeProbed=true;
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
        {{(this.ImportedPrimaryKey is not null?"if(this.__pointJoinEmpty){current=default!;return false;}":string.Empty)}}
        {{this.Start}}:
        if({{this.groupIndex}}<{{this.groupEnd}}){
            var {{this.item}}={{this.arranged}}[{{this.groupIndex}}++];
            {{this.FuncAssignCurrentIndented("    ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,this.item)}}
            {{this.StageCount("Output","current")}}
            return true;
        }
        if(!{{this.e}}.TryGetNext(out var __mn38)){
            {{this.StageCount("Complete")}}
            current=default!;
            return false;
        }
        {{this.CounterCall("IncrementLogicalJoinOuter")}}
        {{this.StageCount("Left","__mn38")}}
        {{this.outerValue}}=__mn38;
        {{this.LazyBuildStatement}}
        {{this.ReadTypedCompositeProbe()}}
        {{(this.TypedCompositeParts is null?string.Empty:"{")}}
        {{FuncReturnTypeName(this.outerKey)}} {{this.key}}=default!;
        {{this.FuncAssignIndented("",this.outerKey,nameof(this.outerKey),this.key,this.outerValue)}}
        if(IsNullKey({{this.key}})){
            goto {{this.Start}};
        }
        {{this.ReadImportedProbe()}}
        {{this.CounterCall("IncrementHashProbe")}}
        {{this.lookup}}.TryGetRange({{this.key}},out {{this.groupIndex}},out {{this.groupEnd}});
        goto {{this.Start}};
        {{(this.TypedCompositeParts is null?string.Empty:"}")}}
        """;
    // LINQ は内側を調べる前に外側の最初の行を取得する。
    private string AdvanceOuterForEmptyInner()=>this.CounterInstrumentationEnabled
        ? $"if({this.e}.TryGetNext(out _)){{{this.CounterCall("IncrementLogicalJoinOuter")}}}"
        : $"{this.e}.TryGetNext(out _);";
    private string RenderSingletonJoin()=>$$"""
        if(this.{{this.built}}&&!this.__hasSingletonMatch){
            current=default!;
            return false;
        }
        while({{this.e}}.TryGetNext(out var {{this.outerValue}})){
            {{this.CounterCall("IncrementLogicalJoinOuter")}}
            if(!this.{{this.built}}){
                this.{{this.built}}=true;
                if(!this.{{this.innerEnumerator}}.TryGetNext(out this.__singletonItem)){break;}
                {{this.CounterCall("IncrementLogicalJoinInner")}}
                {{this.FuncAssignIndented("        ",this.innerKey,nameof(this.innerKey),"this.__singletonKey","this.__singletonItem")}}
                {{(this.InnerKeyType=="int"?string.Empty:"if(!this.__singletonKey.HasValue){break;}")}}
                this.__hasSingletonMatch=true;
            }
            {{this.InnerKeyType}} {{this.key}}=default!;
            {{this.FuncAssignIndented("    ",this.outerKey,nameof(this.outerKey),this.key,this.outerValue)}}
            if({{this.key}}==this.__singletonKey){
                {{this.FuncAssignCurrentIndented("        ",this.resultSelector,nameof(this.resultSelector),$"this.{this.currentValue}",this.outerValue,"this.__singletonItem")}}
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
            {{this.ConsumeStageStart}}
            {{PlanSourceLocation.JoinMethodMarker(番号,JoinPlanMethod.Hash,lookupBuilderName)}}
            var {{lookupBuilderName}}=new global::Seamless.Linq.ContiguousLookupBuilder<{{this.InnerKeyType}},{{this.InnerElementType}}>({{innerArrayName}}.Length,{{this.GroupCapacity($"{innerArrayName}.Length")}},{{this.comparerExpression}});
            try {
            // 外側が空なら、内側のキー選択子を評価しない(System.Linq と同じ)。
            if({{outerArrayName}}.Length!=0){
                for(var {{innerIndexName}}=0;{{innerIndexName}}<{{innerArrayName}}.Length;{{innerIndexName}}++){
                    var {{innerItemName}}={{innerArrayName}}[{{innerIndexName}}];
                    {{this.ConsumeStageCount("Right",innerItemName)}}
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
                {{this.ConsumeStageCount("Left",outerItemName)}}
                {{this.InnerKeyType}} {{outerKeyName}}=default!;
                {{this.FuncAssignStaticIndented("    ",this.outerKey,nameof(this.outerKey),outerKeyName,outerItemName)}}
                if(!{{hasKeyName}}({{outerKeyName}})) continue;
                if(!{{lookupBuilderName}}.TryGetRange({{outerKeyName}},out var {{groupIndexName}},out var {{groupEndName}})) continue;
                for(;{{groupIndexName}}<{{groupEndName}};{{groupIndexName}}++){
                    var {{innerItemName}}={{arrangedName}}[{{groupIndexName}}];
                    {{this.ElementType}} {{resultName}}=default!;
                    {{this.FuncAssignStaticIndented("        ",this.resultSelector,nameof(this.resultSelector),resultName,outerItemName,innerItemName)}}
                    {{this.ConsumeStageCount("Output",resultName)}}
                    {{consumerName}}.Consume({{resultName}});
                }
            }
            {{this.ConsumeStageCount("Complete")}}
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
        var countName = $"__joinCapacity{番号}";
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
        var innerBody = $"{this.ConsumeStageCount("Right",innerItemName)}\n{this.InnerKeyType} {innerKeyName}=default!;\n{this.FuncAssignStatic(this.innerKey,nameof(this.innerKey),innerKeyName,innerItemName)}\nif({hasKeyName}({innerKeyName})){{\n    {innerAdd}\n}}";
        var matchedInner = countsOnly ? $"default({this.InnerElementType})!" : $"{arrangedName}[{startName}]";
        var emit = $"{this.ElementType} {resultName}=default!;\n{this.FuncAssignStatic(this.resultSelector,nameof(this.resultSelector),resultName,outerItemName,matchedInner)}\n{this.ConsumeStageCount("Output",resultName)}\n{consumerName}.Consume({resultName});";
        var probe = countsOnly
            ? $"{this.ReadCount(builderName,outerKeyName,endName,declare:true)}\nfor(var {startName}=0;{startName}<{endName};{startName}++){{\n{IndentGeneratedStatement(emit,"    ")}\n}}"
            : $"if(!{builderName}.TryGetRange({outerKeyName},out var {startName},out var {endName})) continue;\nfor(;{startName}<{endName};{startName}++){{\n{IndentGeneratedStatement(emit,"    ")}\n}}";
        var outerBody = $"{this.ConsumeStageCount("Left",outerItemName)}\n{this.InnerKeyType} {outerKeyName}=default!;\n{this.FuncAssignStatic(this.outerKey,nameof(this.outerKey),outerKeyName,outerItemName)}\nif(!{hasKeyName}({outerKeyName})) continue;\n{probe}";
        var builderDeclaration = countsOnly
            ? $"var {builderName}={this.NewCounts(countName,this.comparerExpression)};"
            : $"{PlanSourceLocation.JoinMethodMarker(番号,JoinPlanMethod.Hash,builderName)}\nvar {builderName}=new global::Seamless.Linq.ContiguousLookupBuilder<{this.InnerKeyType},{this.InnerElementType}>({countName},{this.GroupCapacity(countName)},{this.comparerExpression});";
        var prepare = countsOnly ? string.Empty : $"{builderName}.PrepareProbe();\n{arrangedName}={builderName}.Arranged;";
        var dispose = countsOnly ? string.Empty : $"{builderName}.Dispose();";
        // 外側の最初の要素を得てから、内側の探索表を作る(外側が空なら、内側のキー選択子を評価しない。System.Linq と同じ)。
        var builtName = $"__joinBuilt{番号}";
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
            {{this.ConsumeStageStart}}
            try {
            {{outerLoop}}
            {{this.ConsumeStageCount("Complete")}}
            } finally {
                {{dispose}}
            }
            """;
    }

    private string RenderCountsOnlyArrayConsume(string consumerName,string outerArrayExpression,string innerArrayExpression) {
        var outerArrayName = $"__joinOuterArray{番号}";
        var innerArrayName = $"__joinInnerArray{番号}";
        var countsName = $"__joinCounts{番号}";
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
            {{this.ConsumeStageStart}}
            var {{countsName}}={{this.NewCounts($"{innerArrayName}.Length",this.comparerExpression)}};
            // 外側が空なら、内側のキー選択子を評価しない(System.Linq と同じ)。
            if({{outerArrayName}}.Length!=0){
                for(var {{innerIndexName}}=0;{{innerIndexName}}<{{innerArrayName}}.Length;{{innerIndexName}}++){
                    var {{innerItemName}}={{innerArrayName}}[{{innerIndexName}}];
                    {{this.ConsumeStageCount("Right",innerItemName)}}
                    {{this.InnerKeyType}} {{innerKeyName}}=default!;
                    {{this.FuncAssignStaticIndented("        ",this.innerKey,nameof(this.innerKey),innerKeyName,innerItemName)}}
                    if({{hasKeyName}}({{innerKeyName}})){
                        {{this.IncrementCount(countsName,innerKeyName)}}
                    }
                }
            }
            for(var {{outerIndexName}}=0;{{outerIndexName}}<{{outerArrayName}}.Length;{{outerIndexName}}++){
                var {{outerItemName}}={{outerArrayName}}[{{outerIndexName}}];
                {{this.ConsumeStageCount("Left",outerItemName)}}
                {{this.InnerKeyType}} {{outerKeyName}}=default!;
                {{this.FuncAssignStaticIndented("    ",this.outerKey,nameof(this.outerKey),outerKeyName,outerItemName)}}
                if(!{{hasKeyName}}({{outerKeyName}})) continue;
                {{this.ReadCount(countsName,outerKeyName,matchCountName,declare:true)}}
                for(var {{matchName}}=0;{{matchName}}<{{matchCountName}};{{matchName}}++){
                    {{this.ElementType}} {{resultName}}=default!;
                    {{this.FuncAssignStaticIndented("        ",this.resultSelector,nameof(this.resultSelector),resultName,outerItemName,$"default({this.InnerElementType})!")}}
                    {{this.ConsumeStageCount("Output",resultName)}}
                    {{consumerName}}.Consume({{resultName}});
                }
            }
            {{this.ConsumeStageCount("Complete")}}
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
        var countName=$"__joinCapacity{番号}";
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
        var builtName=$"__joinBuilt{番号}";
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
        : $"{(this.SupportsReservedHash?"this.__reservedHash?.Dispose(); ":string.Empty)}{(this.SupportsReservedInt32Hash?"this.__reservedInt32Hash?.Dispose(); ":string.Empty)}{this.lookup}.Dispose(); {this.e}.Dispose(); if(!this.{this.built}) {{ this.{this.innerEnumerator}.Dispose(); }}";
}
