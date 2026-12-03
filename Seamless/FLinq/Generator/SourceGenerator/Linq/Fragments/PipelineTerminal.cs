using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

/*
PipelineTerminal は PipelineEnumerable の終端を scalar/direct execution として出す。

入力例:
  source.Where(p).Select(s).ToArray()
  source.Where(p).Any()

生成例:
  using var e = pipeline.GetEnumerator();
  if(kind == Any) result = e.TryGetNext(out _);
  if(kind == Count) while(e.TryGetNext(out _)) count++;
  if(kind == ToArray) TryGetNonEnumeratedCount/TryCopyTo を試し、だめなら ArrayPool で蓄積する。

バリエーション:
  - Any/Count/First は単一結果 enumerator も direct execution も生成できる。
  - ToList/ToArray/ToDictionary/Sum は direct execution 専用で、GetEnumeratorExpression は使わない。
  - ToDictionary は func1 を keySelector、func2 を elementSelector として扱い、comparerValue を constructor に渡す。
*/
internal sealed partial class PipelineTerminal(int 番号,PipelineEnumerable pipelineSource,PipelineTerminalKind terminalKind,FuncFragment? func1 = null,FuncFragment? func2 = null,string? comparerValue = null,string? terminalValue = null):Scalar(番号), DirectExecutionFragment {
    private readonly PipelineEnumerable pipeline=BindMaterializationDemand(pipelineSource,terminalKind,func1);

    private static PipelineEnumerable BindMaterializationDemand(PipelineEnumerable pipeline,PipelineTerminalKind terminalKind,FuncFragment? predicate){
        if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList
            &&pipeline.Stages.Count>0
            &&pipeline.Stages[pipeline.Stages.Count-1].Kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending or PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending){
            return pipeline.ForOrderedMaterialization();
        }
        if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault
            &&predicate is null&&pipeline.SupportsOrderedMaterialization){
            return pipeline.ForOrderedConsumer(PipelineEnumerable.OrderedConsumerDemand.First);
        }
        return pipeline;
    }

    internal bool IsArrayTerminal=>terminalKind==PipelineTerminalKind.ToArray;
    internal ExecutionPlanHoist? DirectOrderLengthHoist=>terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList
        ?new($"{ExecutionPlanHoist.MarkerPrefix}span-length:{this.FragmentIndex}",$"__pipelineSpan{this.result}.Length",$"__pipelineLen{this.result}",false,null,null,null){GeneratedSpanLength=true}
        :null;
    internal bool SupportsQueryProfile=>func1 is null&&pipeline.Stages.All(stage=>stage.Kind is PipelineStageKind.Where or PipelineStageKind.Select)
        &&(terminalKind==PipelineTerminalKind.Sum||this.IsArrayTerminal&&pipeline.Stages.Count(stage=>stage.Kind==PipelineStageKind.Where) is >=1 and <=4);
    private string SourceItemName()=>GeneratedNames.PreferLocal($"__pipelineItem{this.result}_0",pipeline.Stages.FirstOrDefault(static stage=>stage.Func is not null)?.Func??func1);
    // Explicit Fragment child visitor
    protected override IEnumerable<Fragment> GetChildFragments() {
        foreach(var child in base.GetChildFragments()) {
            yield return child;
        }
        if(pipeline is { } __visitorChild_pipeline) {
            yield return __visitorChild_pipeline;
        }
    }

    protected override IEnumerable<FuncFragment> GetChildFunctions() {
        foreach(var function in base.GetChildFunctions()) {
                yield return function;
        }
        if(func1 is { } __visitorChild_func1) {
            yield return __visitorChild_func1;
        }
        if(func2 is { } __visitorChild_func2) {
            yield return __visitorChild_func2;
        }
    }

    public override string? RenderInlineComputation(string destVar, string destType) {
        if(terminalKind == PipelineTerminalKind.ToArray && pipeline.Stages.Count == 0 && pipeline.Source is GroupJoin gj) {
            return gj.RenderDenseArray(destVar, destType);
        }
        return base.RenderInlineComputation(destVar, destType);
    }

    protected override Enumerable PrimarySource => pipeline;
    private string ResultType {
        get {
            if(terminalKind is PipelineTerminalKind.Any or PipelineTerminalKind.All or PipelineTerminalKind.Contains) {
                return "bool";
            }
            if(terminalKind==PipelineTerminalKind.Count) {
                return "int";
            }
            if(terminalKind==PipelineTerminalKind.LongCount) {
                return "long";
            }
            if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                return pipeline.ElementType;
            }
            if(terminalKind==PipelineTerminalKind.Aggregate) {
                if(func2 is not null) {
                    return func2.ReturnTypeName;
                }
                if(func1 is not null) {
                    return func1.ReturnTypeName;
                }
                return pipeline.ElementType;
            }
            throw new NotSupportedException($"{terminalKind} does not support scalar enumerator generation.");
        }
    }
    public override string StructMethod {
        get {
            var baseMethod=JoinStaticMethods(JoinStaticMethods(pipeline.StructMethod,
                func1 is null ? string.Empty : this.FuncSupport(func1,nameof(func1))),
                func2 is null ? string.Empty : this.FuncSupport(func2,nameof(func2)));
            if(this.TransactionalJoinSinks() is { } joinSinks){
                baseMethod=JoinStaticMethods(baseMethod,JoinStaticMethods(joinSinks.Outer.StructMethod,joinSinks.Inner.StructMethod));
            }
            // 取引の表の GroupBy を集める部品(Lookup の構築)の定義も出す。
            if(this.TransactionalGroupSink() is { } groupSink){
                baseMethod=JoinStaticMethods(baseMethod,groupSink.StructMethod);
            }
            if(this.CanUseDirectSpanPipelineOrder(out var orderStageIndex)
                ||this.CanUseGroupByAggregateWithOrder(out _,out orderStageIndex,out _)){
                var orderStage=pipeline.Stages[orderStageIndex];
                var isDescending=orderStage.Kind==PipelineStageKind.OrderByDescending;
                var keyType=orderStage.KeyType;
                if(keyType is null){
                    if(orderStage.Func?.ReturnTypeName is { } retType){
                        keyType=retType;
                    }else{
                        keyType=orderStage.InputType??pipeline.ElementType;
                    }
                }
                // クラス直下に置く補助型なので、補助クラス退避の正規表現（Struct\d+_接尾辞）にマッチする名前にしてメソッドごとに付け替えさせる。
                var comparerStructName=$"{this.Struct}_OrderDirectComparer";
                string descExpr;
                if(isDescending){
                    descExpr="-c";
                }else{
                    descExpr="c";
                }
                var structBuilder=new StringBuilder();
                structBuilder.AppendLine($"private readonly struct {comparerStructName} : global::System.Collections.Generic.IComparer<int> {{");
                structBuilder.AppendLine($"    private readonly {keyType}[] __keys;");
                structBuilder.AppendLine($"    private readonly global::System.Collections.Generic.IComparer<{keyType}>? __comparer;");
                structBuilder.AppendLine($"    public {comparerStructName}({keyType}[] keys,global::System.Collections.Generic.IComparer<{keyType}>? comparer) {{");
                structBuilder.AppendLine("        this.__keys=keys;");
                structBuilder.AppendLine("        this.__comparer=comparer;");
                structBuilder.AppendLine("    }");
                structBuilder.AppendLine("    public int Compare(int left,int right) {");
                structBuilder.AppendLine("        int c;");
                structBuilder.AppendLine("        if(this.__comparer is not null) {");
                structBuilder.AppendLine("            c=this.__comparer.Compare(this.__keys[left],this.__keys[right]);");
                structBuilder.AppendLine("        } else {");
                structBuilder.AppendLine($"            c=global::System.Collections.Generic.Comparer<{keyType}>.Default.Compare(this.__keys[left],this.__keys[right]);");
                structBuilder.AppendLine("        }");
                structBuilder.AppendLine("        if(c!=0) {");
                structBuilder.AppendLine($"            return {descExpr};");
                structBuilder.AppendLine("        } else {");
                structBuilder.AppendLine("            return left.CompareTo(right);");
                structBuilder.AppendLine("        }");
                structBuilder.AppendLine("    }");
                structBuilder.AppendLine("}");
                return JoinStaticMethods(baseMethod,structBuilder.ToString().TrimEnd());
            }else{
                return baseMethod;
            }
        }
    }
    public override string GetEnumeratorStruct {
        get {
            if(terminalKind is PipelineTerminalKind.ToList or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToHashSet or PipelineTerminalKind.ToDictionary or PipelineTerminalKind.Sum or PipelineTerminalKind.Average or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy or PipelineTerminalKind.Aggregate or PipelineTerminalKind.All or PipelineTerminalKind.Contains or PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault) {
                return pipeline.GetEnumeratorStruct;
            }
            return $$"""
                {{pipeline.GetEnumeratorStruct}}
                {{this.DefineScalarEnumeratorStruct(this.ResultType)}}
                """;
        }
    }
    public override string GetEnumeratorExpression {
        get {
            if(terminalKind is PipelineTerminalKind.ToList or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToHashSet or PipelineTerminalKind.ToDictionary or PipelineTerminalKind.Sum or PipelineTerminalKind.Average or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy or PipelineTerminalKind.Aggregate or PipelineTerminalKind.All or PipelineTerminalKind.Contains or PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault) {
                throw new NotSupportedException($"{nameof(PipelineTerminal)} uses direct execution.");
            }
            return RenderEnumeratorExpression(this.EnumeratorTypeName,pipeline.GetEnumeratorExpression);
        }
    }
    public override string GetEnumeratorPrimaryConstructorParameters => $"TEnum {this.e}";
    public override string GetEnumeratorConstructor => $"this.Current = Compute(ref this.{this.e});";
    public override string GetEnumeratorFields => $$"""
        public {{this.ResultType}} Current { get; private set; }
        private bool {{this.yielded}} = false;
        {{AggressiveInliningAttribute}}
        private static {{this.ResultType}} Compute(ref TEnum source){
            {{this.ComputeBody}}
        }
        """;
    public override string GetTryGetNextBody => $$"""
        if(this.{{this.yielded}}){
            current=default!;
            return false;
        }
        this.{{this.yielded}} = true;
        current = this.Current;
        return true;
        """;
    protected override string GetCurrentPropertyDeclaration(string currentType) => string.Empty;
    private string ComputeBody {
        get {
            if(terminalKind==PipelineTerminalKind.Count) {
                return "int count = 0;\nwhile(source.TryGetNext(out _)) count++;\nreturn count;";
            }
            if(terminalKind==PipelineTerminalKind.LongCount) {
                return "long count = 0;\nwhile(source.TryGetNext(out _)) count++;\nreturn count;";
            }
            if(terminalKind==PipelineTerminalKind.Any) {
                return "return source.TryGetNext(out _);";
            }
            if(terminalKind==PipelineTerminalKind.First) {
                return "if(source.TryGetNext(out var item)) return item;\nthrow global::Seamless.Linq.GeneratedCodeHelpers.NoElements();";
            }
            if(terminalKind==PipelineTerminalKind.FirstOrDefault) {
                return "if(source.TryGetNext(out var item)) return item;\nreturn default!;";
            }
            throw new NotSupportedException($"{terminalKind} does not support scalar enumerator generation.");
        }
    }
    protected override string GetEnumeratorDisposeBody => $"{this.e}.Dispose();";
    private bool CanUseDirectSpanPipelineCopy() {
        foreach(var stage in pipeline.Stages) {
            switch(stage.Kind) {
                case PipelineStageKind.AsEnumerable:
                case PipelineStageKind.Cast:
                    break;
                case PipelineStageKind.Select:
                    if(stage.UsesIndex||stage.Func is not { } func||!CanUseDirectSpanPipelineFunc(func)) {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool CanUseDirectSpanPipelineFunc(FuncFragment func) {
        if(!func.CanInlineAssign
            ||func.CapturedLocals.Length!=0
            ||func.HoistedLocals.Length!=0
            ||func.RequiresStatementInlining
            ||func.ParameterNames.Length!=1
            ||string.IsNullOrWhiteSpace(func.ParameterNames[0])) {
            return false;
        }

        return true;
    }

    // 集計付き GroupBy の巻き上げ値と捕捉変数は、静的な終端では同名のローカルで参照する。
    private static string StaticProjectedResult(PipelineStage stage,GroupByAggregatePlan aggPlan) {
        return aggPlan.ProjectedResultExpressionWithoutReceiver;
    }

    // 終端の述語(All など)が巻き上げた変数と静的デリゲートの宣言。ループの外、述語を展開する文より前に出す。
    // これを出さないと、述語の中の __hoistN が宣言されず CS0103 になる(2026-10-22)。
    private void AppendTerminalFuncDeclarations(StringBuilder builder) {
        if(func1 is null) {
            return;
        }
        var hoisted = this.HoistedLocalDeclarations(func1);
        if(!string.IsNullOrEmpty(hoisted)) {
            builder.AppendLine(hoisted);
        }
        var staticDelegates = this.StaticDelegateLocalDeclarations(func1);
        if(!string.IsNullOrEmpty(staticDelegates)) {
            builder.AppendLine(staticDelegates);
        }
    }

    private bool IsDirectSpanFilterStage(PipelineStage stage) {
        if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Any or PipelineTerminalKind.Contains) {
            if(stage.Kind is PipelineStageKind.Distinct or PipelineStageKind.DistinctBy) {
                return false;
            }
        }
        return stage.Kind is PipelineStageKind.Where
            or PipelineStageKind.TakeWhile
            or PipelineStageKind.SkipWhile
            or PipelineStageKind.Distinct
            or PipelineStageKind.DistinctBy;
    }

    private static bool IsDirectSpanSliceStage(PipelineStage stage) =>
        stage.Kind is PipelineStageKind.Take
            or PipelineStageKind.Skip
            or PipelineStageKind.TakeLast
            or PipelineStageKind.SkipLast;

    private HashSet<int> GetPrefixSliceStageIndices() {
        var result = new HashSet<int>();
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(this.IsDirectSpanFilterStage(stage)) {
                break;
            }
            if(IsDirectSpanSliceStage(stage)||stage.Kind is PipelineStageKind.Reverse or PipelineStageKind.Prepend or PipelineStageKind.Append) {
                result.Add(i);
            }
        }
        return result;
    }

    private List<PipelineStage> GetPrefixPrependStages() {
        var result = new List<PipelineStage>();
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(this.IsDirectSpanFilterStage(stage)) {
                break;
            }
            if(stage.Kind==PipelineStageKind.Prepend) {
                result.Add(stage);
            }
        }
        return result;
    }

    private List<PipelineStage> GetPrefixAppendStages() {
        var result = new List<PipelineStage>();
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(this.IsDirectSpanFilterStage(stage)) {
                break;
            }
            if(stage.Kind==PipelineStageKind.Append) {
                result.Add(stage);
            }
        }
        return result;
    }

    private bool IsPrefixReversed() {
        var count = 0;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(this.IsDirectSpanFilterStage(stage)) {
                break;
            }
            if(stage.Kind==PipelineStageKind.Reverse) {
                count++;
            }
        }
        return count%2!=0;
    }

    private bool IsPipelineReversed() {
        var count = 0;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(stage.Kind==PipelineStageKind.Reverse) {
                count++;
            }
        }
        return count%2!=0;
    }

    private void AppendDirectSpanPipelineSlices(StringBuilder builder,string spanName,string indent,HashSet<int> sliceIndices) {
        var isReversed = false;
        for(var index = 0;index<pipeline.Stages.Count;index++) {
            var stage = pipeline.Stages[index];
            if(stage.Kind==PipelineStageKind.Reverse) {
                isReversed=!isReversed;
            }
            if(!sliceIndices.Contains(index)) {
                continue;
            }
            var kind = stage.Kind;
            if(isReversed) {
                if(kind==PipelineStageKind.Take) {
                    kind=PipelineStageKind.TakeLast;
                } else if(kind==PipelineStageKind.Skip) {
                    kind=PipelineStageKind.SkipLast;
                } else if(kind==PipelineStageKind.TakeLast) {
                    kind=PipelineStageKind.Take;
                } else if(kind==PipelineStageKind.SkipLast) {
                    kind=PipelineStageKind.Skip;
                } else {
                }
            }
            switch(kind) {
                case PipelineStageKind.Take:
                    builder.AppendLine($"{indent}{spanName}={spanName}.Slice(0,global::System.Math.Min({spanName}.Length,global::System.Math.Max(0,{stage.Value})));");
                    break;
                case PipelineStageKind.Skip:
                    builder.AppendLine($"{indent}{spanName}={spanName}.Slice(global::System.Math.Min({spanName}.Length,global::System.Math.Max(0,{stage.Value})));");
                    break;
                case PipelineStageKind.TakeLast:
                    builder.AppendLine($"{indent}{spanName}={spanName}.Slice(global::System.Math.Max(0,{spanName}.Length-global::System.Math.Max(0,{stage.Value})));");
                    break;
                case PipelineStageKind.SkipLast:
                    builder.AppendLine($"{indent}{spanName}={spanName}.Slice(0,global::System.Math.Max(0,{spanName}.Length-global::System.Math.Max(0,{stage.Value})));");
                    break;
            }
        }
    }

    private static bool IsPrimitiveComparableType(string typeName) {
        switch(typeName) {
            case "int":
            case "long":
            case "short":
            case "byte":
            case "sbyte":
            case "uint":
            case "ulong":
            case "ushort":
            case "float":
            case "double":
            case "decimal":
            case "char":
            case "System.Int32":
            case "System.Int64":
            case "System.Int16":
            case "System.Byte":
            case "System.SByte":
            case "System.UInt32":
            case "System.UInt64":
            case "System.UInt16":
            case "System.Single":
            case "System.Double":
            case "System.Decimal":
            case "System.Char":
                return true;
            default:
                return false;
        }
    }

    private bool CanUseDirectSpanPipelineTop1Order(out int orderStageIndex) {
        orderStageIndex=-1;
        if(terminalKind is not (PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault)) {
            return false;
        }
        var count = 0;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(stage.Kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending) {
                if(stage.UsesIndex) {
                    return false;
                }
                if(stage.Func is { } func&&!CanUseDirectSpanPipelineFunc(func)) {
                    return false;
                }
                orderStageIndex=i;
                count++;
            }
        }
        if(count!=1) {
            orderStageIndex=-1;
            return false;
        }
        // 一次の OrderBy に続く ThenBy は、同じ走査で最良の1件を探す(二次以降の鍵は同順位のときだけ評価する)。
        var runEnd = this.Top1OrderRunEnd(orderStageIndex);
        for(var i = orderStageIndex+1;i<runEnd;i++) {
            var stage = pipeline.Stages[i];
            if(stage.UsesIndex||stage.Func is { } thenFunc&&!CanUseDirectSpanPipelineFunc(thenFunc)) {
                orderStageIndex=-1;
                return false;
            }
        }
        for(var i = runEnd;i<pipeline.Stages.Count;i++) {
            var kind = pipeline.Stages[i].Kind;
            if(kind is not (PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)) {
                orderStageIndex=-1;
                return false;
            }
        }
        return true;
    }

    // orderStageIndex の OrderBy に続く ThenBy の並びの終わり(最後の ThenBy の次の位置)。
    private int Top1OrderRunEnd(int orderStageIndex) {
        var end = orderStageIndex+1;
        while(end<pipeline.Stages.Count&&pipeline.Stages[end].Kind is PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending) {
            end++;
        }
        return end;
    }

    private static bool IsIntegerOrDecimalType(string typeName) {
        switch(typeName) {
            case "int":
            case "long":
            case "short":
            case "byte":
            case "sbyte":
            case "uint":
            case "ulong":
            case "ushort":
            case "decimal":
            case "System.Int32":
            case "System.Int64":
            case "System.Int16":
            case "System.Byte":
            case "System.SByte":
            case "System.UInt32":
            case "System.UInt64":
            case "System.UInt16":
            case "System.Decimal":
                return true;
            default:
                return false;
        }
    }

    // これらのstageを省く/前倒しするfast pathは、checked累積の途中の和を保てない。
    private bool RequiresSumOrderFallback=>terminalKind==PipelineTerminalKind.Sum
        &&Sum.RequiresCheckedAccumulation(pipeline.ElementType)
        &&pipeline.Stages.Any(static stage=>stage.Kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending
            or PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending or PipelineStageKind.Reverse
            or PipelineStageKind.Append or PipelineStageKind.Prepend);

    private bool CanIgnoreOrderForTerminal() {
        if(terminalKind is not (PipelineTerminalKind.Count or PipelineTerminalKind.LongCount or PipelineTerminalKind.Any or PipelineTerminalKind.Contains)) {
            // Sum は checked の途中の和が順序で変わる(桁あふれの有無が変わる)ので、順序を捨てない。
            return false;
        }
        var seenOrder = false;
        var demand = this.Demand();
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var kind = pipeline.Stages[i].Kind;
            if(kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending or PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending) {
                // 並べ替えの後ろで途中で止まり、止まるまでにラムダを評価するなら(Where の後の Any など)、並べ替えた順で評価しないと
                // System.Linq と別の要素にラムダを評価する(例外の有無が変わる)ので、順序を捨てられない(要素ごとに System.Linq に合わせる方針)。
                if(!demand.After[i].AllowsDroppingOrder) {
                    return false;
                }
                seenOrder=true;
                continue;
            }
            if(seenOrder) {
                // 順序づけの後ろに、順序で結果が変わる段があるときは順序を捨てられない。
                // DistinctBy はキーが同じ要素のうちどれを残すかが順序で決まる(Sum などの値が変わる)。添字つきの Select / Where は添字が変わる。
                if(kind is PipelineStageKind.Take or PipelineStageKind.Skip or PipelineStageKind.TakeWhile or PipelineStageKind.SkipWhile or PipelineStageKind.DistinctBy
                    ||pipeline.Stages[i].UsesIndex) {
                    return false;
                }
            }
        }
        return seenOrder;
    }

    // この終端が段の並びの各出口に何を要求するか(DemandAnalysis)。
    private DemandAnalysisResult Demand() =>
        DemandAnalysis.Analyze(pipeline.Stages,new TerminalDemand(terminalKind,func1 is not null,terminalKind!=PipelineTerminalKind.Sum&&IsIntegerOrDecimalType(pipeline.ElementType),terminalValue));

    // 途中で止まる終端(Any / All / Contains)の走査の向き。Reverse が奇数回あるときは、System.Linq は後ろから評価する
    // (ReverseIterator.TryGetFirst が源の TryGetLast を使う)ので、後ろから走査する。後ろから走査できるのは、段が要素ごとの
    // Where / Select / Cast / OfType / AsEnumerable / Reverse だけで、切り出し・前後への追加が無いとき。できなければ false(この描画を使わない)。
    private bool TryGetShortCircuitScanDirection(HashSet<int> sliceIndices,out bool backward) {
        backward=this.IsPipelineReversed();
        if(!backward) {
            return true;
        }
        return sliceIndices.Count==0
            &&pipeline.Stages.All(static stage => !stage.UsesIndex&&stage.Kind is PipelineStageKind.Where or PipelineStageKind.Select or PipelineStageKind.Cast
                or PipelineStageKind.OfType or PipelineStageKind.AsEnumerable or PipelineStageKind.Reverse);
    }

    private static string ScanLoopHeader(string indexName,string spanName,bool backward) => backward
        ? $"for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{"
        : $"for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{";

    private bool TryGetSingleDefaultIfEmptyStage(out PipelineStage? defaultIfEmptyStage) {
        defaultIfEmptyStage=null;
        var count = 0;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            if(pipeline.Stages[i].Kind==PipelineStageKind.DefaultIfEmpty) {
                defaultIfEmptyStage=pipeline.Stages[i];
                count++;
            }
        }
        return count==1;
    }

    private bool CanUseDirectSpanPipelineScalarScan() {
        var isTop1Order = this.CanUseDirectSpanPipelineTop1Order(out var orderIdx);
        var canIgnoreOrder = this.CanIgnoreOrderForTerminal();
        var seenFilter = false;
        var seenStatefulFilter = false;
        var seenReverse = false;
        // First / FirstOrDefault / 述語なしの Any は、Distinct を省いても先頭の要素は変わらず、後ろの Select も先頭の1件にしか評価しない。
        // Contains と述語つきの Any は先頭で止まらないので、後ろにラムダの段や述語があると、重複にも評価する(System.Linq より多い)。
        // Distinct の後ろに位置や数に依存する段(Skip / Take / Where など)があると、重複を除いた後の列で数えるので省けない。
        var stopsAtFirstElement = terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault
            ||terminalKind==PipelineTerminalKind.Any&&func1 is null;
        var skipDistinct = stopsAtFirstElement||terminalKind==PipelineTerminalKind.Contains;
        if(skipDistinct) {
            for(var d = 0;d<pipeline.Stages.Count;d++) {
                if(pipeline.Stages[d].Kind is not (PipelineStageKind.Distinct or PipelineStageKind.DistinctBy)) {
                    continue;
                }
                for(var after = d+1;after<pipeline.Stages.Count;after++) {
                    var laterStage = pipeline.Stages[after];
                    if(laterStage.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast
                        ||stopsAtFirstElement&&laterStage.Kind==PipelineStageKind.Select&&!laterStage.UsesIndex) {
                        continue;
                    }
                    return false;
                }
            }
        }
        // Reverse の後ろに順序に依存する段(TakeWhile / SkipWhile / Distinct / DistinctBy)があるとき、逆順に走査する描画だけが正しい。
        // 逆順に対応するのは First / FirstOrDefault / ElementAt / ToArray / ToList / ToHashSet だけ。Count / Any / Sum などの描画は前から走査する。
        var reversalAwareTerminal = terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault
            or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault
            or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList or PipelineTerminalKind.ToHashSet;
        // DefaultIfEmpty は、Count / Any / Sum の描画が「空なら既定値1個」と決め打ちで扱うので、
        // 前後に件数や中身を変える段(Where / Take / Skip / Distinct / Reverse / Append / Prepend / 順序づけなど)があると結果がずれる。
        // 件数を変えない Select だけが一緒にあるときに限る。
        var hasDefaultIfEmpty = pipeline.Stages.Any(static stage => stage.Kind==PipelineStageKind.DefaultIfEmpty);
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(hasDefaultIfEmpty&&stage.Kind is not (PipelineStageKind.DefaultIfEmpty or PipelineStageKind.Select or PipelineStageKind.AsEnumerable or PipelineStageKind.Cast)) {
                return false;
            }
            if(isTop1Order&&i>=orderIdx&&i<this.Top1OrderRunEnd(orderIdx)) {
                continue;
            }
            if(canIgnoreOrder&&stage.Kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending or PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending) {
                continue;
            }
            switch(stage.Kind) {
                case PipelineStageKind.AsEnumerable:
                case PipelineStageKind.Cast:
                case PipelineStageKind.Take:
                case PipelineStageKind.Skip:
                    break;
                case PipelineStageKind.DefaultIfEmpty:
                    if(terminalKind is not (PipelineTerminalKind.Count or PipelineTerminalKind.LongCount or PipelineTerminalKind.Any or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Sum)) {
                        return false;
                    }
                    break;
                case PipelineStageKind.Reverse:
                    if(seenStatefulFilter) {
                        return false;
                    }
                    seenReverse=true;
                    break;
                case PipelineStageKind.TakeLast:
                case PipelineStageKind.SkipLast:
                case PipelineStageKind.Prepend:
                case PipelineStageKind.Append:
                    if(seenFilter) {
                        return false;
                    }
                    break;
                case PipelineStageKind.Distinct:
                    if(!skipDistinct) {
                        if(seenReverse&&!reversalAwareTerminal) {
                            return false;
                        }
                        seenFilter=true;
                        seenStatefulFilter=true;
                    }
                    break;
                case PipelineStageKind.Select: {
                    if(stage.UsesIndex||stage.Func is not { } selectFunc||!CanUseDirectSpanPipelineFunc(selectFunc)) {
                        return false;
                    }
                    break;
                }
                case PipelineStageKind.Where:
                    if(stage.UsesIndex||stage.Func is not { } whereFunc||!CanUseDirectSpanPipelineFunc(whereFunc)) {
                        return false;
                    }
                    seenFilter=true;
                    break;
                case PipelineStageKind.TakeWhile:
                case PipelineStageKind.SkipWhile:
                    if(stage.UsesIndex||stage.Func is not { } filterFunc||!CanUseDirectSpanPipelineFunc(filterFunc)) {
                        return false;
                    }
                    if(seenReverse&&!reversalAwareTerminal) {
                        return false;
                    }
                    seenFilter=true;
                    seenStatefulFilter=true;
                    break;
                case PipelineStageKind.DistinctBy: {
                    if(stage.UsesIndex||stage.Func is not { } distinctByFunc||!CanUseDirectSpanPipelineFunc(distinctByFunc)) {
                        return false;
                    }
                    if(!skipDistinct) {
                        if(seenReverse&&!reversalAwareTerminal) {
                            return false;
                        }
                        seenFilter=true;
                        seenStatefulFilter=true;
                    }
                    break;
                }
                default:
                    return false;
            }
        }
        return true;
    }

    private bool CanUseDirectSpanBinaryShortCircuit(out PipelineStage? binaryStage,out int binaryStageIndex) {
        binaryStage=null;
        binaryStageIndex=-1;
        var count = 0;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.Union or PipelineStageKind.UnionBy or PipelineStageKind.Concat
                or PipelineStageKind.Intersect or PipelineStageKind.IntersectBy or PipelineStageKind.Except or PipelineStageKind.ExceptBy) {
                binaryStage=st;
                binaryStageIndex=i;
                count++;
            }
        }
        if(count!=1||binaryStage is null) {
            return false;
        }
        var firstFilterIndex = -1;
        for(var i = 0;i<binaryStageIndex;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.Where or PipelineStageKind.TakeWhile or PipelineStageKind.SkipWhile or PipelineStageKind.Distinct or PipelineStageKind.DistinctBy) {
                firstFilterIndex=i;
                break;
            }
        }
        var firstSliceIndex = -1;
        for(var i = 0;i<binaryStageIndex;i++) {
            if(pipeline.Stages[i].Kind is PipelineStageKind.Skip or PipelineStageKind.Take or PipelineStageKind.SkipLast or PipelineStageKind.TakeLast) {
                firstSliceIndex=i;
                break;
            }
        }
        for(var i = 0;i<binaryStageIndex;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast) {
                continue;
            }
            if(st.Kind is PipelineStageKind.Skip or PipelineStageKind.Take) {
                continue;
            }
            if(st.Kind is PipelineStageKind.SkipLast or PipelineStageKind.TakeLast) {
                if(firstFilterIndex>=0&&i>firstFilterIndex) {
                    return false;
                }
                continue;
            }
            if(st.Kind==PipelineStageKind.Select&&!st.UsesIndex&&st.Func is { } f&&CanUseDirectSpanPipelineFunc(f)) {
                continue;
            }
            if(st.Kind is PipelineStageKind.Where or PipelineStageKind.TakeWhile or PipelineStageKind.SkipWhile&&!st.UsesIndex&&st.Func is { } wf&&CanUseDirectSpanPipelineFunc(wf)) {
                continue;
            }
            if(firstSliceIndex<0) {
                if(st.Kind==PipelineStageKind.Distinct&&this.CanDropDistinctBeforeBinary(i,binaryStageIndex,binaryStage)) {
                    continue;
                }
                if(this.CanIgnoreOrderForTerminal()&&st.Kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending or PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending) {
                    continue;
                }
            }
            return false;
        }
        for(var i = binaryStageIndex+1;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast or PipelineStageKind.Skip or PipelineStageKind.Take) {
                continue;
            }
            if(st.Kind==PipelineStageKind.Select&&!st.UsesIndex&&st.Func is { } f&&CanUseDirectSpanPipelineFunc(f)) {
                continue;
            }
            if(st.Kind==PipelineStageKind.Where&&!st.UsesIndex&&st.Func is { } wf&&CanUseDirectSpanPipelineFunc(wf)) {
                continue;
            }
            return false;
        }
        return true;
    }

    // 二項集合演算の前の Distinct を描画で省いてよいか。後ろの Except / Intersect(By の付かない形)は、出力を既定の比較子で重複なしにするので、
    // 既定の比較子の Distinct は結果を変えない。ただし、独自の比較子の Distinct はどの重複が残るかを決めるので省けない。
    // 間にラムダの段があると、そのラムダを重複にも評価する(System.Linq より多い)ので、間は Cast / AsEnumerable だけに限る。
    private bool CanDropDistinctBeforeBinary(int distinctIndex,int binaryStageIndex,PipelineStage binaryStage) {
        var distinct = pipeline.Stages[distinctIndex];
        if(binaryStage.Kind is not (PipelineStageKind.Except or PipelineStageKind.Intersect)
            ||!ComparerExpressionSupport.IsDefaultEqualityComparer(distinct.Value??"null",distinct.OutputType)
            ||!ComparerExpressionSupport.IsDefaultEqualityComparer(binaryStage.Value??"null",binaryStage.OutputType)) {
            return false;
        }
        for(var i = distinctIndex+1;i<binaryStageIndex;i++) {
            if(pipeline.Stages[i].Kind is not (PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)) {
                return false;
            }
        }
        return true;
    }

    private int GetFirstBinaryPreFilterIndex(int binaryStageIndex) {
        for(var i = 0;i<binaryStageIndex;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.Where or PipelineStageKind.TakeWhile or PipelineStageKind.SkipWhile or PipelineStageKind.Distinct or PipelineStageKind.DistinctBy) {
                return i;
            }
        }
        return -1;
    }

    private void AppendBinaryBeforeInit(StringBuilder builder,string indent,int binaryStageIndex) {
        var firstFilterIndex = this.GetFirstBinaryPreFilterIndex(binaryStageIndex);
        for(var i = 0;i<binaryStageIndex;i++) {
            var stage = pipeline.Stages[i];
            if(stage.Kind==PipelineStageKind.SkipWhile) {
                var skipWhileFlag = $"__preSkipWhile{this.result}_{i+1}";
                builder.AppendLine($"{indent}bool {skipWhileFlag}=false;");
            } else if(firstFilterIndex>=0&&i>firstFilterIndex) {
                if(stage.Kind==PipelineStageKind.Take) {
                    var takeCountVar = $"__preTake{this.result}_{i+1}";
                    builder.AppendLine($"{indent}int {takeCountVar}=0;");
                } else if(stage.Kind==PipelineStageKind.Skip) {
                    var skipCountVar = $"__preSkip{this.result}_{i+1}";
                    builder.AppendLine($"{indent}int {skipCountVar}=0;");
                }
            }
        }
    }

    private void AppendBinaryBeforeSlices(StringBuilder builder,string spanName,string indent,int binaryStageIndex) {
        var firstFilterIndex = this.GetFirstBinaryPreFilterIndex(binaryStageIndex);
        for(var i = 0;i<binaryStageIndex;i++) {
            if(firstFilterIndex>=0&&i>firstFilterIndex) {
                continue;
            }
            var st = pipeline.Stages[i];
            if(st.Kind==PipelineStageKind.Skip) {
                builder.AppendLine($"{indent}if({spanName}.Length>{st.Value}) {{");
                builder.AppendLine($"{indent}    {spanName}={spanName}.Slice({st.Value});");
                builder.AppendLine($"{indent}}} else {{");
                builder.AppendLine($"{indent}    {spanName}=global::System.ReadOnlySpan<{pipeline.Source.ElementType}>.Empty;");
                builder.AppendLine($"{indent}}}");
            } else if(st.Kind==PipelineStageKind.Take) {
                builder.AppendLine($"{indent}if({spanName}.Length>{st.Value}) {{");
                builder.AppendLine($"{indent}    {spanName}={spanName}.Slice(0,{st.Value});");
                builder.AppendLine($"{indent}}}");
            } else if(st.Kind==PipelineStageKind.SkipLast) {
                builder.AppendLine($"{indent}if({spanName}.Length>{st.Value}) {{");
                builder.AppendLine($"{indent}    {spanName}={spanName}.Slice(0,{spanName}.Length-{st.Value});");
                builder.AppendLine($"{indent}}} else {{");
                builder.AppendLine($"{indent}    {spanName}=global::System.ReadOnlySpan<{pipeline.Source.ElementType}>.Empty;");
                builder.AppendLine($"{indent}}}");
            } else if(st.Kind==PipelineStageKind.TakeLast) {
                builder.AppendLine($"{indent}if({spanName}.Length>{st.Value}) {{");
                builder.AppendLine($"{indent}    {spanName}={spanName}.Slice({spanName}.Length-{st.Value});");
                builder.AppendLine($"{indent}}}");
            }
        }
    }

    private string AppendBinaryBeforeStages(StringBuilder builder,string currentName,string indent,int binaryStageIndex) {
        // 二項演算の後ろの Take が上限に達していたら、次の要素に対して上流のラムダを動かす前に抜ける。
        if(this.postTakeInitialized.Contains(binaryStageIndex)) {
            for(var j = binaryStageIndex+1;j<pipeline.Stages.Count;j++) {
                if(pipeline.Stages[j].Kind==PipelineStageKind.Take&&pipeline.Stages[j].Value is not null
                    &&pipeline.Stages.Skip(j+1).All(static stage => stage.Kind is PipelineStageKind.Where or PipelineStageKind.Select or PipelineStageKind.Skip
                        or PipelineStageKind.Take or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)) {
                    builder.AppendLine($"{indent}if(__postTake{this.result}_{j+1}>={pipeline.Stages[j].Value}) break;");
                }
            }
        }
        var firstFilterIndex = this.GetFirstBinaryPreFilterIndex(binaryStageIndex);
        for(var i = 0;i<binaryStageIndex;i++) {
            var stage = pipeline.Stages[i];
            if(stage.Kind==PipelineStageKind.Cast) {
                var nextName = $"__preItem{this.result}_{i+1}";
                builder.AppendLine($"{indent}var {nextName}=({stage.OutputType})(object?){currentName};");
                currentName=nextName;
            } else if(stage.Kind==PipelineStageKind.Where) {
                var condName = $"__preCond{this.result}_{i+1}";
                builder.AppendLine($"{indent}bool {condName}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Where),condName,currentName),indent));
                builder.AppendLine($"{indent}if(!{PlanConditionMarker(stage.Func!)}{condName}) continue;");
            } else if(stage.Kind==PipelineStageKind.Select) {
                var nextName = $"__preItem{this.result}_{i+1}";
                builder.AppendLine($"{indent}{stage.OutputType} {nextName}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Select),nextName,currentName),indent));
                currentName=nextName;
            } else if(stage.Kind==PipelineStageKind.TakeWhile) {
                var condName = $"__preCond{this.result}_{i+1}";
                builder.AppendLine($"{indent}bool {condName}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.TakeWhile),condName,currentName),indent));
                builder.AppendLine($"{indent}if(!{condName}) break;");
            } else if(stage.Kind==PipelineStageKind.SkipWhile) {
                var skipWhileFlag = $"__preSkipWhile{this.result}_{i+1}";
                builder.AppendLine($"{indent}if(!{skipWhileFlag}) {{");
                builder.AppendLine($"{indent}    bool __cond=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.SkipWhile),"__cond",currentName),$"{indent}    "));
                builder.AppendLine($"{indent}    if(__cond) continue;");
                builder.AppendLine($"{indent}    {skipWhileFlag}=true;");
                builder.AppendLine($"{indent}}}");
            } else if(firstFilterIndex>=0&&i>firstFilterIndex) {
                if(stage.Kind==PipelineStageKind.Take) {
                    var takeCountVar = $"__preTake{this.result}_{i+1}";
                    builder.AppendLine($"{indent}if(++{takeCountVar}>{stage.Value}) break;");
                } else if(stage.Kind==PipelineStageKind.Skip) {
                    var skipCountVar = $"__preSkip{this.result}_{i+1}";
                    builder.AppendLine($"{indent}if(++{skipCountVar}<={stage.Value}) continue;");
                }
            }
        }
        return currentName;
    }

    // AppendBinaryAfterInit で __postTake の宣言を出した二項演算の位置(宣言のある範囲でだけ、先頭の Take 判定を出せる)。
    private readonly HashSet<int> postTakeInitialized = [];

    private void AppendBinaryAfterInit(StringBuilder builder,string indent,int binaryStageIndex) {
        this.postTakeInitialized.Add(binaryStageIndex);
        for(var i = binaryStageIndex+1;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(stage.Kind==PipelineStageKind.Take) {
                var takeCountName = $"__postTake{this.result}_{i+1}";
                builder.AppendLine($"{indent}int {takeCountName}=0;");
            } else if(stage.Kind==PipelineStageKind.Skip) {
                var skipCountName = $"__postSkip{this.result}_{i+1}";
                builder.AppendLine($"{indent}int {skipCountName}=0;");
            }
        }
    }

    private string AppendBinaryAfterStages(StringBuilder builder,string currentName,string indent,int binaryStageIndex) {
        for(var i = binaryStageIndex+1;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(stage.Kind==PipelineStageKind.Cast) {
                var nextName = $"__pipelineItem{this.result}_{i+1}";
                builder.AppendLine($"{indent}var {nextName}=({stage.OutputType})(object?){currentName};");
                currentName=nextName;
            } else if(stage.Kind==PipelineStageKind.Where) {
                var condName = $"__pipelineCond{this.result}_{i+1}";
                builder.AppendLine($"{indent}bool {condName}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Where),condName,currentName),indent));
                builder.AppendLine($"{indent}if(!{PlanConditionMarker(stage.Func!)}{condName}) continue;");
            } else if(stage.Kind==PipelineStageKind.Select) {
                var nextName = $"__pipelineItem{this.result}_{i+1}";
                builder.AppendLine($"{indent}{stage.OutputType} {nextName}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Select),nextName,currentName),indent));
                currentName=nextName;
            } else if(stage.Kind==PipelineStageKind.Take) {
                var takeCountName = $"__postTake{this.result}_{i+1}";
                builder.AppendLine($"{indent}if(++{takeCountName}>{stage.Value}) break;");
            } else if(stage.Kind==PipelineStageKind.Skip) {
                var skipCountName = $"__postSkip{this.result}_{i+1}";
                builder.AppendLine($"{indent}if(++{skipCountName}<={stage.Value}) continue;");
            }
        }
        return currentName;
    }

    private static string RenderHashSetConstructorArgs(string capacityExpr,string? comparerExpr){
        if(string.IsNullOrEmpty(comparerExpr)){
            return capacityExpr;
        }else{
            return $"{capacityExpr},{comparerExpr}";
        }
    }

    private bool TryGetDirectPrimarySourceSpanSetup(
        string firstSourceVar,
        out string firstSourceExpression,
        out string firstDirectSpanExpression) {
        firstSourceExpression=string.Empty;
        firstDirectSpanExpression=string.Empty;
        try {
            firstSourceExpression=pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return false;
        }
        firstDirectSpanExpression=pipeline.Source.GetDirectSpanExpression(firstSourceVar)??string.Empty;
        return firstDirectSpanExpression.Length>0;
    }

    private static bool TryGetDirectSecondSourceSpanSetup(
        PipelineStage binaryStage,
        string secondSourceVar,
        out string secondSourceExpression,
        out string secondDirectSpanExpression) {
        secondSourceExpression=string.Empty;
        secondDirectSpanExpression=string.Empty;
        if(binaryStage.SecondSource is not { } secondSource) {
            return false;
        }
        try {
            secondSourceExpression=secondSource.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return false;
        }
        secondDirectSpanExpression=secondSource.GetDirectSpanExpression(secondSourceVar)??string.Empty;
        return secondDirectSpanExpression.Length>0;
    }

    private bool CanUseDirectSpanUnionIntersectShortCircuit(
        out PipelineStage? unionStage,
        out int unionStageIndex,
        out PipelineStage? intersectStage,
        out int intersectStageIndex) {
        unionStage=null;
        unionStageIndex=-1;
        intersectStage=null;
        intersectStageIndex=-1;
        var binaryCount = 0;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.Union or PipelineStageKind.UnionBy or PipelineStageKind.Concat
                or PipelineStageKind.Intersect or PipelineStageKind.IntersectBy or PipelineStageKind.Except or PipelineStageKind.ExceptBy) {
                if(binaryCount==0) {
                    unionStage=st;
                    unionStageIndex=i;
                } else if(binaryCount==1) {
                    intersectStage=st;
                    intersectStageIndex=i;
                }
                binaryCount++;
            }
        }
        if(binaryCount!=2||unionStage is null||intersectStage is null) {
            return false;
        }
        if(unionStage.Kind is not (PipelineStageKind.Union or PipelineStageKind.UnionBy or PipelineStageKind.Concat)) {
            return false;
        }
        if(intersectStage.Kind is not (PipelineStageKind.Intersect or PipelineStageKind.IntersectBy)) {
            return false;
        }
        for(var i = 0;i<unionStageIndex;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast or PipelineStageKind.Skip or PipelineStageKind.Take or PipelineStageKind.SkipLast or PipelineStageKind.TakeLast) {
                continue;
            }
            if(st.Kind==PipelineStageKind.Select&&!st.UsesIndex&&st.Func is { } f&&CanUseDirectSpanPipelineFunc(f)) {
                continue;
            }
            if(st.Kind is PipelineStageKind.Where or PipelineStageKind.TakeWhile or PipelineStageKind.SkipWhile&&!st.UsesIndex&&st.Func is { } wf&&CanUseDirectSpanPipelineFunc(wf)) {
                continue;
            }
            return false;
        }
        for(var i = unionStageIndex+1;i<intersectStageIndex;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast) {
                continue;
            }
            return false;
        }
        for(var i = intersectStageIndex+1;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast) {
                continue;
            }
            if(st.Kind==PipelineStageKind.Select&&!st.UsesIndex&&st.Func is { } f&&CanUseDirectSpanPipelineFunc(f)) {
                continue;
            }
            if(st.Kind==PipelineStageKind.Where&&!st.UsesIndex&&st.Func is { } wf&&CanUseDirectSpanPipelineFunc(wf)) {
                continue;
            }
            return false;
        }
        return true;
    }

    private string? RenderDirectSpanPipelineUnionIntersect(string actualVariableName,string actualTypeName) {
        if(!this.CanUseDirectSpanUnionIntersectShortCircuit(out var unionStage,out var unionStageIndex,out var intersectStage,out var intersectStageIndex)) {
            return null;
        }
        if(terminalKind is not (PipelineTerminalKind.Count or PipelineTerminalKind.LongCount or PipelineTerminalKind.Any or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Sum or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList)) {
            return null;
        }
        var firstSrcName = $"__firstSrc{this.result}";
        var secondSrcName = $"__secondSrc{this.result}";
        var thirdSrcName = $"__thirdSrc{this.result}";
        if(!this.TryGetDirectPrimarySourceSpanSetup(firstSrcName,out var firstSrcExpr,out var firstSpanExpr)) {
            return null;
        }
        if(!TryGetDirectSecondSourceSpanSetup(unionStage!,secondSrcName,out var secondSrcExpr,out var secondSpanExpr)) {
            return null;
        }
        if(!TryGetDirectSecondSourceSpanSetup(intersectStage!,thirdSrcName,out var thirdSrcExpr,out var thirdSpanExpr)) {
            return null;
        }
        var firstSpanName = $"__firstSpan{this.result}";
        var secondSpanName = $"__secondSpan{this.result}";
        var thirdSpanName = $"__thirdSpan{this.result}";
        var foundName = $"__found{this.result}";
        var builder = new StringBuilder();

        var keyType = intersectStage!.KeyType;
        if(keyType is null) {
            if(intersectStage.Func?.ReturnTypeName is { } retType) {
                keyType=retType;
            } else {
                keyType=intersectStage.OutputType;
            }
        }

        if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=0;");
        } else if(terminalKind==PipelineTerminalKind.Any) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
        } else if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
        } else if(terminalKind==PipelineTerminalKind.Sum) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}={Sum.InitialValue(actualTypeName)};");
        } else {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        }
        if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault) {
            builder.AppendLine($"var {foundName}=false;");
        }

        var rentedBufferName = $"__rentedBuffer{this.result}";
        var countName = $"__count{this.result}";
        var maxCountName = $"__maxCount{this.result}";

        builder.AppendLine($"using(var {thirdSrcName}={thirdSrcExpr}) {{");
        builder.AppendLine($"    var {thirdSpanName}={thirdSpanExpr};");
        builder.AppendLine($"    if({thirdSpanName}.Length>0) {{");
        string capExpr;
        if(intersectStage.Func is not null) {
            capExpr=$"global::System.Math.Min({thirdSpanName}.Length,32)";
        } else {
            capExpr=$"{thirdSpanName}.Length";
        }
        var setArgs=RenderHashSetConstructorArgs(capExpr,intersectStage.Value);
        builder.AppendLine($"        var __set{this.result}=new global::System.Collections.Generic.HashSet<{keyType}>({setArgs});");
        builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{thirdSpanName}.Length;__i{this.result}++) {{");
        // ExceptBy / IntersectBy の second は「キーの列」なので、キー選択子は掛けずにそのまま集合へ入れる(first の要素にだけ掛ける)。
        builder.AppendLine($"            __set{this.result}.Add({thirdSpanName}[__i{this.result}]);");
        builder.AppendLine("        }");

        builder.AppendLine($"        using(var {firstSrcName}={firstSrcExpr}) {{");
        builder.AppendLine($"            var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"            ",unionStageIndex);
        this.AppendBinaryBeforeInit(builder,"            ",unionStageIndex);
        builder.AppendLine($"            using(var {secondSrcName}={secondSrcExpr}) {{");
        builder.AppendLine($"                var {secondSpanName}={secondSpanExpr};");

        var innerIndent = "                ";
        if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
            builder.AppendLine($"{innerIndent}var {maxCountName}=global::System.Math.Min({firstSpanName}.Length+{secondSpanName}.Length,{thirdSpanName}.Length);");
            builder.AppendLine($"{innerIndent}var {rentedBufferName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({maxCountName});");
            builder.AppendLine($"{innerIndent}var {countName}=0;");
            builder.AppendLine($"{innerIndent}try {{");
            innerIndent="                    ";
        }

        // firstSpan 走査
        builder.AppendLine($"{innerIndent}for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
        builder.AppendLine($"{innerIndent}    var __item{this.result}={firstSpanName}[__i{this.result}];");
        var filteredItem1 = this.AppendBinaryBeforeStages(builder,$"__item{this.result}",$"{innerIndent}    ",unionStageIndex);
        if(intersectStage.Func is not null) {
            builder.AppendLine($"{innerIndent}    {keyType} __k{this.result}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(intersectStage.Func,"IntersectBy",$"__k{this.result}",filteredItem1),$"{innerIndent}    "));
            builder.AppendLine($"{innerIndent}    if(__set{this.result}.Remove(__k{this.result})) {{");
        } else {
            builder.AppendLine($"{innerIndent}    if(__set{this.result}.Remove({filteredItem1})) {{");
        }
        if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
            builder.AppendLine($"{innerIndent}        {actualVariableName}++;");
        } else if(terminalKind==PipelineTerminalKind.Any) {
            builder.AppendLine($"{innerIndent}        {actualVariableName}=true;");
            builder.AppendLine($"{innerIndent}        goto __end{this.result};");
        } else if(terminalKind==PipelineTerminalKind.Sum) {
            var hitItem = this.AppendBinaryAfterStages(builder,filteredItem1,$"{innerIndent}        ",intersectStageIndex);
            builder.AppendLine($"{innerIndent}        {Sum.Accumulate(actualTypeName,actualVariableName,hitItem)}");
        } else if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
            var hitItem = this.AppendBinaryAfterStages(builder,filteredItem1,$"{innerIndent}        ",intersectStageIndex);
            builder.AppendLine($"{innerIndent}        {rentedBufferName}[{countName}++]={hitItem};");
        } else {
            var hitItem = this.AppendBinaryAfterStages(builder,filteredItem1,$"{innerIndent}        ",intersectStageIndex);
            builder.AppendLine($"{innerIndent}        {actualVariableName}={hitItem};");
            builder.AppendLine($"{innerIndent}        {foundName}=true;");
            builder.AppendLine($"{innerIndent}        goto __end{this.result};");
        }
        builder.AppendLine($"{innerIndent}    }}");
        builder.AppendLine($"{innerIndent}}}");

        // secondSpan 走査
        builder.AppendLine($"{innerIndent}for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
        builder.AppendLine($"{innerIndent}    var __item{this.result}={secondSpanName}[__i{this.result}];");
        if(intersectStage.Func is not null) {
            builder.AppendLine($"{innerIndent}    {keyType} __k{this.result}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(intersectStage.Func,"IntersectBy",$"__k{this.result}",$"__item{this.result}"),$"{innerIndent}    "));
            builder.AppendLine($"{innerIndent}    if(__set{this.result}.Remove(__k{this.result})) {{");
        } else {
            builder.AppendLine($"{innerIndent}    if(__set{this.result}.Remove(__item{this.result})) {{");
        }
        if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
            builder.AppendLine($"{innerIndent}        {actualVariableName}++;");
        } else if(terminalKind==PipelineTerminalKind.Any) {
            builder.AppendLine($"{innerIndent}        {actualVariableName}=true;");
            builder.AppendLine($"{innerIndent}        goto __end{this.result};");
        } else if(terminalKind==PipelineTerminalKind.Sum) {
            var hitItem = this.AppendBinaryAfterStages(builder,$"__item{this.result}",$"{innerIndent}        ",intersectStageIndex);
            builder.AppendLine($"{innerIndent}        {Sum.Accumulate(actualTypeName,actualVariableName,hitItem)}");
        } else if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
            var hitItem = this.AppendBinaryAfterStages(builder,$"__item{this.result}",$"{innerIndent}        ",intersectStageIndex);
            builder.AppendLine($"{innerIndent}        {rentedBufferName}[{countName}++]={hitItem};");
        } else {
            var hitItem = this.AppendBinaryAfterStages(builder,$"__item{this.result}",$"{innerIndent}        ",intersectStageIndex);
            builder.AppendLine($"{innerIndent}        {actualVariableName}={hitItem};");
            builder.AppendLine($"{innerIndent}        {foundName}=true;");
            builder.AppendLine($"{innerIndent}        goto __end{this.result};");
        }
        builder.AppendLine($"{innerIndent}    }}");
        builder.AppendLine($"{innerIndent}}}");

        if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
            if(terminalKind==PipelineTerminalKind.ToArray) {
                builder.AppendLine($"                    if({countName}==0) {{");
                builder.AppendLine($"                        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                builder.AppendLine("                    } else {");
                builder.AppendLine($"                        {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countName});");
                builder.AppendLine($"                        global::System.Array.Copy({rentedBufferName},{actualVariableName},{countName});");
                builder.AppendLine("                    }");
            } else {
                builder.AppendLine($"                    {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({countName});");
                builder.AppendLine($"                    global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{countName});");
                builder.AppendLine($"                    global::System.MemoryExtensions.AsSpan({rentedBufferName},0,{countName}).CopyTo(global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName}));");
            }
            builder.AppendLine("                } finally {");
            builder.AppendLine($"                    global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({rentedBufferName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
            builder.AppendLine("                }");
        }

        builder.AppendLine("            }");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
            builder.AppendLine("    else {");
            if(terminalKind==PipelineTerminalKind.ToArray) {
                builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            } else {
                builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>();");
            }
            builder.AppendLine("    }");
        }
        builder.AppendLine("}");

        if(terminalKind is PipelineTerminalKind.Any or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault) {
            builder.AppendLine($"__end{this.result}:;");
            if(terminalKind==PipelineTerminalKind.First) {
                builder.AppendLine($"if(!{foundName}) {{");
                builder.AppendLine("    throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                builder.AppendLine("}");
            }
        }
        return builder.ToString().TrimEnd();
    }

    private bool ConcatFollowedByOneToOneStagesOnly(int binaryStageIndex) {
        for(var i = binaryStageIndex+1;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is not (PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)||st.UsesIndex) {
                return false;
            }
        }
        return true;
    }

    // 二項の段をその場で回す形は static メソッドの本体に置き、段の関数を FuncAssignStatic で呼ぶ。
    // デリゲートのまま呼ぶ関数(カウンタ版など)は局所変数で受けるので、その宣言を先頭にまとめて置く。
    private string? RenderDirectSpanPipelineBinaryScalar(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalarCore(actualVariableName,actualTypeName) is not { } body) {
            return null;
        }
        var allFuncs = pipeline.Stages.SelectMany(static st => new[] { st.Func,st.SecondFunc,st.ThirdFunc }).Append(func1).Append(func2).OfType<FuncFragment>().Distinct().ToArray();
        var staticDelegates = this.StaticDelegateLocalDeclarations(allFuncs);
        return string.IsNullOrEmpty(staticDelegates) ? body : staticDelegates+"\n"+body;
    }

    private string? RenderDirectSpanPipelineBinaryScalarCore(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineUnionIntersect(actualVariableName,actualTypeName) is { } unionIntersectResult) {
            return unionIntersectResult;
        }
        if(!this.CanUseDirectSpanBinaryShortCircuit(out var binaryStage,out var binaryStageIndex)) {
            return null;
        }
        var firstSrcName = $"__firstSrc{this.result}";
        var secondSrcName = $"__secondSrc{this.result}";
        if(!this.TryGetDirectPrimarySourceSpanSetup(firstSrcName,out var firstSrcExpr,out var firstSpanExpr)) {
            return null;
        }
        if(!TryGetDirectSecondSourceSpanSetup(binaryStage!,secondSrcName,out var secondSrcExpr,out var secondSpanExpr)) {
            return null;
        }
        var firstSpanName = $"__firstSpan{this.result}";
        var secondSpanName = $"__secondSpan{this.result}";
        var builder = new StringBuilder();

        if(binaryStage!.Kind is PipelineStageKind.Union or PipelineStageKind.UnionBy or PipelineStageKind.Concat) {
            if(terminalKind==PipelineTerminalKind.Any) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
                builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                builder.AppendLine($"    if({firstSpanName}.Length>0) {{");
                builder.AppendLine($"        {actualVariableName}=true;");
                builder.AppendLine("    } else {");
                builder.AppendLine($"        using(var {secondSrcName}={secondSrcExpr}) {{");
                builder.AppendLine($"            var {secondSpanName}={secondSpanExpr};");
                builder.AppendLine($"            {actualVariableName}={secondSpanName}.Length>0;");
                builder.AppendLine("        }");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }

            if(terminalKind==PipelineTerminalKind.Contains) {
                var comparerExpr = comparerValue is null ? null : $"({comparerValue})";
                string equalsCheck(string itm) {
                    if(comparerExpr is not null) {
                        return $"{comparerExpr}.Equals({itm}, {terminalValue})";
                    } else {
                        return $"global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({itm}, {terminalValue})";
                    }
                }
                var isSimpleConcat = pipeline.Stages.Count == 1 && binaryStageIndex == 0 && comparerExpr is null;
                builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
                builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
                this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
                this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                if(isSimpleConcat) {
                    builder.AppendLine($"    if(global::System.MemoryExtensions.Contains({firstSpanName}, {terminalValue})) {{");
                    builder.AppendLine($"        {actualVariableName}=true;");
                    builder.AppendLine($"    }} else {{");
                    builder.AppendLine($"        using(var {secondSrcName}={secondSrcExpr}) {{");
                    builder.AppendLine($"            var {secondSpanName}={secondSpanExpr};");
                    builder.AppendLine($"            if(global::System.MemoryExtensions.Contains({secondSpanName}, {terminalValue})) {{");
                    builder.AppendLine($"                {actualVariableName}=true;");
                    builder.AppendLine($"            }}");
                    builder.AppendLine($"        }}");
                    builder.AppendLine($"    }}");
                    builder.AppendLine($"}}");
                    return builder.ToString().TrimEnd();
                }
                builder.AppendLine($"    for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                builder.AppendLine($"        var __item{this.result}={firstSpanName}[__i{this.result}];");
                var filteredFirst = this.AppendBinaryBeforeStages(builder,$"__item{this.result}","        ",binaryStageIndex);
                var hitFirst = this.AppendBinaryAfterStages(builder,filteredFirst,"        ",binaryStageIndex);
                builder.AppendLine($"        if({equalsCheck(hitFirst)}) {{");
                builder.AppendLine($"            {actualVariableName}=true;");
                builder.AppendLine($"            break;");
                builder.AppendLine($"        }}");
                builder.AppendLine($"    }}");
                builder.AppendLine($"    if(!{actualVariableName}) {{");
                builder.AppendLine($"        using(var {secondSrcName}={secondSrcExpr}) {{");
                builder.AppendLine($"            var {secondSpanName}={secondSpanExpr};");
                builder.AppendLine($"            for(var __j{this.result}=0;__j{this.result}<{secondSpanName}.Length;__j{this.result}++) {{");
                builder.AppendLine($"                var __item2{this.result}={secondSpanName}[__j{this.result}];");
                var hitSecond = this.AppendBinaryAfterStages(builder,$"__item2{this.result}","                ",binaryStageIndex);
                builder.AppendLine($"                if({equalsCheck(hitSecond)}) {{");
                builder.AppendLine($"                    {actualVariableName}=true;");
                builder.AppendLine($"                    break;");
                builder.AppendLine($"                }}");
                builder.AppendLine($"            }}");
                builder.AppendLine($"        }}");
                builder.AppendLine($"    }}");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }

            if(terminalKind==PipelineTerminalKind.Sum && binaryStage.Kind==PipelineStageKind.Concat) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}={Sum.InitialValue(actualTypeName)};");
                builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
                this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
                this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                builder.AppendLine($"    for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                builder.AppendLine($"        var __item{this.result}={firstSpanName}[__i{this.result}];");
                var filteredFirst = this.AppendBinaryBeforeStages(builder,$"__item{this.result}","        ",binaryStageIndex);
                var hitFirst = this.AppendBinaryAfterStages(builder,filteredFirst,"        ",binaryStageIndex);
                builder.AppendLine($"        {Sum.Accumulate(actualTypeName,actualVariableName,hitFirst)}");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                builder.AppendLine($"using(var {secondSrcName}={secondSrcExpr}) {{");
                builder.AppendLine($"    var {secondSpanName}={secondSpanExpr};");
                builder.AppendLine($"    for(var __j{this.result}=0;__j{this.result}<{secondSpanName}.Length;__j{this.result}++) {{");
                builder.AppendLine($"        var __item2{this.result}={secondSpanName}[__j{this.result}];");
                var hitSecond = this.AppendBinaryAfterStages(builder,$"__item2{this.result}","        ",binaryStageIndex);
                builder.AppendLine($"        {Sum.Accumulate(actualTypeName,actualVariableName,hitSecond)}");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
                if(binaryStage.Kind==PipelineStageKind.Concat) {
                    builder.AppendLine($"{actualTypeName} {actualVariableName}=0;");
                    builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                    builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                    builder.AppendLine($"    using(var {secondSrcName}={secondSrcExpr}) {{");
                    builder.AppendLine($"        var {secondSpanName}={secondSpanExpr};");
                    builder.AppendLine($"        {actualVariableName}={firstSpanName}.Length+{secondSpanName}.Length;");
                    builder.AppendLine("    }");
                    builder.AppendLine("}");
                    return builder.ToString().TrimEnd();
                }
                if(binaryStage.Kind is PipelineStageKind.Union or PipelineStageKind.UnionBy) {
                    var unionKeyType = binaryStage.KeyType;
                    if(unionKeyType is null) {
                        if(binaryStage.Func?.ReturnTypeName is { } retType) {
                            unionKeyType=retType;
                        } else {
                            unionKeyType=pipeline.ElementType;
                        }
                    }
                    builder.AppendLine($"{actualTypeName} {actualVariableName}=0;");
                    builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                    builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                    builder.AppendLine($"    using(var {secondSrcName}={secondSrcExpr}) {{");
                    builder.AppendLine($"        var {secondSpanName}={secondSpanExpr};");
                    string capExpr;
                    if(binaryStage.Func is not null){
                        capExpr=$"global::System.Math.Min({firstSpanName}.Length+{secondSpanName}.Length,32)";
                    }else{
                        capExpr=$"{firstSpanName}.Length+{secondSpanName}.Length";
                    }
                    var setArgs=RenderHashSetConstructorArgs(capExpr,binaryStage.Value);
                    builder.AppendLine($"        var __set{this.result}=new global::System.Collections.Generic.HashSet<{unionKeyType}>({setArgs});");
                    builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                    if(binaryStage.Func is not null) {
                        builder.AppendLine($"            {unionKeyType} __k{this.result}=default!;");
                        builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"UnionBy",$"__k{this.result}",$"{firstSpanName}[__i{this.result}]"),"            "));
                        builder.AppendLine($"            __set{this.result}.Add(__k{this.result});");
                    } else {
                        builder.AppendLine($"            __set{this.result}.Add({firstSpanName}[__i{this.result}]);");
                    }
                    builder.AppendLine("        }");
                    builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
                    if(binaryStage.Func is not null) {
                        builder.AppendLine($"            {unionKeyType} __k{this.result}=default!;");
                        builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"UnionBy",$"__k{this.result}",$"{secondSpanName}[__i{this.result}]"),"            "));
                        builder.AppendLine($"            __set{this.result}.Add(__k{this.result});");
                    } else {
                        builder.AppendLine($"            __set{this.result}.Add({secondSpanName}[__i{this.result}]);");
                    }
                    builder.AppendLine("        }");
                    builder.AppendLine($"        {actualVariableName}=__set{this.result}.Count;");
                    builder.AppendLine("    }");
                    builder.AppendLine("}");
                    return builder.ToString().TrimEnd();
                }
            }

            if(terminalKind==PipelineTerminalKind.Sum) {
                if(binaryStage.Kind==PipelineStageKind.Concat) {
                    builder.AppendLine($"{actualTypeName} {actualVariableName}={Sum.InitialValue(actualTypeName)};");
                    builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                    builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                    builder.AppendLine($"    for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"        var __item{this.result}={firstSpanName}[__i{this.result}];");
                    var sumItem1 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","        ",binaryStageIndex);
                    builder.AppendLine($"        {Sum.Accumulate(actualTypeName,actualVariableName,sumItem1)}");
                    builder.AppendLine("    }");
                    builder.AppendLine($"    using(var {secondSrcName}={secondSrcExpr}) {{");
                    builder.AppendLine($"        var {secondSpanName}={secondSpanExpr};");
                    builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"            var __item{this.result}={secondSpanName}[__i{this.result}];");
                    var sumItem2 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","            ",binaryStageIndex);
                    builder.AppendLine($"            {Sum.Accumulate(actualTypeName,actualVariableName,sumItem2)}");
                    builder.AppendLine("        }");
                    builder.AppendLine("    }");
                    builder.AppendLine("}");
                    return builder.ToString().TrimEnd();
                }
                if(binaryStage.Kind is PipelineStageKind.Union or PipelineStageKind.UnionBy) {
                    var unionKeyType = binaryStage.KeyType??binaryStage.Func?.ReturnTypeName??binaryStage.OutputType;
                    builder.AppendLine($"{actualTypeName} {actualVariableName}={Sum.InitialValue(actualTypeName)};");
                    builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                    builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                    builder.AppendLine($"    using(var {secondSrcName}={secondSrcExpr}) {{");
                    builder.AppendLine($"        var {secondSpanName}={secondSpanExpr};");
                    string capExpr;
                    if(binaryStage.Func is not null){
                        capExpr=$"global::System.Math.Min({firstSpanName}.Length+{secondSpanName}.Length,32)";
                    }else{
                        capExpr=$"{firstSpanName}.Length+{secondSpanName}.Length";
                    }
                    var setArgs=RenderHashSetConstructorArgs(capExpr,binaryStage.Value);
                    var useBitSet=string.IsNullOrEmpty(this.CounterCall("IncrementLogicalDelegate"))&&actualTypeName=="long"&&unionKeyType=="int"&&binaryStage.Value=="null"
                        &&binaryStage.Func is {IsIdentity:true}&&binaryStageIndex==0&&pipeline.Stages.Count==2
                        &&pipeline.Stages[1] is {Kind:PipelineStageKind.Select,Func:{ } selector}
                        &&selector.RenderInlineExpression("__value").Replace(" ",string.Empty)=="(long)__value";
                    if(useBitSet){
                        var trySum=$"__tryBitSum{this.result}";
                        builder.AppendLine($$"""
                                    static bool {{trySum}}(global::System.ReadOnlySpan<int> left,global::System.ReadOnlySpan<int> right,out long sum){
                                        sum=0;
                                        if(left.IsEmpty&&right.IsEmpty)return true;
                                        int min=int.MaxValue,max=int.MinValue;
                                        foreach(var value in left){min=global::System.Math.Min(min,value);max=global::System.Math.Max(max,value);}
                                        foreach(var value in right){min=global::System.Math.Min(min,value);max=global::System.Math.Max(max,value);}
                                        long width=(long)max-min;
                                        if(width>=1024)return false;
                                        global::System.Span<ulong> seen=stackalloc ulong[(int)(width/64)+1];
                                        seen.Clear();
                                        if(Add(left,seen,min,width,ref sum)&&Add(right,seen,min,width,ref sum))return true;
                                        sum=0;
                                        return false;
                                        static bool Add(global::System.ReadOnlySpan<int> input,global::System.Span<ulong> seen,int min,long width,ref long sum){
                                            foreach(var value in input){
                                                var delta=(long)value-min;
                                                if((ulong)delta>(ulong)width)return false;
                                                var offset=(int)delta;
                                                var bit=1UL<<(offset&63);
                                                ref var word=ref seen[offset>>6];
                                                if((word&bit)==0){word|=bit;sum+=value;}
                                            }
                                            return true;
                                        }
                                    }
                                    if(!{{trySum}}({{firstSpanName}},{{secondSpanName}},out {{actualVariableName}})){
                            """);
                    }
                    builder.AppendLine($"        var __set{this.result}=new global::System.Collections.Generic.HashSet<{unionKeyType}>({setArgs});");
                    builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"            var __item{this.result}={firstSpanName}[__i{this.result}];");
                    if(binaryStage.Func is not null) {
                        builder.AppendLine($"            {unionKeyType} __k{this.result}=default!;");
                        builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"UnionBy",$"__k{this.result}",$"__item{this.result}"),"            "));
                        builder.AppendLine($"            if(__set{this.result}.Add(__k{this.result})) {{");
                    } else {
                        builder.AppendLine($"            if(__set{this.result}.Add(__item{this.result})) {{");
                    }
                    var sumItem1 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","                ",binaryStageIndex);
                    builder.AppendLine($"                {Sum.Accumulate(actualTypeName,actualVariableName,sumItem1)}");
                    builder.AppendLine("            }");
                    builder.AppendLine("        }");
                    builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"            var __item{this.result}={secondSpanName}[__i{this.result}];");
                    if(binaryStage.Func is not null) {
                        builder.AppendLine($"            {unionKeyType} __k{this.result}=default!;");
                        builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"UnionBy",$"__k{this.result}",$"__item{this.result}"),"            "));
                        builder.AppendLine($"            if(__set{this.result}.Add(__k{this.result})) {{");
                    } else {
                        builder.AppendLine($"            if(__set{this.result}.Add(__item{this.result})) {{");
                    }
                    var sumItem2 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","                ",binaryStageIndex);
                    builder.AppendLine($"                {Sum.Accumulate(actualTypeName,actualVariableName,sumItem2)}");
                    builder.AppendLine("            }");
                    builder.AppendLine("        }");
                    if(useBitSet)builder.AppendLine("        }");
                    builder.AppendLine("    }");
                    builder.AppendLine("}");
                    return builder.ToString().TrimEnd();
                }
            }

            if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
                builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                builder.AppendLine($"    if({firstSpanName}.Length>0) {{");
                builder.AppendLine($"        var __item{this.result}={firstSpanName}[0];");
                var firstItem1 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","        ",binaryStageIndex);
                builder.AppendLine($"        {actualVariableName}={firstItem1};");
                builder.AppendLine("    } else {");
                builder.AppendLine($"        using(var {secondSrcName}={secondSrcExpr}) {{");
                builder.AppendLine($"            var {secondSpanName}={secondSpanExpr};");
                builder.AppendLine($"            if({secondSpanName}.Length>0) {{");
                builder.AppendLine($"                var __item{this.result}={secondSpanName}[0];");
                var firstItem2 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","                ",binaryStageIndex);
                builder.AppendLine($"                {actualVariableName}={firstItem2};");
                if(terminalKind==PipelineTerminalKind.First) {
                    builder.AppendLine("            } else {");
                    builder.AppendLine("                throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                }
                builder.AppendLine("            }");
                builder.AppendLine("        }");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }

            // 件数を先に確定して添字で書き込む経路なので、Concat の後ろが 1 件を 1 件へ写す段(Select など)だけのときに限る。
            // Where・Skip・Take などが続くと出力が詰まらず、添字がずれて既定値が残る。
            var concatKeepsOneToOne = this.ConcatFollowedByOneToOneStagesOnly(binaryStageIndex);
            if(terminalKind==PipelineTerminalKind.ToArray&&binaryStage.Kind==PipelineStageKind.Concat&&concatKeepsOneToOne) {
                var totalCountName = $"__totalCount{this.result}";
                var destSpanName = $"__destSpan{this.result}";
                var hasAfterStages = binaryStageIndex+1<pipeline.Stages.Count;
                builder.AppendLine($"{actualTypeName} {actualVariableName};");
                builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                builder.AppendLine($"    using(var {secondSrcName}={secondSrcExpr}) {{");
                builder.AppendLine($"        var {secondSpanName}={secondSpanExpr};");
                builder.AppendLine($"        var {totalCountName}={firstSpanName}.Length+{secondSpanName}.Length;");
                builder.AppendLine($"        if({totalCountName}==0) {{");
                builder.AppendLine($"            {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                builder.AppendLine("        } else {");
                builder.AppendLine($"            {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({totalCountName});");
                builder.AppendLine($"            var {destSpanName}=global::System.MemoryExtensions.AsSpan({actualVariableName});");
                if(!hasAfterStages) {
                    builder.AppendLine($"            {firstSpanName}.CopyTo({destSpanName}.Slice(0,{firstSpanName}.Length));");
                    builder.AppendLine($"            {secondSpanName}.CopyTo({destSpanName}.Slice({firstSpanName}.Length));");
                } else {
                    builder.AppendLine($"            for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"                var __item{this.result}={firstSpanName}[__i{this.result}];");
                    var item1 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","                ",binaryStageIndex);
                    builder.AppendLine($"                {destSpanName}[__i{this.result}]={item1};");
                    builder.AppendLine("            }");
                    builder.AppendLine($"            for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"                var __item{this.result}={secondSpanName}[__i{this.result}];");
                    var item2 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","                ",binaryStageIndex);
                    builder.AppendLine($"                {destSpanName}[{firstSpanName}.Length+__i{this.result}]={item2};");
                    builder.AppendLine("            }");
                }
                builder.AppendLine("        }");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }

            if(terminalKind==PipelineTerminalKind.ToList&&binaryStage.Kind==PipelineStageKind.Concat&&concatKeepsOneToOne) {
                var totalCountName = $"__totalCount{this.result}";
                var destSpanName = $"__destSpan{this.result}";
                var hasAfterStages = binaryStageIndex+1<pipeline.Stages.Count;
                builder.AppendLine($"{actualTypeName} {actualVariableName};");
                builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                builder.AppendLine($"    using(var {secondSrcName}={secondSrcExpr}) {{");
                builder.AppendLine($"        var {secondSpanName}={secondSpanExpr};");
                builder.AppendLine($"        var {totalCountName}={firstSpanName}.Length+{secondSpanName}.Length;");
                builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({totalCountName});");
                builder.AppendLine($"        global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{totalCountName});");
                builder.AppendLine($"        var {destSpanName}=global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName});");
                if(!hasAfterStages) {
                    builder.AppendLine($"        {firstSpanName}.CopyTo({destSpanName}.Slice(0,{firstSpanName}.Length));");
                    builder.AppendLine($"        {secondSpanName}.CopyTo({destSpanName}.Slice({firstSpanName}.Length));");
                } else {
                    builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"            var __item{this.result}={firstSpanName}[__i{this.result}];");
                    var item1 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","            ",binaryStageIndex);
                    builder.AppendLine($"            {destSpanName}[__i{this.result}]={item1};");
                    builder.AppendLine("        }");
                    builder.AppendLine($"        for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
                    builder.AppendLine($"            var __item{this.result}={secondSpanName}[__i{this.result}];");
                    var item2 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","            ",binaryStageIndex);
                    builder.AppendLine($"            {destSpanName}[{firstSpanName}.Length+__i{this.result}]={item2};");
                    builder.AppendLine("        }");
                }
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }

            if((terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList)&&(binaryStage.Kind is PipelineStageKind.Union or PipelineStageKind.UnionBy)) {
                var unionKeyType = binaryStage.KeyType??binaryStage.Func?.ReturnTypeName??binaryStage.OutputType;
                var maxCountName = $"__maxCount{this.result}";
                var rentedBufferName = $"__rentedBuffer{this.result}";
                var countName = $"__count{this.result}";
                builder.AppendLine($"{actualTypeName} {actualVariableName};");
                builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
                builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
                builder.AppendLine($"    using(var {secondSrcName}={secondSrcExpr}) {{");
                builder.AppendLine($"        var {secondSpanName}={secondSpanExpr};");
                builder.AppendLine($"        var {maxCountName}={firstSpanName}.Length+{secondSpanName}.Length;");
                builder.AppendLine($"        if({maxCountName}==0) {{");
                if(terminalKind==PipelineTerminalKind.ToArray) {
                    builder.AppendLine($"            {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                } else {
                    builder.AppendLine($"            {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>();");
                }
                builder.AppendLine("        } else {");
                builder.AppendLine($"            var {rentedBufferName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({maxCountName});");
                builder.AppendLine($"            var {countName}=0;");
                builder.AppendLine("            try {");
                string capExpr;
                if(binaryStage.Func is not null){
                    capExpr=$"global::System.Math.Min({maxCountName},32)";
                }else{
                    capExpr=maxCountName;
                }
                var setArgs=RenderHashSetConstructorArgs(capExpr,binaryStage.Value);
                builder.AppendLine($"                var __set{this.result}=new global::System.Collections.Generic.HashSet<{unionKeyType}>({setArgs});");
                builder.AppendLine($"                for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
                builder.AppendLine($"                    var __item{this.result}={firstSpanName}[__i{this.result}];");
                if(binaryStage.Func is not null) {
                    builder.AppendLine($"                    {unionKeyType} __k{this.result}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"UnionBy",$"__k{this.result}",$"__item{this.result}"),"                    "));
                    builder.AppendLine($"                    if(__set{this.result}.Add(__k{this.result})) {{");
                } else {
                    builder.AppendLine($"                    if(__set{this.result}.Add(__item{this.result})) {{");
                }
                var item1 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","                        ",binaryStageIndex);
                builder.AppendLine($"                        {rentedBufferName}[{countName}++]={item1};");
                builder.AppendLine("                    }");
                builder.AppendLine("                }");
                builder.AppendLine($"                for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
                builder.AppendLine($"                    var __item{this.result}={secondSpanName}[__i{this.result}];");
                if(binaryStage.Func is not null) {
                    builder.AppendLine($"                    {unionKeyType} __k{this.result}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"UnionBy",$"__k{this.result}",$"__item{this.result}"),"                    "));
                    builder.AppendLine($"                    if(__set{this.result}.Add(__k{this.result})) {{");
                } else {
                    builder.AppendLine($"                    if(__set{this.result}.Add(__item{this.result})) {{");
                }
                var item2 = this.AppendBinaryAfterStages(builder,$"__item{this.result}","                        ",binaryStageIndex);
                builder.AppendLine($"                        {rentedBufferName}[{countName}++]={item2};");
                builder.AppendLine("                    }");
                builder.AppendLine("                }");
                if(terminalKind==PipelineTerminalKind.ToArray) {
                    builder.AppendLine($"                if({countName}==0) {{");
                    builder.AppendLine($"                    {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                    builder.AppendLine("                } else {");
                    builder.AppendLine($"                    {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countName});");
                    builder.AppendLine($"                    global::System.Array.Copy({rentedBufferName},{actualVariableName},{countName});");
                    builder.AppendLine("                }");
                } else {
                    builder.AppendLine($"                {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({countName});");
                    builder.AppendLine($"                global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{countName});");
                    builder.AppendLine($"                global::System.MemoryExtensions.AsSpan({rentedBufferName},0,{countName}).CopyTo(global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName}));");
                }
                builder.AppendLine("            } finally {");
                builder.AppendLine($"                global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({rentedBufferName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            return null;
        }

        var keyType = binaryStage.KeyType;
        if(keyType is null) {
            if(binaryStage.Func?.ReturnTypeName is { } retType) {
                keyType=retType;
            } else {
                keyType=binaryStage.OutputType;
            }
        }
        var foundName = $"__found{this.result}";

        if(binaryStage.Kind is PipelineStageKind.Intersect or PipelineStageKind.IntersectBy) {
            if(terminalKind is not (PipelineTerminalKind.Any or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Count or PipelineTerminalKind.LongCount or PipelineTerminalKind.Sum or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault)) {
                return null;
            }
            var rentedBufferName = $"__rentedBuffer{this.result}";
            var countName = $"__count{this.result}";
            var maxCountName = $"__maxCount{this.result}";
            if(terminalKind==PipelineTerminalKind.Any) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
            } else if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=0;");
            } else if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                builder.AppendLine($"{actualTypeName} {actualVariableName};");
            } else if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                var minMaxKeyType = func1?.ReturnTypeName??"object";
                builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
                builder.AppendLine($"{minMaxKeyType} __bestKey{this.result}=default!;");
                builder.AppendLine($"var __comparer{this.result}=global::System.Collections.Generic.Comparer<{minMaxKeyType}>.Default;");
            } else if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
                builder.AppendLine($"var __comparer{this.result}=global::System.Collections.Generic.Comparer<{actualTypeName}>.Default;");
            } else if(terminalKind is PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
                builder.AppendLine($"var __targetIndex{this.result}={terminalValue};");
                builder.AppendLine($"var __elemCount{this.result}=0;");
                if(terminalKind==PipelineTerminalKind.ElementAt) {
                    builder.AppendLine($"if(__targetIndex{this.result}<0) throw new global::System.ArgumentOutOfRangeException(\"index\");");
                }
            } else {
                var initialValue=terminalKind==PipelineTerminalKind.Sum?Sum.InitialValue(actualTypeName):"default!";
                builder.AppendLine($"{actualTypeName} {actualVariableName}={initialValue};");
            }
            if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
                builder.AppendLine($"var {foundName}=false;");
            }
            builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
            builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
            builder.AppendLine($"    if({firstSpanName}.Length>0) {{");
            builder.AppendLine($"        using(var {secondSrcName}={secondSrcExpr}) {{");
            builder.AppendLine($"            var {secondSpanName}={secondSpanExpr};");
            builder.AppendLine($"            if({secondSpanName}.Length>0) {{");
            if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                builder.AppendLine($"                var {maxCountName}=global::System.Math.Min({firstSpanName}.Length,{secondSpanName}.Length);");
                builder.AppendLine($"                var {rentedBufferName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({maxCountName});");
                builder.AppendLine($"                var {countName}=0;");
                builder.AppendLine("                try {");
            }
            var setIndent = terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList ? "                    " : "                ";
            string capExpr;
            if(binaryStage.Func is not null){
                capExpr=$"global::System.Math.Min({secondSpanName}.Length,32)";
            }else{
                capExpr=$"{secondSpanName}.Length";
            }
            var setArgs=RenderHashSetConstructorArgs(capExpr,binaryStage.Value);
            builder.AppendLine($"{setIndent}var __set{this.result}=new global::System.Collections.Generic.HashSet<{keyType}>({setArgs});");
        this.AppendBinaryAfterInit(builder,setIndent,binaryStageIndex);
            builder.AppendLine($"{setIndent}for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
            // ExceptBy / IntersectBy の second は「キーの列」なので、キー選択子は掛けずにそのまま集合へ入れる(first の要素にだけ掛ける)。
            builder.AppendLine($"{setIndent}    __set{this.result}.Add({secondSpanName}[__i{this.result}]);");
            builder.AppendLine($"{setIndent}}}");
            builder.AppendLine($"{setIndent}for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
            builder.AppendLine($"{setIndent}    var __item{this.result}={firstSpanName}[__i{this.result}];");
            var filteredItem = this.AppendBinaryBeforeStages(builder,$"__item{this.result}",$"{setIndent}    ",binaryStageIndex);
            if(binaryStage.Func is not null) {
                builder.AppendLine($"{setIndent}    {keyType} __k{this.result}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"IntersectBy",$"__k{this.result}",filteredItem),$"{setIndent}    "));
                builder.AppendLine($"{setIndent}    if(__set{this.result}.Remove(__k{this.result})) {{");
            } else {
                builder.AppendLine($"{setIndent}    if(__set{this.result}.Remove({filteredItem})) {{");
            }
            if(terminalKind==PipelineTerminalKind.Any) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        {actualVariableName}=true;");
                builder.AppendLine($"{setIndent}        break;");
            } else if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        {actualVariableName}++;");
            } else if(terminalKind==PipelineTerminalKind.Sum) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        {Sum.Accumulate(actualTypeName,actualVariableName,hitItem)}");
            } else if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        {rentedBufferName}[{countName}++]={hitItem};");
            } else if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                var isMax = terminalKind==PipelineTerminalKind.MaxBy;
                string compOp;
                if(isMax) {
                    compOp=">0";
                } else {
                    compOp="<0";
                }
                var minMaxKeyType = func1?.ReturnTypeName??"object";
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        {minMaxKeyType} __key{this.result}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(func1!,"keySelector",$"__key{this.result}",hitItem),$"{setIndent}        "));
                builder.AppendLine($"{setIndent}        if(!{foundName}) {{");
                builder.AppendLine($"{setIndent}            {actualVariableName}={hitItem};");
                builder.AppendLine($"{setIndent}            __bestKey{this.result}=__key{this.result};");
                builder.AppendLine($"{setIndent}            {foundName}=true;");
                builder.AppendLine($"{setIndent}        }} else if(__comparer{this.result}.Compare(__key{this.result},__bestKey{this.result}){compOp}) {{");
                builder.AppendLine($"{setIndent}            {actualVariableName}={hitItem};");
                builder.AppendLine($"{setIndent}            __bestKey{this.result}=__key{this.result};");
                builder.AppendLine($"{setIndent}        }}");
            } else if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
                var isMax = terminalKind==PipelineTerminalKind.Max;
                string compOp;
                if(isMax) {
                    compOp=">0";
                } else {
                    compOp="<0";
                }
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        if(!{foundName}) {{");
                builder.AppendLine($"{setIndent}            {actualVariableName}={hitItem};");
                builder.AppendLine($"{setIndent}            {foundName}=true;");
                builder.AppendLine($"{setIndent}        }} else if(__comparer{this.result}.Compare({hitItem},{actualVariableName}){compOp}) {{");
                builder.AppendLine($"{setIndent}            {actualVariableName}={hitItem};");
                builder.AppendLine($"{setIndent}        }}");
            } else if(terminalKind is PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        if(__elemCount{this.result}++==__targetIndex{this.result}) {{");
                builder.AppendLine($"{setIndent}            {actualVariableName}={hitItem};");
                builder.AppendLine($"{setIndent}            {foundName}=true;");
                builder.AppendLine($"{setIndent}            break;");
                builder.AppendLine($"{setIndent}        }}");
            } else {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{setIndent}        ",binaryStageIndex);
                builder.AppendLine($"{setIndent}        {actualVariableName}={hitItem};");
                builder.AppendLine($"{setIndent}        {foundName}=true;");
                builder.AppendLine($"{setIndent}        break;");
            }
            builder.AppendLine($"{setIndent}    }}");
            builder.AppendLine($"{setIndent}}}");
            if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                if(terminalKind==PipelineTerminalKind.ToArray) {
                    builder.AppendLine($"                    if({countName}==0) {{");
                    builder.AppendLine($"                        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                    builder.AppendLine("                    } else {");
                    builder.AppendLine($"                        {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countName});");
                    builder.AppendLine($"                        global::System.Array.Copy({rentedBufferName},{actualVariableName},{countName});");
                    builder.AppendLine("                    }");
                } else {
                    builder.AppendLine($"                    {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({countName});");
                    builder.AppendLine($"                    global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{countName});");
                    builder.AppendLine($"                    global::System.MemoryExtensions.AsSpan({rentedBufferName},0,{countName}).CopyTo(global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName}));");
                }
                builder.AppendLine("                } finally {");
                builder.AppendLine($"                    global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({rentedBufferName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
                builder.AppendLine("                }");
            }
            builder.AppendLine("            }");
            if(terminalKind is PipelineTerminalKind.ToArray) {
                builder.AppendLine("            else {");
                builder.AppendLine($"                {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                builder.AppendLine("            }");
            } else if(terminalKind is PipelineTerminalKind.ToList) {
                builder.AppendLine("            else {");
                builder.AppendLine($"                {actualVariableName}=new();");
                builder.AppendLine("            }");
            }
            builder.AppendLine("        }");
            builder.AppendLine("    }");
            if(terminalKind is PipelineTerminalKind.ToArray) {
                builder.AppendLine("    else {");
                builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                builder.AppendLine("    }");
            } else if(terminalKind is PipelineTerminalKind.ToList) {
                builder.AppendLine("    else {");
                builder.AppendLine($"        {actualVariableName}=new();");
                builder.AppendLine("    }");
            }
            builder.AppendLine("}");
            if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                builder.AppendLine($"if(!{foundName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            } else if(terminalKind==PipelineTerminalKind.ElementAt) {
                builder.AppendLine($"if(!{foundName}) throw new global::System.ArgumentOutOfRangeException(\"index\");");
            } else if(terminalKind==PipelineTerminalKind.ElementAt) {
                builder.AppendLine($"if(!{foundName}) throw new global::System.ArgumentOutOfRangeException(\"index\");");
            }
            return builder.ToString().TrimEnd();
        }

        if(binaryStage.Kind is PipelineStageKind.Except or PipelineStageKind.ExceptBy) {
            if(terminalKind is not (PipelineTerminalKind.Any or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Count or PipelineTerminalKind.LongCount or PipelineTerminalKind.Sum or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault)) {
                return null;
            }
            var rentedBufferName = $"__rentedBuffer{this.result}";
            var countName = $"__count{this.result}";
            if(terminalKind==PipelineTerminalKind.Any) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
            } else if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=0;");
            } else if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                builder.AppendLine($"{actualTypeName} {actualVariableName};");
            } else if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                var minMaxKeyType = func1?.ReturnTypeName??"object";
                builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
                builder.AppendLine($"{minMaxKeyType} __bestKey{this.result}=default!;");
                builder.AppendLine($"var __comparer{this.result}=global::System.Collections.Generic.Comparer<{minMaxKeyType}>.Default;");
            } else if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
                builder.AppendLine($"var __comparer{this.result}=global::System.Collections.Generic.Comparer<{actualTypeName}>.Default;");
            } else if(terminalKind is PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
                builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
                builder.AppendLine($"var __targetIndex{this.result}={terminalValue};");
                builder.AppendLine($"var __elemCount{this.result}=0;");
                if(terminalKind==PipelineTerminalKind.ElementAt) {
                    builder.AppendLine($"if(__targetIndex{this.result}<0) throw new global::System.ArgumentOutOfRangeException(\"index\");");
                }
            } else {
                var initialValue=terminalKind==PipelineTerminalKind.Sum?Sum.InitialValue(actualTypeName):"default!";
                builder.AppendLine($"{actualTypeName} {actualVariableName}={initialValue};");
            }
            if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
                builder.AppendLine($"var {foundName}=false;");
            }
            builder.AppendLine($"using(var {firstSrcName}={firstSrcExpr}) {{");
            builder.AppendLine($"    var {firstSpanName}={firstSpanExpr};");
        this.AppendBinaryBeforeSlices(builder,firstSpanName,"    ",binaryStageIndex);
        this.AppendBinaryBeforeInit(builder,"    ",binaryStageIndex);
            builder.AppendLine($"    if({firstSpanName}.Length>0) {{");
            if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                builder.AppendLine($"        var {rentedBufferName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({firstSpanName}.Length);");
                builder.AppendLine($"        var {countName}=0;");
                builder.AppendLine("        try {");
            }
            var exceptIndent = terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList ? "            " : "        ";
            builder.AppendLine($"{exceptIndent}using(var {secondSrcName}={secondSrcExpr}) {{");
            builder.AppendLine($"{exceptIndent}    var {secondSpanName}={secondSpanExpr};");
            string capExpr;
            if(binaryStage.Func is not null){
                capExpr=$"global::System.Math.Min({secondSpanName}.Length,32)";
            }else{
                capExpr=$"{secondSpanName}.Length";
            }
            var exceptSetArgs=RenderHashSetConstructorArgs(capExpr,binaryStage.Value);
            builder.AppendLine($"{exceptIndent}    var __set{this.result}=new global::System.Collections.Generic.HashSet<{keyType}>({exceptSetArgs});");
        this.AppendBinaryAfterInit(builder,$"{exceptIndent}    ",binaryStageIndex);
            builder.AppendLine($"{exceptIndent}    for(var __i{this.result}=0;__i{this.result}<{secondSpanName}.Length;__i{this.result}++) {{");
            // ExceptBy / IntersectBy の second は「キーの列」なので、キー選択子は掛けずにそのまま集合へ入れる(first の要素にだけ掛ける)。
            builder.AppendLine($"{exceptIndent}        __set{this.result}.Add({secondSpanName}[__i{this.result}]);");
            builder.AppendLine($"{exceptIndent}    }}");
            builder.AppendLine($"{exceptIndent}    for(var __i{this.result}=0;__i{this.result}<{firstSpanName}.Length;__i{this.result}++) {{");
            builder.AppendLine($"{exceptIndent}        var __item{this.result}={firstSpanName}[__i{this.result}];");
            var filteredItem = this.AppendBinaryBeforeStages(builder,$"__item{this.result}",$"{exceptIndent}        ",binaryStageIndex);
            if(binaryStage.Func is not null) {
                builder.AppendLine($"{exceptIndent}        {keyType} __k{this.result}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(binaryStage.Func,"ExceptBy",$"__k{this.result}",filteredItem),$"{exceptIndent}        "));
                builder.AppendLine($"{exceptIndent}        if(__set{this.result}.Add(__k{this.result})) {{");
            } else {
                builder.AppendLine($"{exceptIndent}        if(__set{this.result}.Add({filteredItem})) {{");
            }
            if(terminalKind==PipelineTerminalKind.Any) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            {actualVariableName}=true;");
                builder.AppendLine($"{exceptIndent}            break;");
            } else if(terminalKind==PipelineTerminalKind.Contains) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                var comparerExpr = comparerValue is null ? null : $"({comparerValue})";
                if(comparerExpr is not null) {
                    builder.AppendLine($"{exceptIndent}            if({comparerExpr}.Equals({hitItem}, {terminalValue})) {{");
                } else {
                    builder.AppendLine($"{exceptIndent}            if(global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({hitItem}, {terminalValue})) {{");
                }
                builder.AppendLine($"{exceptIndent}                {actualVariableName}=true;");
                builder.AppendLine($"{exceptIndent}                break;");
                builder.AppendLine($"{exceptIndent}            }}");
            } else if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            {actualVariableName}++;");
            } else if(terminalKind==PipelineTerminalKind.Sum) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            {Sum.Accumulate(actualTypeName,actualVariableName,hitItem)}");
            } else if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            {rentedBufferName}[{countName}++]={hitItem};");
            } else if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                var isMax = terminalKind==PipelineTerminalKind.MaxBy;
                string compOp;
                if(isMax) {
                    compOp=">0";
                } else {
                    compOp="<0";
                }
                var minMaxKeyType = func1?.ReturnTypeName??"object";
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            {minMaxKeyType} __key{this.result}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(func1!,"keySelector",$"__key{this.result}",hitItem),$"{exceptIndent}            "));
                builder.AppendLine($"{exceptIndent}            if(!{foundName}) {{");
                builder.AppendLine($"{exceptIndent}                {actualVariableName}={hitItem};");
                builder.AppendLine($"{exceptIndent}                __bestKey{this.result}=__key{this.result};");
                builder.AppendLine($"{exceptIndent}                {foundName}=true;");
                builder.AppendLine($"{exceptIndent}            }} else if(__comparer{this.result}.Compare(__key{this.result},__bestKey{this.result}){compOp}) {{");
                builder.AppendLine($"{exceptIndent}                {actualVariableName}={hitItem};");
                builder.AppendLine($"{exceptIndent}                __bestKey{this.result}=__key{this.result};");
                builder.AppendLine($"{exceptIndent}            }}");
            } else if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
                var isMax = terminalKind==PipelineTerminalKind.Max;
                string compOp;
                if(isMax) {
                    compOp=">0";
                } else {
                    compOp="<0";
                }
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            if(!{foundName}) {{");
                builder.AppendLine($"{exceptIndent}                {actualVariableName}={hitItem};");
                builder.AppendLine($"{exceptIndent}                {foundName}=true;");
                builder.AppendLine($"{exceptIndent}            }} else if(__comparer{this.result}.Compare({hitItem},{actualVariableName}){compOp}) {{");
                builder.AppendLine($"{exceptIndent}                {actualVariableName}={hitItem};");
                builder.AppendLine($"{exceptIndent}            }}");
            } else if(terminalKind is PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            if(__elemCount{this.result}++==__targetIndex{this.result}) {{");
                builder.AppendLine($"{exceptIndent}                {actualVariableName}={hitItem};");
                builder.AppendLine($"{exceptIndent}                {foundName}=true;");
                builder.AppendLine($"{exceptIndent}                break;");
                builder.AppendLine($"{exceptIndent}            }}");
            } else {
                var hitItem = this.AppendBinaryAfterStages(builder,filteredItem,$"{exceptIndent}            ",binaryStageIndex);
                builder.AppendLine($"{exceptIndent}            {actualVariableName}={hitItem};");
                builder.AppendLine($"{exceptIndent}            {foundName}=true;");
                builder.AppendLine($"{exceptIndent}            break;");
            }
            builder.AppendLine($"{exceptIndent}        }}");
            builder.AppendLine($"{exceptIndent}    }}");
            builder.AppendLine($"{exceptIndent}}}");
            if(terminalKind is PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList) {
                if(terminalKind==PipelineTerminalKind.ToArray) {
                    builder.AppendLine($"            if({countName}==0) {{");
                    builder.AppendLine($"                {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                    builder.AppendLine("            } else {");
                    builder.AppendLine($"                {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countName});");
                    builder.AppendLine($"                global::System.Array.Copy({rentedBufferName},{actualVariableName},{countName});");
                    builder.AppendLine("            }");
                } else {
                    builder.AppendLine($"            {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({countName});");
                    builder.AppendLine($"            global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{countName});");
                    builder.AppendLine($"            global::System.MemoryExtensions.AsSpan({rentedBufferName},0,{countName}).CopyTo(global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName}));");
                }
                builder.AppendLine("        } finally {");
                builder.AppendLine($"            global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({rentedBufferName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
                builder.AppendLine("        }");
            }
            builder.AppendLine("    }");
            if(terminalKind is PipelineTerminalKind.ToArray) {
                builder.AppendLine("    else {");
                builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
                builder.AppendLine("    }");
            } else if(terminalKind is PipelineTerminalKind.ToList) {
                builder.AppendLine("    else {");
                builder.AppendLine($"        {actualVariableName}=new();");
                builder.AppendLine("    }");
            }
            builder.AppendLine("}");
            if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                builder.AppendLine($"if(!{foundName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            }
            return builder.ToString().TrimEnd();
        }

        return null;
    }

    private string? TryGetDirectSourceSpanSetupForScalar(string sourceVar,out string sourceExpression,out string directSpanExpression) {
        sourceExpression=string.Empty;
        directSpanExpression=string.Empty;
        if(!this.CanUseDirectSpanPipelineScalarScan()) {
            return null;
        }
        try {
            sourceExpression=pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        directSpanExpression=pipeline.Source.GetDirectSpanExpression(sourceVar)??string.Empty;
        if(directSpanExpression.Length==0) {
            return null;
        }
        return string.Empty;
    }

    private string? TryGetDirectSourceSpanSetup(string sourceVar,out string sourceExpression,out string directSpanExpression) {
        sourceExpression=string.Empty;
        directSpanExpression=string.Empty;
        if(!this.CanUseDirectSpanPipelineCopy()) {
            return null;
        }
        try {
            sourceExpression=pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        directSpanExpression=pipeline.Source.GetDirectSpanExpression(sourceVar)??string.Empty;
        return directSpanExpression.Length==0 ? null : string.Empty;
    }

    private string AppendDirectSpanPipelineStages(StringBuilder builder,string currentName,string indent,int startIndex=0,int topKOrderIndex=-1){
        if(topKOrderIndex>=0){
            builder.AppendLine(indent+QueryProbeMarkers.Flow(QueryProbeMarkers.Stage(pipeline.FragmentIndex,topKOrderIndex),true));
        }
        for(var index = startIndex;index<pipeline.Stages.Count;index++){
            var stage = pipeline.Stages[index];
            string? marker=null;
            if(topKOrderIndex>=0&&stage.Kind is (PipelineStageKind.Take or PipelineStageKind.Select)){
                marker=QueryProbeMarkers.Stage(pipeline.FragmentIndex,index);
                builder.AppendLine(indent+QueryProbeMarkers.Flow(marker,false,QueryProbeMarkers.Stage(pipeline.FragmentIndex,index-1),
                    stage.Kind==PipelineStageKind.Select?currentName:null));
            }
            switch(stage.Kind) {
                case PipelineStageKind.AsEnumerable:
                case PipelineStageKind.DefaultIfEmpty:
                case PipelineStageKind.Take:
                    // DefaultIfEmpty は要素を変えない(空のときの既定値は呼び出し側が先に用意する)。
                    break;
                case PipelineStageKind.Cast: {
                    var nextName = $"__pipelineItem{this.result}_{index+1}";
                    builder.AppendLine($"{indent}var {nextName}=({stage.OutputType})(object?){currentName};");
                    currentName=nextName;
                    break;
                }
                case PipelineStageKind.Select: {
                    var nextName = $"__pipelineItem{this.result}_{index+1}";
                    string? codeMarker=null;
                    if(marker is not null){
                        codeMarker=PlanSourceLocation.PipelineStageMarker(pipeline.FragmentIndex,index);
                        builder.AppendLine($"{indent}/*{codeMarker}:begin*/");
                    }
                    builder.AppendLine($"{indent}{stage.OutputType} {nextName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Select),nextName,currentName),indent));
                    if(codeMarker is not null){builder.AppendLine($"{indent}/*{codeMarker}:end*/");}
                    currentName=nextName;
                    break;
                }
                default:
                    throw new NotSupportedException($"{stage.Kind} is not a direct span pipeline copy stage.");
            }
            if(marker is not null){builder.AppendLine(indent+QueryProbeMarkers.Flow(marker,true,value:stage.Kind==PipelineStageKind.Select?currentName:null));}
        }
        return currentName;
    }

    private bool TryGetDistinctSmallIntKeyRange(int stageIndex, out (int Minimum, int Maximum) range) {
        range = default;
        var stage = pipeline.Stages[stageIndex];
        if (!string.IsNullOrEmpty(stage.Value) && stage.Value != "null") {
            return false;
        }
        if (stage.Kind == PipelineStageKind.DistinctBy) {
            var keyType = stage.KeyType ?? stage.Func?.ReturnTypeName;
            bool isSmallKey = keyType is "int" or "global::System.Int32" or "System.Int32"
                or "byte" or "global::System.Byte" or "System.Byte"
                or "sbyte" or "global::System.SByte" or "System.SByte";
            if (isSmallKey
                && stage.Func?.SmallIntKeyRange is { } r
                && (r.Maximum - r.Minimum + 1) is > 0 and <= 256) {
                range = r;
                return true;
            }
            return false;
        }
        if (stage.Kind == PipelineStageKind.Distinct) {
            var keyType = stage.KeyType ?? stage.OutputType;
            bool isSmallKey = keyType is "int" or "global::System.Int32" or "System.Int32"
                or "byte" or "global::System.Byte" or "System.Byte"
                or "sbyte" or "global::System.SByte" or "System.SByte";
            if (!isSmallKey) {
                return false;
            }
            for (var prev = stageIndex - 1; prev >= 0; prev--) {
                var prevStage = pipeline.Stages[prev];
                if (prevStage.Kind == PipelineStageKind.Select) {
                    if (prevStage.Func?.SmallIntKeyRange is { } r
                        && (r.Maximum - r.Minimum + 1) is > 0 and <= 256) {
                        range = r;
                        return true;
                    }
                    return false;
                }
                if (prevStage.Kind is PipelineStageKind.Where or PipelineStageKind.AsEnumerable or PipelineStageKind.Take or PipelineStageKind.Skip or PipelineStageKind.TakeWhile or PipelineStageKind.SkipWhile or PipelineStageKind.Reverse) {
                    continue;
                }
                break;
            }
        }
        return false;
    }

    private void AppendDirectSpanPipelineScalarInit(StringBuilder builder,string spanName,string indent,HashSet<int> sliceIndices) {
        var skipDistinct = terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Any or PipelineTerminalKind.Contains;
        for(var index = 0;index<pipeline.Stages.Count;index++) {
            if(sliceIndices.Contains(index)) {
                continue;
            }
            var stage = pipeline.Stages[index];
            switch(stage.Kind) {
                case PipelineStageKind.Take:
                    builder.AppendLine($"{indent}var __pipelineTake{this.result}_{index+1}=0;");
                    break;
                case PipelineStageKind.Skip:
                    builder.AppendLine($"{indent}var __pipelineSkip{this.result}_{index+1}=0;");
                    break;
                case PipelineStageKind.SkipWhile:
                    builder.AppendLine($"{indent}var __pipelineSkipWhileActive{this.result}_{index+1}=true;");
                    break;
                case PipelineStageKind.Distinct: {
                    if(skipDistinct) {
                        break;
                    }
                    var keyTypeDistinct = stage.KeyType??stage.OutputType;
                    if(this.TryGetDistinctSmallIntKeyRange(index,out var distRange)) {
                        var distSpan = distRange.Maximum - distRange.Minimum + 1;
                        builder.AppendLine($"{indent}global::System.Span<byte> __pipelineSeen{this.result}_{index+1}=stackalloc byte[{distSpan}];");
                        builder.AppendLine($"{indent}__pipelineSeen{this.result}_{index+1}.Clear();");
                        break;
                    }
                    var cmpArg = string.IsNullOrEmpty(stage.Value) ? "null" : stage.Value;
                    builder.AppendLine($"{indent}using var __pipelineSet{this.result}_{index+1}=new global::Seamless.Linq.ValueHashSetSlim<{keyTypeDistinct}>({spanName}.Length, {cmpArg});");
                    break;
                }
                case PipelineStageKind.DistinctBy: {
                    if(skipDistinct) {
                        break;
                    }
                    var keyTypeDistinctBy = stage.KeyType??stage.Func?.ReturnTypeName??"object";
                    if(this.TryGetDistinctSmallIntKeyRange(index,out var distByRange)) {
                        var distBySpan = distByRange.Maximum - distByRange.Minimum + 1;
                        builder.AppendLine($"{indent}global::System.Span<byte> __pipelineSeen{this.result}_{index+1}=stackalloc byte[{distBySpan}];");
                        builder.AppendLine($"{indent}__pipelineSeen{this.result}_{index+1}.Clear();");
                        break;
                    }
                    var cmpByArg = string.IsNullOrEmpty(stage.Value) ? "null" : stage.Value;
                    builder.AppendLine($"{indent}using var __pipelineSet{this.result}_{index+1}=new global::Seamless.Linq.ValueHashSetSlim<{keyTypeDistinctBy}>({spanName}.Length, {cmpByArg});");
                    break;
                }
            }
        }
    }

    private string AppendDirectSpanPipelineScalarStages(StringBuilder builder,string currentName,string indent,HashSet<int> sliceIndices,int startIndex=0,int endIndex=-1) {
        if(endIndex<0) {
            endIndex=pipeline.Stages.Count;
        }
        var skipDistinct = terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Any or PipelineTerminalKind.Contains;
        for(var index = startIndex;index<endIndex;index++) {
            if(sliceIndices.Contains(index)) {
                continue;
            }
            var stage = pipeline.Stages[index];
            // Take の上限に達していたら、上流のラムダを呼ぶ前に抜ける(TakeGuard を参照)。
            foreach(var takeIndex in TakeGuard.TakesGuardedBefore(pipeline.Stages,index)) {
                if(takeIndex<endIndex&&!sliceIndices.Contains(takeIndex)) {
                    builder.AppendLine($"{indent}if(__pipelineTake{this.result}_{takeIndex+1}>={pipeline.Stages[takeIndex].Value}) break;");
                }
            }
            switch(stage.Kind) {
                case PipelineStageKind.AsEnumerable:
                case PipelineStageKind.OrderBy:
                case PipelineStageKind.OrderByDescending:
                case PipelineStageKind.ThenBy:
                case PipelineStageKind.ThenByDescending:
                case PipelineStageKind.DefaultIfEmpty:
                    break;
                case PipelineStageKind.Cast: {
                    var nextName = $"__pipelineItem{this.result}_{index+1}";
                    builder.AppendLine($"{indent}var {nextName}=({stage.OutputType})(object?){currentName};");
                    currentName=nextName;
                    break;
                }
                case PipelineStageKind.Select: {
                    var nextName = $"__pipelineItem{this.result}_{index+1}";
                    var mark=QueryProbeMarkers.Stage(pipeline.FragmentIndex,index);
                    var codeMarker=PlanSourceLocation.PipelineStageMarker(pipeline.FragmentIndex,index);
                    var observeValues=this.SupportsQueryProfile&&stage.InputType!="dynamic"&&stage.OutputType!="dynamic";
                    if(this.SupportsQueryProfile){
                        string? upstream=null;
                        if(index>startIndex&&!sliceIndices.Contains(index-1)){
                            upstream=QueryProbeMarkers.Stage(pipeline.FragmentIndex,index-1);
                        }
                        builder.AppendLine(indent+QueryProbeMarkers.Flow(mark,false,upstream,value:observeValues?currentName:null));
                    }
                    if(observeValues){builder.AppendLine($"{indent}/*{codeMarker}:begin*/");}
                    builder.AppendLine($"{indent}{stage.OutputType} {nextName}=default!;");
                    var transform=IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Select),nextName,currentName),indent);
                    if(observeValues){transform=transform.TrimEnd()+$"/*{codeMarker}:end*/";}
                    builder.AppendLine(transform);
                    if(this.SupportsQueryProfile){
                        builder.AppendLine(indent+QueryProbeMarkers.Flow(mark,true,value:observeValues?nextName:null));
                    }
                    currentName=nextName;
                    break;
                }
                case PipelineStageKind.Where: {
                    var condName = $"__pipelineCond{this.result}_{index+1}";
                    builder.AppendLine($"{indent}bool {condName}=default!;");
                    if(this.SupportsQueryProfile){builder.AppendLine(indent+QueryProbeMarkers.Flow(QueryProbeMarkers.Stage(pipeline.FragmentIndex,index),false));}
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Where),condName,currentName),indent));
                    if(this.SupportsQueryProfile){builder.AppendLine(indent+QueryProbeMarkers.ObserveWhereValue(currentName));}
                    builder.AppendLine($"{indent}if(!{PlanConditionMarker(stage.Func!)}{condName}) continue;");
                    break;
                }
                case PipelineStageKind.Take: {
                    var takeName = $"__pipelineTake{this.result}_{index+1}";
                    builder.AppendLine($"{indent}if({takeName}>={stage.Value}) break;");
                    builder.AppendLine($"{indent}{takeName}++;");
                    break;
                }
                case PipelineStageKind.Skip: {
                    var skipName = $"__pipelineSkip{this.result}_{index+1}";
                    builder.AppendLine($"{indent}if({skipName}<{stage.Value}) {{ {skipName}++; continue; }}");
                    break;
                }
                case PipelineStageKind.TakeWhile: {
                    var condName = $"__pipelineTakeWhileCond{this.result}_{index+1}";
                    builder.AppendLine($"{indent}bool {condName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.TakeWhile),condName,currentName),indent));
                    builder.AppendLine($"{indent}if(!{condName}) break;");
                    break;
                }
                case PipelineStageKind.SkipWhile: {
                    var activeName = $"__pipelineSkipWhileActive{this.result}_{index+1}";
                    var condName = $"__pipelineSkipWhileCond{this.result}_{index+1}";
                    builder.AppendLine($"{indent}if({activeName}) {{");
                    builder.AppendLine($"{indent}    bool {condName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.SkipWhile),condName,currentName),$"{indent}    "));
                    builder.AppendLine($"{indent}    if({condName}) continue;");
                    builder.AppendLine($"{indent}    {activeName}=false;");
                    builder.AppendLine($"{indent}}}");
                    break;
                }
                case PipelineStageKind.Distinct: {
                    if(skipDistinct) {
                        break;
                    }
                    if(this.TryGetDistinctSmallIntKeyRange(index,out var distRange)) {
                        var seenName = $"__pipelineSeen{this.result}_{index+1}";
                        var offsetExpr = distRange.Minimum == 0 ? $"{currentName}" : $"({currentName}-({distRange.Minimum}))";
                        builder.AppendLine($"{indent}if({seenName}[{offsetExpr}]!=0) continue;");
                        builder.AppendLine($"{indent}{seenName}[{offsetExpr}]=1;");
                        break;
                    }
                    var setName = $"__pipelineSet{this.result}_{index+1}";
                    builder.AppendLine($"{indent}if(!{setName}.Add({currentName})) continue;");
                    break;
                }
                case PipelineStageKind.DistinctBy: {
                    if(skipDistinct) {
                        break;
                    }
                    var keyName = $"__pipelineKey{this.result}_{index+1}";
                    var keyType = stage.KeyType??stage.Func?.ReturnTypeName??"object";
                    builder.AppendLine($"{indent}{keyType} {keyName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.DistinctBy),keyName,currentName),indent));
                    if(this.TryGetDistinctSmallIntKeyRange(index,out var distByRange)) {
                        var seenName = $"__pipelineSeen{this.result}_{index+1}";
                        var offsetExpr = distByRange.Minimum == 0 ? $"{keyName}" : $"({keyName}-({distByRange.Minimum}))";
                        builder.AppendLine($"{indent}if({seenName}[{offsetExpr}]!=0) continue;");
                        builder.AppendLine($"{indent}{seenName}[{offsetExpr}]=1;");
                        break;
                    }
                    var setName = $"__pipelineSet{this.result}_{index+1}";
                    builder.AppendLine($"{indent}if(!{setName}.Add({keyName})) continue;");
                    break;
                }
                case PipelineStageKind.Reverse:
                    break;
                default:
                    throw new NotSupportedException($"{stage.Kind} is not a direct span pipeline scalar stage.");
            }
        }
        return currentName;
    }

    private string? RenderDirectSpanPipelineCount(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryCount) {
            return binaryCount;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var hasDefaultIfEmpty = this.TryGetSingleDefaultIfEmptyStage(out _);
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        // .NoHoist を書いたラムダは System.Linq と同じ回数だけ評価する契約なので、件数だけ数える近道(Select を飛ばす)に使わず、段を実行する。
        var hasFilter = pipeline.Stages.Any(this.IsDirectSpanFilterStage)||pipeline.Stages.Any(static stage => stage.Func is { ContainsNoHoist: true });
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var extraCount = prefixPrepends.Count+prefixAppends.Count;
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}=0;");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        if(!hasFilter) {
            if(extraCount>0) {
                builder.AppendLine($"    {actualVariableName}={spanName}.Length+{extraCount};");
            } else {
                builder.AppendLine($"    {actualVariableName}={spanName}.Length;");
            }
            if(hasDefaultIfEmpty) {
                builder.AppendLine($"    if({actualVariableName}==0) {actualVariableName}=1;");
            }
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {actualVariableName}++;");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        if(hasDefaultIfEmpty) {
            builder.AppendLine($"if({actualVariableName}==0) {actualVariableName}=1;");
        }
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineAny(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryAny) {
            return binaryAny;
        }
        // DefaultIfEmpty があれば Any は常に true。ただし後ろに TakeWhile / SkipWhile などの段があると空になりうるので、
        // 件数を変える段がないとき(CanUseDirectSpanPipelineScalarScan が通るとき)に限る。
        if(this.TryGetSingleDefaultIfEmptyStage(out _)&&this.CanUseDirectSpanPipelineScalarScan()) {
            return $"{actualTypeName} {actualVariableName}=true;";
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var hasFilter = pipeline.Stages.Any(this.IsDirectSpanFilterStage);
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var extraCount = prefixPrepends.Count+prefixAppends.Count;
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        if(!hasFilter) {
            if(extraCount>0) {
                builder.AppendLine($"    {actualVariableName}=true;");
            } else {
                builder.AppendLine($"    {actualVariableName}={spanName}.Length>0;");
            }
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(!this.TryGetShortCircuitScanDirection(sliceIndices,out var backward)||backward&&extraCount>0) {
            return null;
        }
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        builder.AppendLine($"    {ScanLoopHeader(indexName,spanName,backward)}");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {actualVariableName}=true;");
        builder.AppendLine("        break;");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineTop1Order(string actualVariableName,string actualTypeName,int orderStageIndex) {
        if(this.Top1OrderRunEnd(orderStageIndex)>orderStageIndex+1) {
            return this.RenderDirectSpanPipelineTop1OrderLevels(actualVariableName,actualTypeName,orderStageIndex);
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var isReversed = this.IsPrefixReversed();
        var orderStage = pipeline.Stages[orderStageIndex];
        var isDescending = orderStage.Kind==PipelineStageKind.OrderByDescending;
        string itemBeforeOrderType;
        if(orderStageIndex==0) {
            itemBeforeOrderType=pipeline.ElementType;
        } else {
            itemBeforeOrderType=pipeline.Stages[orderStageIndex-1].OutputType;
        }
        var keyType = orderStage.KeyType;
        if(keyType is null) {
            if(orderStage.Func?.ReturnTypeName is { } retType) {
                keyType=retType;
            } else {
                keyType=itemBeforeOrderType;
            }
        }

        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        var hasMinName = $"__pipelineHasTop{this.result}";
        var bestItemName = $"__pipelineBestItem{this.result}";
        var bestKeyName = $"__pipelineBestKey{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();

        builder.AppendLine($"var {hasMinName}=false;");
        builder.AppendLine($"{itemBeforeOrderType} {bestItemName}=default!;");
        builder.AppendLine($"{keyType} {bestKeyName}=default!;");

        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);

        if(isReversed) {
            builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
        } else {
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        }
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentBeforeOrder = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices,0,orderStageIndex);

        var currentKeyName = $"__pipelineKey{this.result}_{orderStageIndex+1}";
        builder.AppendLine($"        {keyType} {currentKeyName}=default!;");
        if(orderStage.Func is not null) {
            builder.AppendLine(IndentLines(this.FuncAssignStatic(orderStage.Func,nameof(PipelineStageKind.OrderBy),currentKeyName,currentBeforeOrder),"        "));
        } else {
            builder.AppendLine($"        {currentKeyName}={currentBeforeOrder};");
        }

        string comparisonExpr;
        var hasCustomComparer = orderStage.Value is not null and not "null";
        var isPrimitive = IsPrimitiveComparableType(keyType);
        if(hasCustomComparer) {
            if(isDescending) {
                comparisonExpr = $"({orderStage.Value}.Compare({currentKeyName},{bestKeyName})>0)";
            } else {
                comparisonExpr = $"({orderStage.Value}.Compare({currentKeyName},{bestKeyName})<0)";
            }
        } else if(isPrimitive) {
            if(isDescending) {
                comparisonExpr = $"{currentKeyName}>{bestKeyName}";
            } else {
                comparisonExpr = $"{currentKeyName}<{bestKeyName}";
            }
        } else {
            if(isDescending) {
                comparisonExpr = $"(global::System.Collections.Generic.Comparer<{keyType}>.Default.Compare({currentKeyName},{bestKeyName})>0)";
            } else {
                comparisonExpr = $"(global::System.Collections.Generic.Comparer<{keyType}>.Default.Compare({currentKeyName},{bestKeyName})<0)";
            }
        }

        builder.AppendLine($"        if(!{hasMinName}) {{");
        builder.AppendLine($"            {hasMinName}=true;");
        builder.AppendLine($"            {bestKeyName}={currentKeyName};");
        builder.AppendLine($"            {bestItemName}={currentBeforeOrder};");
        builder.AppendLine($"        }} else if({comparisonExpr}) {{");
        builder.AppendLine($"            {bestKeyName}={currentKeyName};");
        builder.AppendLine($"            {bestItemName}={currentBeforeOrder};");
        builder.AppendLine($"        }}");
        if(!hasCustomComparer && orderStage.Func?.SmallIntKeyRange is { } r) {
            if(!isDescending) {
                builder.AppendLine($"        if({bestKeyName}<={r.Minimum}) break;");
            } else {
                builder.AppendLine($"        if({bestKeyName}>={r.Maximum}) break;");
            }
        }
        builder.AppendLine("    }");
        builder.AppendLine("}");

        if(terminalKind==PipelineTerminalKind.First) {
            builder.AppendLine($"if(!{hasMinName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        }

        builder.AppendLine($"if({hasMinName}) {{");
        var afterItem = bestItemName;
        for(var i = orderStageIndex+1;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind==PipelineStageKind.Cast) {
                var nextItem = $"__pipelineItem{this.result}_{i+1}";
                builder.AppendLine($"    var {nextItem}=({st.OutputType})(object?){afterItem};");
                afterItem=nextItem;
            } else if(st.Kind==PipelineStageKind.Select) {
                var nextItem = $"__pipelineItem{this.result}_{i+1}";
                builder.AppendLine($"    {st.OutputType} {nextItem}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(st.Func!,nameof(PipelineStageKind.Select),nextItem,afterItem),"    "));
                afterItem=nextItem;
            }
        }
        builder.AppendLine($"    {actualVariableName}={afterItem};");
        builder.AppendLine("}");

        return builder.ToString().TrimEnd();
    }

    // OrderBy(a).ThenBy(b)….First / FirstOrDefault を、並べ替えずに最良の1件を探す走査にする。
    // 一次の鍵は全要素で評価し、二次以降の鍵は、上の段の鍵が同順位になったときだけ評価する(最良の要素の鍵も、必要になったときに1回だけ評価する)。
    // System.Linq(CachingComparer)は、最良の要素が変わるたびに下の段の鍵も先に評価するので、これはその回数以下になる。
    // 鍵に .NoHoist があるときは評価の回数を変えられないので、System.Linq と同じく、最良の要素が変わったら下の段の鍵をすぐに評価する。
    // 全部の段で同順位なら、先に見つけた要素を残す(安定な並べ替えの先頭と同じ)。
    private string? RenderDirectSpanPipelineTop1OrderLevels(string actualVariableName,string actualTypeName,int orderStageIndex) {
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var runEnd = this.Top1OrderRunEnd(orderStageIndex);
        var levels = new List<PipelineStage>();
        for(var i = orderStageIndex;i<runEnd;i++) {
            levels.Add(pipeline.Stages[i]);
        }
        var eager = levels.Skip(1).Any(static level => level.Func?.ContainsNoHoist==true);
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var isReversed = this.IsPrefixReversed();
        var itemType = orderStageIndex==0 ? pipeline.Source.ElementType : pipeline.Stages[orderStageIndex-1].OutputType;
        string KeyType(PipelineStage level) => level.KeyType??level.Func?.ReturnTypeName??itemType;
        string BestKey(int level) => $"__pipelineBestKey{this.result}_{level}";
        string HasBestKey(int level) => $"__pipelineHasBestKey{this.result}_{level}";
        string CurrentKey(int level) => $"__pipelineKey{this.result}_{level}";
        string AssignKey(int level,string destination,string item,string indent) {
            var stage = levels[level];
            return stage.Func is null
                ? $"{indent}{destination}={item};"
                : IndentLines(this.FuncAssignStatic(stage.Func,stage.Kind.ToString(),destination,item),indent);
        }
        string Compare(int level,string left,string right) {
            var stage = levels[level];
            var descending = stage.Kind is PipelineStageKind.OrderByDescending or PipelineStageKind.ThenByDescending;
            var (a,b) = descending ? (right,left) : (left,right);
            return stage.Value is not null and not "null"
                ? $"{stage.Value}.Compare({a},{b})"
                : $"global::System.Collections.Generic.Comparer<{KeyType(stage)}>.Default.Compare({a},{b})";
        }
        var bestItemName = $"__pipelineBestItem{this.result}";
        var hasTopName = $"__pipelineHasTop{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        builder.AppendLine($"var {hasTopName}=false;");
        builder.AppendLine($"{itemType} {bestItemName}=default!;");
        for(var level = 0;level<levels.Count;level++) {
            builder.AppendLine($"{KeyType(levels[level])} {BestKey(level)}=default!;");
            if(level>0) {
                builder.AppendLine($"var {HasBestKey(level)}=false;");
            }
        }
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        builder.AppendLine($"    {ScanLoopHeader(indexName,spanName,isReversed)}");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var item = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices,0,orderStageIndex);
        // 最良の要素を item に替える。level より上の段の鍵は呼び出し側で入れる。level 以降は、今の要素で計算済みの鍵を入れ、下の段は未計算にする(eager なら計算する)。
        void Replace(StringBuilder target,int fromLevel,string indent) {
            target.AppendLine($"{indent}{bestItemName}={item};");
            target.AppendLine($"{indent}{BestKey(fromLevel)}={CurrentKey(fromLevel)};");
            if(fromLevel>0) {
                target.AppendLine($"{indent}{HasBestKey(fromLevel)}=true;");
            }
            for(var deeper = fromLevel+1;deeper<levels.Count;deeper++) {
                if(eager) {
                    target.AppendLine(AssignKey(deeper,BestKey(deeper),bestItemName,indent));
                    target.AppendLine($"{indent}{HasBestKey(deeper)}=true;");
                } else {
                    target.AppendLine($"{indent}{HasBestKey(deeper)}=false;");
                }
            }
        }
        // level の段で比べる。同順位なら下の段へ。
        void CompareLevel(StringBuilder target,int level,string indent) {
            if(level>0) {
                target.AppendLine($"{indent}if(!{HasBestKey(level)}) {{");
                target.AppendLine(AssignKey(level,BestKey(level),bestItemName,indent+"    "));
                target.AppendLine($"{indent}    {HasBestKey(level)}=true;");
                target.AppendLine($"{indent}}}");
            }
            target.AppendLine($"{indent}{KeyType(levels[level])} {CurrentKey(level)}=default!;");
            target.AppendLine(AssignKey(level,CurrentKey(level),item,indent));
            var compareName = $"__pipelineCompare{this.result}_{level}";
            target.AppendLine($"{indent}var {compareName}={Compare(level,CurrentKey(level),BestKey(level))};");
            target.AppendLine($"{indent}if({compareName}<0) {{");
            Replace(target,level,indent+"    ");
            if(level+1<levels.Count) {
                target.AppendLine($"{indent}}} else if({compareName}==0) {{");
                CompareLevel(target,level+1,indent+"    ");
            }
            target.AppendLine($"{indent}}}");
        }
        builder.AppendLine($"        if(!{hasTopName}) {{");
        builder.AppendLine($"            {hasTopName}=true;");
        builder.AppendLine($"            {KeyType(levels[0])} {CurrentKey(0)}=default!;");
        builder.AppendLine(AssignKey(0,CurrentKey(0),item,"            "));
        Replace(builder,0,"            ");
        builder.AppendLine("        } else {");
        CompareLevel(builder,0,"            ");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        if(terminalKind==PipelineTerminalKind.First) {
            builder.AppendLine($"if(!{hasTopName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        }
        builder.AppendLine($"if({hasTopName}) {{");
        var afterItem = bestItemName;
        for(var i = runEnd;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind==PipelineStageKind.Cast) {
                var nextItem = $"__pipelineItem{this.result}_{i+1}";
                builder.AppendLine($"    var {nextItem}=({st.OutputType})(object?){afterItem};");
                afterItem=nextItem;
            } else if(st.Kind==PipelineStageKind.Select) {
                var nextItem = $"__pipelineItem{this.result}_{i+1}";
                builder.AppendLine($"    {st.OutputType} {nextItem}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(st.Func!,nameof(PipelineStageKind.Select),nextItem,afterItem),"    "));
                afterItem=nextItem;
            }
        }
        builder.AppendLine($"    {actualVariableName}={afterItem};");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineFirst(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryFirst) {
            return binaryFirst;
        }
        if(this.CanUseDirectSpanPipelineTop1Order(out var orderStageIndex)) {
            return this.RenderDirectSpanPipelineTop1Order(actualVariableName,actualTypeName,orderStageIndex);
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var hasFilter = pipeline.Stages.Any(this.IsDirectSpanFilterStage);
        var isReversed = this.IsPrefixReversed();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var hasDefaultIfEmpty = this.TryGetSingleDefaultIfEmptyStage(out var defaultIfEmptyStage);
        var defaultValue = defaultIfEmptyStage?.Value;
        if(defaultValue is null) {
            defaultValue="default!";
        }
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        if(!hasFilter && sliceIndices.Count == 0 && !isReversed && pipeline.Source is ArrayRoot { DirectArrayExpression: { } arrayExprFirst }) {
            if(prefixPrepends.Count > 0) {
                return $"{actualTypeName} {actualVariableName}={prefixPrepends[0].Value};";
            }
            if(prefixAppends.Count > 0) {
                var sourceItemName = this.SourceItemName();
                return $$"""
{{actualTypeName}} {{actualVariableName}};
if({{arrayExprFirst}}.Length==0) {
    {{actualVariableName}}={{prefixAppends[0].Value}};
} else {
    var {{sourceItemName}}={{arrayExprFirst}}[0];
    {{actualVariableName}}={{sourceItemName}};
}
""".TrimEnd();
            }
        }
        if(!hasFilter) {
            builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
            builder.AppendLine($"    var {spanName}={directSpanExpression};");
            this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
            if(prefixPrepends.Count>0) {
                builder.AppendLine($"    {actualVariableName}={prefixPrepends[0].Value};");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            if(isReversed) {
                if(prefixAppends.Count>0) {
                    builder.AppendLine($"    {actualVariableName}={prefixAppends[prefixAppends.Count-1].Value};");
                    builder.AppendLine("}");
                    return builder.ToString().TrimEnd();
                }
                builder.AppendLine($"    if({spanName}.Length==0) {{");
                if(hasDefaultIfEmpty) {
                    builder.AppendLine($"        {actualVariableName}={defaultValue};");
                } else {
                    builder.AppendLine($"        throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                }
                builder.AppendLine("    } else {");
                var sourceItemName = this.SourceItemName();
                builder.AppendLine($"        var {sourceItemName}={spanName}[{spanName}.Length-1];");
                var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
                builder.AppendLine($"        {actualVariableName}={currentName};");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            builder.AppendLine($"    if({spanName}.Length==0) {{");
            if(prefixAppends.Count>0) {
                builder.AppendLine($"        {actualVariableName}={prefixAppends[0].Value};");
                builder.AppendLine("    } else {");
                var sourceItemName = this.SourceItemName();
                builder.AppendLine($"        var {sourceItemName}={spanName}[0];");
                var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
                builder.AppendLine($"        {actualVariableName}={currentName};");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            if(hasDefaultIfEmpty) {
                builder.AppendLine($"        {actualVariableName}={defaultValue};");
            } else {
                builder.AppendLine($"        throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            }
            builder.AppendLine("    } else {");
            var directItemName = this.SourceItemName();
            builder.AppendLine($"        var {directItemName}={spanName}[0];");
            var directCurrentName = this.AppendDirectSpanPipelineScalarStages(builder,directItemName,"        ",sliceIndices);
            builder.AppendLine($"        {actualVariableName}={directCurrentName};");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        var foundName = $"__pipelineFound{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var loopSourceItemName = this.SourceItemName();
        builder.AppendLine($"var {foundName}=false;");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        if(isReversed) {
            builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
        } else {
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        }
        builder.AppendLine($"        var {loopSourceItemName}={spanName}[{indexName}];");
        var currentLoopName = this.AppendDirectSpanPipelineScalarStages(builder,loopSourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {actualVariableName}={currentLoopName};");
        builder.AppendLine($"        {foundName}=true;");
        builder.AppendLine("        break;");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        if(hasDefaultIfEmpty) {
            builder.AppendLine($"if(!{foundName}) {actualVariableName}={defaultValue};");
        } else {
            builder.AppendLine($"if(!{foundName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        }
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineFirstOrDefault(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryFirstOrDefault) {
            return binaryFirstOrDefault;
        }
        if(this.CanUseDirectSpanPipelineTop1Order(out var orderStageIndex)) {
            return this.RenderDirectSpanPipelineTop1Order(actualVariableName,actualTypeName,orderStageIndex);
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var hasFilter = pipeline.Stages.Any(this.IsDirectSpanFilterStage);
        var isReversed = this.IsPrefixReversed();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var hasDefaultIfEmpty = this.TryGetSingleDefaultIfEmptyStage(out var defaultIfEmptyStage);
        var defaultValue = defaultIfEmptyStage?.Value;
        if(defaultValue is null) {
            defaultValue="default!";
        }
        var builder = new StringBuilder();
        if(hasDefaultIfEmpty) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}={defaultValue};");
        } else {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        }
        if(!hasFilter && sliceIndices.Count == 0 && !isReversed && pipeline.Source is ArrayRoot { DirectArrayExpression: { } arrayExprFod }) {
            if(prefixPrepends.Count > 0) {
                return $"{actualTypeName} {actualVariableName}={prefixPrepends[0].Value};";
            }
            if(prefixAppends.Count > 0) {
                var sourceItemName = this.SourceItemName();
                return $$"""
{{actualTypeName}} {{actualVariableName}};
if({{arrayExprFod}}.Length==0) {
    {{actualVariableName}}={{prefixAppends[0].Value}};
} else {
    var {{sourceItemName}}={{arrayExprFod}}[0];
    {{actualVariableName}}={{sourceItemName}};
}
""".TrimEnd();
            }
        }
        if(!hasFilter) {
            builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
            builder.AppendLine($"    var {spanName}={directSpanExpression};");
            this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
            if(prefixPrepends.Count>0) {
                builder.AppendLine($"    {actualVariableName}={prefixPrepends[0].Value};");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            if(isReversed) {
                if(prefixAppends.Count>0) {
                    builder.AppendLine($"    {actualVariableName}={prefixAppends[prefixAppends.Count-1].Value};");
                    builder.AppendLine("}");
                    return builder.ToString().TrimEnd();
                }
                builder.AppendLine($"    if({spanName}.Length>0) {{");
                var sourceItemName = this.SourceItemName();
                builder.AppendLine($"        var {sourceItemName}={spanName}[{spanName}.Length-1];");
                var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
                builder.AppendLine($"        {actualVariableName}={currentName};");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            builder.AppendLine($"    if({spanName}.Length>0) {{");
            var directItemName = this.SourceItemName();
            builder.AppendLine($"        var {directItemName}={spanName}[0];");
            var directCurrentName = this.AppendDirectSpanPipelineScalarStages(builder,directItemName,"        ",sliceIndices);
            builder.AppendLine($"        {actualVariableName}={directCurrentName};");
            if(prefixAppends.Count>0) {
                builder.AppendLine("    } else {");
                builder.AppendLine($"        {actualVariableName}={prefixAppends[0].Value};");
            } else if(hasDefaultIfEmpty) {
                builder.AppendLine("    } else {");
                builder.AppendLine($"        {actualVariableName}={defaultValue};");
            }
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        var indexName = $"__pipelineIndex{this.result}";
        var loopSourceItemName = this.SourceItemName();
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        if(isReversed) {
            builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
        } else {
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        }
        builder.AppendLine($"        var {loopSourceItemName}={spanName}[{indexName}];");
        var currentLoopName = this.AppendDirectSpanPipelineScalarStages(builder,loopSourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {actualVariableName}={currentLoopName};");
        builder.AppendLine("        break;");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineSum(string actualVariableName,string actualTypeName) {
        if(this.RequiresSumOrderFallback){
            return null;
        }
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binarySum) {
            return binarySum;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var hasDefaultIfEmpty = this.TryGetSingleDefaultIfEmptyStage(out var defaultIfEmptyStage);
        var defaultValue = defaultIfEmptyStage?.Value;
        if(defaultValue is null) {
            defaultValue="default!";
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}={Sum.InitialValue(actualTypeName)};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var prefixIndex=0;
        foreach(var prep in prefixPrepends) {
            var valueName=$"__sumPrefix{this.result}_{prefixIndex++}";
            builder.AppendLine($"    {actualTypeName} {valueName}={prep.Value};");
            builder.AppendLine($"    {Sum.Accumulate(actualTypeName,actualVariableName,valueName)}");
        }
        foreach(var app in prefixAppends) {
            var valueName=$"__sumPrefix{this.result}_{prefixIndex++}";
            builder.AppendLine($"    {actualTypeName} {valueName}={app.Value};");
            builder.AppendLine($"    {Sum.Accumulate(actualTypeName,actualVariableName,valueName)}");
        }
        builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        if(this.SupportsQueryProfile&&pipeline.Stages.Count>0){
            builder.AppendLine("        "+QueryProbeMarkers.TerminalTransfer(QueryProbeMarkers.Stage(pipeline.FragmentIndex,pipeline.Stages.Count-1)));
        }
        builder.AppendLine($"        {Sum.Accumulate(actualTypeName,actualVariableName,currentName)}");
        builder.AppendLine("    }");
        if(hasDefaultIfEmpty) {
            builder.AppendLine($"    if({spanName}.Length==0) {{");
            builder.AppendLine($"        {actualVariableName}={Sum.Addend(actualTypeName,$"({actualTypeName})({defaultValue})")};");
            builder.AppendLine("    }");
        }
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineAverage(string actualVariableName,string actualTypeName) {
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var countName = $"__count{this.result}";
        var sumName = $"__sum{this.result}";
        string accType;
        string zeroLiteral;
        if(actualTypeName=="decimal") {
            accType="decimal";
            zeroLiteral="0m";
        } else {
            accType="double";
            zeroLiteral="0.0";
        }
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        builder.AppendLine($"    long {countName}=0;");
        builder.AppendLine($"    {accType} {sumName}={zeroLiteral};");
        foreach(var prep in prefixPrepends) {
            builder.AppendLine($"    {countName}++;");
            builder.AppendLine($"    {sumName}+={prep.Value};");
        }
        builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {countName}++;");
        builder.AppendLine($"        {sumName}+={currentName};");
        builder.AppendLine("    }");
        foreach(var app in prefixAppends) {
            builder.AppendLine($"    {countName}++;");
            builder.AppendLine($"    {sumName}+={app.Value};");
        }
        builder.AppendLine($"    if({countName}==0) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        builder.AppendLine($"    {actualVariableName}=({actualTypeName})({sumName}/{countName});");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineMinMax(string actualVariableName,string actualTypeName,bool isMax) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryMinMax) {
            return binaryMinMax;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var hasValueName = $"__hasValue{this.result}";
        var valName = $"__val{this.result}";
        var compOp = "<0";
        if(isMax) {
            compOp=">0";
        }
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        builder.AppendLine($"    var {hasValueName}=false;");
        builder.AppendLine($"    {actualTypeName} {valName}=default!;");
        builder.AppendLine($"    var __comparer{this.result}=global::System.Collections.Generic.Comparer<{actualTypeName}>.Default;");
        for(var __pIdx=0;__pIdx<prefixPrepends.Count;__pIdx++){
            var __prep=prefixPrepends[__pIdx];
            var __prepItemName=$"__prepItem{this.result}_{__pIdx}";
            builder.AppendLine($"    var {__prepItemName}={__prep.Value};");
            builder.AppendLine($"    if((object?){__prepItemName} is not null) {{\r\n        if(!{hasValueName}) {{\r\n            {valName}={__prepItemName};\r\n            {hasValueName}=true;\r\n        }} else if(__comparer{this.result}.Compare({__prepItemName},{valName}){compOp}) {{\r\n            {valName}={__prepItemName};\r\n        }}\r\n    }}");
        }
        builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        if((object?){currentName} is null) continue;");
        builder.AppendLine($"        if(!{hasValueName}) {{");
        builder.AppendLine($"            {valName}={currentName};");
        builder.AppendLine($"            {hasValueName}=true;");
        builder.AppendLine($"        }} else if(__comparer{this.result}.Compare({currentName},{valName}){compOp}) {{");
        builder.AppendLine($"            {valName}={currentName};");
        builder.AppendLine($"        }}");
        builder.AppendLine("    }");
        for(var __aIdx=0;__aIdx<prefixAppends.Count;__aIdx++){
            var __app=prefixAppends[__aIdx];
            var __appItemName=$"__appItem{this.result}_{__aIdx}";
            builder.AppendLine($"    var {__appItemName}={__app.Value};");
            builder.AppendLine($"    if((object?){__appItemName} is not null) {{\r\n        if(!{hasValueName}) {{\r\n            {valName}={__appItemName};\r\n            {hasValueName}=true;\r\n        }} else if(__comparer{this.result}.Compare({__appItemName},{valName}){compOp}) {{\r\n            {valName}={__appItemName};\r\n        }}\r\n    }}");
        }
        builder.AppendLine($"    if(!{hasValueName}) {{");
        builder.AppendLine($"        if((object?)default({actualTypeName}) is not null) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        builder.AppendLine($"    }}");
        builder.AppendLine($"    {actualVariableName}={valName};");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineElementAt(string actualVariableName,string actualTypeName,bool orDefault) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryElementAt) {
            return binaryElementAt;
        }
        if(pipeline.Stages.Any(static s => s.Kind is PipelineStageKind.Prepend or PipelineStageKind.Append)) {
            return null;
        }
        var seenFilter = false;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var stage = pipeline.Stages[i];
            if(this.IsDirectSpanFilterStage(stage)) {
                seenFilter=true;
            } else if(seenFilter&&stage.Kind==PipelineStageKind.Reverse) {
                return null;
            } else {
            }
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var isReversed = this.IsPrefixReversed();
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var countName = $"__count{this.result}";
        var foundVar = $"__found{this.result}";
        var targetIndexVar = $"__targetIndex{this.result}";
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        builder.AppendLine($"var {targetIndexVar}={terminalValue};");
        builder.AppendLine($"if({targetIndexVar}>=0) {{");
        builder.AppendLine($"    using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"        var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"        ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"        ",sliceIndices);
        if(!seenFilter) {
            var actualIdx = isReversed ? $"({spanName}.Length-1-{targetIndexVar})" : targetIndexVar;
            builder.AppendLine($"        if((uint)({actualIdx})<(uint){spanName}.Length) {{");
            builder.AppendLine($"            var {sourceItemName}={spanName}[{actualIdx}];");
            var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"            ",sliceIndices);
            builder.AppendLine($"            {actualVariableName}={currentName};");
            if(!orDefault) {
                builder.AppendLine($"        }} else {{");
                builder.AppendLine($"            throw new global::System.ArgumentOutOfRangeException(\"index\");");
            }
            builder.AppendLine($"        }}");
        } else {
            builder.AppendLine($"        var {countName}=0;");
            builder.AppendLine($"        var {foundVar}=false;");
            if(isReversed) {
                builder.AppendLine($"        for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
            } else {
                builder.AppendLine($"        for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            }
            builder.AppendLine($"            var {sourceItemName}={spanName}[{indexName}];");
            var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"            ",sliceIndices);
            builder.AppendLine($"            if({countName}=={targetIndexVar}) {{");
            builder.AppendLine($"                {actualVariableName}={currentName};");
            builder.AppendLine($"                {foundVar}=true;");
            builder.AppendLine($"                break;");
            builder.AppendLine($"            }}");
            builder.AppendLine($"            {countName}++;");
            builder.AppendLine($"        }}");
            if(!orDefault) {
                builder.AppendLine($"        if(!{foundVar}) throw new global::System.ArgumentOutOfRangeException(\"index\");");
            }
        }
        builder.AppendLine($"    }}");
        builder.AppendLine($"}} else {{");
        if(!orDefault) {
            builder.AppendLine($"    throw new global::System.ArgumentOutOfRangeException(\"index\");");
        } else {
            builder.AppendLine($"    {actualVariableName}=default!;");
        }
        builder.AppendLine($"}}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineMinMaxBy(string actualVariableName,string actualTypeName,bool isMax) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryMinMaxBy) {
            return binaryMinMaxBy;
        }
        if(func1 is null) {
            return null;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var keyType = func1.ReturnTypeName;
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var hasValueName = $"__hasValue{this.result}";
        var bestItemName = $"__bestItem{this.result}";
        var bestKeyName = $"__bestKey{this.result}";
        var currentKeyName = $"__currentKey{this.result}";
        var compOp = "<0";
        if(isMax) {
            compOp=">0";
        }
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        builder.AppendLine($"    var {hasValueName}=false;");
        builder.AppendLine($"    {actualTypeName} {bestItemName}=default!;");
        builder.AppendLine($"    {keyType} {bestKeyName}=default!;");
        builder.AppendLine($"    var __comparer{this.result}=global::System.Collections.Generic.Comparer<{keyType}>.Default;");
        for(var __pIdx=0;__pIdx<prefixPrepends.Count;__pIdx++){
            var __prep=prefixPrepends[__pIdx];
            var __prepItemName=$"__prepItem{this.result}_{__pIdx}";
            var __prepKeyName=$"__prepKey{this.result}_{__pIdx}";
            builder.AppendLine($"    var {__prepItemName}={__prep.Value};");
            builder.AppendLine($"    {keyType} {__prepKeyName}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"keySelector",__prepKeyName,__prepItemName),"    "));
            builder.AppendLine($"    if(!{hasValueName}) {{\r\n        {bestItemName}={__prepItemName};\r\n        {bestKeyName}={__prepKeyName};\r\n        {hasValueName}=true;\r\n    }} else if(__comparer{this.result}.Compare({__prepKeyName},{bestKeyName}){compOp}) {{\r\n        {bestItemName}={__prepItemName};\r\n        {bestKeyName}={__prepKeyName};\r\n    }}");
        }
        builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {keyType} {currentKeyName}=default!;");
        builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"keySelector",currentKeyName,currentName),"        "));
        builder.AppendLine($"        if(!{hasValueName}) {{");
        builder.AppendLine($"            {bestItemName}={currentName};");
        builder.AppendLine($"            {bestKeyName}={currentKeyName};");
        builder.AppendLine($"            {hasValueName}=true;");
        builder.AppendLine($"        }} else if(__comparer{this.result}.Compare({currentKeyName},{bestKeyName}){compOp}) {{");
        builder.AppendLine($"            {bestItemName}={currentName};");
        builder.AppendLine($"            {bestKeyName}={currentKeyName};");
        builder.AppendLine($"        }}");
        builder.AppendLine("    }");
        for(var __aIdx=0;__aIdx<prefixAppends.Count;__aIdx++){
            var __app=prefixAppends[__aIdx];
            var __appItemName=$"__appItem{this.result}_{__aIdx}";
            var __appKeyName=$"__appKey{this.result}_{__aIdx}";
            builder.AppendLine($"    var {__appItemName}={__app.Value};");
            builder.AppendLine($"    {keyType} {__appKeyName}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"keySelector",__appKeyName,__appItemName),"    "));
            builder.AppendLine($"    if(!{hasValueName}) {{\r\n        {bestItemName}={__appItemName};\r\n        {bestKeyName}={__appKeyName};\r\n        {hasValueName}=true;\r\n    }} else if(__comparer{this.result}.Compare({__appKeyName},{bestKeyName}){compOp}) {{\r\n        {bestItemName}={__appItemName};\r\n        {bestKeyName}={__appKeyName};\r\n    }}");
        }
        builder.AppendLine($"    if(!{hasValueName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        builder.AppendLine($"    {actualVariableName}={bestItemName};");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineAggregate(string actualVariableName,string actualTypeName) {
        if(func1 is null) {
            return null;
        }
        var isReversed = this.IsPipelineReversed();
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var accType = func1.ReturnTypeName;
        var hasSeed = terminalValue is not null;
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var hasValueName = $"__hasValue{this.result}";
        var accName = $"__acc{this.result}";
        var nextAccName = $"__nextAcc{this.result}";
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        if(hasSeed) {
            builder.AppendLine($"    {accType} {accName}={terminalValue};");
            builder.AppendLine($"    {accType} {nextAccName}=default!;");
        } else {
            builder.AppendLine($"    var {hasValueName}=false;");
            builder.AppendLine($"    {accType} {accName}=default!;");
            builder.AppendLine($"    {accType} {nextAccName}=default!;");
        }
        void AppendAggregateStep(string itemExpr, string indent) {
            if(hasSeed) {
                builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"func",nextAccName,accName,itemExpr),indent));
                builder.AppendLine($"{indent}{accName}={nextAccName};");
            } else {
                builder.AppendLine($"{indent}if(!{hasValueName}) {{");
                builder.AppendLine($"{indent}    {accName}=({accType})(object?){itemExpr}!;");
                builder.AppendLine($"{indent}    {hasValueName}=true;");
                builder.AppendLine($"{indent}}} else {{");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"func",nextAccName,accName,itemExpr),$"{indent}    "));
                builder.AppendLine($"{indent}    {accName}={nextAccName};");
                builder.AppendLine($"{indent}}}");
            }
        }
        if(isReversed) {
            for(var i = prefixAppends.Count - 1; i >= 0; i--) {
                AppendAggregateStep(prefixAppends[i].Value!, "    ");
            }
            builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
            var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
            AppendAggregateStep(currentName, "        ");
            builder.AppendLine("    }");
            for(var i = prefixPrepends.Count - 1; i >= 0; i--) {
                AppendAggregateStep(prefixPrepends[i].Value!, "    ");
            }
        } else {
            foreach(var prep in prefixPrepends) {
                AppendAggregateStep(prep.Value!, "    ");
            }
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
            var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
            AppendAggregateStep(currentName, "        ");
            builder.AppendLine("    }");
            foreach(var app in prefixAppends) {
                AppendAggregateStep(app.Value!, "    ");
            }
        }
        if(!hasSeed) {
            builder.AppendLine($"    if(!{hasValueName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        }
        if(func2 is not null) {
            builder.AppendLine($"    {actualTypeName} __finalResult{this.result}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(func2,"resultSelector",$"__finalResult{this.result}",accName),"    "));
            builder.AppendLine($"    {actualVariableName}=__finalResult{this.result};");
        } else {
            builder.AppendLine($"    {actualVariableName}={accName};");
        }
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private bool CanUseDirectSpanPipelineDefaultIfEmpty(out PipelineStage defaultIfEmptyStage) {
        defaultIfEmptyStage=null!;
        if(!this.TryGetSingleDefaultIfEmptyStage(out var st)||st is null) {
            return false;
        }
        defaultIfEmptyStage=st;
        // 既定値は DefaultIfEmpty より後ろの段だけを通る。描画は全ての段を既定値にも掛けるので、DefaultIfEmpty が先頭のときに限る
        // (Select の後ろの DefaultIfEmpty の既定値に Select を掛けてしまうと結果がずれる)。
        if(pipeline.Stages.Count==0||pipeline.Stages[0].Kind!=PipelineStageKind.DefaultIfEmpty) {
            return false;
        }
        foreach(var stage in pipeline.Stages) {
            if(stage.Kind is PipelineStageKind.DefaultIfEmpty or PipelineStageKind.AsEnumerable or PipelineStageKind.Cast) {
                continue;
            }
            if(stage.Kind==PipelineStageKind.Select&&!stage.UsesIndex&&stage.Func is { } func&&CanUseDirectSpanPipelineFunc(func)) {
                continue;
            }
            return false;
        }
        return true;
    }

    private string? RenderDirectSpanPipelineDefaultIfEmptyToList(string actualVariableName,string actualTypeName) {
        if(!this.CanUseDirectSpanPipelineDefaultIfEmpty(out var defaultIfEmptyStage)) {
            return null;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        string sourceExpression;
        try {
            sourceExpression=pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        var directSpanExpression = pipeline.Source.GetDirectSpanExpression(sourceName)??string.Empty;
        if(directSpanExpression.Length==0) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var defaultValue = defaultIfEmptyStage.Value??"default!";
        var hasAfterStages = pipeline.Stages.Any(static s => s.Kind==PipelineStageKind.Select);
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        builder.AppendLine($"    if({spanName}.Length==0) {{");
        if(hasAfterStages) {
            builder.AppendLine($"        {pipeline.Source.ElementType} {sourceItemName}={defaultValue};");
            var mappedDefault = this.AppendDirectSpanPipelineStages(builder,sourceItemName,"        ");
            builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}> {{ {mappedDefault} }};");
        } else {
            builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}> {{ {defaultValue} }};");
        }
        builder.AppendLine("    } else {");
        builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({spanName}.Length);");
        builder.AppendLine($"        global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{spanName}.Length);");
        builder.AppendLine($"        var __destSpan=global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName});");
        if(!hasAfterStages) {
            builder.AppendLine($"        {spanName}.CopyTo(__destSpan);");
        } else {
            builder.AppendLine($"        for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            builder.AppendLine($"            var {sourceItemName}={spanName}[{indexName}];");
            var currentName = this.AppendDirectSpanPipelineStages(builder,sourceItemName,"            ");
            builder.AppendLine($"            __destSpan[{indexName}]={currentName};");
            builder.AppendLine("        }");
        }
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineDefaultIfEmptyToArray(string actualVariableName,string actualTypeName) {
        if(!this.CanUseDirectSpanPipelineDefaultIfEmpty(out var defaultIfEmptyStage)) {
            return null;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        string sourceExpression;
        try {
            sourceExpression=pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        var directSpanExpression = pipeline.Source.GetDirectSpanExpression(sourceName)??string.Empty;
        if(directSpanExpression.Length==0) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var defaultValue = defaultIfEmptyStage.Value??"default!";
        var hasAfterStages = pipeline.Stages.Any(static s => s.Kind==PipelineStageKind.Select);
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        builder.AppendLine($"    if({spanName}.Length==0) {{");
        if(hasAfterStages) {
            builder.AppendLine($"        {pipeline.Source.ElementType} {sourceItemName}={defaultValue};");
            var mappedDefault = this.AppendDirectSpanPipelineStages(builder,sourceItemName,"        ");
            builder.AppendLine($"        {actualVariableName}=new {pipeline.ElementType}[] {{ {mappedDefault} }};");
        } else {
            builder.AppendLine($"        {actualVariableName}=new {pipeline.ElementType}[] {{ {defaultValue} }};");
        }
        builder.AppendLine("    } else {");
        builder.AppendLine($"        {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({spanName}.Length);");
        if(!hasAfterStages) {
            builder.AppendLine($"        {spanName}.CopyTo(global::System.MemoryExtensions.AsSpan({actualVariableName}));");
        } else {
            builder.AppendLine($"        for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            builder.AppendLine($"            var {sourceItemName}={spanName}[{indexName}];");
            var currentName = this.AppendDirectSpanPipelineStages(builder,sourceItemName,"            ");
            builder.AppendLine($"            {actualVariableName}[{indexName}]={currentName};");
            builder.AppendLine("        }");
        }
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineToList(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryList) {
            return binaryList;
        }
        if(this.RenderDirectSpanPipelineDefaultIfEmptyToList(actualVariableName,actualTypeName) is { } defaultIfEmptyList) {
            return defaultIfEmptyList;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetup(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var destinationName = $"__pipelineDestination{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        // Direct span pipeline copy avoids runtime TryCopyTo for count-preserving chains.
        // Example: `int[] src; src.Select(static x=>x+1).ToArray()` emits
        // `var __pipelineSpan=__pipelineSrc.GetSpan();` and fills the destination by index.
        // IEnumerable<T>, Tsavorite, and Persisted roots have no direct span expression, so
        // they keep the runtime fallback or backend-native scan path.
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        builder.AppendLine($"    {actualVariableName}=new({spanName}.Length);");
        builder.AppendLine($"    global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{spanName}.Length);");
        builder.AppendLine($"    var {destinationName}=global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName});");
        builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineStages(builder,sourceItemName,"        ");
        builder.AppendLine($"        {destinationName}[{indexName}]={currentName};");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private bool CanUseDirectSpanPipelineOrder(out int orderStageIndex){
        return this.CanUseDirectSpanPipelineOrder(out orderStageIndex, out _, out _, out _);
    }

    private bool CanUseDirectSpanPipelineOrder(out int orderStageIndex, out List<PipelineStage> orderStages, out int takeStageIndex, out string? takeCountExpr){
        orderStageIndex=-1;
        orderStages=new List<PipelineStage>();
        takeStageIndex=-1;
        takeCountExpr=null;
        if(terminalKind is not (PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList)){
            return false;
        }
        for(var i=0;i<pipeline.Stages.Count;i++){
            var stage=pipeline.Stages[i];
            if(stage.Kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending){
                orderStageIndex=i;
                break;
            }
        }
        if(orderStageIndex<0){
            return false;
        }

        // OrderBy谿ｵ縺ｮ蜿朱寔
        for(var i=orderStageIndex;i<pipeline.Stages.Count;i++){
            var stage=pipeline.Stages[i];
            if(i==orderStageIndex){
                if(stage.UsesIndex||(stage.Func is { } func&&!CanUseDirectSpanPipelineFunc(func))){
                    return false;
                }
                orderStages.Add(stage);
            }else if(stage.Kind is PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending){
                if(stage.UsesIndex||(stage.Func is { } func&&!CanUseDirectSpanPipelineFunc(func))){
                    return false;
                }
                orderStages.Add(stage);
            }else{
                break;
            }
        }
        if(orderStages.Count < 1 || orderStages.Count > 2){
            return false;
        }

        // 蠕梧ｮｵ縺ｮTake縺ｾ縺溘・Select/Cast遲峨・讀懷・
        var afterOrderIndex = orderStageIndex + orderStages.Count;
        for(var i=afterOrderIndex;i<pipeline.Stages.Count;i++){
            var stage=pipeline.Stages[i];
            if(stage.Kind==PipelineStageKind.Take){
                if(takeStageIndex>=0||stage.UsesIndex||stage.Value is null){
                    return false;
                }
                takeStageIndex=i;
                takeCountExpr=stage.Value;
            }else if(stage.Kind is PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable){
                if(stage.Kind==PipelineStageKind.Select){
                    if(stage.UsesIndex||stage.Func is not { } selectFunc||!CanUseDirectSpanPipelineFunc(selectFunc)){
                        return false;
                    }
                }
            }else{
                return false;
            }
        }

        // 蜑肴ｮｵ繧ｹ繝・・繧ｸ縺ｮ讀懆ｨｼ
        for(var i=0;i<orderStageIndex;i++){
            var stage=pipeline.Stages[i];
            if(stage.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast){
                continue;
            }
            if(takeCountExpr is not null && stage.Kind is PipelineStageKind.Where or PipelineStageKind.Select){
                if(stage.UsesIndex||stage.Func is not { } func||!CanUseDirectSpanPipelineFunc(func)){
                    return false;
                }
                continue;
            }
            return false;
        }
        return true;
    }

    private string? RenderDirectSpanPipelineOrderTopK(string actualVariableName, string actualTypeName, int orderStageIndex, List<PipelineStage> orderStages, int takeStageIndex, string takeCountExpr) {
        var sourceName = $"__pipelineSrc{this.result}";
        string sourceExpression;
        string directSpanExpression;
        try {
            sourceExpression = pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        directSpanExpression = pipeline.Source.GetDirectSpanExpression(sourceName) ?? string.Empty;
        if(directSpanExpression.Length == 0) {
            return null;
        }

        var primaryOrder = orderStages[0];
        var isDescending1 = primaryOrder.Kind == PipelineStageKind.OrderByDescending;
        var orderInputType = primaryOrder.InputType ?? pipeline.ElementType;
        var keyType1 = primaryOrder.KeyType ?? primaryOrder.Func?.ReturnTypeName ?? orderInputType;

        var hasSecondary = orderStages.Count > 1;
        var secondaryOrder = hasSecondary ? orderStages[1] : null;
        var isDescending2 = secondaryOrder?.Kind == PipelineStageKind.ThenByDescending;
        var keyType2 = secondaryOrder is not null ? (secondaryOrder.KeyType ?? secondaryOrder.Func?.ReturnTypeName ?? orderInputType) : "int";

        var hasPrefixStages = orderStageIndex > 0;
        bool isOrderInputUnmanaged = orderInputType is "int" or "global::System.Int32" or "long" or "global::System.Int64"
            or "float" or "global::System.Single" or "double" or "global::System.Double"
            or "decimal" or "global::System.Decimal"
            or "byte" or "global::System.Byte" or "sbyte" or "global::System.SByte"
            or "short" or "global::System.Int16" or "ushort" or "global::System.UInt16"
            or "uint" or "global::System.UInt32" or "ulong" or "global::System.UInt64"
            or "bool" or "global::System.Boolean" or "char" or "global::System.Char";

        var spanName = $"__pipelineSpan{this.result}";
        var iName = $"__pipelineI{this.result}";
        var kName = $"__topK{this.result}";
        var countName = $"__topKCount{this.result}";
        var indicesName = $"__topIndices{this.result}";
        var valuesName = $"__topValues{this.result}";
        var pKeysName = $"__topPKeys{this.result}";
        var sKeysName = $"__topSKeys{this.result}";
        var posName = $"__pos{this.result}";
        var rawItemVar = $"__rawItem{this.result}";
        var pkeyVar = $"__pkey{this.result}";
        var skeyVar = $"__skey{this.result}";
        var takeMarker=PlanSourceLocation.PipelineStageMarker(pipeline.FragmentIndex,takeStageIndex);
        var primaryMarker=PlanSourceLocation.PipelineStageMarker(pipeline.FragmentIndex,orderStageIndex);
        // 複数のキーで整列する場合、最後のキーのノードが一つの選別処理を代表する。
        var topKOrderIndex=orderStageIndex+orderStages.Count-1;
        var topKOrderMarker=QueryProbeMarkers.Stage(pipeline.FragmentIndex,topKOrderIndex);

        var builder = new StringBuilder();
        builder.AppendLine(QueryProbeMarkers.DirectSpanTopK);
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        builder.AppendLine($"    /*{takeMarker}:begin*/");
        builder.AppendLine($"    var __takeCap{this.result}={takeCountExpr};");
        builder.AppendLine($"    /*{takeMarker}:end*/");
        builder.AppendLine($"    if({spanName}.Length==0 || __takeCap{this.result}<=0) {{");
        if(terminalKind == PipelineTerminalKind.ToArray) {
            builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
        } else {
            builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>();");
        }
        builder.AppendLine("    } else {");
        builder.AppendLine($"        var {kName}=global::System.Math.Min(__takeCap{this.result},{spanName}.Length);");
        builder.AppendLine($"        global::System.Span<int> {indicesName}={kName}<=64 ? stackalloc int[64] : new int[{kName}];");
        if(hasPrefixStages) {
            if(isOrderInputUnmanaged) {
                builder.AppendLine($"        global::System.Span<{orderInputType}> {valuesName}={kName}<=64 ? stackalloc {orderInputType}[64] : new {orderInputType}[{kName}];");
            } else {
                builder.AppendLine($"        global::System.Span<{orderInputType}> {valuesName}=new {orderInputType}[{kName}];");
            }
        }
        builder.AppendLine($"        global::System.Span<{keyType1}> {pKeysName}={kName}<=64 ? stackalloc {keyType1}[64] : new {keyType1}[{kName}];");
        if(hasSecondary) {
            builder.AppendLine($"        global::System.Span<{keyType2}> {sKeysName}={kName}<=64 ? stackalloc {keyType2}[64] : new {keyType2}[{kName}];");
        }
        builder.AppendLine($"        var {countName}=0;");
        builder.AppendLine($"        for(var {iName}=0;{iName}<{spanName}.Length;{iName}++) {{");
        builder.AppendLine($"            ref readonly var {rawItemVar}=ref {spanName}[{iName}];");

        // orderStageIndex 繧医ｊ蜑阪・繧ｹ繝・・繧ｸ・・here, Select, Cast遲会ｼ峨ｒ繧､繝ｳ繝ｩ繧､繝ｳ螻暮幕
        var currentItemVar = rawItemVar;
        for(var stageIdx = 0; stageIdx < orderStageIndex; stageIdx++) {
            var stage = pipeline.Stages[stageIdx];
            switch(stage.Kind) {
                case PipelineStageKind.AsEnumerable:
                    break;
                case PipelineStageKind.Cast: {
                    var nextName = $"__pipelineItem{this.result}_{stageIdx+1}";
                    builder.AppendLine($"            var {nextName}=({stage.OutputType})(object?){currentItemVar};");
                    currentItemVar = nextName;
                    break;
                }
                case PipelineStageKind.Where: {
                    var condName = $"__pipelineCond{this.result}_{stageIdx+1}";
                    builder.AppendLine("            "+QueryProbeMarkers.Flow(QueryProbeMarkers.Stage(pipeline.FragmentIndex,stageIdx),false));
                    builder.AppendLine($"            bool {condName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Where),condName,currentItemVar),"            "));
                    builder.AppendLine("            "+QueryProbeMarkers.ObserveWhereValue(currentItemVar));
                    builder.AppendLine($"            if(!{PlanConditionMarker(stage.Func!)}{condName}) continue;");
                    break;
                }
                case PipelineStageKind.Select: {
                    var nextName = $"__pipelineItem{this.result}_{stageIdx+1}";
                    builder.AppendLine($"            {stage.OutputType} {nextName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Select),nextName,currentItemVar),"            "));
                    currentItemVar = nextName;
                    break;
                }
            }
        }

        var previousFilter=topKOrderIndex==orderStageIndex&&orderStageIndex>0
            &&pipeline.Stages[orderStageIndex-1].Kind==PipelineStageKind.Where
            ?QueryProbeMarkers.Stage(pipeline.FragmentIndex,orderStageIndex-1):null;
        builder.AppendLine("            "+QueryProbeMarkers.Flow(topKOrderMarker,false,previousFilter));
        builder.AppendLine($"            /*{primaryMarker}:begin*/");
        builder.AppendLine($"            {keyType1} {pkeyVar}=default!;");
        if(primaryOrder.Func is null) {
            builder.AppendLine($"            {pkeyVar}={currentItemVar};");
        } else {
            builder.AppendLine(IndentLines(this.FuncAssignStatic(primaryOrder.Func,"OrderBy",pkeyVar,currentItemVar),"            "));
        }
        builder.AppendLine($"            /*{primaryMarker}:end*/");
        if(hasSecondary) {
            var secondaryMarker=PlanSourceLocation.PipelineStageMarker(pipeline.FragmentIndex,orderStageIndex+1);
            builder.AppendLine($"            /*{secondaryMarker}:begin*/");
            builder.AppendLine($"            {keyType2} {skeyVar}=default!;");
            if(secondaryOrder!.Func is null) {
                builder.AppendLine($"            {skeyVar}={currentItemVar};");
            } else {
                builder.AppendLine(IndentLines(this.FuncAssignStatic(secondaryOrder.Func,"ThenBy",skeyVar,currentItemVar),"            "));
            }
            builder.AppendLine($"            /*{secondaryMarker}:end*/");
        }

        string CompExpr(string curPk, string curSk, string targetPk, string targetSk, string targetIdx) {
            var cmpP = isDescending1 ? $"{targetPk}.CompareTo({curPk})" : $"{curPk}.CompareTo({targetPk})";
            if(!hasSecondary) {
                return $"({cmpP}<0 || ({cmpP}==0 && {iName}<{targetIdx}))";
            }
            var cmpS = isDescending2 ? $"{targetSk}.CompareTo({curSk})" : $"{curSk}.CompareTo({targetSk})";
            return $"({cmpP}<0 || ({cmpP}==0 && ({cmpS}<0 || ({cmpS}==0 && {iName}<{targetIdx}))))";
        }

        string IsWorseOrEqualExpr(string curPk, string curSk, string targetPk, string targetSk, string targetIdx) {
            var cmpP = isDescending1 ? $"{targetPk}.CompareTo({curPk})" : $"{curPk}.CompareTo({targetPk})";
            if(!hasSecondary) {
                return $"({cmpP}>0 || ({cmpP}==0 && {iName}>={targetIdx}))";
            }
            var cmpS = isDescending2 ? $"{targetSk}.CompareTo({curSk})" : $"{curSk}.CompareTo({targetSk})";
            return $"({cmpP}>0 || ({cmpP}==0 && ({cmpS}>0 || ({cmpS}==0 && {iName}>={targetIdx}))))";
        }

        builder.AppendLine($"            if({countName}<{kName}) {{");
        builder.AppendLine($"                int {posName}={countName};");
        builder.AppendLine($"                while({posName}>0 && {CompExpr(pkeyVar, skeyVar, $"{pKeysName}[{posName}-1]", hasSecondary ? $"{sKeysName}[{posName}-1]" : "0", $"{indicesName}[{posName}-1]")}) {{");
        builder.AppendLine($"                    {indicesName}[{posName}]={indicesName}[{posName}-1];");
        if(hasPrefixStages) {
            builder.AppendLine($"                    {valuesName}[{posName}]={valuesName}[{posName}-1];");
        }
        builder.AppendLine($"                    {pKeysName}[{posName}]={pKeysName}[{posName}-1];");
        if(hasSecondary) {
            builder.AppendLine($"                    {sKeysName}[{posName}]={sKeysName}[{posName}-1];");
        }
        builder.AppendLine($"                    {posName}--;");
        builder.AppendLine("                }");
        builder.AppendLine($"                {indicesName}[{posName}]={iName};");
        if(hasPrefixStages) {
            builder.AppendLine($"                {valuesName}[{posName}]={currentItemVar};");
        }
        builder.AppendLine($"                {pKeysName}[{posName}]={pkeyVar};");
        if(hasSecondary) {
            builder.AppendLine($"                {sKeysName}[{posName}]={skeyVar};");
        }
        builder.AppendLine($"                {countName}++;");
        builder.AppendLine("            } else {");
        builder.AppendLine($"                if({IsWorseOrEqualExpr(pkeyVar, skeyVar, $"{pKeysName}[{kName}-1]", hasSecondary ? $"{sKeysName}[{kName}-1]" : "0", $"{indicesName}[{kName}-1]")}) continue;");
        builder.AppendLine($"                int {posName}={kName}-1;");
        builder.AppendLine($"                while({posName}>0 && {CompExpr(pkeyVar, skeyVar, $"{pKeysName}[{posName}-1]", hasSecondary ? $"{sKeysName}[{posName}-1]" : "0", $"{indicesName}[{posName}-1]")}) {{");
        builder.AppendLine($"                    {indicesName}[{posName}]={indicesName}[{posName}-1];");
        if(hasPrefixStages) {
            builder.AppendLine($"                    {valuesName}[{posName}]={valuesName}[{posName}-1];");
        }
        builder.AppendLine($"                    {pKeysName}[{posName}]={pKeysName}[{posName}-1];");
        if(hasSecondary) {
            builder.AppendLine($"                    {sKeysName}[{posName}]={sKeysName}[{posName}-1];");
        }
        builder.AppendLine($"                    {posName}--;");
        builder.AppendLine("                }");
        builder.AppendLine($"                {indicesName}[{posName}]={iName};");
        if(hasPrefixStages) {
            builder.AppendLine($"                {valuesName}[{posName}]={currentItemVar};");
        }
        builder.AppendLine($"                {pKeysName}[{posName}]={pkeyVar};");
        if(hasSecondary) {
            builder.AppendLine($"                {sKeysName}[{posName}]={skeyVar};");
        }
        builder.AppendLine("            }");
        builder.AppendLine("        }");

        var afterOrderIndex=topKOrderIndex+1;
        var storeMarker=PlanSourceLocation.PipelineTerminalMarker(this.FragmentIndex);
        var lastStageMarker=QueryProbeMarkers.Stage(pipeline.FragmentIndex,pipeline.Stages.Count-1);
        if(terminalKind == PipelineTerminalKind.ToArray) {
            builder.AppendLine($"        if({countName}==0) {{");
            builder.AppendLine($"            {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            builder.AppendLine($"        }} else {{");
            builder.AppendLine($"            {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countName});");
            builder.AppendLine($"            for(var {iName}=0;{iName}<{countName};{iName}++) {{");
            if(hasPrefixStages) {
                builder.AppendLine($"                var __valItem{this.result}={valuesName}[{iName}];");
                var afterName = this.AppendDirectSpanPipelineStages(builder, $"__valItem{this.result}", "                ", afterOrderIndex, topKOrderIndex);
                AppendResultStore("                ",$"{actualVariableName}[{iName}]={afterName};");
            } else {
                builder.AppendLine($"                var __sortedIdx{this.result}={indicesName}[{iName}];");
                builder.AppendLine($"                var __itemOut{this.result}={spanName}[__sortedIdx{this.result}];");
                var afterName = this.AppendDirectSpanPipelineStages(builder, $"__itemOut{this.result}", "                ", afterOrderIndex, topKOrderIndex);
                AppendResultStore("                ",$"{actualVariableName}[{iName}]={afterName};");
            }
            builder.AppendLine($"            }}");
            builder.AppendLine($"        }}");
        } else {
            builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({countName});");
            builder.AppendLine($"        for(var {iName}=0;{iName}<{countName};{iName}++) {{");
            if(hasPrefixStages) {
                builder.AppendLine($"            var __valItem{this.result}={valuesName}[{iName}];");
                var afterName = this.AppendDirectSpanPipelineStages(builder, $"__valItem{this.result}", "            ", afterOrderIndex, topKOrderIndex);
                AppendResultStore("            ",$"{actualVariableName}.Add({afterName});");
            } else {
                builder.AppendLine($"            var __sortedIdx{this.result}={indicesName}[{iName}];");
                builder.AppendLine($"            var __itemOut{this.result}={spanName}[__sortedIdx{this.result}];");
                var afterName = this.AppendDirectSpanPipelineStages(builder, $"__itemOut{this.result}", "            ", afterOrderIndex, topKOrderIndex);
                AppendResultStore("            ",$"{actualVariableName}.Add({afterName});");
            }
            builder.AppendLine($"        }}");
        }
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();

        void AppendResultStore(string indent,string statement){
            builder.AppendLine($"{indent}/*{storeMarker}:begin*/");
            builder.AppendLine(indent+QueryProbeMarkers.MaterializationStore(lastStageMarker));
            builder.AppendLine(indent+statement);
            builder.AppendLine($"{indent}/*{storeMarker}:end*/");
        }
    }

    private bool CanUseGroupByAggregateWithOrder(out int groupByIndex,out int orderStageIndex,out int takeStageIndex){
        groupByIndex=-1;
        orderStageIndex=-1;
        takeStageIndex=-1;
        if(terminalKind is not (PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList)){
            return false;
        }
        for(var i=0;i<pipeline.Stages.Count;i++){
            if(pipeline.Stages[i].Kind==PipelineStageKind.GroupBy){
                if(groupByIndex>=0){
                    return false;
                }
                groupByIndex=i;
            }
        }
        if(groupByIndex<0){
            return false;
        }
        var stage=pipeline.Stages[groupByIndex];
        if(stage.AggregatePlan is null||stage.Func is null){
            return false;
        }
        for(var i=0;i<groupByIndex;i++){
            var st=pipeline.Stages[i];
            if(st.Kind is not (PipelineStageKind.Where or PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)
                ||st.UsesIndex
                ||(st.Func is not null&&!CanUseDirectSpanPipelineFunc(st.Func))){
                return false;
            }
        }
        for(var i=groupByIndex+1;i<pipeline.Stages.Count;i++){
            var st=pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending){
                if(orderStageIndex>=0||st.UsesIndex||(st.Func is not null&&!CanUseDirectSpanPipelineFunc(st.Func))){
                    return false;
                }
                orderStageIndex=i;
            }else if(st.Kind==PipelineStageKind.Take){
                if(takeStageIndex>=0||st.UsesIndex){
                    return false;
                }
                takeStageIndex=i;
            }else if(st.Kind is PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable){
                if(st.UsesIndex||(st.Func is not null&&!CanUseDirectSpanPipelineFunc(st.Func))){
                    return false;
                }
            }else{
                return false;
            }
        }
        if(orderStageIndex<0){
            return false;
        }
        if(takeStageIndex>=0&&takeStageIndex<orderStageIndex){
            return false;
        }
        return true;
    }
    private string? RenderDirectSpanPipelineOrderBy(string actualVariableName,string actualTypeName){
        if(!this.CanUseDirectSpanPipelineOrder(out var orderStageIndex, out var orderStages, out var takeStageIndex, out var takeCountExpr)){
            return null;
        }
        if(takeCountExpr is not null){
            return this.RenderDirectSpanPipelineOrderTopK(actualVariableName, actualTypeName, orderStageIndex, orderStages, takeStageIndex, takeCountExpr);
        }
        if(orderStages.Count != 1){
            return null;
        }
        var sourceName=$"__pipelineSrc{this.result}";
        string sourceExpression;
        string directSpanExpression;
        try{
            sourceExpression=pipeline.Source.GetEnumeratorExpression;
        }catch(NotSupportedException){
            return null;
        }
        directSpanExpression=pipeline.Source.GetDirectSpanExpression(sourceName)??string.Empty;
        if(directSpanExpression.Length==0){
            return null;
        }

        var orderStage=pipeline.Stages[orderStageIndex];
        var isDescending=orderStage.Kind==PipelineStageKind.OrderByDescending;
        var keyType=orderStage.KeyType;
        if(keyType is null){
            if(orderStage.Func?.ReturnTypeName is { } retType){
                keyType=retType;
            }else{
                keyType=pipeline.ElementType;
            }
        }

        var spanName=$"__pipelineSpan{this.result}";
        var nName=$"__pipelineLen{this.result}";
        var indexesName=$"__pipelineIndexes{this.result}";
        var keysName=$"__pipelineKeys{this.result}";
        var indexesPoolName=$"__pipelineIndexesPool{this.result}";
        var keysPoolName=$"__pipelineKeysPool{this.result}";
        var iName=$"__pipelineI{this.result}";
        var comparerStructName=$"{this.Struct}_OrderDirectComparer";
        var comparerVarName=$"__orderDirectComp{this.result}";
        string comparerArg;
        if(string.IsNullOrEmpty(orderStage.Value)){
            comparerArg="null";
        }else{
            comparerArg=ComparerExpressionSupport.RenderOrderComparer(orderStage.Value!,keyType);
        }
        var builder=new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        var inputName=$"__orderInput{this.result}";
        var directlyOrderedSource=orderStageIndex==0?pipeline.Source as DirectSpanRootBase:null;
        if(directlyOrderedSource is not null){
            builder.AppendLine(directlyOrderedSource.RenderSourceBinding(inputName));
            sourceExpression=RenderEnumeratorExpression(directlyOrderedSource.EnumeratorTypeName,inputName);
        }
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        // OrderBy の引数は列挙前に1回評価する。空/1件でも factory や例外を省略しない。
        var capturedComparerName=$"__orderCapturedComparer{this.result}";
        builder.AppendLine($"    global::System.Collections.Generic.IComparer<{keyType}>? {capturedComparerName}={comparerArg};");
        comparerArg=capturedComparerName;
        if(directlyOrderedSource is not null){builder.AppendLine($"    global::System.ArgumentNullException.ThrowIfNull({inputName},\"source\");");}
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        var bound=this.DirectOrderLengthHoist!;
        builder.AppendLine($"    var {nName}=/*{bound.Marker}:begin*/{spanName}.Length/*{bound.Marker}:end*/;");
        builder.AppendLine($"    if({nName}==0) {{");
        if(terminalKind==PipelineTerminalKind.ToArray){
            builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
        }else{
            builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>();");
        }
        builder.AppendLine("    } else {");
        builder.AppendLine($"        int[]? {indexesPoolName}=null;");
        builder.AppendLine($"        {keyType}[]? {keysPoolName}=null;");
        builder.AppendLine($"        var __indexesInline{this.result}=default(global::Seamless.Linq.GeneratedCodeHelpers.InlineBuffer16<int>);");
        builder.AppendLine($"        var __keysInline{this.result}=default(global::Seamless.Linq.GeneratedCodeHelpers.InlineBuffer16<{keyType}>);");
        builder.AppendLine($"        global::System.Span<int> {indexesName}={nName}<=16 ? ((global::System.Span<int>)__indexesInline{this.result}).Slice(0,{nName}) : new global::System.Span<int>({indexesPoolName}=global::System.Buffers.ArrayPool<int>.Shared.Rent({nName}),0,{nName});");
        builder.AppendLine($"        global::System.Span<{keyType}> {keysName}={nName}<=16 ? ((global::System.Span<{keyType}>)__keysInline{this.result}).Slice(0,{nName}) : new global::System.Span<{keyType}>({keysPoolName}=global::System.Buffers.ArrayPool<{keyType}>.Shared.Rent({nName}),0,{nName});");
        builder.AppendLine("        try {");
        // 要素が1個のときは並べ替えの鍵を評価しない(System.Linq と同じ)。
        builder.AppendLine($"            if({nName}==1) {{");
        builder.AppendLine($"                {indexesName}[0]=0;");
        builder.AppendLine("            } else {");
        builder.AppendLine($"                for(var {iName}=0;{iName}<{nName};{iName}++) {{");
        builder.AppendLine($"                    {indexesName}[{iName}]={iName};");
        builder.AppendLine($"                    var __srcItem{this.result}={spanName}[{iName}];");
        if(orderStage.Func is not null){
            builder.AppendLine($"                    {keyType} __keyVal{this.result}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(orderStage.Func,"OrderBy",$"__keyVal{this.result}",$"__srcItem{this.result}"),"                    "));
            builder.AppendLine($"                    {keysName}[{iName}]=__keyVal{this.result};");
        }else{
            builder.AppendLine($"                    {keysName}[{iName}]=__srcItem{this.result};");
        }
        builder.AppendLine("                }");
        builder.AppendLine($"                if({nName}<=16) {{");
        if(keyType=="int" && (string.IsNullOrEmpty(orderStage.Value) || orderStage.Value == "null")){
            builder.AppendLine($"                    global::Seamless.Linq.GeneratedCodeHelpers.InsertionSortIndexes({indexesName},{keysName},{(isDescending ? "true" : "false")});");
        }else{
            builder.AppendLine($"                    global::Seamless.Linq.GeneratedCodeHelpers.InsertionSortIndexes<{keyType}>({indexesName},{keysName},{comparerArg},{(isDescending ? "true" : "false")});");
        }
        builder.AppendLine("                } else {");
        builder.AppendLine($"                    var {comparerVarName}=new {comparerStructName}({keysPoolName}!,{comparerArg});");
        builder.AppendLine($"                    global::Seamless.Linq.GeneratedCodeHelpers.SortIndexes({indexesPoolName}!,{nName},{comparerVarName});");
        builder.AppendLine("                }");
        builder.AppendLine("            }");
        if(terminalKind==PipelineTerminalKind.ToArray){
            builder.AppendLine($"            {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({nName});");
            builder.AppendLine($"            for(var {iName}=0;{iName}<{nName};{iName}++) {{");
            builder.AppendLine($"                var __sortedIdx{this.result}={indexesName}[{iName}];");
            builder.AppendLine($"                var __item{this.result}={spanName}[__sortedIdx{this.result}];");
            var afterName=this.AppendDirectSpanPipelineStages(builder,$"__item{this.result}","                ",orderStageIndex+1);
            builder.AppendLine($"                {actualVariableName}[{iName}]={afterName};");
            builder.AppendLine("            }");
        }else{
            builder.AppendLine($"            {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({nName});");
            builder.AppendLine($"            for(var {iName}=0;{iName}<{nName};{iName}++) {{");
            builder.AppendLine($"                var __sortedIdx{this.result}={indexesName}[{iName}];");
            builder.AppendLine($"                var __item{this.result}={spanName}[__sortedIdx{this.result}];");
            var afterName=this.AppendDirectSpanPipelineStages(builder,$"__item{this.result}","                ",orderStageIndex+1);
            builder.AppendLine($"                {actualVariableName}.Add({afterName});");
            builder.AppendLine("            }");
        }
        builder.AppendLine("        } finally {");
        builder.AppendLine($"            if({indexesPoolName} is not null) {{");
        builder.AppendLine($"                global::System.Buffers.ArrayPool<int>.Shared.Return({indexesPoolName});");
        builder.AppendLine("            }");
        builder.AppendLine($"            if({keysPoolName} is not null) {{");
        builder.AppendLine($"                global::System.Buffers.ArrayPool<{keyType}>.Shared.Return({keysPoolName});");
        builder.AppendLine("            }");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineToArray(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryArray) {
            return binaryArray;
        }
        if(this.RenderDirectSpanPipelineDefaultIfEmptyToArray(actualVariableName,actualTypeName) is { } defaultIfEmptyArray) {
            return defaultIfEmptyArray;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetup(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        // See RenderDirectSpanPipelineToList: direct span roots prove the count at generation
        // time, so Select/AsEnumerable/identity Cast materialization can skip TryCopyTo.
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        builder.AppendLine($"    if({spanName}.Length==0) {{");
        builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
        builder.AppendLine("    } else {");
        builder.AppendLine($"        {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({spanName}.Length);");
        builder.AppendLine($"        for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"            var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineStages(builder,sourceItemName,"            ");
        builder.AppendLine($"            {actualVariableName}[{indexName}]={currentName};");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineToListWithFilter(string actualVariableName,string actualTypeName) {
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var hasFilter = pipeline.Stages.Any(this.IsDirectSpanFilterStage);
        var isReversed = this.IsPipelineReversed();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var extraCount = prefixPrepends.Count+prefixAppends.Count;
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        if(!hasFilter) {
            if(extraCount == 0 && !isReversed && sliceIndices.Count == pipeline.Stages.Count) {
                builder.AppendLine($"    {actualVariableName}=new({spanName}.Length);");
                builder.AppendLine($"    global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{spanName}.Length);");
                builder.AppendLine($"    {spanName}.CopyTo(global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName}));");
                builder.AppendLine("}");
                return builder.ToString().TrimEnd();
            }
            if(extraCount>0) {
                builder.AppendLine($"    {actualVariableName}=new({spanName}.Length+{extraCount});");
            } else {
                builder.AppendLine($"    {actualVariableName}=new({spanName}.Length);");
            }
            foreach(var prep in prefixPrepends) {
                builder.AppendLine($"    {actualVariableName}.Add({prep.Value});");
            }
            if(isReversed) {
                builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
            } else {
                builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            }
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
            var currentDirectName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
            builder.AppendLine($"        {actualVariableName}.Add({currentDirectName});");
            builder.AppendLine("    }");
            foreach(var app in prefixAppends) {
                builder.AppendLine($"    {actualVariableName}.Add({app.Value});");
            }
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        builder.AppendLine($"    {actualVariableName}=new();");
        foreach(var prep in prefixPrepends) {
            builder.AppendLine($"    {actualVariableName}.Add({prep.Value});");
        }
        if(isReversed) {
            builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
        } else {
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        }
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {actualVariableName}.Add({currentName});");
        builder.AppendLine("    }");
        foreach(var app in prefixAppends) {
            builder.AppendLine($"    {actualVariableName}.Add({app.Value});");
        }
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineToArrayWithFilter(string actualVariableName,string actualTypeName) {
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var hasFilter = pipeline.Stages.Any(this.IsDirectSpanFilterStage);
        var isReversed = this.IsPipelineReversed();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var extraCount = prefixPrepends.Count+prefixAppends.Count;
        var indexName = $"__pipelineIndex{this.result}";
        var dstIndexName = $"__pipelineDstIndex{this.result}";
        var countVarName = $"__pipelineTotalCount{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        if(!hasFilter) {
            if(extraCount>0) {
                builder.AppendLine($"    var {countVarName}={spanName}.Length+{extraCount};");
            } else {
                builder.AppendLine($"    var {countVarName}={spanName}.Length;");
            }
            builder.AppendLine($"    if({countVarName}==0) {{");
            builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            builder.AppendLine("    } else {");
            builder.AppendLine($"        {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countVarName});");
            builder.AppendLine($"        var {dstIndexName}=0;");
            foreach(var prep in prefixPrepends) {
                builder.AppendLine($"        {actualVariableName}[{dstIndexName}++]={prep.Value};");
            }
            builder.AppendLine($"        for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            if(isReversed) {
                builder.AppendLine($"            var {sourceItemName}={spanName}[{spanName}.Length-1-{indexName}];");
            } else {
                builder.AppendLine($"            var {sourceItemName}={spanName}[{indexName}];");
            }
            var currentDirectName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"            ",sliceIndices);
            builder.AppendLine($"            {actualVariableName}[{dstIndexName}++]={currentDirectName};");
            builder.AppendLine("        }");
            foreach(var app in prefixAppends) {
                builder.AppendLine($"        {actualVariableName}[{dstIndexName}++]={app.Value};");
            }
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var bufferName = $"__pipelineBuffer{this.result}";
        var countName = $"__pipelineCount{this.result}";
        if(extraCount>0) {
            builder.AppendLine($"    var {countVarName}={spanName}.Length+{extraCount};");
        } else {
            builder.AppendLine($"    var {countVarName}={spanName}.Length;");
        }
        builder.AppendLine($"    if({countVarName}==0) {{");
        builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
        builder.AppendLine("    } else {");
        builder.AppendLine($"        var {bufferName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({countVarName});");
        builder.AppendLine($"        var {countName}=0;");
        builder.AppendLine("        try {");
        foreach(var prep in prefixPrepends) {
            builder.AppendLine($"            {bufferName}[{countName}++]={prep.Value};");
        }
        if(isReversed) {
            builder.AppendLine($"            for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
        } else {
            builder.AppendLine($"            for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        }
        builder.AppendLine($"                var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"                ",sliceIndices);
        if(this.SupportsQueryProfile) {
            builder.AppendLine("                "+QueryProbeMarkers.MaterializationStore(QueryProbeMarkers.Stage(pipeline.FragmentIndex,pipeline.Stages.Count-1)));
        }
        builder.AppendLine($"                {bufferName}[{countName}++]={currentName};");
        builder.AppendLine("            }");
        foreach(var app in prefixAppends) {
            builder.AppendLine($"            {bufferName}[{countName}++]={app.Value};");
        }
        builder.AppendLine($"            if({countName}==0) {{");
        builder.AppendLine($"                {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
        builder.AppendLine("            } else {");
        builder.AppendLine($"                {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countName});");
        builder.AppendLine($"                global::System.Array.Copy({bufferName},{actualVariableName},{countName});");
        builder.AppendLine("            }");
        builder.AppendLine("        } finally {");
        builder.AppendLine($"            global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({bufferName},clearArray:true);");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineToHashSet(string actualVariableName,string actualTypeName) {
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetup(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        var comparerArg = string.IsNullOrEmpty(comparerValue) ? string.Empty : $", {comparerValue}";
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        builder.AppendLine($"    {actualVariableName}=new({spanName}.Length{comparerArg});");
        builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentName = this.AppendDirectSpanPipelineStages(builder,sourceItemName,"        ");
        builder.AppendLine($"        {actualVariableName}.Add({currentName});");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineToHashSetWithFilter(string actualVariableName,string actualTypeName) {
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var hasFilter = pipeline.Stages.Any(this.IsDirectSpanFilterStage);
        var isReversed = this.IsPipelineReversed();
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var extraCount = prefixPrepends.Count+prefixAppends.Count;
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        var comparerArg = string.IsNullOrEmpty(comparerValue) ? string.Empty : comparerValue;
        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        if(!hasFilter) {
            var capacityExpr = extraCount>0 ? $"{spanName}.Length+{extraCount}" : $"{spanName}.Length";
            var ctorArgs = string.IsNullOrEmpty(comparerArg) ? capacityExpr : $"{capacityExpr}, {comparerArg}";
            builder.AppendLine($"    {actualVariableName}=new({ctorArgs});");
            foreach(var prep in prefixPrepends) {
                builder.AppendLine($"    {actualVariableName}.Add({prep.Value});");
            }
            if(isReversed) {
                builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
            } else {
                builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            }
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
            var currentDirectName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
            builder.AppendLine($"        {actualVariableName}.Add({currentDirectName});");
            builder.AppendLine("    }");
            foreach(var app in prefixAppends) {
                builder.AppendLine($"    {actualVariableName}.Add({app.Value});");
            }
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var filterCtorArgs = string.IsNullOrEmpty(comparerArg) ? string.Empty : comparerArg;
        builder.AppendLine($"    {actualVariableName}=new({filterCtorArgs});");
        foreach(var prep in prefixPrepends) {
            builder.AppendLine($"    {actualVariableName}.Add({prep.Value});");
        }
        if(isReversed) {
            builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
        } else {
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
        }
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentFilteredName = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        builder.AppendLine($"        {actualVariableName}.Add({currentFilteredName});");
        builder.AppendLine("    }");
        foreach(var app in prefixAppends) {
            builder.AppendLine($"    {actualVariableName}.Add({app.Value});");
        }
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineAll(string actualVariableName,string actualTypeName) {
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        if(!this.TryGetShortCircuitScanDirection(sliceIndices,out var backward)) {
            return null;
        }
        var builder = new StringBuilder();
        this.AppendTerminalFuncDeclarations(builder);
        builder.AppendLine($"{actualTypeName} {actualVariableName}=true;");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        foreach(var prep in prefixPrepends) {
            builder.AppendLine($"    if({actualVariableName}) {{");
            builder.AppendLine($"        bool __allCond{this.result}=default!;");
            AppendIndented(builder,this.FuncAssign(func1!,"All",$"__allCond{this.result}",prep.Value!),"        ");
            builder.AppendLine($"        if(!__allCond{this.result}) {actualVariableName}=false;");
            builder.AppendLine("    }");
        }
        builder.AppendLine($"    if({actualVariableName}) {{");
        builder.AppendLine($"        {ScanLoopHeader(indexName,spanName,backward)}");
        builder.AppendLine($"            var {sourceItemName}={spanName}[{indexName}];");
        var currentItem = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"            ",sliceIndices);
        builder.AppendLine($"            bool __allCond{this.result}=default!;");
        AppendIndented(builder,this.FuncAssign(func1!,"All",$"__allCond{this.result}",currentItem),"            ");
        builder.AppendLine($"            if(!__allCond{this.result}) {{");
        builder.AppendLine($"                {actualVariableName}=false;");
        builder.AppendLine($"                break;");
        builder.AppendLine($"            }}");
        builder.AppendLine($"        }}");
        builder.AppendLine("    }");
        foreach(var app in prefixAppends) {
            builder.AppendLine($"    if({actualVariableName}) {{");
            builder.AppendLine($"        bool __allCond{this.result}=default!;");
            AppendIndented(builder,this.FuncAssign(func1!,"All",$"__allCond{this.result}",app.Value!),"        ");
            builder.AppendLine($"        if(!__allCond{this.result}) {actualVariableName}=false;");
            builder.AppendLine("    }");
        }
        builder.AppendLine($"}}");
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineContains(string actualVariableName,string actualTypeName) {
        if(this.RenderDirectSpanPipelineBinaryScalar(actualVariableName,actualTypeName) is { } binaryContains) {
            return binaryContains;
        }
        {
            var sliceIndicesContains = this.GetPrefixSliceStageIndices();
            var prefixPrependsContains = this.GetPrefixPrependStages();
            var prefixAppendsContains = this.GetPrefixAppendStages();
            if(sliceIndicesContains.Count == 0 && !pipeline.Stages.Any(static s => s.Kind is not (PipelineStageKind.Prepend or PipelineStageKind.Append))
               && pipeline.Source is ArrayRoot { DirectArrayExpression: { } arrayExprContains }) {
                var fastBuilder = new StringBuilder();
                fastBuilder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
                var compExpr = comparerValue is null ? null : $"({comparerValue})";
                foreach(var prep in prefixPrependsContains) {
                    fastBuilder.AppendLine($"if(!{actualVariableName}) {{");
                    if(compExpr is not null) {
                        fastBuilder.AppendLine($"    if({compExpr}.Equals({prep.Value}, {terminalValue})) {actualVariableName}=true;");
                    } else {
                        fastBuilder.AppendLine($"    if(global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({prep.Value}, {terminalValue})) {actualVariableName}=true;");
                    }
                    fastBuilder.AppendLine("}");
                }
                fastBuilder.AppendLine($"if(!{actualVariableName}) {{");
                if(compExpr is not null) {
                    fastBuilder.AppendLine($"    for(var __i=0;__i<{arrayExprContains}.Length;__i++) {{");
                    fastBuilder.AppendLine($"        if({compExpr}.Equals({arrayExprContains}[__i], {terminalValue})) {{ {actualVariableName}=true; break; }}");
                    fastBuilder.AppendLine($"    }}");
                } else {
                    fastBuilder.AppendLine($"    if(global::System.Array.IndexOf({arrayExprContains}, {terminalValue}) >= 0) {actualVariableName}=true;");
                }
                fastBuilder.AppendLine("}");
                foreach(var app in prefixAppendsContains) {
                    fastBuilder.AppendLine($"if(!{actualVariableName}) {{");
                    if(compExpr is not null) {
                        fastBuilder.AppendLine($"    if({compExpr}.Equals({app.Value}, {terminalValue})) {actualVariableName}=true;");
                    } else {
                        fastBuilder.AppendLine($"    if(global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({app.Value}, {terminalValue})) {actualVariableName}=true;");
                    }
                    fastBuilder.AppendLine("}");
                }
                return fastBuilder.ToString().TrimEnd();
            }
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var spanName = $"__pipelineSpan{this.result}";
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        if(!this.TryGetShortCircuitScanDirection(sliceIndices,out var backward)) {
            return null;
        }
        var builder = new StringBuilder();
        builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        var comparerExpr = comparerValue is null ? null : $"({comparerValue})";
        var prefixPrepends = this.GetPrefixPrependStages();
        var prefixAppends = this.GetPrefixAppendStages();
        var onlyPrependAppend = !pipeline.Stages.Any(static s => s.Kind is not (PipelineStageKind.Prepend or PipelineStageKind.Append));
        if(onlyPrependAppend && comparerExpr is null) {
            foreach(var prep in prefixPrepends) {
                builder.AppendLine($"    if(!{actualVariableName}) {{");
                builder.AppendLine($"        if(global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({prep.Value}, {terminalValue})) {actualVariableName}=true;");
                builder.AppendLine($"    }}");
            }
            builder.AppendLine($"    if(!{actualVariableName}) {{");
            builder.AppendLine($"        {actualVariableName}=global::System.MemoryExtensions.Contains({spanName}, {terminalValue});");
            builder.AppendLine($"    }}");
            foreach(var app in prefixAppends) {
                builder.AppendLine($"    if(!{actualVariableName}) {{");
                builder.AppendLine($"        if(global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({app.Value}, {terminalValue})) {actualVariableName}=true;");
                builder.AppendLine($"    }}");
            }
            builder.AppendLine($"}}");
            return builder.ToString().TrimEnd();
        }
        if(sliceIndices.Count == 0 && pipeline.Stages.Count == 0 && comparerExpr is null) {
            builder.AppendLine($"    {actualVariableName}=global::System.MemoryExtensions.Contains({spanName}, {terminalValue});");
            builder.AppendLine($"}}");
            return builder.ToString().TrimEnd();
        }
        builder.AppendLine($"    {ScanLoopHeader(indexName,spanName,backward)}");
        builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        var currentItem = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
        if(comparerExpr is not null) {
            builder.AppendLine($"        if({comparerExpr}.Equals({currentItem}, {terminalValue})) {{");
        } else {
            builder.AppendLine($"        if(global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({currentItem}, {terminalValue})) {{");
        }
        builder.AppendLine($"            {actualVariableName}=true;");
        builder.AppendLine($"            break;");
        builder.AppendLine($"        }}");
        builder.AppendLine($"    }}");
        builder.AppendLine($"}}");
        return builder.ToString().TrimEnd();
    }

    // GroupBy の後の Last / LastOrDefault(Reverse().First() の書き換えを含む)。System.Linq はキー選択子と要素選択子を全要素で評価してグループを作り、
    // 結果の選択子(Select(g=>…)・(key,g)=>…)は最後のグループにだけ評価する。全グループを作ってから、最後のグループにだけ結果の選択子を通す。
    // 形: [Where|Select|Cast|AsEnumerable]* GroupBy(集約の融合なし) [Select(結果の選択子) が高々1つ|結果選択子つきの GroupBy] [Cast|AsEnumerable]*
    private string? TryRenderGroupByLast(string actualVariableName,string actualTypeName,bool orDefault) {
        var groupByIndex = -1;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            if(pipeline.Stages[i].Kind==PipelineStageKind.GroupBy) {
                if(groupByIndex>=0) {
                    return null;
                }
                groupByIndex=i;
            }
        }
        if(groupByIndex<0) {
            return null;
        }
        var stage = pipeline.Stages[groupByIndex];
        if(stage.AggregatePlan is not null||stage.Func is null||stage.ThirdFunc is { ParameterNames.Length: not 2 }) {
            return null;
        }
        for(var i = 0;i<groupByIndex;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is not (PipelineStageKind.Where or PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)
                ||st.UsesIndex
                ||(st.Func is not null&&!CanUseDirectSpanPipelineFunc(st.Func))) {
                return null;
            }
        }
        FuncFragment? groupSelector = null;
        for(var i = groupByIndex+1;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.Cast or PipelineStageKind.AsEnumerable) {
                continue;
            }
            if(st.Kind==PipelineStageKind.Select&&!st.UsesIndex&&groupSelector is null&&stage.ThirdFunc is null&&i==groupByIndex+1&&st.Func is { } selectFunc) {
                groupSelector=selectFunc;
                continue;
            }
            return null;
        }
        string sourceExpression;
        try {
            sourceExpression=pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        var directSpanExpression = pipeline.Source.GetDirectSpanExpression(sourceName);
        var allFuncs = pipeline.Stages.SelectMany(static st => new[] { st.Func,st.SecondFunc,st.ThirdFunc }).OfType<FuncFragment>().ToArray();
        var builder = new StringBuilder();
        var hoistedLocals = this.HoistedLocalDeclarations(allFuncs);
        if(!string.IsNullOrEmpty(hoistedLocals)) {
            builder.AppendLine(hoistedLocals);
        }
        var staticDelegates = this.StaticDelegateLocalDeclarations(allFuncs);
        if(!string.IsNullOrEmpty(staticDelegates)) {
            builder.AppendLine(staticDelegates);
        }
        var comparerExpr = string.IsNullOrWhiteSpace(stage.Value)||"null".Equals(stage.Value,StringComparison.Ordinal) ? "null" : stage.Value!;
        var keyTypeName = stage.KeyType??stage.Func.ReturnTypeName;
        var elementTypeName = stage.InnerElementType!;
        var lookupName = $"__groupLastBuilder{this.result}";
        var firstName = $"__groupLastFirst{this.result}";
        var lastName = $"__groupLastGroup{this.result}";
        var sourceItemName = GeneratedNames.PreferLocal($"__sourceItem{this.result}",pipeline.Stages.FirstOrDefault()?.Func);
        builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        builder.AppendLine($"global::Seamless.Linq.Grouping<{keyTypeName},{elementTypeName}>? {firstName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var __hasCnt{this.result}={sourceName}.TryGetNonEnumeratedCount(out var __cnt{this.result});");
        builder.AppendLine($"    var {lookupName}=new global::Seamless.Linq.ContiguousLookupBuilder<{keyTypeName},{elementTypeName}>(__hasCnt{this.result} ? __cnt{this.result} : 0,__hasCnt{this.result} ? global::System.Math.Min(__cnt{this.result},1024) : 0,{comparerExpr});");
        const string indent = "        ";
        if(directSpanExpression is not null) {
            var spanName = $"__pipelineSpan{this.result}";
            var indexName = $"__pipelineIndex{this.result}";
            builder.AppendLine($"    var {spanName}={directSpanExpression};");
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
        } else {
            builder.AppendLine($"    while({sourceName}.TryGetNext(out var {sourceItemName})) {{");
        }
        var currentName = sourceItemName;
        for(var index = 0;index<groupByIndex;index++) {
            var st = pipeline.Stages[index];
            if(st.Kind==PipelineStageKind.Where) {
                var (preCode,condition) = this.FuncInvokeConditionStatic(st.Func!,nameof(PipelineStageKind.Where),$"__condPreTemp{this.result}_{index}",currentName);
                if(!string.IsNullOrEmpty(preCode)) {
                    builder.AppendLine(IndentLines(preCode,indent));
                }
                builder.AppendLine($"{indent}if(!{WrapConditionExpression(condition)}) continue;");
            } else if(st.Kind==PipelineStageKind.Select) {
                var nextName = $"__preItem{this.result}_{index+1}";
                builder.AppendLine($"{indent}{st.OutputType} {nextName}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(st.Func!,nameof(PipelineStageKind.Select),nextName,currentName),indent));
                currentName=nextName;
            } else if(st.Kind==PipelineStageKind.Cast) {
                var nextName = $"__preItem{this.result}_{index+1}";
                builder.AppendLine($"{indent}var {nextName}=({st.OutputType})(object?){currentName};");
                currentName=nextName;
            }
        }
        var keyName = $"__groupLastKey{this.result}";
        builder.AppendLine($"{indent}{keyTypeName} {keyName}=default!;");
        builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func,nameof(PipelineStageKind.GroupBy),keyName,currentName),indent));
        var elementName = $"__groupLastElem{this.result}";
        builder.AppendLine($"{indent}{elementTypeName} {elementName}=default!;");
        if(stage.SecondFunc is { } elementSelector) {
            builder.AppendLine(IndentLines(this.FuncAssignStatic(elementSelector,nameof(PipelineStageKind.GroupBy),elementName,currentName),indent));
        } else {
            builder.AppendLine($"{indent}{elementName}=({elementTypeName})(object?){currentName}!;");
        }
        builder.AppendLine($"{indent}{lookupName}.Add({keyName},{elementName});");
        builder.AppendLine("    }");
        builder.AppendLine($"    {firstName}={lookupName}.GetRootGroupAndClear();");
        builder.AppendLine("}");
        builder.AppendLine($"if({firstName} is not null) {{");
        builder.AppendLine($"    var {lastName}={firstName};");
        builder.AppendLine($"    while(!ReferenceEquals({lastName}.NextGroupInAddOrder,{firstName})) {{");
        builder.AppendLine($"        {lastName}={lastName}.NextGroupInAddOrder!;");
        builder.AppendLine("    }");
        var groupType = $"global::System.Linq.IGrouping<{keyTypeName},{elementTypeName}>";
        if(stage.ThirdFunc is { } resultSelector) {
            var resultName = $"__groupLastResult{this.result}";
            builder.AppendLine($"    {resultSelector.ReturnTypeName} {resultName}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(resultSelector,nameof(PipelineStageKind.GroupBy),resultName,$"{lastName}.Key",$"(global::System.Collections.Generic.IEnumerable<{elementTypeName}>){lastName}"),"    "));
            builder.AppendLine($"    {actualVariableName}=({actualTypeName})(object?){resultName}!;");
        } else if(groupSelector is not null) {
            var resultName = $"__groupLastResult{this.result}";
            builder.AppendLine($"    {groupSelector.ReturnTypeName} {resultName}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(groupSelector,nameof(PipelineStageKind.Select),resultName,$"(({groupType}){lastName})"),"    "));
            builder.AppendLine($"    {actualVariableName}=({actualTypeName})(object?){resultName}!;");
        } else {
            builder.AppendLine($"    {actualVariableName}=({actualTypeName})(object?)(({groupType}){lastName})!;");
        }
        if(orDefault) {
            builder.AppendLine("}");
        } else {
            builder.AppendLine("} else {");
            builder.AppendLine("    throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            builder.AppendLine("}");
        }
        return builder.ToString().TrimEnd();
    }

    private string? RenderDirectSpanPipelineLast(string actualVariableName,string actualTypeName,bool orDefault) {
        // Select の後の Where は、System.Linq が後ろから評価する Last と評価の順序が変わるので、この経路を使わない。
        var sawSelect=false;
        foreach(var stage in pipeline.Stages){
            if(stage.Kind==PipelineStageKind.Select){sawSelect=true;}
            else if(stage.Kind==PipelineStageKind.Where&&sawSelect){return null;}
        }
        if(pipeline.Stages.Any(static s => s.Kind is PipelineStageKind.Reverse or PipelineStageKind.Prepend or PipelineStageKind.Append)) {
            return null;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        if(this.TryGetDirectSourceSpanSetupForScalar(sourceName,out var sourceExpression,out var directSpanExpression) is null) {
            return null;
        }
        var sliceIndices = this.GetPrefixSliceStageIndices();
        var hasOrderDependentStage = pipeline.Stages.Any(static s => s.Kind is PipelineStageKind.Take or PipelineStageKind.Skip or PipelineStageKind.TakeWhile or PipelineStageKind.SkipWhile or PipelineStageKind.Distinct or PipelineStageKind.DistinctBy or PipelineStageKind.TakeLast or PipelineStageKind.SkipLast);
        var spanName = $"__pipelineSpan{this.result}";
        var indexName = $"__pipelineIndex{this.result}";
        var sourceItemName = this.SourceItemName();
        var builder = new StringBuilder();
        var foundName = $"__pipelineFound{this.result}";
        builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        builder.AppendLine($"bool {foundName}=false;");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        builder.AppendLine($"    var {spanName}={directSpanExpression};");
        this.AppendDirectSpanPipelineSlices(builder,spanName,"    ",sliceIndices);
        this.AppendDirectSpanPipelineScalarInit(builder,spanName,"    ",sliceIndices);
        if(!hasOrderDependentStage) {
            builder.AppendLine($"    for(var {indexName}={spanName}.Length-1;{indexName}>=0;{indexName}--) {{");
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
            var currentItem = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices);
            builder.AppendLine($"        {actualVariableName}={currentItem};");
            builder.AppendLine($"        {foundName}=true;");
            builder.AppendLine($"        break;");
            builder.AppendLine($"    }}");
        } else {
            // 後ろの 1 対 1 の段(Select・Cast・AsEnumerable)は、最後の要素にだけ通す(System.Linq の Select の TryGetLast と同じ。選択子は1回)。
            var tailStart = pipeline.Stages.Count;
            while(tailStart>0
                &&!sliceIndices.Contains(tailStart-1)
                &&pipeline.Stages[tailStart-1].Kind is PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable
                &&!pipeline.Stages[tailStart-1].UsesIndex) {
                tailStart--;
            }
            var lastBeforeTailName = $"__pipelineLastBeforeTail{this.result}";
            var beforeTailType = tailStart==0 ? pipeline.Source.ElementType : pipeline.Stages[tailStart-1].OutputType;
            if(tailStart<pipeline.Stages.Count) {
                builder.AppendLine($"    {beforeTailType} {lastBeforeTailName}=default!;");
            }
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
            var currentItem = this.AppendDirectSpanPipelineScalarStages(builder,sourceItemName,"        ",sliceIndices,0,tailStart);
            builder.AppendLine(tailStart<pipeline.Stages.Count ? $"        {lastBeforeTailName}={currentItem};" : $"        {actualVariableName}={currentItem};");
            builder.AppendLine($"        {foundName}=true;");
            builder.AppendLine($"    }}");
            if(tailStart<pipeline.Stages.Count) {
                builder.AppendLine($"    if({foundName}) {{");
                var tailItem = this.AppendDirectSpanPipelineScalarStages(builder,lastBeforeTailName,"        ",sliceIndices,tailStart,pipeline.Stages.Count);
                builder.AppendLine($"        {actualVariableName}={tailItem};");
                builder.AppendLine($"    }}");
            }
        }
        builder.AppendLine($"}}");
        if(!orDefault) {
            builder.AppendLine($"if(!{foundName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        }
        return builder.ToString().TrimEnd();
    }

    private bool CanUseConsumeBasedDirectScalar(out List<PipelineStage> afterStages) {
        afterStages=new List<PipelineStage>();
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is PipelineStageKind.AsEnumerable or PipelineStageKind.Cast) {
                afterStages.Add(st);
                continue;
            }
            if(st.Kind==PipelineStageKind.Select&&!st.UsesIndex&&st.Func is { } f&&CanUseDirectSpanPipelineFunc(f)) {
                afterStages.Add(st);
                continue;
            }
            if(st.Kind==PipelineStageKind.Where&&!st.UsesIndex&&st.Func is { } wf&&CanUseDirectSpanPipelineFunc(wf)) {
                afterStages.Add(st);
                continue;
            }
            if(st.Kind is PipelineStageKind.Skip or PipelineStageKind.Take&&st.Value is not null) {
                afterStages.Add(st);
                continue;
            }
            return false;
        }
        return true;
    }

    private string AppendPostGroupByStages(StringBuilder builder,string currentName,string indent,int groupByIndex,string continueStatement = "continue;") {
        for(var index = groupByIndex+1;index<pipeline.Stages.Count;index++) {
            var stage = pipeline.Stages[index];
            switch(stage.Kind) {
                case PipelineStageKind.AsEnumerable:
                    break;
                case PipelineStageKind.Cast: {
                    var nextName = $"__postItem{this.result}_{index}";
                    builder.AppendLine($"{indent}var {nextName}=({stage.OutputType})(object?){currentName};");
                    currentName=nextName;
                    break;
                }
                case PipelineStageKind.Select: {
                    var nextName = $"__postItem{this.result}_{index}";
                    builder.AppendLine($"{indent}{stage.OutputType} {nextName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.Select),nextName,currentName),indent));
                    currentName=nextName;
                    break;
                }
                case PipelineStageKind.Where: {
                    var (preCode,condition) = this.FuncInvokeConditionStatic(stage.Func!,nameof(PipelineStageKind.Where),$"__condPostTemp{this.result}_{index}",currentName);
                    if(!string.IsNullOrEmpty(preCode)) {
                        builder.AppendLine(IndentLines(preCode,indent));
                    }
                    builder.AppendLine($"{indent}if(!{WrapConditionExpression(condition)}) {continueStatement}");
                    break;
                }
                default:
                    throw new NotSupportedException($"{stage.Kind} is not supported in post-GroupBy direct execution.");
            }
        }
        return currentName;
    }

    private string? TryRenderGroupByAggregateDirectExecution(string actualVariableName,string actualTypeName) {
        if(this.RequiresSumOrderFallback){
            return null;
        }
        if(terminalKind is not (PipelineTerminalKind.Count or PipelineTerminalKind.LongCount or PipelineTerminalKind.Any or PipelineTerminalKind.Sum or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToList or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault)) {
            return null;
        }
        var groupByIndex = -1;
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            if(pipeline.Stages[i].Kind==PipelineStageKind.GroupBy) {
                if(groupByIndex>=0) {
                    return null;
                }
                groupByIndex=i;
            }
        }
        if(groupByIndex<0) {
            return null;
        }
        var stage = pipeline.Stages[groupByIndex];
        if(stage.AggregatePlan is not { } aggPlan) {
            return null;
        }
        if(stage.Func is null) {
            return null;
        }
        for(var i = 0;i<groupByIndex;i++) {
            var st = pipeline.Stages[i];
            if(st.Kind is not (PipelineStageKind.Where or PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)
                ||st.UsesIndex
                ||(st.Func is not null&&!CanUseDirectSpanPipelineFunc(st.Func))) {
                return null;
            }
        }
        var hasOrder = this.CanUseGroupByAggregateWithOrder(out _,out var orderStageIndex,out var takeStageIndex);
        var hasPostFilter = false;
        if(!hasOrder) {
            for(var i = groupByIndex+1;i<pipeline.Stages.Count;i++) {
                var st = pipeline.Stages[i];
                if(st.Kind is not (PipelineStageKind.Where or PipelineStageKind.Select or PipelineStageKind.Cast or PipelineStageKind.AsEnumerable)
                    ||st.UsesIndex
                    ||(st.Func is not null&&!CanUseDirectSpanPipelineFunc(st.Func))) {
                    return null;
                }
                if(st.Kind==PipelineStageKind.Where) {
                    hasPostFilter=true;
                }
            }
        }

        string sourceExpression;
        try {
            sourceExpression=pipeline.Source.GetEnumeratorExpression;
        } catch(NotSupportedException) {
            return null;
        }
        var sourceName = $"__pipelineSrc{this.result}";
        var directSpanExpression = pipeline.Source.GetDirectSpanExpression(sourceName);

        var allFuncs = new List<FuncFragment>();
        if(stage.Func is not null) {
            allFuncs.Add(stage.Func);
        }
        if(stage.SecondFunc is not null) {
            allFuncs.Add(stage.SecondFunc);
        }
        // 結果選択子(Select(g=>...) や (key,g)=>...)が巻き上げた変数も宣言する。集計の結果式(ProjectedResultExpression)が参照する。
        if(stage.ThirdFunc is not null) {
            allFuncs.Add(stage.ThirdFunc);
        }
        foreach(var item in aggPlan.Items) {
            if(item.InnerFunc is not null) {
                allFuncs.Add(item.InnerFunc);
            }
        }
        for(var i = 0;i<pipeline.Stages.Count;i++) {
            if(i==groupByIndex) {
                continue;
            }
            if(pipeline.Stages[i].Func is { } f) {
                allFuncs.Add(f);
            }
            if(pipeline.Stages[i].SecondFunc is { } f2) {
                allFuncs.Add(f2);
            }
        }
        var hoistedLocals = this.HoistedLocalDeclarations(allFuncs.ToArray());
        var staticDelegates = this.StaticDelegateLocalDeclarations(allFuncs.ToArray());

        string comparerExpr;
        if(string.IsNullOrWhiteSpace(stage.Value)||"null".Equals(stage.Value,StringComparison.Ordinal)) {
            comparerExpr="null";
        } else {
            comparerExpr=stage.Value!;
        }

        var keyTypeName = stage.KeyType??stage.Func!.ReturnTypeName;
        var accTypeName = aggPlan.AccumulatorType;
        var mapName = $"__groupAggMap{this.result}";
        var builder = new StringBuilder();

        // --- FLinq GroupBy 集約最適化 ---
        // 1. [Dense stackalloc パス]:
        //    キー範囲が静的に限定（0〜255）される場合（例: x & 15, Math.Abs(x) % 8 等）、
        //    DictionarySlim 等のハッシュ探索やヒープ割当を完全排除し、stackalloc による直結テーブル＋出現順序追跡（seen/order）で
        //    アロケーションをゼロ（戻り値のみ）にし、実行速度を 10〜20倍 高速化する。
        // 2. [キー範囲不明時のさらなる高速化（今後の拡張余地）]:
        //    ZLinq (LookupBuilder) の設計（ArrayPool.Shared.Rent によるバケット管理 + 2の累乗ビット積 hashCode & (len - 1) + 侵入型ノード）
        //    を参考にし、汎用キーに対しても ArrayPool から Rent した単一連続バッファ上の開放番地法（Open Addressing）プールテーブル
        //    を展開することで、キー範囲不明時でもヒープ割当 0B と ZLinq を上回る集約速度を達成可能。
        var keyRange = stage.Func?.SmallIntKeyRange;
        int keyMin = keyRange?.Minimum ?? 0;
        int keyMax = keyRange?.Maximum ?? 0;
        int rangeSpan = keyMax - keyMin + 1;
        static bool IsUnmanagedScalarType(string typeName) => typeName is
            "int" or "System.Int32" or "global::System.Int32" or
            "long" or "System.Int64" or "global::System.Int64" or
            "double" or "System.Double" or "global::System.Double" or
            "float" or "System.Single" or "global::System.Single" or
            "decimal" or "System.Decimal" or "global::System.Decimal" or
            "short" or "System.Int16" or "global::System.Int16" or
            "byte" or "System.Byte" or "global::System.Byte" or
            "sbyte" or "System.SByte" or "global::System.SByte" or
            "ushort" or "System.UInt16" or "global::System.UInt16" or
            "uint" or "System.UInt32" or "global::System.UInt32" or
            "ulong" or "System.UInt64" or "global::System.UInt64" or
            "bool" or "System.Boolean" or "global::System.Boolean" or
            "char" or "System.Char" or "global::System.Char";
        static bool IsDenseStackallocField(GroupAggregateItem item) => item.Kind switch {
            GroupAggregateKind.Count or GroupAggregateKind.LongCount or GroupAggregateKind.Average => true,
            GroupAggregateKind.Sum => item.DeferredCheckedSum || IsUnmanagedScalarType(item.AccumulatorFieldType),
            GroupAggregateKind.Min or GroupAggregateKind.Max => IsUnmanagedScalarType(item.AccumulatorFieldType),
            _ => false,
        };
        bool isDenseKeyType = keyTypeName is "int" or "System.Int32" or "global::System.Int32"
            or "byte" or "System.Byte" or "global::System.Byte"
            or "sbyte" or "System.SByte" or "global::System.SByte"
            or "short" or "System.Int16" or "global::System.Int16"
            or "ushort" or "System.UInt16" or "global::System.UInt16";
        bool canUseDense = comparerExpr == "null"
            && isDenseKeyType
            && keyRange is not null
            && rangeSpan is > 0 and <= 256
            && aggPlan.GroupLimit is null
            && aggPlan.Items.All(IsDenseStackallocField);
        bool isSimpleDenseCount = canUseDense
            && aggPlan.IsSingleField
            && aggPlan.Items[0] is { Kind: GroupAggregateKind.Count, InnerFunc: null };

        var seenName = $"__denseSeen{this.result}";
        var countsName = $"__denseCounts{this.result}";
        var orderName = $"__denseOrder{this.result}";
        var groupCountName = $"__denseGroupCount{this.result}";
        var countExpr = canUseDense ? groupCountName : $"{mapName}.Count";
        string GetKeyValueStatement(string iVar, string ind) => canUseDense
            ? $"{ind}var __shiftedK{this.result}={orderName}[{iVar}];\n{ind}var __key=({keyTypeName})(__shiftedK{this.result}+({keyMin}));\n{ind}var __acc={countsName}[__shiftedK{this.result}];"
            : $"{ind}{mapName}.GetKeyAndValue({iVar},out var __key,out var __acc);";

        if(!string.IsNullOrEmpty(hoistedLocals)) {
            builder.AppendLine(hoistedLocals);
        }
        if(!string.IsNullOrEmpty(staticDelegates)) {
            builder.AppendLine(staticDelegates);
        }

        builder.AppendLine($"{actualTypeName} {actualVariableName};");
        builder.AppendLine($"using(var {sourceName}={sourceExpression}) {{");
        if(canUseDense) {
            builder.AppendLine("    // [FLinq Optimization: Dense GroupBy Aggregation]");
            builder.AppendLine($"    // 静的に確定したキー範囲 ({keyMin}..{keyMax}, 幅 {rangeSpan}) に基づき stackalloc 直結テーブルで集約。ハッシュ探索・ヒープ割当ゼロ。");
            if(!isSimpleDenseCount) {
                builder.AppendLine($"    global::System.Span<byte> {seenName}=stackalloc byte[{rangeSpan}];");
                builder.AppendLine($"    {seenName}.Clear();");
            }
            builder.AppendLine($"    global::System.Span<{accTypeName}> {countsName}=stackalloc {accTypeName}[{rangeSpan}];");
            builder.AppendLine($"    {countsName}.Clear();");
            builder.AppendLine($"    global::System.Span<int> {orderName}=stackalloc int[{rangeSpan}];");
            builder.AppendLine($"    int {groupCountName}=0;");
        } else {
            builder.AppendLine("    // [FLinq Aggregation: Generic Hash Aggregation (DictionarySlim)]");
            builder.AppendLine("    // ZLinq と同様に ArrayPool.Shared.Rent(16) + 2の累乗ビット積による可変構造体プールテーブルでヒープ割当 0B 集約。");
            builder.AppendLine($"    using var {mapName}=new global::Seamless.Linq.DictionarySlim<{keyTypeName},{accTypeName}>({comparerExpr});");
        }
        // 集約するグループ数の上限(Take(n) の n など)は、ループの前に1回だけ評価する。
        string? groupLimitName = null;
        if(aggPlan.GroupLimit is { } groupLimit) {
            groupLimitName=$"__groupLimit{this.result}";
            builder.AppendLine($"    var {groupLimitName}={groupLimit.Render()};");
        }

        string indent;
        var sourceItemName = GeneratedNames.PreferLocal($"__sourceItem{this.result}",pipeline.Stages.FirstOrDefault()?.Func);
        if(directSpanExpression is not null) {
            var spanName = $"__pipelineSpan{this.result}";
            var indexName = $"__pipelineIndex{this.result}";
            builder.AppendLine($"    var {spanName}={directSpanExpression};");
            builder.AppendLine($"    for(var {indexName}=0;{indexName}<{spanName}.Length;{indexName}++) {{");
            builder.AppendLine($"        var {sourceItemName}={spanName}[{indexName}];");
            indent="        ";
        } else {
            builder.AppendLine($"    while({sourceName}.TryGetNext(out var {sourceItemName})) {{");
            indent="        ";
        }

        var currentName = sourceItemName;
        for(var index = 0;index<groupByIndex;index++) {
            var st = pipeline.Stages[index];
            if(st.Kind==PipelineStageKind.Where) {
                var (preCode,condition) = this.FuncInvokeConditionStatic(st.Func!,nameof(PipelineStageKind.Where),$"__condPreTemp{this.result}_{index}",currentName);
                if(!string.IsNullOrEmpty(preCode)) {
                    builder.AppendLine(IndentLines(preCode,indent));
                }
                builder.AppendLine($"{indent}if(!{WrapConditionExpression(condition)}) continue;");
            } else if(st.Kind==PipelineStageKind.Select) {
                var nextName = $"__preItem{this.result}_{index+1}";
                builder.AppendLine($"{indent}{st.OutputType} {nextName}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(st.Func!,nameof(PipelineStageKind.Select),nextName,currentName),indent));
                currentName=nextName;
            } else if(st.Kind==PipelineStageKind.Cast) {
                var nextName = $"__preItem{this.result}_{index+1}";
                builder.AppendLine($"{indent}var {nextName}=({st.OutputType})(object?){currentName};");
                currentName=nextName;
            }
        }

        var keyName = $"__k{this.result}";
        builder.AppendLine($"{indent}{keyTypeName} {keyName}=default!;");
        builder.AppendLine(IndentLines(this.FuncAssignStatic(stage.Func!,nameof(PipelineStageKind.GroupBy),keyName,currentName),indent));

        var groupElementName=currentName;
        if(stage.SecondFunc is { } elemSelector){
            groupElementName=$"__groupElem{this.result}";
            builder.AppendLine($"{indent}{stage.InnerElementType} {groupElementName}=default!;");
            builder.AppendLine(IndentLines(this.FuncAssignStatic(elemSelector,nameof(PipelineStageKind.GroupBy),groupElementName,currentName),indent));
        }
        if(canUseDense) {
            builder.AppendLine($"{indent}var __shiftedKey{this.result}={keyName}-({keyMin});");
            builder.AppendLine($"{indent}if((uint)__shiftedKey{this.result}<(uint){countsName}.Length) {{");
            if(isSimpleDenseCount) {
                builder.AppendLine($"{indent}    if({countsName}[__shiftedKey{this.result}]++==0) {{");
                builder.AppendLine($"{indent}        {orderName}[{groupCountName}++]=(int)__shiftedKey{this.result};");
                builder.AppendLine($"{indent}    }}");
            } else {
                builder.AppendLine($"{indent}    var __exists={seenName}[__shiftedKey{this.result}]!=0;");
                builder.AppendLine($"{indent}    if(!__exists) {{");
                builder.AppendLine($"{indent}        {seenName}[__shiftedKey{this.result}]=1;");
                builder.AppendLine($"{indent}        {orderName}[{groupCountName}++]=(int)__shiftedKey{this.result};");
                builder.AppendLine($"{indent}    }}");
                builder.AppendLine($"{indent}    ref var __acc=ref {countsName}[__shiftedKey{this.result}];");
                builder.AppendLine(aggPlan.RenderAccumulatorUpdate("__acc",groupElementName,indent+"    "));
            }
            builder.AppendLine($"{indent}}}");
        } else {
            builder.AppendLine(aggPlan.RenderAccumulate(mapName,keyName,groupElementName,indent,groupLimitName));
        }

        builder.AppendLine("    }");

        if(hasOrder){
            var orderStage=pipeline.Stages[orderStageIndex];
            var isDescending=orderStage.Kind==PipelineStageKind.OrderByDescending;
            var orderKeyType=orderStage.KeyType;
            if(orderKeyType is null){
                if(orderStage.Func?.ReturnTypeName is { } retType){
                    orderKeyType=retType;
                }else{
                    orderKeyType=orderStage.InputType??pipeline.ElementType;
                }
            }
            var comparerStructName=$"{this.Struct}_OrderDirectComparer";
            var comparerVarName=$"__orderDirectComp{this.result}";
            string comparerArg;
            if(string.IsNullOrEmpty(orderStage.Value)){
                comparerArg="null";
            }else{
                comparerArg=ComparerExpressionSupport.RenderOrderComparer(orderStage.Value!,orderKeyType);
            }
            var nName=$"__groupCount{this.result}";
            var indexesName=$"__indexes{this.result}";
            var keysName=$"__sortKeys{this.result}";
            var indexesPoolName=$"__indexesPool{this.result}";
            var keysPoolName=$"__sortKeysPool{this.result}";
            var orderValuesPoolName=$"__orderValuesPool{this.result}";
            var iName=$"__i{this.result}";
            var outIdxName=$"__outIdx{this.result}";

            builder.AppendLine($"    if({countExpr}==0) {{");
            if(terminalKind==PipelineTerminalKind.ToArray){
                builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            }else{
                builder.AppendLine($"        {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>();");
            }
            builder.AppendLine("    } else {");
            builder.AppendLine($"        var {nName}={countExpr};");
            string finalCountName;
            if(takeStageIndex>=0){
                var takeStage=pipeline.Stages[takeStageIndex];
                var takeCountExpr=takeStage.Value!;
                finalCountName=$"__finalCount{this.result}";
                builder.AppendLine($"        var {finalCountName}=global::System.Math.Max(0,global::System.Math.Min({nName},{takeCountExpr}));");
            }else{
                finalCountName=nName;
            }
            builder.AppendLine($"        if({finalCountName}==0) {{");
            if(terminalKind==PipelineTerminalKind.ToArray){
                builder.AppendLine($"            {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            }else{
                builder.AppendLine($"            {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>();");
            }
            builder.AppendLine("        } else {");
            if(terminalKind==PipelineTerminalKind.ToArray){
                builder.AppendLine($"            {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({finalCountName});");
            }else{
                builder.AppendLine($"            {actualVariableName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({finalCountName});");
                builder.AppendLine($"            global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{finalCountName});");
                builder.AppendLine($"            var __destSpan{this.result}=global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName});");
            }
            // 並べ替えの前の値(集約の結果と、その後の Select)は各グループで1回だけ計算して溜め、並べ替えた後はそれを使う
            // (System.Linq の OrderBy は、手前の Select の結果を溜めて並べ替える)。鍵は2件以上のときだけ評価する。
            var orderInputType = orderStageIndex-1>groupByIndex ? pipeline.Stages[orderStageIndex-1].OutputType : stage.OutputType;
            var orderValuesName = $"__orderValues{this.result}";
            bool isDenseStackOrder = canUseDense && IsUnmanagedScalarType(orderKeyType) && IsUnmanagedScalarType(orderInputType);
            if(!isDenseStackOrder) {
                builder.AppendLine($"            int[]? {indexesPoolName}=null;");
                builder.AppendLine($"            {orderKeyType}[]? {keysPoolName}=null;");
                builder.AppendLine($"            {orderInputType}[]? {orderValuesPoolName}=null;");
                builder.AppendLine($"            var __indexesInline{this.result}=default(global::Seamless.Linq.GeneratedCodeHelpers.InlineBuffer16<int>);");
                builder.AppendLine($"            var __keysInline{this.result}=default(global::Seamless.Linq.GeneratedCodeHelpers.InlineBuffer16<{orderKeyType}>);");
                builder.AppendLine($"            var __orderValuesInline{this.result}=default(global::Seamless.Linq.GeneratedCodeHelpers.InlineBuffer16<{orderInputType}>);");
                builder.AppendLine($"            global::System.Span<int> {indexesName}={nName}<=16 ? ((global::System.Span<int>)__indexesInline{this.result}).Slice(0,{nName}) : new global::System.Span<int>({indexesPoolName}=global::System.Buffers.ArrayPool<int>.Shared.Rent({nName}),0,{nName});");
                builder.AppendLine($"            global::System.Span<{orderKeyType}> {keysName}={nName}<=16 ? ((global::System.Span<{orderKeyType}>)__keysInline{this.result}).Slice(0,{nName}) : new global::System.Span<{orderKeyType}>({keysPoolName}=global::System.Buffers.ArrayPool<{orderKeyType}>.Shared.Rent({nName}),0,{nName});");
                builder.AppendLine($"            global::System.Span<{orderInputType}> {orderValuesName}={nName}<=16 ? ((global::System.Span<{orderInputType}>)__orderValuesInline{this.result}).Slice(0,{nName}) : new global::System.Span<{orderInputType}>({orderValuesPoolName}=global::System.Buffers.ArrayPool<{orderInputType}>.Shared.Rent({nName}),0,{nName});");
                builder.AppendLine("            try {");
            } else {
                builder.AppendLine($"            global::System.Span<int> {indexesName}=stackalloc int[{nName}];");
                builder.AppendLine($"            global::System.Span<{orderKeyType}> {keysName}=stackalloc {orderKeyType}[{nName}];");
                builder.AppendLine($"            global::System.Span<{orderInputType}> {orderValuesName}=stackalloc {orderInputType}[{nName}];");
                builder.AppendLine("            {");
            }
            builder.AppendLine($"                for(var {iName}=0;{iName}<{nName};{iName}++) {{");
            builder.AppendLine($"                    {indexesName}[{iName}]={iName};");
            builder.AppendLine(GetKeyValueStatement(iName,"                    "));
            builder.AppendLine($"                    {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");

            var currentOrderInput="__resItem";
            for(var stIdx=groupByIndex+1;stIdx<orderStageIndex;stIdx++){
                var midStage=pipeline.Stages[stIdx];
                if(midStage.Kind==PipelineStageKind.Select){
                    var nextName=$"__midItem{this.result}_{stIdx}";
                    builder.AppendLine($"                    {midStage.OutputType} {nextName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(midStage.Func!,nameof(PipelineStageKind.Select),nextName,currentOrderInput),"                    "));
                    currentOrderInput=nextName;
                }else if(midStage.Kind==PipelineStageKind.Cast){
                    var nextName=$"__midItem{this.result}_{stIdx}";
                    builder.AppendLine($"                    var {nextName}=({midStage.OutputType})(object?){currentOrderInput};");
                    currentOrderInput=nextName;
                }
            }

            builder.AppendLine($"                    {orderValuesName}[{iName}]={currentOrderInput};");
            builder.AppendLine($"                    if({nName}>1) {{");
            if(orderStage.Func is not null){
                builder.AppendLine($"                        {orderKeyType} __keyVal{this.result}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(orderStage.Func,nameof(PipelineStageKind.OrderBy),$"__keyVal{this.result}",currentOrderInput),"                        "));
                builder.AppendLine($"                        {keysName}[{iName}]=__keyVal{this.result};");
            }else{
                builder.AppendLine($"                        {keysName}[{iName}]={currentOrderInput};");
            }
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
            builder.AppendLine($"                if({nName}>1) {{");
            var isIntOrderKey = (orderKeyType == "int" || orderKeyType == "System.Int32" || orderKeyType == "global::System.Int32") && (string.IsNullOrEmpty(orderStage.Value) || orderStage.Value == "null");
            if(isDenseStackOrder) {
                if(isIntOrderKey) {
                    var cmpOp = isDescending ? "<" : ">";
                    builder.AppendLine($"                    for(var __si=1;__si<{nName};__si++) {{");
                    builder.AppendLine($"                        var __currIdx={indexesName}[__si];");
                    builder.AppendLine($"                        var __currKey={keysName}[__currIdx];");
                    builder.AppendLine($"                        var __sj=__si-1;");
                    builder.AppendLine($"                        while(__sj>=0&&{keysName}[{indexesName}[__sj]]{cmpOp}__currKey) {{");
                    builder.AppendLine($"                            {indexesName}[__sj+1]={indexesName}[__sj];");
                    builder.AppendLine($"                            __sj--;");
                    builder.AppendLine($"                        }}");
                    builder.AppendLine($"                        {indexesName}[__sj+1]=__currIdx;");
                    builder.AppendLine($"                    }}");
                } else {
                    builder.AppendLine($"                    global::Seamless.Linq.GeneratedCodeHelpers.InsertionSortIndexes<{orderKeyType}>({indexesName},{keysName},{comparerArg},{(isDescending ? "true" : "false")});");
                }
            } else {
                builder.AppendLine($"                    if({nName}<=16) {{");
                if(isIntOrderKey){
                    builder.AppendLine($"                        global::Seamless.Linq.GeneratedCodeHelpers.InsertionSortIndexes({indexesName},{keysName},{(isDescending ? "true" : "false")});");
                }else{
                    builder.AppendLine($"                        global::Seamless.Linq.GeneratedCodeHelpers.InsertionSortIndexes<{orderKeyType}>({indexesName},{keysName},{comparerArg},{(isDescending ? "true" : "false")});");
                }
                builder.AppendLine("                    } else {");
                builder.AppendLine($"                        var {comparerVarName}=new {comparerStructName}({keysPoolName}!,{comparerArg});");
                builder.AppendLine($"                        global::Seamless.Linq.GeneratedCodeHelpers.SortIndexes({indexesPoolName}!,{nName},{comparerVarName});");
                builder.AppendLine("                    }");
            }
            builder.AppendLine("                }");
            builder.AppendLine($"                for(var {outIdxName}=0;{outIdxName}<{finalCountName};{outIdxName}++) {{");
            builder.AppendLine($"                    var __sortedIdx{this.result}={indexesName}[{outIdxName}];");
            builder.AppendLine($"                    var __orderedItem{this.result}={orderValuesName}[__sortedIdx{this.result}];");

            var currentFinalItem=$"__orderedItem{this.result}";
            for(var stIdx=orderStageIndex+1;stIdx<pipeline.Stages.Count;stIdx++){
                if(stIdx==takeStageIndex){
                    continue;
                }
                var midStage=pipeline.Stages[stIdx];
                if(midStage.Kind==PipelineStageKind.Select){
                    var nextName=$"__finalItem{this.result}_{stIdx}";
                    builder.AppendLine($"                    {midStage.OutputType} {nextName}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(midStage.Func!,nameof(PipelineStageKind.Select),nextName,currentFinalItem),"                    "));
                    currentFinalItem=nextName;
                }else if(midStage.Kind==PipelineStageKind.Cast){
                    var nextName=$"__finalItem{this.result}_{stIdx}";
                    builder.AppendLine($"                    var {nextName}=({midStage.OutputType})(object?){currentFinalItem};");
                    currentFinalItem=nextName;
                }
            }
            if(terminalKind==PipelineTerminalKind.ToArray){
                builder.AppendLine($"                    {actualVariableName}[{outIdxName}]={currentFinalItem};");
            }else{
                builder.AppendLine($"                    __destSpan{this.result}[{outIdxName}]={currentFinalItem};");
            }
            builder.AppendLine("                }");
            if(!isDenseStackOrder) {
                builder.AppendLine("            } finally {");
                builder.AppendLine($"                if({indexesPoolName} is not null) global::System.Buffers.ArrayPool<int>.Shared.Return({indexesPoolName});");
                builder.AppendLine($"                if({keysPoolName} is not null) global::System.Buffers.ArrayPool<{orderKeyType}>.Shared.Return({keysPoolName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{orderKeyType}>());");
                builder.AppendLine($"                if({orderValuesPoolName} is not null) global::System.Buffers.ArrayPool<{orderInputType}>.Shared.Return({orderValuesPoolName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{orderInputType}>());");
                builder.AppendLine("            }");
            } else {
                builder.AppendLine("            }");
            }
            builder.AppendLine("        }");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }

        if(!hasPostFilter&&(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount)) {
            builder.AppendLine($"    {actualVariableName}=({actualTypeName}){countExpr};");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(!hasPostFilter&&terminalKind==PipelineTerminalKind.Any) {
            builder.AppendLine($"    {actualVariableName}={countExpr}>0;");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(!hasPostFilter&&terminalKind==PipelineTerminalKind.ToArray) {
            var iName = $"__i{this.result}";
            builder.AppendLine($"    if({countExpr}==0) {{");
            builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            builder.AppendLine("    } else {");
            builder.AppendLine($"        {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countExpr});");
            builder.AppendLine($"        for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"            "));
            builder.AppendLine($"            {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            var afterName = this.AppendPostGroupByStages(builder,"__resItem","            ",groupByIndex);
            builder.AppendLine($"            {actualVariableName}[{iName}]={afterName};");
            builder.AppendLine("        }");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(!hasPostFilter&&terminalKind==PipelineTerminalKind.ToList) {
            var iName = $"__i{this.result}";
            builder.AppendLine($"    {actualVariableName}=new({countExpr});");
            builder.AppendLine($"    global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},{countExpr});");
            builder.AppendLine($"    var __destSpan{this.result}=global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName});");
            builder.AppendLine($"    for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"        "));
            builder.AppendLine($"        {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            var afterName = this.AppendPostGroupByStages(builder,"__resItem","        ",groupByIndex);
            builder.AppendLine($"        __destSpan{this.result}[{iName}]={afterName};");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind==PipelineTerminalKind.Sum) {
            var iName = $"__i{this.result}";
            builder.AppendLine($"    {actualVariableName}={Sum.InitialValue(actualTypeName)};");
            builder.AppendLine($"    for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"        "));
            builder.AppendLine($"        {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            var afterName = this.AppendPostGroupByStages(builder,"__resItem","        ",groupByIndex);
            builder.AppendLine($"        {Sum.Accumulate(actualTypeName,actualVariableName,afterName)}");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault) {
            var foundName = $"__found{this.result}";
            builder.AppendLine($"    {actualVariableName}=default!;");
            builder.AppendLine($"    var {foundName}=false;");
            var iName = $"__i{this.result}";
            builder.AppendLine($"    for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"        "));
            builder.AppendLine($"        {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            var afterName = this.AppendPostGroupByStages(builder,"__resItem","        ",groupByIndex);
            builder.AppendLine($"        {actualVariableName}={afterName};");
            builder.AppendLine($"        {foundName}=true;");
            builder.AppendLine("        break;");
            builder.AppendLine("    }");
            if(terminalKind==PipelineTerminalKind.First) {
                builder.AppendLine($"    if(!{foundName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            }
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind is PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault) {
            var foundName = $"__found{this.result}";
            builder.AppendLine($"    {actualVariableName}=default!;");
            builder.AppendLine($"    var {foundName}=false;");
            var iName = $"__i{this.result}";
            builder.AppendLine($"    for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"        "));
            builder.AppendLine($"        {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            var afterName = this.AppendPostGroupByStages(builder,"__resItem","        ",groupByIndex);
            builder.AppendLine($"        {actualVariableName}={afterName};");
            builder.AppendLine($"        {foundName}=true;");
            builder.AppendLine("    }");
            if(terminalKind==PipelineTerminalKind.Last) {
                builder.AppendLine($"    if(!{foundName}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            }
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
            builder.AppendLine($"    {actualVariableName}=0;");
            var iName = $"__i{this.result}";
            builder.AppendLine($"    for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"        "));
            builder.AppendLine($"        {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            this.AppendPostGroupByStages(builder,"__resItem","        ",groupByIndex);
            builder.AppendLine($"        {actualVariableName}++;");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind==PipelineTerminalKind.Any) {
            builder.AppendLine($"    {actualVariableName}=false;");
            var iName = $"__i{this.result}";
            builder.AppendLine($"    for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"        "));
            builder.AppendLine($"        {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            this.AppendPostGroupByStages(builder,"__resItem","        ",groupByIndex);
            builder.AppendLine($"        {actualVariableName}=true;");
            builder.AppendLine("        break;");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind==PipelineTerminalKind.ToArray) {
            var poolBuffer = $"__poolBuffer{this.result}";
            var poolCount = $"__poolCount{this.result}";
            var poolNext = $"__poolNext{this.result}";
            var iName = $"__i{this.result}";
            builder.AppendLine($"    var {poolBuffer}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent(16);");
            builder.AppendLine($"    var {poolCount}=0;");
            builder.AppendLine("    try {");
            builder.AppendLine($"        for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"            "));
            builder.AppendLine($"            {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            var afterName = this.AppendPostGroupByStages(builder,"__resItem","            ",groupByIndex);
            builder.AppendLine($"            if({poolCount}=={poolBuffer}.Length) {{");
            builder.AppendLine($"                var {poolNext}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({poolBuffer}.Length*2);");
            builder.AppendLine($"                global::System.Array.Copy({poolBuffer},{poolNext},{poolCount});");
            builder.AppendLine($"                global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({poolBuffer},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
            builder.AppendLine($"                {poolBuffer}={poolNext};");
            builder.AppendLine("            }");
            builder.AppendLine($"            {poolBuffer}[{poolCount}++]={afterName};");
            builder.AppendLine("        }");
            builder.AppendLine($"        if({poolCount}==0) {{");
            builder.AppendLine($"            {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            builder.AppendLine("        } else {");
            builder.AppendLine($"            {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({poolCount});");
            builder.AppendLine($"            global::System.Array.Copy({poolBuffer},{actualVariableName},{poolCount});");
            builder.AppendLine("        }");
            builder.AppendLine("    } finally {");
            builder.AppendLine($"        global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({poolBuffer},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind==PipelineTerminalKind.ToList) {
            var iName = $"__i{this.result}";
            builder.AppendLine($"    {actualVariableName}=new();");
            builder.AppendLine($"    for(var {iName}=0;{iName}<{countExpr};{iName}++) {{");
            builder.AppendLine(GetKeyValueStatement(iName,"        "));
            builder.AppendLine($"        {stage.OutputType} __resItem={StaticProjectedResult(stage,aggPlan)};");
            var afterName = this.AppendPostGroupByStages(builder,"__resItem","        ",groupByIndex);
            builder.AppendLine($"        {actualVariableName}.Add({afterName});");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        builder.AppendLine("}");
        return null;
    }

    private string? TryRenderConsumeBasedDirectScalar(string actualVariableName,string actualTypeName) {
        if(this.RequiresSumOrderFallback){
            return null;
        }
        if(terminalKind is not (PipelineTerminalKind.Sum or PipelineTerminalKind.Average or PipelineTerminalKind.Min or PipelineTerminalKind.Max or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault or PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy or PipelineTerminalKind.Aggregate or PipelineTerminalKind.Count or PipelineTerminalKind.LongCount or PipelineTerminalKind.Any or PipelineTerminalKind.All or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault or PipelineTerminalKind.Contains or PipelineTerminalKind.ToList or PipelineTerminalKind.ToArray or PipelineTerminalKind.ToHashSet)) {
            return null;
        }
        var placeholder = $"__FLINQ_CONSUME_{this.result}__";
        string? consumeStatement = null;
        List<PipelineStage>? afterStages = null;

        // パス1: SelectMany ステージを持つパイプラインの場合、pipeline.GetConsumeExecutionStatement を使って入れ子ループを展開
        if(pipeline.Stages.Any(static s => s.Kind==PipelineStageKind.SelectMany)) {
            try {
                var fullStatement = pipeline.GetConsumeExecutionStatement(placeholder);
                if(!string.IsNullOrWhiteSpace(fullStatement)
                    &&!fullStatement.Contains($"__ce{pipeline.FragmentIndex}.TryGetNext")
                    &&!fullStatement.Contains("GetRemainingEnumerator")
                    &&fullStatement.Contains($"{placeholder}.Consume(")) {
                    consumeStatement=fullStatement;
                    afterStages=new List<PipelineStage>();
                } else {
                }
            } catch(NotSupportedException) {
            }
        } else {
        }

        if(consumeStatement is null) {
            if(pipeline.Source is not (Join or Zip or Zip_resultSelector or GroupJoin or SelectManyBase or CountBy or AggregateBy or SetBase or SetByBase or DistinctBase or DistinctByBase)) {
                return null;
            }
            if(!this.CanUseConsumeBasedDirectScalar(out afterStages)) {
                return null;
            }
            try {
                consumeStatement=pipeline.Source.GetConsumeExecutionStatement(placeholder);
            } catch(NotSupportedException) {
                return null;
            }
            if(string.IsNullOrWhiteSpace(consumeStatement)
                ||consumeStatement.Contains($"__ce{pipeline.Source.FragmentIndex}.TryGetNext")
                ||consumeStatement.Contains("GetRemainingEnumerator")
                ||!consumeStatement.Contains($"{placeholder}.Consume(")) {
                return null;
            } else {
            }
        }

        afterStages??=new List<PipelineStage>();
        var builder = new StringBuilder();
        var endLabel = $"__consumeEnd{this.result}";
        var foundVar = $"__consumeFound{this.result}";

        var afterFuncs=afterStages.Where(static st => st.Func is not null).Select(static st => st.Func!).ToArray();
        if(afterFuncs.Length>0){
            var hoisted=this.HoistedLocalDeclarations(afterFuncs);
            if(!string.IsNullOrEmpty(hoisted)){
                builder.AppendLine(hoisted);
            }
            var staticDelegates=this.StaticDelegateLocalDeclarations(afterFuncs);
            if(!string.IsNullOrEmpty(staticDelegates)){
                builder.AppendLine(staticDelegates);
            }
        }

        var listBufferName = $"__consumeList{this.result}";
        var poolBufferName = $"__consumePoolBuffer{this.result}";
        var poolCountName = $"__consumePoolCount{this.result}";
        var poolNextName = $"__consumePoolNext{this.result}";
        for(var i = 0;i<afterStages.Count;i++) {
            var st = afterStages[i];
            if(st.Kind==PipelineStageKind.Skip) {
                builder.AppendLine($"var __stageSkip{this.result}_{i+1}=0;");
            } else if(st.Kind==PipelineStageKind.Take) {
                builder.AppendLine($"var __stageTake{this.result}_{i+1}=0;");
            } else {
            }
        }
        if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=0;");
        } else if(terminalKind==PipelineTerminalKind.Any) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
        } else if(terminalKind==PipelineTerminalKind.Contains) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=false;");
        } else if(terminalKind==PipelineTerminalKind.All) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=true;");
        } else if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
            builder.AppendLine($"var {foundVar}=false;");
        } else if(terminalKind==PipelineTerminalKind.Sum) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}={Sum.InitialValue(actualTypeName)};");
        } else if(terminalKind==PipelineTerminalKind.Average) {
            var accType = actualTypeName=="decimal" ? "decimal" : "double";
            var zeroLit = actualTypeName=="decimal" ? "0m" : "0.0";
            builder.AppendLine($"long __count{this.result}=0;");
            builder.AppendLine($"{accType} __sum{this.result}={zeroLit};");
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
        } else if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
            builder.AppendLine($"var {foundVar}=false;");
            builder.AppendLine($"var __comparer{this.result}=global::System.Collections.Generic.Comparer<{actualTypeName}>.Default;");
        } else if(terminalKind is PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
            builder.AppendLine($"var {foundVar}=false;");
            builder.AppendLine($"var __targetIndex{this.result}={terminalValue};");
            builder.AppendLine($"var __count{this.result}=0;");
        } else if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
            var keyType = func1?.ReturnTypeName??"object";
            builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
            builder.AppendLine($"var {foundVar}=false;");
            builder.AppendLine($"{keyType} __bestKey{this.result}=default!;");
            builder.AppendLine($"var __comparer{this.result}=global::System.Collections.Generic.Comparer<{keyType}>.Default;");
        } else if(terminalKind==PipelineTerminalKind.Aggregate) {
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
            var accType = func1?.ReturnTypeName??actualTypeName;
            var hasSeed = terminalValue is not null;
            if(hasSeed) {
                builder.AppendLine($"{accType} __acc{this.result}={terminalValue};");
            } else {
                builder.AppendLine($"var {foundVar}=false;");
                builder.AppendLine($"{accType} __acc{this.result}=default!;");
            }
        } else if(terminalKind==PipelineTerminalKind.ToList) {
            builder.AppendLine($"{actualTypeName} {actualVariableName}=new();");
        } else if(terminalKind==PipelineTerminalKind.ToHashSet) {
            var comparerArg = string.IsNullOrEmpty(comparerValue) ? string.Empty : comparerValue;
            builder.AppendLine($"{actualTypeName} {actualVariableName}=new({comparerArg});");
        } else if(terminalKind==PipelineTerminalKind.ToArray) {
            var rentCapExpr = "16";
            if(pipeline.Source is GroupJoin gj && gj.TransactionOuter.DirectArrayExpression is { } outerArrExpr
                && afterStages.All(static s => s.Kind is PipelineStageKind.Select or PipelineStageKind.Cast)) {
                rentCapExpr = $"global::System.Math.Max(16, {outerArrExpr}.Length)";
            }
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
            builder.AppendLine($"var {poolBufferName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({rentCapExpr});");
            builder.AppendLine($"var {poolCountName}=0;");
            builder.AppendLine("try {");
        }

        var escapedPlaceholder = global::System.Text.RegularExpressions.Regex.Escape(placeholder);
        var pattern = $@"(?<indent>[ \t]*){escapedPlaceholder}\.Consume\((?<arg>.+?)\);";
        var replacedStatement = global::System.Text.RegularExpressions.Regex.Replace(consumeStatement,pattern,match => {
            var indent = match.Groups["indent"].Value;
            var arg = match.Groups["arg"].Value;
            var sb = new StringBuilder();
            var currentItem = arg;
            for(var i = 0;i<afterStages.Count;i++) {
                var st = afterStages[i];
                // Take の上限に達していたら、上流のラムダを呼ぶ前に抜ける(TakeGuard を参照)。
                foreach(var takeIndex in TakeGuard.TakesGuardedBefore(afterStages,i)) {
                    sb.AppendLine($"{indent}if(__stageTake{this.result}_{takeIndex+1}>={afterStages[takeIndex].Value}) {{");
                    sb.AppendLine($"{indent}    goto {endLabel};");
                    sb.AppendLine($"{indent}}}");
                }
                if(st.Kind==PipelineStageKind.Cast) {
                    var nextName = $"__stageItem{this.result}_{i+1}";
                    sb.AppendLine($"{indent}var {nextName}=({st.OutputType})(object?){currentItem};");
                    currentItem=nextName;
                } else if(st.Kind==PipelineStageKind.Select) {
                    var nextName = $"__stageItem{this.result}_{i+1}";
                    sb.AppendLine($"{indent}{st.OutputType} {nextName}=default!;");
                    sb.AppendLine(IndentLines(this.FuncAssignStatic(st.Func!,nameof(PipelineStageKind.Select),nextName,currentItem),indent));
                    currentItem=nextName;
                } else if(st.Kind==PipelineStageKind.Where) {
                    var condName = $"__stageCond{this.result}_{i+1}";
                    sb.AppendLine($"{indent}bool {condName}=default!;");
                    sb.AppendLine(IndentLines(this.FuncAssignStatic(st.Func!,nameof(PipelineStageKind.Where),condName,currentItem),indent));
                    sb.AppendLine(indent+QueryProbeMarkers.ObserveWhereValue(currentItem));
                    sb.AppendLine($"{indent}if(!{PlanConditionMarker(st.Func!)}{condName}) continue;");
                } else if(st.Kind==PipelineStageKind.Skip) {
                    var skipVar = $"__stageSkip{this.result}_{i+1}";
                    sb.AppendLine($"{indent}if({skipVar}<{st.Value}) {{");
                    sb.AppendLine($"{indent}    {skipVar}++;");
                    sb.AppendLine($"{indent}    continue;");
                    sb.AppendLine($"{indent}}}");
                } else if(st.Kind==PipelineStageKind.Take) {
                    var takeVar = $"__stageTake{this.result}_{i+1}";
                    sb.AppendLine($"{indent}if({takeVar}>={st.Value}) {{");
                    sb.AppendLine($"{indent}    goto {endLabel};");
                    sb.AppendLine($"{indent}}}");
                    sb.AppendLine($"{indent}{takeVar}++;");
                }
            }
            if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
                sb.Append($"{indent}{actualVariableName}++;");
            } else if(terminalKind==PipelineTerminalKind.Sum) {
                sb.Append($"{indent}{Sum.Accumulate(actualTypeName,actualVariableName,currentItem)}");
            } else if(terminalKind==PipelineTerminalKind.Average) {
                sb.AppendLine($"{indent}__count{this.result}++;");
                sb.Append($"{indent}__sum{this.result}+={currentItem};");
            } else if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
                var compOp = "<0";
                if(terminalKind==PipelineTerminalKind.Max) {
                    compOp=">0";
                }
                sb.AppendLine($"{indent}if((object?){currentItem} is not null) {{");
                sb.AppendLine($"{indent}    if(!{foundVar}) {{");
                sb.AppendLine($"{indent}        {actualVariableName}={currentItem};");
                sb.AppendLine($"{indent}        {foundVar}=true;");
                sb.AppendLine($"{indent}    }} else if(__comparer{this.result}.Compare({currentItem},{actualVariableName}){compOp}) {{");
                sb.AppendLine($"{indent}        {actualVariableName}={currentItem};");
                sb.AppendLine($"{indent}    }}");
                sb.Append($"{indent}}}");
            } else if(terminalKind is PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
                sb.AppendLine($"{indent}if(__count{this.result}==__targetIndex{this.result}) {{");
                sb.AppendLine($"{indent}    {actualVariableName}={currentItem};");
                sb.AppendLine($"{indent}    {foundVar}=true;");
                sb.AppendLine($"{indent}    goto {endLabel};");
                sb.AppendLine($"{indent}}}");
                sb.Append($"{indent}__count{this.result}++;");
            } else if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
                var keyType = func1?.ReturnTypeName??"object";
                var keyName = $"__key{this.result}";
                var compOp = "<0";
                if(terminalKind==PipelineTerminalKind.MaxBy) {
                    compOp=">0";
                }
                sb.AppendLine($"{indent}{keyType} {keyName}=default!;");
                sb.AppendLine(IndentLines(this.FuncAssignStatic(func1!,"keySelector",keyName,currentItem),indent));
                sb.AppendLine($"{indent}if(!{foundVar}) {{");
                sb.AppendLine($"{indent}    {actualVariableName}={currentItem};");
                sb.AppendLine($"{indent}    __bestKey{this.result}={keyName};");
                sb.AppendLine($"{indent}    {foundVar}=true;");
                sb.AppendLine($"{indent}}} else if(__comparer{this.result}.Compare({keyName},__bestKey{this.result}){compOp}) {{");
                sb.AppendLine($"{indent}    {actualVariableName}={currentItem};");
                sb.AppendLine($"{indent}    __bestKey{this.result}={keyName};");
                sb.AppendLine($"{indent}}}");
            } else if(terminalKind==PipelineTerminalKind.Aggregate) {
                var accType = func1?.ReturnTypeName??actualTypeName;
                var hasSeed = terminalValue is not null;
                var nextAccName = $"__nextAcc{this.result}";
                if(hasSeed) {
                    sb.AppendLine($"{indent}{accType} {nextAccName}=default!;");
                    sb.AppendLine(IndentLines(this.FuncAssignStatic(func1!,"func",nextAccName,$"__acc{this.result}",currentItem),indent));
                    sb.AppendLine($"{indent}__acc{this.result}={nextAccName};");
                } else {
                    sb.AppendLine($"{indent}if(!{foundVar}) {{");
                    sb.AppendLine($"{indent}    __acc{this.result}=({accType})(object?){currentItem}!;");
                    sb.AppendLine($"{indent}    {foundVar}=true;");
                    sb.AppendLine($"{indent}}} else {{");
                    sb.AppendLine($"{indent}    {accType} {nextAccName}=default!;");
                    sb.AppendLine(IndentLines(this.FuncAssignStatic(func1!,"func",nextAccName,$"__acc{this.result}",currentItem),$"{indent}    "));
                    sb.AppendLine($"{indent}    __acc{this.result}={nextAccName};");
                    sb.AppendLine($"{indent}}}");
                }
            } else if(terminalKind==PipelineTerminalKind.Any) {
                sb.AppendLine($"{indent}{actualVariableName}=true;");
                sb.Append($"{indent}goto {endLabel};");
            } else if(terminalKind==PipelineTerminalKind.Contains) {
                var comparerExpr = comparerValue is null ? null : $"({comparerValue})";
                if(comparerExpr is not null) {
                    sb.AppendLine($"{indent}if({comparerExpr}.Equals({currentItem}, {terminalValue})) {{");
                } else {
                    sb.AppendLine($"{indent}if(global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default.Equals({currentItem}, {terminalValue})) {{");
                }
                sb.AppendLine($"{indent}    {actualVariableName}=true;");
                sb.AppendLine($"{indent}    goto {endLabel};");
                sb.Append($"{indent}}}");
            } else if(terminalKind==PipelineTerminalKind.All) {
                var condName = $"__allCond{this.result}";
                sb.AppendLine($"{indent}bool {condName}=default!;");
                sb.AppendLine(IndentLines(this.FuncAssignStatic(func1!,"All",condName,currentItem),indent));
                sb.AppendLine($"{indent}if(!{condName}) {{");
                sb.AppendLine($"{indent}    {actualVariableName}=false;");
                sb.AppendLine($"{indent}    goto {endLabel};");
                sb.Append($"{indent}}}");
            } else if(terminalKind is PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault) {
                sb.AppendLine($"{indent}{actualVariableName}={currentItem};");
                sb.AppendLine($"{indent}{foundVar}=true;");
                sb.Append($"{indent}goto {endLabel};");
            } else if(terminalKind is PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault) {
                sb.AppendLine($"{indent}{actualVariableName}={currentItem};");
                sb.Append($"{indent}{foundVar}=true;");
            } else if(terminalKind==PipelineTerminalKind.ToList) {
                sb.Append($"{indent}{actualVariableName}.Add({currentItem});");
            } else if(terminalKind==PipelineTerminalKind.ToHashSet) {
                sb.Append($"{indent}{actualVariableName}.Add({currentItem});");
            } else if(terminalKind==PipelineTerminalKind.ToArray) {
                sb.AppendLine($"{indent}if({poolCountName}=={poolBufferName}.Length) {{");
                sb.AppendLine($"{indent}    var {poolNextName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({poolBufferName}.Length*2);");
                sb.AppendLine($"{indent}    global::System.Array.Copy({poolBufferName},{poolNextName},{poolCountName});");
                sb.AppendLine($"{indent}    global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({poolBufferName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
                sb.AppendLine($"{indent}    {poolBufferName}={poolNextName};");
                sb.AppendLine($"{indent}}}");
                sb.Append($"{indent}{poolBufferName}[{poolCountName}++]={currentItem};");
            }
            // Take の上限に達したら、この要素を使い終えた直後に抜ける(次の要素の上流 = Zip の結果選択子など を動かさない)。
            // Any / First 系は、その時点で goto 済みなので足さない。
            if(terminalKind is not (PipelineTerminalKind.Any or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault)) {
                for(var i = 0;i<afterStages.Count;i++) {
                    if(afterStages[i].Kind==PipelineStageKind.Take&&afterStages[i].Value is not null) {
                        sb.AppendLine();
                        sb.Append($"{indent}if(__stageTake{this.result}_{i+1}>={afterStages[i].Value}) goto {endLabel};");
                    }
                }
            }
            return sb.ToString();
        });

        builder.AppendLine(replacedStatement);

        if(terminalKind==PipelineTerminalKind.ToArray) {
            // Take で打ち切るとき(goto)も、配列を作る処理を通る必要がある。ラベルは try の中、配列を作る処理の直前に置く
            // (try の外に置くと、配列の代入を飛ばして CS0165 になる)。goto で try から出ても、プールの返却は finally が行う。
            if(afterStages.Any(static st => st.Kind==PipelineStageKind.Take)) {
                builder.AppendLine($"    {endLabel}:;");
            }
            builder.AppendLine($"    if({poolCountName}==0) {{");
            builder.AppendLine($"        {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            builder.AppendLine("    } else {");
            builder.AppendLine($"        {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({poolCountName});");
            builder.AppendLine($"        global::System.Array.Copy({poolBufferName},{actualVariableName},{poolCountName});");
            builder.AppendLine("    }");
            builder.AppendLine("} finally {");
            builder.AppendLine($"    global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({poolBufferName},clearArray:global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<{pipeline.ElementType}>());");
            builder.AppendLine("}");
        }

        var hasEarlyExit = terminalKind is PipelineTerminalKind.Any or PipelineTerminalKind.Contains or PipelineTerminalKind.All or PipelineTerminalKind.First or PipelineTerminalKind.FirstOrDefault or PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault;
        var hasTakeStage = afterStages.Any(static st => st.Kind==PipelineStageKind.Take);
        if(hasEarlyExit||(hasTakeStage&&terminalKind!=PipelineTerminalKind.ToArray)) {
            builder.AppendLine($"{endLabel}:;");
            if(terminalKind==PipelineTerminalKind.First) {
                builder.AppendLine($"if(!{foundVar}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            }
            if(terminalKind==PipelineTerminalKind.ElementAt) {
                builder.AppendLine($"if(!{foundVar}) throw new global::System.ArgumentOutOfRangeException(\"index\");");
            }
        }
        if(terminalKind==PipelineTerminalKind.Last) {
            builder.AppendLine($"if(!{foundVar}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        }
        if(terminalKind==PipelineTerminalKind.Average) {
            builder.AppendLine($"if(__count{this.result}==0) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            builder.AppendLine($"{actualVariableName}=({actualTypeName})(__sum{this.result}/__count{this.result});");
        }
        if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
            builder.AppendLine($"if(!{foundVar}) {{");
            builder.AppendLine($"    if((object?)default({actualTypeName}) is not null) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            builder.AppendLine($"}}");
        }
        if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
            builder.AppendLine($"if(!{foundVar}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
        }
        if(terminalKind==PipelineTerminalKind.Aggregate) {
            var hasSeed = terminalValue is not null;
            if(!hasSeed) {
                builder.AppendLine($"if(!{foundVar}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
            }
            if(func2 is not null) {
                builder.AppendLine($"{actualTypeName} __finalResult{this.result}=default!;");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(func2,"resultSelector",$"__finalResult{this.result}",$"__acc{this.result}"),""));
                builder.AppendLine($"{actualVariableName}=__finalResult{this.result};");
            } else {
                builder.AppendLine($"{actualVariableName}=__acc{this.result};");
            }
        }

        return builder.ToString().TrimEnd();
    }

    public string GetDirectExecutionStatement(string actualVariableName,string actualTypeName) {
        var statement=this.GetDirectExecutionStatementCore(actualVariableName,actualTypeName);
        // 利用者が指定した順序ヒントを、採用した計画の根拠として生成コードに残す。
        return pipeline.OrderHint is { } hint?$"// [順序] WithOrder({hint})\n{statement}":statement;
    }

    private string PredicateLastLocal(string role){
        var preferred=$"__lastPredicate{role}{this.result}";
        return GeneratedNames.Current?.StableLocal($"LastPredicatePipeline:{this.FragmentIndex}:{role}",preferred)??preferred;
    }
    private string RenderPredicateLast(LastTerminalContract contract,string destination,string destinationType){
        var builder=new StringBuilder();
        this.AppendTerminalFuncDeclarations(builder);
        var found=this.PredicateLastLocal("Found");
        var item=this.PredicateLastLocal("Item");
        var keep=this.PredicateLastLocal("Keep");
        builder.AppendLine($"{destinationType} {destination}=default!;");
        var markFound=string.Empty;
        if(!contract.OrDefault){
            builder.AppendLine($"var {found}=false;");
            markFound=$"{found}=true;";
        }
        builder.AppendLine($"using(var {this.EnumeratorName()}={pipeline.GetEnumeratorExpression}){{");
        builder.AppendLine($"    while({this.EnumeratorName()}.TryGetNext(out var {item})){{");
        builder.AppendLine($"        bool {keep}=default!;");
        builder.AppendLine(IndentLines(this.FuncAssign(contract.Predicate!,"Last",keep,item),"        "));
        builder.AppendLine($"        if({keep}){{{destination}={item};{markFound}}}");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        if(!contract.OrDefault){builder.AppendLine($"if(!{found}) {contract.NoMatchThrow}");}
        return builder.ToString().TrimEnd();
    }

    private string GetDirectExecutionStatementCore(string actualVariableName,string actualTypeName) {
        if(this.TryRenderTransactionalJoin(actualVariableName,actualTypeName) is { } transactionJoin){
            return transactionJoin;
        }
        // 取引の表の GroupBy は、取引の所有する Lookup で集め、group を外へ返すときは所有配列へ移す(QueryGrouping.Materialize)。
        if(this.TryRenderTransactionalGrouping(actualVariableName,actualTypeName) is { } transactionGroup){
            return transactionGroup;
        }
        // Last/LastOrDefault は System.Linq と同じ評価順(後ろから・需要の分だけ)で描く経路を先に試す。
        if(terminalKind is PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault){
            var contract=new LastTerminalContract(terminalKind==PipelineTerminalKind.LastOrDefault,func1);
            if(OrderedLastDemandRenderer.TryRender(this,pipeline,contract,actualVariableName,actualTypeName) is { } orderedLastDemand){
                return orderedLastDemand;
            }
            if(LastDemandRenderer.TryRender(this,pipeline,contract,actualVariableName,actualTypeName) is { } lastDemand){
                return lastDemand;
            }
            if(contract.HasPredicate){
                return this.RenderPredicateLast(contract,actualVariableName,actualTypeName);
            }
        }
        if(this.TryRenderGroupByAggregateDirectExecution(actualVariableName,actualTypeName) is { } directGroupBy) {
            return directGroupBy;
        }
        var builder = new StringBuilder();
        if(terminalKind==PipelineTerminalKind.ToList) {
            if(this.RenderDirectSpanPipelineOrderBy(actualVariableName,actualTypeName) is { } directSpanOrderByList){
                return directSpanOrderByList;
            }else{
            }
            if(this.RenderDirectSpanPipelineToList(actualVariableName,actualTypeName) is { } directSpanPipeline) {
                return directSpanPipeline;
            }
            if(this.RenderDirectSpanPipelineToListWithFilter(actualVariableName,actualTypeName) is { } directSpanFilteredList) {
                return directSpanFilteredList;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } directConsumeList) {
                return directConsumeList;
            }
            // using ではなく try-finally なのは、遅経路のヘルパーへ enumerator を ref で渡すため。
            // using ローカルは読み取り専用で ref に渡せず、値渡しにするとコンストラクタで
            // プール配列を借りる enumerator（OrderBy 等）で二重 Return になる。
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
            builder.AppendLine($"var {this.EnumeratorName()}={pipeline.GetEnumeratorExpression};");
            builder.AppendLine("try {");
            builder.AppendLine($"    if({this.EnumeratorName()}.TryGetNonEnumeratedCount(out var __count{this.result})) {{");
            builder.AppendLine($"        {actualVariableName}=new(__count{this.result});");
            builder.AppendLine($"        global::System.Runtime.InteropServices.CollectionsMarshal.SetCount({actualVariableName},__count{this.result});");
            builder.AppendLine($"        var __destination{this.result}=global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan({actualVariableName});");
            builder.AppendLine($"        if(!{this.EnumeratorName()}.TryCopyTo(__destination{this.result},0)) {{");
            builder.AppendLine($"            var __index{this.result}=0;");
            builder.AppendLine($"            while({this.EnumeratorName()}.TryGetNext(out var __item{this.result})) __destination{this.result}[__index{this.result}++]=__item{this.result};");
            builder.AppendLine("        }");
            builder.AppendLine($"    }}else{{");
            builder.AppendLine($"        {actualVariableName}=global::Seamless.Linq.GeneratedCodeHelpers.ToListFromValueEnumerator<{pipeline.EnumeratorTypeName},{pipeline.ElementType}>(ref {this.EnumeratorName()});");
            builder.AppendLine($"    }}");
            builder.AppendLine("}");
            builder.AppendLine("finally {");
            builder.AppendLine($"    {this.EnumeratorName()}.Dispose();");
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind==PipelineTerminalKind.ToArray) {
            if(pipeline.Stages.Count==0&&pipeline.Source is GroupJoin gjDense&&gjDense.RenderDenseArray(actualVariableName,actualTypeName) is { } denseGroupJoinArray){
                return denseGroupJoinArray;
            }
            if(this.RenderDirectSpanPipelineOrderBy(actualVariableName,actualTypeName) is { } directSpanOrderByArray){
                return directSpanOrderByArray;
            }else{
            }
            if(this.RenderDirectSpanPipelineToArray(actualVariableName,actualTypeName) is { } directSpanPipeline) {
                return directSpanPipeline;
            }
            if(this.RenderDirectSpanPipelineToArrayWithFilter(actualVariableName,actualTypeName) is { } directSpanFilteredArray) {
                return directSpanFilteredArray;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } directConsumeArray) {
                return directConsumeArray;
            }
            var listName = $"{actualVariableName}_list";
            var countName = $"{actualVariableName}_count";
            var indexName = $"{actualVariableName}_index";
            var bufferName = $"{actualVariableName}_buffer";
            var nName = $"{actualVariableName}_n";
            var nextName = $"{actualVariableName}_next";
            var endLabel = $"__arrayEnd{this.result}";
            builder.AppendLine($"using var {this.EnumeratorName()}={pipeline.GetEnumeratorExpression};");
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
            builder.AppendLine($"if({this.EnumeratorName()}.TryGetNonEnumeratedCount(out var {countName})) {{");
            builder.AppendLine($"    {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({countName});");
            builder.AppendLine($"    if({this.EnumeratorName()}.TryCopyTo(global::System.MemoryExtensions.AsSpan({actualVariableName}),0)) goto {endLabel};");
            builder.AppendLine($"    var {indexName}=0;");
            builder.AppendLine($"    while({this.EnumeratorName()}.TryGetNext(out var __item{this.result})) {{");
            builder.AppendLine($"        if((uint){indexName}>=(uint){actualVariableName}.Length) {{");
            builder.AppendLine($"            var {listName}=new global::System.Collections.Generic.List<{pipeline.ElementType}>({actualVariableName});");
            builder.AppendLine($"            do {{");
            builder.AppendLine($"                {listName}.Add(__item{this.result});");
            builder.AppendLine($"            }} while({this.EnumeratorName()}.TryGetNext(out __item{this.result}));");
            builder.AppendLine($"            {actualVariableName}={listName}.ToArray();");
            builder.AppendLine($"            goto {endLabel};");
            builder.AppendLine($"        }}");
            builder.AppendLine($"        {actualVariableName}[{indexName}++]=__item{this.result};");
            builder.AppendLine($"    }}");
            builder.AppendLine($"    if({indexName}!={actualVariableName}.Length) global::System.Array.Resize(ref {actualVariableName},{indexName});");
            builder.AppendLine($"}}else{{");
            builder.AppendLine($"    {pipeline.ElementType}[]? {bufferName}=null;");
            builder.AppendLine($"    var {nName}=0;");
            builder.AppendLine($"    try {{");
            builder.AppendLine($"        while({this.EnumeratorName()}.TryGetNext(out var __item{this.result})) {{");
            builder.AppendLine($"            if({bufferName} is null) {{");
            builder.AppendLine($"                {bufferName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent(16);");
            builder.AppendLine($"            }} else if({nName}=={bufferName}.Length) {{");
            builder.AppendLine($"                var {nextName}=global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Rent({bufferName}.Length*2);");
            builder.AppendLine($"                global::System.Array.Copy({bufferName},{nextName},{nName});");
            builder.AppendLine($"                global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({bufferName},clearArray:true);");
            builder.AppendLine($"                {bufferName}={nextName};");
            builder.AppendLine($"            }}");
            builder.AppendLine($"            {bufferName}[{nName}++]=__item{this.result};");
            builder.AppendLine($"        }}");
            builder.AppendLine($"        if({nName}==0) {{");
            builder.AppendLine($"            {actualVariableName}=global::System.Array.Empty<{pipeline.ElementType}>();");
            builder.AppendLine($"        }} else {{");
            builder.AppendLine($"            {actualVariableName}=global::System.GC.AllocateUninitializedArray<{pipeline.ElementType}>({nName});");
            builder.AppendLine($"            global::System.Array.Copy({bufferName}!,{actualVariableName},{nName});");
            builder.AppendLine($"        }}");
            builder.AppendLine($"    }} finally {{");
            builder.AppendLine($"        if({bufferName} is not null) global::System.Buffers.ArrayPool<{pipeline.ElementType}>.Shared.Return({bufferName},clearArray:true);");
            builder.AppendLine($"    }}");
            builder.AppendLine($"}}");
            builder.AppendLine($"{endLabel}:;");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind==PipelineTerminalKind.ToHashSet) {
            if(this.RenderDirectSpanPipelineToHashSet(actualVariableName,actualTypeName) is { } directSpanHashSet) {
                return directSpanHashSet;
            }
            if(this.RenderDirectSpanPipelineToHashSetWithFilter(actualVariableName,actualTypeName) is { } directSpanFilteredHashSet) {
                return directSpanFilteredHashSet;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } directConsumeHashSet) {
                return directConsumeHashSet;
            }
            if(string.IsNullOrEmpty(comparerValue)
                &&pipeline.ElementType=="int"
                &&pipeline.Source is ArrayRoot left
                &&pipeline.Stages.Count==1
                &&pipeline.Stages[0] is {Kind:PipelineStageKind.Intersect,Value:"null",SecondSource:Intersect_comparer { UsesDefaultComparer:true,FirstArray: { } right,SecondArray: { } repeated }}
                &&left.SourceExpression==repeated.SourceExpression){
                var suffix=this.result;
                var leftName=$"__intersectLeft{suffix}";
                var rightName=$"__intersectRight{suffix}";
                var repeatedName=$"__intersectRepeated{suffix}";
                var leftEnumerator=$"new {left.EnumeratorTypeName}({leftName}!)";
                var innerEnumerator=$"new {pipeline.Stages[0].SecondSource!.EnumeratorTypeName}(new {right.EnumeratorTypeName}({rightName}!),new {repeated.EnumeratorTypeName}({repeatedName}!),null)";
                return $$"""
                    {{actualTypeName}} {{actualVariableName}};
                    {
                        var {{leftName}}={{left.SourceExpression}};
                        var {{rightName}}={{right.SourceExpression}};
                        var {{repeatedName}}={{repeated.SourceExpression}};
                        global::System.ArgumentNullException.ThrowIfNull({{rightName}},"first");
                        global::System.ArgumentNullException.ThrowIfNull({{repeatedName}},"second");
                        global::System.ArgumentNullException.ThrowIfNull({{leftName}},"first");
                        if(global::System.Object.ReferenceEquals({{leftName}},{{repeatedName}})){
                            using var membership=new global::Seamless.Linq.HashSetSlim<int>({{rightName}}.Length,null);
                            foreach(var value in {{rightName}})membership.Add(value);
                            if({{leftName}}.Length<=256){
                                var pool=global::System.Buffers.ArrayPool<int>.Shared;
                                var matched=pool.Rent({{leftName}}.Length);
                                try{
                                    var count=0;
                                    foreach(var value in {{leftName}}){
                                        if(membership.Remove(value))matched[count++]=value;
                                    }
                                    {{actualVariableName}}=new(count);
                                    for(var index=0;index<count;index++){
                                        {{actualVariableName}}.Add(matched[index]);
                                    }
                                }finally{
                                    pool.Return(matched);
                                }
                            }else{
                                {{actualVariableName}}=new();
                                foreach(var value in {{leftName}}){
                                    if(membership.Remove(value)){{actualVariableName}}.Add(value);
                                }
                            }
                        }else{
                            using var fallback=new {{pipeline.EnumeratorTypeName}}({{leftEnumerator}},{{innerEnumerator}},null);
                            {{actualVariableName}}=new();
                            while(fallback.TryGetNext(out var value)){{actualVariableName}}.Add(value);
                        }
                    }
                    """;
            }
            var comparerArg = string.IsNullOrEmpty(comparerValue) ? string.Empty : comparerValue;
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
            builder.AppendLine($"using var {this.EnumeratorName()}={pipeline.GetEnumeratorExpression};");
            builder.AppendLine($"if({this.EnumeratorName()}.TryGetNonEnumeratedCount(out var __count{this.result})) {{");
            var ctorWithCount = string.IsNullOrEmpty(comparerArg) ? $"__count{this.result}" : $"__count{this.result}, {comparerArg}";
            builder.AppendLine($"    {actualVariableName}=new({ctorWithCount});");
            builder.AppendLine($"}} else {{");
            var ctorWithoutCount = string.IsNullOrEmpty(comparerArg) ? string.Empty : comparerArg;
            builder.AppendLine($"    {actualVariableName}=new({ctorWithoutCount});");
            builder.AppendLine($"}}");
            builder.AppendLine($"while({this.EnumeratorName()}.TryGetNext(out var __item{this.result})) {actualVariableName}.Add(__item{this.result});");
            return builder.ToString().TrimEnd();
        }
        if(terminalKind is PipelineTerminalKind.Count or PipelineTerminalKind.LongCount) {
            if(this.RenderDirectSpanPipelineCount(actualVariableName,actualTypeName) is { } directSpanCount) {
                return directSpanCount;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeCount) {
                return consumeCount;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.Any) {
            if(this.RenderDirectSpanPipelineAny(actualVariableName,actualTypeName) is { } directSpanAny) {
                return directSpanAny;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeAny) {
                return consumeAny;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.All) {
            if(this.RenderDirectSpanPipelineAll(actualVariableName,actualTypeName) is { } directSpanAll) {
                return directSpanAll;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeAll) {
                return consumeAll;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.Contains) {
            if(this.RenderDirectSpanPipelineContains(actualVariableName,actualTypeName) is { } directSpanContains) {
                return directSpanContains;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeContains) {
                return consumeContains;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.First) {
            if(!pipeline.SupportsOrderedMaterialization&&this.RenderDirectSpanPipelineFirst(actualVariableName,actualTypeName) is { } directSpanFirst) {
                return directSpanFirst;
            }
            if(!pipeline.SupportsOrderedMaterialization&&this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeFirst) {
                return consumeFirst;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.FirstOrDefault) {
            if(!pipeline.SupportsOrderedMaterialization&&this.RenderDirectSpanPipelineFirstOrDefault(actualVariableName,actualTypeName) is { } directSpanFirstOrDefault) {
                return directSpanFirstOrDefault;
            }
            if(!pipeline.SupportsOrderedMaterialization&&this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeFirstOrDefault) {
                return consumeFirstOrDefault;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind is PipelineTerminalKind.Last or PipelineTerminalKind.LastOrDefault) {
            var orDefault = terminalKind==PipelineTerminalKind.LastOrDefault;
            if(this.TryRenderGroupByLast(actualVariableName,actualTypeName,orDefault) is { } groupByLast) {
                return groupByLast;
            }
            if(this.RenderDirectSpanPipelineLast(actualVariableName,actualTypeName,orDefault) is { } directSpanLast) {
                return directSpanLast;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeLast) {
                return consumeLast;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.Sum) {
            if(this.RenderDirectSpanPipelineSum(actualVariableName,actualTypeName) is { } directSpanSum) {
                return directSpanSum;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeSum) {
                return consumeSum;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.Average) {
            if(this.RenderDirectSpanPipelineAverage(actualVariableName,actualTypeName) is { } directSpanAverage) {
                return directSpanAverage;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeAverage) {
                return consumeAverage;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind is PipelineTerminalKind.Min or PipelineTerminalKind.Max) {
            var isMax = terminalKind==PipelineTerminalKind.Max;
            if(this.RenderDirectSpanPipelineMinMax(actualVariableName,actualTypeName,isMax) is { } directSpanMinMax) {
                return directSpanMinMax;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeMinMax) {
                return consumeMinMax;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind is PipelineTerminalKind.ElementAt or PipelineTerminalKind.ElementAtOrDefault) {
            var orDefault = terminalKind==PipelineTerminalKind.ElementAtOrDefault;
            if(this.RenderDirectSpanPipelineElementAt(actualVariableName,actualTypeName,orDefault) is { } directSpanElementAt) {
                return directSpanElementAt;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeElementAt) {
                return consumeElementAt;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind is PipelineTerminalKind.MinBy or PipelineTerminalKind.MaxBy) {
            var isMax = terminalKind==PipelineTerminalKind.MaxBy;
            if(this.RenderDirectSpanPipelineMinMaxBy(actualVariableName,actualTypeName,isMax) is { } directSpanMinMaxBy) {
                return directSpanMinMaxBy;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeMinMaxBy) {
                return consumeMinMaxBy;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.Aggregate) {
            if(this.RenderDirectSpanPipelineAggregate(actualVariableName,actualTypeName) is { } directSpanAggregate) {
                return directSpanAggregate;
            }
            if(this.TryRenderConsumeBasedDirectScalar(actualVariableName,actualTypeName) is { } consumeAggregate) {
                return consumeAggregate;
            }
            return this.RenderFallbackScalarFromEnumerator(actualVariableName,actualTypeName);
        }
        if(terminalKind==PipelineTerminalKind.ToDictionary) {
            var func1Code = func1;
            var func2Code = func2;
            var cmpArg = comparerValue??"null";
            var keyType = func1Code?.ReturnTypeName??"object";
            var valType = func2Code?.ReturnTypeName??pipeline.ElementType;
            var dictTypeName = $"global::System.Collections.Generic.Dictionary<{keyType},{valType}>";
            var eName = this.EnumeratorName();
            var itemName = $"__dItem{this.result}";
            var keyName = $"__dKey{this.result}";
            var valName = $"__dVal{this.result}";
            builder.AppendLine($"using var {eName}={pipeline.GetEnumeratorExpression};");
            builder.AppendLine($"{actualTypeName} {actualVariableName};");
            builder.AppendLine($"if({eName}.TryGetNonEnumeratedCount(out var __count{this.result})) {{");
            builder.AppendLine($"    {actualVariableName}=new {dictTypeName}(__count{this.result},(global::System.Collections.Generic.IEqualityComparer<{keyType}>?){cmpArg});");
            builder.AppendLine($"}}else{{");
            builder.AppendLine($"    {actualVariableName}=new {dictTypeName}((global::System.Collections.Generic.IEqualityComparer<{keyType}>?){cmpArg});");
            builder.AppendLine($"}}");
            builder.AppendLine($"while({eName}.TryGetNext(out var {itemName})) {{");
            builder.AppendLine($"    {keyType} {keyName}=default!;");
            AppendIndented(builder,this.FuncAssign(func1Code!,"ToDictionary",keyName,itemName),"    ");
            if(func2Code is not null) {
                builder.AppendLine($"    {valType} {valName}=default!;");
                AppendIndented(builder,this.FuncAssign(func2Code,"ToDictionary",valName,itemName),"    ");
                builder.AppendLine($"    {actualVariableName}.Add({keyName},{valName});");
            } else {
                builder.AppendLine($"    {actualVariableName}.Add({keyName},({valType})(object?){itemName}!);");
            }
            builder.AppendLine("}");
            return builder.ToString().TrimEnd();
        }
        throw new NotSupportedException($"Unsupported pipeline terminal: {terminalKind}.");
    }

    private string EnumeratorName() => $"__pipeline{this.result}";
    private static void AppendIndented(StringBuilder sb,string text,string indent) {
        GeneratedCodeWriter.AppendIndented(sb,text,indent);
    }

    private string RenderFallbackScalarFromEnumerator(string actualVariableName, string actualTypeName) {
        var builder = new StringBuilder();
        // 終端の関数は FuncAssignStatic で呼ぶので、デリゲートのまま呼ぶもの(カウンタ版など)は局所変数で受ける。
        var terminalDelegates = this.StaticDelegateLocalDeclarations(new[]{func1,func2}.OfType<FuncFragment>().ToArray());
        if(!string.IsNullOrEmpty(terminalDelegates)) {
            builder.AppendLine(terminalDelegates);
        }
        var enumName = this.EnumeratorName();
        var itemVar = $"__item{this.result}";
        builder.AppendLine($"{actualTypeName} {actualVariableName}=default!;");
        builder.AppendLine($"var {enumName}={pipeline.GetEnumeratorExpression};");
        builder.AppendLine("try {");

        switch(terminalKind) {
            case PipelineTerminalKind.Count:
            case PipelineTerminalKind.LongCount:
                builder.AppendLine($"    {actualVariableName}=0;");
                builder.AppendLine($"    if({enumName}.TryGetNonEnumeratedCount(out var __nonEnumCount{this.result})) {{");
                builder.AppendLine($"        {actualVariableName}=({actualTypeName})__nonEnumCount{this.result};");
                builder.AppendLine($"    }} else {{");
                builder.AppendLine($"        while({enumName}.TryGetNext(out _)) {actualVariableName}++;");
                builder.AppendLine($"    }}");
                break;

            case PipelineTerminalKind.Any:
                builder.AppendLine($"    {actualVariableName}=false;");
                if(func1 is not null) {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine($"        bool __matched{this.result};");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"predicate",$"__matched{this.result}",itemVar),"        "));
                    builder.AppendLine($"        if(__matched{this.result}) {{ {actualVariableName}=true; break; }}");
                    builder.AppendLine($"    }}");
                } else {
                    builder.AppendLine($"    if({enumName}.TryGetNext(out _)) {actualVariableName}=true;");
                }
                break;

            case PipelineTerminalKind.All:
                builder.AppendLine($"    {actualVariableName}=true;");
                builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                builder.AppendLine($"        bool __matched{this.result};");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(func1!,"predicate",$"__matched{this.result}",itemVar),"        "));
                builder.AppendLine($"        if(!__matched{this.result}) {{ {actualVariableName}=false; break; }}");
                builder.AppendLine($"    }}");
                break;

            case PipelineTerminalKind.Contains:
                builder.AppendLine($"    {actualVariableName}=false;");
                var comparerExpr = string.IsNullOrEmpty(comparerValue) ? $"global::System.Collections.Generic.EqualityComparer<{pipeline.ElementType}>.Default" : comparerValue;
                builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                builder.AppendLine($"        if({comparerExpr}.Equals({itemVar}, {terminalValue})) {{ {actualVariableName}=true; break; }}");
                builder.AppendLine($"    }}");
                break;

            case PipelineTerminalKind.First:
            case PipelineTerminalKind.FirstOrDefault:
                var isFod = terminalKind == PipelineTerminalKind.FirstOrDefault;
                builder.AppendLine($"    bool __found{this.result}=false;");
                if(func1 is not null) {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine($"        bool __matched{this.result};");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"predicate",$"__matched{this.result}",itemVar),"        "));
                    builder.AppendLine($"        if(__matched{this.result}) {{ {actualVariableName}={itemVar}; __found{this.result}=true; break; }}");
                    builder.AppendLine($"    }}");
                } else {
                    builder.AppendLine($"    if({enumName}.TryGetNext(out var {itemVar})) {{ {actualVariableName}={itemVar}; __found{this.result}=true; }}");
                }
                if(!isFod) {
                    builder.AppendLine($"    if(!__found{this.result}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                }
                break;

            case PipelineTerminalKind.Last:
            case PipelineTerminalKind.LastOrDefault:
                var isLod = terminalKind == PipelineTerminalKind.LastOrDefault;
                builder.AppendLine($"    bool __found{this.result}=false;");
                if(func1 is not null) {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine($"        bool __matched{this.result};");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"predicate",$"__matched{this.result}",itemVar),"        "));
                    builder.AppendLine($"        if(__matched{this.result}) {{ {actualVariableName}={itemVar}; __found{this.result}=true; }}");
                    builder.AppendLine($"    }}");
                } else {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{ {actualVariableName}={itemVar}; __found{this.result}=true; }}");
                }
                if(!isLod) {
                    builder.AppendLine($"    if(!__found{this.result}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                }
                break;

            case PipelineTerminalKind.Sum:
                builder.AppendLine($"    {actualVariableName}={Sum.InitialValue(actualTypeName)};");
                if(func1 is not null) {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"selector",$"__val{this.result}",itemVar),"        "));
                    builder.AppendLine($"        {Sum.Accumulate(actualTypeName,actualVariableName,$"__val{this.result}")}");
                    builder.AppendLine($"    }}");
                } else {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine($"        {Sum.Accumulate(actualTypeName,actualVariableName,itemVar)}");
                    builder.AppendLine($"    }}");
                }
                break;

            case PipelineTerminalKind.Average:
                string accType = actualTypeName == "decimal" ? "decimal" : "double";
                builder.AppendLine($"    {accType} __sum{this.result}=0;");
                builder.AppendLine($"    long __count{this.result}=0;");
                if(func1 is not null) {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"selector",$"__val{this.result}",itemVar),"        "));
                    builder.AppendLine($"        __sum{this.result}+=__val{this.result};");
                    builder.AppendLine($"        __count{this.result}++;");
                    builder.AppendLine($"    }}");
                } else {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine($"        __sum{this.result}+={itemVar};");
                    builder.AppendLine($"        __count{this.result}++;");
                    builder.AppendLine($"    }}");
                }
                builder.AppendLine($"    if(__count{this.result}==0) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                builder.AppendLine($"    {actualVariableName}=({actualTypeName})(__sum{this.result}/__count{this.result});");
                break;

            case PipelineTerminalKind.Min:
            case PipelineTerminalKind.Max:
                var isMax = terminalKind == PipelineTerminalKind.Max;
                var compOp = isMax ? ">0" : "<0";
                var minMaxComparer = string.IsNullOrEmpty(comparerValue) ? $"global::System.Collections.Generic.Comparer<{pipeline.ElementType}>.Default" : comparerValue;
                builder.AppendLine($"    bool __hasValue{this.result}=false;");
                if(func1 is not null) {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"selector",$"__val{this.result}",itemVar),"        "));
                    builder.AppendLine($"        if(!__hasValue{this.result}) {{ {actualVariableName}=__val{this.result}; __hasValue{this.result}=true; }}");
                    builder.AppendLine($"        else if({minMaxComparer}.Compare(__val{this.result},{actualVariableName}){compOp}) {{ {actualVariableName}=__val{this.result}; }}");
                    builder.AppendLine($"    }}");
                } else {
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine($"        if(!__hasValue{this.result}) {{ {actualVariableName}={itemVar}; __hasValue{this.result}=true; }}");
                    builder.AppendLine($"        else if({minMaxComparer}.Compare({itemVar},{actualVariableName}){compOp}) {{ {actualVariableName}={itemVar}; }}");
                    builder.AppendLine($"    }}");
                }
                builder.AppendLine($"    if(!__hasValue{this.result}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                break;

            case PipelineTerminalKind.MinBy:
            case PipelineTerminalKind.MaxBy:
                var isMaxBy = terminalKind == PipelineTerminalKind.MaxBy;
                var compOpBy = isMaxBy ? ">0" : "<0";
                var keyType = func1!.ReturnTypeName;
                var keyComparer = string.IsNullOrEmpty(comparerValue) ? $"global::System.Collections.Generic.Comparer<{keyType}>.Default" : comparerValue;
                builder.AppendLine($"    bool __hasValue{this.result}=false;");
                builder.AppendLine($"    {keyType} __bestKey{this.result}=default!;");
                builder.AppendLine($"    {keyType} __key{this.result}=default!;");
                builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"keySelector",$"__key{this.result}",itemVar),"        "));
                builder.AppendLine($"        if(!__hasValue{this.result}) {{ {actualVariableName}={itemVar}; __bestKey{this.result}=__key{this.result}; __hasValue{this.result}=true; }}");
                builder.AppendLine($"        else if({keyComparer}.Compare(__key{this.result},__bestKey{this.result}){compOpBy}) {{ {actualVariableName}={itemVar}; __bestKey{this.result}=__key{this.result}; }}");
                builder.AppendLine($"    }}");
                builder.AppendLine($"    if(!__hasValue{this.result}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                break;

            case PipelineTerminalKind.ElementAt:
            case PipelineTerminalKind.ElementAtOrDefault:
                var isEod = terminalKind == PipelineTerminalKind.ElementAtOrDefault;
                builder.AppendLine($"    int __targetIndex{this.result}={terminalValue};");
                builder.AppendLine($"    int __currentIndex{this.result}=0;");
                builder.AppendLine($"    bool __found{this.result}=false;");
                builder.AppendLine($"    if(__targetIndex{this.result}>=0) {{");
                builder.AppendLine($"        while({enumName}.TryGetNext(out var {itemVar})) {{");
                builder.AppendLine($"            if(__currentIndex{this.result}++==__targetIndex{this.result}) {{ {actualVariableName}={itemVar}; __found{this.result}=true; break; }}");
                builder.AppendLine($"        }}");
                builder.AppendLine($"    }}");
                if(!isEod) {
                    builder.AppendLine($"    if(!__found{this.result}) throw new global::System.ArgumentOutOfRangeException(\"index\");");
                }
                break;

            case PipelineTerminalKind.Aggregate:
                var aggAccType = func1!.ReturnTypeName;
                var hasSeed = terminalValue is not null;
                builder.AppendLine($"    bool __hasValue{this.result}=false;");
                if(hasSeed) {
                    builder.AppendLine($"    {aggAccType} __acc{this.result}={terminalValue};");
                    builder.AppendLine($"    {aggAccType} __nextAcc{this.result}=default!;");
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"func",$"__nextAcc{this.result}",$"__acc{this.result}",itemVar),"        "));
                    builder.AppendLine($"        __acc{this.result}=__nextAcc{this.result};");
                    builder.AppendLine($"    }}");
                } else {
                    builder.AppendLine($"    {aggAccType} __acc{this.result}=default!;");
                    builder.AppendLine($"    {aggAccType} __nextAcc{this.result}=default!;");
                    builder.AppendLine($"    while({enumName}.TryGetNext(out var {itemVar})) {{");
                    builder.AppendLine($"        if(!__hasValue{this.result}) {{ __acc{this.result}=({aggAccType})(object?){itemVar}!; __hasValue{this.result}=true; }}");
                    builder.AppendLine($"        else {{");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func1,"func",$"__nextAcc{this.result}",$"__acc{this.result}",itemVar),"            "));
                    builder.AppendLine($"            __acc{this.result}=__nextAcc{this.result};");
                    builder.AppendLine($"        }}");
                    builder.AppendLine($"    }}");
                    builder.AppendLine($"    if(!__hasValue{this.result}) throw global::Seamless.Linq.GeneratedCodeHelpers.NoElements();");
                }
                if(func2 is not null) {
                    builder.AppendLine($"    {actualTypeName} __finalResult{this.result}=default!;");
                    builder.AppendLine(IndentLines(this.FuncAssignStatic(func2,"resultSelector",$"__finalResult{this.result}",$"__acc{this.result}"),"    "));
                    builder.AppendLine($"    {actualVariableName}=__finalResult{this.result};");
                } else {
                    builder.AppendLine($"    {actualVariableName}=__acc{this.result};");
                }
                break;

            default:
                return $"{actualTypeName} {actualVariableName}=default!;\r\nthrow global::Seamless.Linq.GeneratedCodeHelpers.UnsupportedLinqExpansion(\"{terminalKind}\",\"Direct execution pipeline could not be fully inlined.\");";
        }

        builder.AppendLine("}");
        builder.AppendLine("finally {");
        builder.AppendLine($"    {enumName}.Dispose();");
        builder.AppendLine("}");
        return builder.ToString().TrimEnd();
    }

}
