using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

internal enum GroupAggregateKind {
    Count,
    LongCount,
    Sum,
    Min,
    Max,
    Average,
}

internal sealed class GroupAggregateItem {
    public GroupAggregateKind Kind { get; set; }
    public string FieldName { get; set; } = string.Empty;
    public string AccumulatorFieldType { get; set; } = string.Empty;
    public string ResultExpressionType { get; set; } = string.Empty;
    public FuncFragment? InnerFunc { get; set; }
    public string OriginalInvocationText { get; set; } = string.Empty;
    public string RawInvocationText { get; set; } = string.Empty;
    public bool DeferredCheckedSum{get;set;}
}

internal sealed class GroupByAggregatePlan {
    public string KeyType { get; set; } = string.Empty;
    public string AccumulatorType { get; set; } = string.Empty;
    public List<GroupAggregateItem> Items { get; } = new();
    public string ProjectedResultExpression { get; set; } = string.Empty;
    // ProjectedResultExpression で this. を前置した束縛済みローカルの名前。
    public List<string> ReceiverNames { get; } = new();
    // static メソッドへ展開する終端は this を持たず、同名のローカル変数で参照するので、this. を外した式を使う。
    public string ProjectedResultExpressionWithoutReceiver {
        get {
            var text = this.ProjectedResultExpression;
            foreach(var name in this.ReceiverNames) {
                text=text.Replace($"this.{name}",name,StringComparison.Ordinal);
            }
            return text;
        }
    }
    public string ResultType { get; set; } = string.Empty;
    public bool IsSingleField => this.Items.Count==1;

    internal bool CanUseStackStorage=>this.GroupLimit is null&&this.Items.All(IsDenseStackallocField);
    internal static bool IsUnmanagedScalarType(string typeName) => typeName is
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
    private static bool IsDenseStackallocField(GroupAggregateItem item) => item.Kind switch {
        GroupAggregateKind.Count or GroupAggregateKind.LongCount or GroupAggregateKind.Average => true,
        GroupAggregateKind.Sum => item.DeferredCheckedSum || IsUnmanagedScalarType(item.AccumulatorFieldType),
        GroupAggregateKind.Min or GroupAggregateKind.Max => IsUnmanagedScalarType(item.AccumulatorFieldType),
        _ => false,
    };

    // 後ろの Take(n)・First・Any などが先頭の n グループしか使わないとき、その n(実行時の式も可。GroupByFusionPass が下流の要求から決める)。
    // null なら全グループを集約する。System.Linq は集約のラムダを、使うグループの分しか評価しないので、
    // それを超えるグループの要素は集約しない(キー選択子と要素選択子は全要素で評価する)。
    public GroupByConsumptionPlan? Consumption{get;private init;}
    public CountExpr? GroupLimit=>this.Consumption?.Limit;
    public GroupByAggregatePlan WithConsumption(GroupByConsumptionPlan consumption){
        var snapshot=new GroupByAggregatePlan{
            KeyType=this.KeyType,AccumulatorType=this.AccumulatorType,ProjectedResultExpression=this.ProjectedResultExpression,
            ResultType=this.ResultType,Consumption=consumption,WritesInQuery=this.WritesInQuery
        };
        snapshot.Items.AddRange(this.Items.Select(static item=>new GroupAggregateItem{
            Kind=item.Kind,FieldName=item.FieldName,AccumulatorFieldType=item.AccumulatorFieldType,ResultExpressionType=item.ResultExpressionType,
            InnerFunc=item.InnerFunc,OriginalInvocationText=item.OriginalInvocationText,RawInvocationText=item.RawInvocationText,DeferredCheckedSum=item.DeferredCheckedSum
        }));
        snapshot.ReceiverNames.AddRange(this.ReceiverNames);
        return snapshot;
    }

    // グループのアキュムレータを探して(必要なら作って)、要素を集約する文。GroupLimit があるときは、上限に達した後の新しいグループを作らず、その要素の集約を飛ばす。
    // limitExpression は、呼び出し側がループの前に評価した上限の式(GroupLimit があるときは必須)。
    public string RenderAccumulate(string mapExpression,string keyName,string elementVarName,string indent,string? limitExpression) {
        if(this.GroupLimit is null) {
            var existing=this.Items.Any(static item=>item.Kind is GroupAggregateKind.Min or GroupAggregateKind.Max)||GeneratedNames.Current?.CanUseDiscard!=true ? "var __exists" : "_";
            return $"{indent}ref var __acc=ref {mapExpression}.GetValueRefOrAddDefault({keyName},out {existing});\n"+this.RenderAccumulatorUpdate("__acc",elementVarName,indent);
        }
        var sb = new StringBuilder();
        sb.AppendLine($"{indent}ref var __acc=ref {mapExpression}.GetValueRefOrNullRef({keyName});");
        sb.AppendLine($"{indent}var __exists=!global::System.Runtime.CompilerServices.Unsafe.IsNullRef(ref __acc);");
        var limit = limitExpression??throw new InvalidOperationException("GroupLimit needs a limit expression.");
        sb.AppendLine($"{indent}if(!__exists&&{mapExpression}.Count<{limit}) {{");
        sb.AppendLine($"{indent}    __acc=ref {mapExpression}.GetValueRefOrAddDefault({keyName},out _);");
        sb.AppendLine($"{indent}}}");
        sb.AppendLine($"{indent}if(!global::System.Runtime.CompilerServices.Unsafe.IsNullRef(ref __acc)) {{");
        sb.AppendLine(this.RenderAccumulatorUpdate("__acc",elementVarName,indent+"    "));
        sb.Append($"{indent}}}");
        return sb.ToString();
    }

    // 問い合わせのどこかに、何かを書き換えるか、中身の分からないラムダがあるか。
    internal bool WritesInQuery{get;set;}
    // 取引の走査で、行を貯めずに集計してよいか。集計の選択子を、キーの選択子と交互に、グループの順ではなく行の順で呼ぶことになるので、
    // 書き換えのない問い合わせに限る。Min/Max は、途中の値がメモリを余分に持たない数の型に限る。
    internal bool CanAccumulateDuringScan=>!this.WritesInQuery&&this.GroupLimit is null&&this.Items.All(static item=>item.Kind is not (GroupAggregateKind.Min or GroupAggregateKind.Max)
        ||IsPlainNumber(item.AccumulatorFieldType)||item.AccumulatorFieldType is "float" or "double");

    // 大小の演算子だけで最小と最大が決まる型。NaN と null がない。
    private static bool IsPlainNumber(string type)=>type is "int" or "long" or "decimal" or "short" or "byte" or "sbyte" or "ushort" or "uint" or "ulong";
    private static string Replaces(GroupAggregateItem item,string symbol,string method,string value,string current){
        if(IsPlainNumber(item.AccumulatorFieldType)){
            return $"{value} {symbol} {current}";
        }else{
            return $"global::Seamless.Linq.GroupOrder.{method}({value},{current})";
        }
    }

    // renderFunction は、集計の選択子を書き出す方法。省くと、呼び出し側のローカルをそのまま使う。
    public string RenderAccumulatorUpdate(string accRefName,string elementVarName,string indent,Func<FuncFragment,string,string,string>? renderFunction=null) {
        var sb = new StringBuilder();
        for(var i = 0;i<this.Items.Count;i++) {
            var item = this.Items[i];
            string fieldAccess;
            if(this.IsSingleField){
                fieldAccess=accRefName;
            }else{
                fieldAccess=$"{accRefName}.{item.FieldName}";
            }
            var valueExpr = elementVarName;
            if(item.InnerFunc is not null) {
                var innerVar = $"__aggVal_{i}";
                sb.AppendLine($"{indent}{item.InnerFunc.ReturnTypeName} {innerVar}=default!;");
                string assignment;
                if(renderFunction is null){
                    assignment=item.InnerFunc.RenderInlineAssign(innerVar,i,elementVarName);
                }else{
                    assignment=renderFunction(item.InnerFunc,innerVar,elementVarName);
                }
                sb.AppendLine(PipelineEnumerable.IndentBlock(assignment,indent));
                valueExpr=innerVar;
            }
            switch(item.Kind) {
                case GroupAggregateKind.Count:
                    if(item.InnerFunc is not null) {
                        sb.AppendLine($"{indent}if({valueExpr}) {fieldAccess}++;");
                    } else {
                        sb.AppendLine($"{indent}{fieldAccess}++;");
                    }
                    break;
                case GroupAggregateKind.LongCount:
                    if(item.InnerFunc is not null) {
                        sb.AppendLine($"{indent}if({valueExpr}) {fieldAccess}++;");
                    } else {
                        sb.AppendLine($"{indent}{fieldAccess}++;");
                    }
                    break;
                case GroupAggregateKind.Sum:
                    if(item.DeferredCheckedSum){
                        sb.AppendLine($"{indent}{fieldAccess}.Add({valueExpr});");
                    }else{
                        sb.AppendLine($"{indent}{fieldAccess}+={valueExpr};");
                    }
                    break;
                case GroupAggregateKind.Min:
                    sb.AppendLine($"{indent}if(!__exists || {Replaces(item,"<","IsNewMin",valueExpr,fieldAccess)}) {fieldAccess}={valueExpr};");
                    break;
                case GroupAggregateKind.Max:
                    sb.AppendLine($"{indent}if(!__exists || {Replaces(item,">","IsNewMax",valueExpr,fieldAccess)}) {fieldAccess}={valueExpr};");
                    break;
                case GroupAggregateKind.Average:
                    if(item.DeferredCheckedSum){
                        sb.AppendLine($"{indent}{fieldAccess}.Sum.Add({valueExpr});");
                    }else{
                        sb.AppendLine($"{indent}{fieldAccess}.Sum+={valueExpr};");
                    }
                    sb.AppendLine($"{indent}{fieldAccess}.Count++;");
                    break;
            }
        }
        return sb.ToString().TrimEnd();
    }
}

internal static class GroupByAggregateFusion {
    public static bool TryAnalyzeSelect(
        LambdaExpressionSyntax selectLambda,
        FuncFragment selectFunc,
        SemanticModel semanticModel,
        string keyType,
        string groupElementType,
        PipelineBuildServices services,
        ref int uniqueNumber,
        out GroupByAggregatePlan plan) {
        plan=null!;
        var groupParamName = selectLambda switch {
            SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText,
            ParenthesizedLambdaExpressionSyntax parenthesized when parenthesized.ParameterList.Parameters.Count==1 => parenthesized.ParameterList.Parameters[0].Identifier.ValueText,
            _ => null,
        };
        if(groupParamName is null) {
            return false;
        }

        ExpressionSyntax? bodyExpr = selectLambda.Body as ExpressionSyntax;
        if(bodyExpr is null) {
            return false;
        }

        return TryAnalyzeBody(bodyExpr,selectFunc,groupParamName,null,semanticModel,keyType,groupElementType,services,ref uniqueNumber,out plan);
    }

    public static bool TryAnalyzeResultSelector(
        LambdaExpressionSyntax resultLambda,
        FuncFragment resultFunc,
        SemanticModel semanticModel,
        string keyType,
        string groupElementType,
        PipelineBuildServices services,
        ref int uniqueNumber,
        out GroupByAggregatePlan plan) {
        plan=null!;
        if(resultLambda is not ParenthesizedLambdaExpressionSyntax parenthesized
            ||parenthesized.ParameterList.Parameters.Count!=2) {
            return false;
        }

        var keyParamName = parenthesized.ParameterList.Parameters[0].Identifier.ValueText;
        var groupParamName = parenthesized.ParameterList.Parameters[1].Identifier.ValueText;

        ExpressionSyntax? bodyExpr = resultLambda.Body as ExpressionSyntax;
        if(bodyExpr is null) {
            return false;
        }

        return TryAnalyzeBody(bodyExpr,resultFunc,groupParamName,keyParamName,semanticModel,keyType,groupElementType,services,ref uniqueNumber,out plan);
    }

    private static bool TryAnalyzeBody(
        ExpressionSyntax bodyExpr,
        FuncFragment funcFragment,
        string groupParamName,
        string? keyParamName,
        SemanticModel semanticModel,
        string keyType,
        string groupElementType,
        PipelineBuildServices services,
        ref int uniqueNumber,
        out GroupByAggregatePlan plan) {
        plan=null!;
        // デリゲートで持つ関数は、外側の変数を元の場所で共有している。本体を集計の中へ移さない。
        if(funcFragment.ContainsNoHoist||funcFragment.CanInvokeAsDelegate){return false;}

        // Check all references to groupParamName
        var idNodes = bodyExpr.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Where(id => id.Identifier.ValueText==groupParamName)
            .ToList();
        if(idNodes.Count==0) {
            return false; // ResultIgnoresGroup handles this case via distinct
        }

        var resultTypeSymbol = semanticModel.GetTypeInfo(bodyExpr).ConvertedType
            ??semanticModel.GetTypeInfo(bodyExpr).Type;
        var anonymousResult=resultTypeSymbol is not null&&services.ContainsAnonymousType(resultTypeSymbol);
        if(anonymousResult&&(!funcFragment.CanInlineAssign||funcFragment.RequiresStatementInlining
            ||string.IsNullOrWhiteSpace(funcFragment.InlineBody))) {
            return false;
        }

        var aggPlan = new GroupByAggregatePlan {
            KeyType=keyType,
            ResultType=anonymousResult?funcFragment.ReturnTypeName:resultTypeSymbol?.ToDisplayString(services.FullyQualifiedFormat)??"object",
        };

        var invocationReplacements = new Dictionary<string,string>(StringComparer.Ordinal);

        foreach(var idNode in idNodes) {
            // Case 1: g.Key
            if(idNode.Parent is MemberAccessExpressionSyntax memberAccess
                &&memberAccess.Expression==idNode
                &&memberAccess.Name.Identifier.ValueText=="Key") {
                continue;
            }

            // Case 2: invocation of Count, Sum, Min, Max, Average on g
            // Can be member access g.Sum(...) or Enumerable.Sum(g, ...)
            InvocationExpressionSyntax? invocation = null;
            if(idNode.Parent is MemberAccessExpressionSyntax ma && ma.Expression==idNode && ma.Parent is InvocationExpressionSyntax inv1) {
                invocation=inv1;
            } else if(idNode.Parent is ArgumentSyntax arg && arg.Expression==idNode && arg.Parent is ArgumentListSyntax argList && argList.Parent is InvocationExpressionSyntax inv2) {
                invocation=inv2;
            }

            if(invocation is null) {
                return false; // Group parameter used in unsupported way
            }

            if(IsConditionallyEvaluated(invocation,bodyExpr)) {
                return false;
            }

            if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
                ||(method.ReducedFrom??method).ContainingType?.ToDisplayString()!="System.Linq.Enumerable") {
                return false;
            }

            var methodName = (method.ReducedFrom??method).Name;
            if(!TryMapAggregateKind(methodName,out var aggKind)) {
                return false;
            }

            var item = new GroupAggregateItem {
                Kind=aggKind,
                FieldName=$"Agg{aggPlan.Items.Count}",
                OriginalInvocationText=services.RenderExpression(invocation),
                RawInvocationText=invocation.ToString(),
            };

            // Check arguments of aggregation method
            var regularArgs = invocation.ArgumentList.Arguments;
            var isExtension = method.ReducedFrom is not null;
            int actualArgStartIndex;
            if(isExtension){
                actualArgStartIndex=0;
            }else{
                actualArgStartIndex=1;
            }
            var numInnerArgs = regularArgs.Count-actualArgStartIndex;

            if(numInnerArgs>1) {
                return false;
            }

            if(numInnerArgs==1) {
                var innerArgExpr = regularArgs[actualArgStartIndex].Expression;
                var paramType = method.Parameters[actualArgStartIndex].Type;
                if(!services.BuildFunc(innerArgExpr,paramType,ref uniqueNumber,out var innerFunc)
                    ||!services.CanUseFunc(innerFunc)
                    ||innerFunc.ContainsNoHoist||innerFunc.CanInvokeAsDelegate) {
                    return false;
                }
                item.InnerFunc=innerFunc;
            }

            if(!DetermineTypes(item,groupElementType)){return false;}
            aggPlan.Items.Add(item);
        }

        if(aggPlan.Items.Count==0) {
            return false;
        }

        // Determine AccumulatorType
        if(aggPlan.Items.Count==1) {
            aggPlan.AccumulatorType=aggPlan.Items[0].AccumulatorFieldType;
        }else{
            var fields = string.Join(",",aggPlan.Items.Select(item => $"{item.AccumulatorFieldType} {item.FieldName}"));
            aggPlan.AccumulatorType=$"({fields})";
        }

        // Render ProjectedResultExpression
        var bodyText = anonymousResult?funcFragment.InlineBody:services.RenderExpression(bodyExpr);

        // Replace g.Key (and keyParamName if present) with __key
        bodyText=GeneratedTextReferences.Replace(
            bodyText,
            $@"\b{groupParamName}\.Key\b",
            "__key");

        if(!string.IsNullOrEmpty(keyParamName)){
            bodyText=GeneratedTextReferences.Replace(
                bodyText,
                $@"\b{keyParamName}\b",
                "__key");
        }

        // Replace each aggregate invocation with acc expression
        for(var i = 0;i<aggPlan.Items.Count;i++) {
            var item = aggPlan.Items[i];
            string fieldAccess;
            if(aggPlan.IsSingleField){
                fieldAccess="__acc";
            }else{
                fieldAccess=$"__acc.{item.FieldName}";
            }
            string replacementExpr;
            if(item.Kind==GroupAggregateKind.Average){
                var sum=fieldAccess+(item.DeferredCheckedSum?".Sum.Value":".Sum");
                var division=item.ResultExpressionType=="double"?$"((double){sum}/{fieldAccess}.Count)":$"({sum}/{fieldAccess}.Count)";
                replacementExpr=$"(({item.ResultExpressionType}){division})";
            }else if(item.DeferredCheckedSum){
                replacementExpr=fieldAccess+".Value";
            }else if(item.Kind==GroupAggregateKind.Sum&&item.AccumulatorFieldType!=item.ResultExpressionType){
                replacementExpr=$"(({item.ResultExpressionType}){fieldAccess})";
            }else{
                replacementExpr=fieldAccess;
            }
            var normInv = item.OriginalInvocationText;
            bodyText=bodyText.Replace(normInv,replacementExpr,StringComparison.Ordinal);
            if(!string.IsNullOrEmpty(item.RawInvocationText)&&!string.Equals(normInv,item.RawInvocationText,StringComparison.Ordinal)){
                bodyText=bodyText.Replace(item.RawInvocationText,replacementExpr,StringComparison.Ordinal);
            }
        }

        // Replace hoisted and captured local expressions with this. receivers
        if(funcFragment is not null){
            foreach(var hoisted in funcFragment.HoistedLocals){
                aggPlan.ReceiverNames.Add(hoisted.Name);
                bodyText=bodyText.Replace(hoisted.BindingExpressionText,$"this.{hoisted.ValueExpression}",StringComparison.Ordinal);
                bodyText=GeneratedTextReferences.Replace(
                    bodyText,
                    $@"(?<!\w|(?<!\.)\.){System.Text.RegularExpressions.Regex.Escape(hoisted.Name)}\b",
                    $"this.{hoisted.Name}");
            }
            foreach(var captured in funcFragment.CapturedLocals){
                aggPlan.ReceiverNames.Add(captured.Name);
                bodyText=GeneratedTextReferences.Replace(
                    bodyText,
                    $@"(?<!\w|(?<!\.)\.){System.Text.RegularExpressions.Regex.Escape(captured.Name)}\b",
                    $"this.{captured.Name}");
            }
        }

        if(System.Text.RegularExpressions.Regex.IsMatch(bodyText,$@"\b{groupParamName}\b")) {
            return false;
        }

        aggPlan.ProjectedResultExpression=bodyText;
        plan=aggPlan;
        return true;
    }

    // 融合は要素走査中に集約するため、元の条件が評価を抑止する呼出しは通常の射影へ残す。
    private static bool IsConditionallyEvaluated(ExpressionSyntax expression,ExpressionSyntax body) {
        for(SyntaxNode current=expression;current!=body&&current.Parent is{} parent;current=parent) {
            if(parent is ConditionalExpressionSyntax conditional&&current!=conditional.Condition) {
                return true;
            }
            if(parent is BinaryExpressionSyntax binary&&current==binary.Right
                &&(binary.IsKind(SyntaxKind.LogicalAndExpression)||binary.IsKind(SyntaxKind.LogicalOrExpression)||binary.IsKind(SyntaxKind.CoalesceExpression))) {
                return true;
            }
            if(parent is ConditionalAccessExpressionSyntax access&&current==access.WhenNotNull) {
                return true;
            }
        }
        return false;
    }

    private static bool TryMapAggregateKind(string methodName,out GroupAggregateKind kind) {
        switch(methodName) {
            case "Count":
                kind=GroupAggregateKind.Count;
                return true;
            case "LongCount":
                kind=GroupAggregateKind.LongCount;
                return true;
            case "Sum":
                kind=GroupAggregateKind.Sum;
                return true;
            case "Min":
                kind=GroupAggregateKind.Min;
                return true;
            case "Max":
                kind=GroupAggregateKind.Max;
                return true;
            case "Average":
                kind=GroupAggregateKind.Average;
                return true;
            default:
                kind=default;
                return false;
        }
    }

    private static bool DetermineTypes(GroupAggregateItem item,string groupElementType) {
        var inputType = item.InnerFunc?.ReturnTypeName??groupElementType;
        inputType=inputType switch{
            "System.Int32" or "global::System.Int32"=>"int",
            "System.Int64" or "global::System.Int64"=>"long",
            "System.Single" or "global::System.Single"=>"float",
            "System.Double" or "global::System.Double"=>"double",
            "System.Decimal" or "global::System.Decimal"=>"decimal",
            _=>inputType,
        };
        switch(item.Kind) {
            case GroupAggregateKind.Count:
                item.AccumulatorFieldType="int";
                item.ResultExpressionType="int";
                break;
            case GroupAggregateKind.LongCount:
                item.AccumulatorFieldType="long";
                item.ResultExpressionType="long";
                break;
            case GroupAggregateKind.Sum:
                if(inputType is not ("int" or "long" or "float" or "double" or "decimal")){return false;}
                item.AccumulatorFieldType=inputType;
                item.ResultExpressionType=inputType;
                if(inputType is "int" or "long" or "decimal"){
                    item.DeferredCheckedSum=true;
                    item.AccumulatorFieldType=$"global::Seamless.Linq.DeferredGroupSum<{inputType}>";
                }else if(inputType=="float"){
                    item.AccumulatorFieldType="double";
                }
                break;
            case GroupAggregateKind.Min:
            case GroupAggregateKind.Max:
                item.AccumulatorFieldType=inputType;
                item.ResultExpressionType=inputType;
                break;
            case GroupAggregateKind.Average:
                var sumType=inputType switch{
                    "int" or "long"=>"long",
                    "decimal"=>"decimal",
                    "float" or "double"=>"double",
                    _=>null,
                };
                if(sumType is null){return false;}
                item.DeferredCheckedSum=sumType!="double";
                if(item.DeferredCheckedSum){sumType=$"global::Seamless.Linq.DeferredGroupSum<{sumType}>";}
                item.AccumulatorFieldType=$"({sumType} Sum, long Count)";
                item.ResultExpressionType=inputType switch {
                    "decimal" => "decimal",
                    "float" => "float",
                    _ => "double",
                };
                break;
        }
        return true;
    }
}
