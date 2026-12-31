using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal sealed partial class PipelineTerminal{
    private const int JoinPointProbeLimit=64;
    private (ProviderIterateTerminal Outer,ProviderIterateTerminal Inner)? transactionalJoinSinks;
    private int transactionalJoinOrder=-1;
    private string TransactionJoinOuter=>$"__transactionJoinOuter{this.result}";
    private string TransactionJoinInner=>$"__transactionJoinInner{this.result}";
    private static (int Minimum,int Maximum)? DenseGroupJoinRange(JoinBase join)=>
        join is GroupJoin&&join.TransactionComparer=="null"&&(join.TransactionResult.ReadsGroupCountOnly||join.TransactionResult.ReturnsGroupLongCount)
        &&!join.TransactionResult.ContainsNoHoist?join.TransactionInnerKey.SmallIntKeyRange:null;
    // 取引用の専用終端が整列を重ねて扱える入力(取引の行、または両側が取引の行の結合)。組み立て側が整列で列を切るか決めるのに使う。
    internal static bool IsTransactionalOrderSource(Enumerable source)=>source is TransactionRowsRoot
        ||source is Join join&&TransactionJoinInput(join.TransactionOuter,out _,out _)&&TransactionJoinInput(join.TransactionInner,out _,out _);
    private static bool TransactionJoinInput(Enumerable source,out TransactionRowsRoot root,out PipelineStage[] stages){
        stages=[];
        if(source is PipelineEnumerable input){source=input.Source;stages=input.Stages.ToArray();}
        root=source as TransactionRowsRoot??null!;
        return root is not null&&stages.All(static stage=>PipelineStageCapabilityTable.SupportsProviderNativeIterate(stage.Kind)&&stage.Value is null&&stage.Func is not{RequiresStatementInlining:true}&&stage.Func is not{RequiresResultTypeParameter:true}&&stage.Func is not{HoistedLocals.Length:>0});
    }
    private (ProviderIterateTerminal Outer,ProviderIterateTerminal Inner)? TransactionalJoinSinks(){
        if(this.transactionalJoinSinks is not null){return this.transactionalJoinSinks;}
        var tail=pipeline.Stages.ToArray();var order=-1;
        if(!this.SupportsTransactionalOutput||pipeline.Source is not JoinBase join||join is not (Join or GroupJoin)
            ||join is GroupJoin groupJoin&&groupJoin.CanSkipLookup()
            ||(!IsTransactionalTail(tail)&&!TryTransactionalOrder(tail,out order))
            ||join.TransactionResult.RequiresResultTypeParameter||join.TransactionOuterKey.RequiresResultTypeParameter||join.TransactionInnerKey.RequiresResultTypeParameter||join.TransactionInnerKey.HoistedLocals.Length!=0
            ||!TransactionJoinInput(join.TransactionOuter,out var outer,out var outerStages)
            ||!TransactionJoinInput(join.TransactionInner,out var inner,out var innerStages)){return null;}
        var outerRoot=outer.WithSource(番号,this.TransactionJoinOuter,outer.ElementType,$"global::System.Collections.Generic.IEnumerator<{outer.ElementType}>");
        var innerRoot=inner.WithSource(join.TransactionNumber,this.TransactionJoinInner,inner.ElementType,$"global::System.Collections.Generic.IEnumerator<{inner.ElementType}>");
        var outerSink=ProviderIterateTerminal.Consumer(番号,new PipelineEnumerable(番号,outerRoot,outerStages,join.TransactionOuter.ElementType),outerRoot);
        var innerPipeline=new PipelineEnumerable(join.TransactionNumber,innerRoot,innerStages,join.TransactionInner.ElementType);
        var innerSink=order<0&&(pipeline.ParallelSlots is null or "1")&&DenseGroupJoinRange(join) is not null
            ?ProviderIterateTerminal.Consumer(join.TransactionNumber,innerPipeline,innerRoot)
            :ProviderIterateTerminal.JoinBuilder(join.TransactionNumber,innerPipeline,innerRoot,join.TransactionInnerKey);
        outerSink.JoinScanReceiverMarker=PlanSourceLocation.JoinScanReceiverMarker(join.TransactionNumber,outer:true);
        innerSink.JoinScanReceiverMarker=PlanSourceLocation.JoinScanReceiverMarker(join.TransactionNumber,outer:false);
        innerSink.Columns=StoredColumns(join);
        innerSink.結合構築を計測するか=join is Join {段階の入出力を計測するか:true};
        outerSink.ApplyRenderContext(this.RenderContext);innerSink.ApplyRenderContext(this.RenderContext);
        this.transactionalJoinOrder=order;return this.transactionalJoinSinks=(outerSink,innerSink);
    }
    // null の行から列を先に読むと例外の出る時点が変わるので、参照型は、表の行をそのまま受け取るときだけ絞る。
    private static JoinColumns? StoredColumns(JoinBase join){
        if(join.Columns is not {} columns||columns.IsReference&&TransactionJoinInput(join.TransactionInner,out _,out var stages)&&stages.Any(static stage=>stage.Kind==PipelineStageKind.Select)){
            return null;
        }
        return columns;
    }
    private string? TryRenderTransactionalJoin(string actualVariableName,string actualTypeName){
        var sinks=this.TransactionalJoinSinks();if(sinks is null){return null;}
        if(this.transactionalJoinOrder>=0){return this.RenderTransactionalJoinOrder(actualVariableName,actualTypeName,sinks.Value.Inner);}
        var join=(JoinBase)pipeline.Source;
        TransactionJoinInput(join.TransactionOuter,out var outer,out _);TransactionJoinInput(join.TransactionInner,out var inner,out _);
        var keyType=join.TransactionInnerKey.ReturnTypeName;var innerType=join.TransactionInner.ElementType;
        string? indexKey=null;
        if(join is Join&&join.TransactionComparer=="null"&&inner.KeyType==keyType
            &&ReferenceEquals(join.TransactionInner,inner)&&!inner.TreeContainsNoHoist()
            &&!join.TransactionInnerKey.ContainsNoHoist&&pipeline.ParallelSlots is null or "1"){
            var selector=join.TransactionInnerKey;
            if(selector.IsDirectJoinKeyMethod){indexKey=selector.DelegateConstructorArg;}
            else if(inner.DeclaredJoinKey is{} declared&&SymbolEqualityComparer.Default.Equals(declared.Member,selector.DirectJoinKeyMember)){
                indexKey=declared.Method;
            }
        }
        var denseRange=pipeline.ParallelSlots is null or "1"?DenseGroupJoinRange(join):null;
        var selectors=denseRange is null?new[]{join.TransactionOuterKey,join.TransactionResult}:new[]{join.TransactionOuterKey,join.TransactionInnerKey,join.TransactionResult};
        var functions=selectors.Concat(this.TransactionalOutputFunctions(pipeline.Stages)).Distinct().ToArray();
        var scope=$"__joinResources{this.result}";var lookup=$"__joinLookup{this.result}";var result=$"__joinResult{this.result}";var built=$"__joinBuilt{this.result}";
        var storedType=StoredColumns(join)?.Type??innerType;
        var lookupType=$"global::Seamless.Linq.PartitionedLookupBuilder<{keyType},{storedType}>";
        var deferLookup=join is Join;
        var deferred=$"__joinDeferred{this.result}";
        var deferredType=$"global::Seamless.Linq.DeferredJoin<{keyType},{join.TransactionOuter.ElementType},{storedType}>";
        var 結合を計測するか=join is Join {段階の入出力を計測するか:true};
        var 探索経路を計測するか=join is Join {段階の入出力を計測するか:true,段階の探索経路を計測するか:true};
        var 結合の計測器=結合を計測するか?$"__結合の計測器{this.result}":null;
        string 探索経路の記録を生成する(string 経路,string 追加引数="")=>探索経路を計測するか
            ?$"{結合の計測器}?.RecordLookupRoute(global::Seamless.Linq.JoinStageMeasurement.LookupRoute.{経路}{追加引数});"
            :string.Empty;
        var 列挙を中断したか=結合を計測するか?$"__結合の列挙を中断したか{this.result}":null;
        var lookupAccess=deferLookup?lookup+"!":lookup;
        var allowParallel=IsParallelValueType(keyType)&&join.TransactionComparer=="null";
        var builder=new StringBuilder();
        if(join is Join&&indexKey is null&&join.TransactionInnerKey.CanInvokeAsDelegate){
            builder.AppendLine($"// [Join/主キー候補] 内側は {inner.KeyType??"不明"} 型の索引、セレクター戻り値は {keyType}、未加工行={ReferenceEquals(join.TransactionInner,inner)}、直接キー関数={join.TransactionInnerKey.IsDirectJoinKeyMethod}、内側NoHoist={inner.TreeContainsNoHoist()||join.TransactionInnerKey.ContainsNoHoist}。");
        }
        if(join is GroupJoin){builder.AppendLine("// [GroupJoin/取引] 外側順で一致列を取得し、借用集計または所有化をproducer上で実行する。");}
        if(outer is DatabaseRowsRoot||inner is DatabaseRowsRoot){builder.AppendLine("// [Join/DB行] 版付きGatewayは所有snapshotのoperation、従来方式は既存の読取sessionを使い、producer/格納worker/照合/結果解放まで保持する。");}
        else{builder.AppendLine("// [Join/取引] 同じsnapshotをnative走査し、producer/格納worker/照合/結果解放までoperationを保持する。");}
        builder.AppendLine($"var {this.TransactionJoinOuter}={outer.SourceExpression};");builder.AppendLine($"var {this.TransactionJoinInner}={inner.SourceExpression};");
        if(結合を計測するか){builder.AppendLine($"var {結合の計測器}=global::Seamless.Linq.JoinStageMeasurement.EnterGenerated(\"transactional:{join.TransactionNumber}\");");}
        builder.AppendLine($"{actualTypeName} {actualVariableName}={this.TransactionJoinOuter}.ExecuteQuery(()=>global::Seamless.Execution.CpuScheduler.Shared.Run(()=>{{");
        if(結合を計測するか){builder.AppendLine($"bool {列挙を中断したか}=false;");}
        builder.AppendLine(this.HoistedLocalDeclarations(functions));builder.AppendLine(this.StaticDelegateLocalDeclarations(functions));
        if(join is Join){builder.AppendLine("static bool __joinHasKey<TKey>(TKey key)=>key is not null;");}
        if(denseRange is null){builder.AppendLine($"var {lookup}Comparer=(global::System.Collections.Generic.IEqualityComparer<{keyType}>?)({join.TransactionComparer});");}
        var parallelArgument=this.AppendParallelSlotArgument(builder,allowParallel);
        this.AppendTransactionalOutputPreamble(builder,result,actualTypeName,pipeline.Stages);
        builder.AppendLine($"using var {scope}={this.TransactionJoinOuter}.CreateQueryScope();");
        if(denseRange is null){AppendGroupJoinOwner(builder,join,scope);}
        this.AppendTransactionalOutputState(builder,scope,result,actualTypeName,join.ElementType,pipeline.Stages);
        if(denseRange is{} range){
            builder.AppendLine($"// [GroupJoin/件数配列] 既定比較の整数キー範囲 {range.Minimum}..{range.Maximum}。一致行を格納せず、producerが予約付き配列のカウンターを加算する。");
            builder.AppendLine($"using var {lookup}=new global::Seamless.Linq.DenseGroupCounts<{innerType}>({scope},{range.Minimum},{range.Maximum});");
        }else if(deferLookup){
            builder.AppendLine("// [Join/索引構築] 最初の外側行で必要になった時点で、同じ読取スコープに索引を一度だけ確保する。");
            builder.AppendLine(PlanSourceLocation.JoinMethodMarker(join.TransactionNumber,indexKey is null?JoinPlanMethod.Hash:JoinPlanMethod.PointOrHash,lookup));
            builder.AppendLine($"{lookupType}? {lookup}=null;{deferredType}? {deferred}=null;");
            if(indexKey is not null){
                builder.AppendLine($"// [Join/主キー] キー関数と符号化が一致する読取り専用の表を最大{JoinPointProbeLimit}回点照合する。超過後は同じsnapshotのLookupへ移り、外側行を再評価しない。");
                builder.AppendLine($"global::Seamless.Transactions.Collections.TransactionRows<{keyType},{innerType}>.JoinIndex __joinIndex=default;");
                builder.AppendLine("bool __joinUseIndex=false,__joinIndexHasRows=false;");
                builder.AppendLine("int __joinPointProbes=0;");
            }
            builder.AppendLine($"void __joinBuildLookup(){{{lookup}=new {lookupType}({scope},{lookup}Comparer,{parallelArgument});{deferred}=new({scope},{lookup},{lookup}Comparer);");
            builder.AppendLine($"{lookup}.Build(__target=>{{");
            builder.AppendLine(sinks.Value.Inner.GetDirectExecutionStatement("__target","void",結合の計測器));
            builder.AppendLine("});}");
        }else{
            builder.AppendLine($"using var {lookup}=new {lookupType}({scope},{lookup}Comparer,{parallelArgument});");
        }
        builder.AppendLine($"var {built}=false;");
        this.AppendTransactionalOutputConsumer(builder,result,join.ElementType,pipeline.Stages);
        builder.AppendLine("// [評価順序] 最初の外側行を得てから内側を構築。外側が空なら内側のselectorは呼ばず、内側のnullキーは格納しない。");
        builder.AppendLine($"global::System.Func<{join.TransactionOuter.ElementType},bool> __joinConsume=__outer=>{{");
        if(結合を計測するか){builder.AppendLine($"{結合の計測器}?.Left(__outer);");}
        if(denseRange is not null){
            builder.AppendLine($"if(!{built}){{{built}=true;");
            builder.AppendLine($"bool __countInner({innerType} __denseRow){{int __denseKey=default;");
            builder.AppendLine(this.FuncAssignStatic(join.TransactionInnerKey,"GroupJoin","__denseKey","__denseRow"));
            builder.AppendLine($"{lookup}.AddKey(__denseKey);return true;}}");
            builder.AppendLine(sinks.Value.Inner.GetDirectExecutionStatement("__countInner","void"));
            builder.AppendLine("}");
        }else if(indexKey is not null){
            builder.AppendLine($"if(!{built}){{{built}=true;");
            builder.AppendLine($"__joinUseIndex={this.TransactionJoinInner}.TryGetJoinIndex({indexKey},out __joinIndex);");
            var observeFirst=結合を計測するか?$"if(__joinIndexHasRows){{{結合の計測器}?.Right();}}":string.Empty;
            const string route="global::Seamless.Linq.JoinStageMeasurement.LookupRoute";
            var observeIndex=探索経路を計測するか?$"{結合の計測器}?.RecordLookupRoute(__joinIndexHasRows?{route}.PrimaryKey:{route}.EmptyRight);":string.Empty;
            builder.AppendLine($"if(__joinUseIndex){{using var __firstInner={this.TransactionJoinInner}.GetEnumerator();__joinIndexHasRows=__firstInner.MoveNext();{observeFirst}{observeIndex}}}else{{{探索経路の記録を生成する("Hash")}__joinBuildLookup();}}}}");
        }else if(deferLookup){
            builder.AppendLine($"if(!{built}){{{built}=true;__joinBuildLookup();}}");
        }else{
            builder.AppendLine($"if(!{built}){{{built}=true;{lookup}.Build(__target=>{{");builder.AppendLine(sinks.Value.Inner.GetDirectExecutionStatement("__target","void"));builder.AppendLine("});}");
        }
        if(join is Join){
            var noRows=indexKey is null?$"{lookupAccess}.LongCount==0":$"(__joinUseIndex?!__joinIndexHasRows:{lookupAccess}.LongCount==0)";
            builder.AppendLine($"if({noRows}){{return false;}}");
        }
        builder.AppendLine($"{keyType} __outerKey=default!;");builder.AppendLine(this.FuncAssignStatic(join.TransactionOuterKey,"Join","__outerKey","__outer"));
        if(join is GroupJoin grouping){
            if(denseRange is not null){
                if(join.TransactionResult.ReturnsGroupLongCount){
                    builder.AppendLine($"// [GroupJoin/LongCount] 保持した64 bit件数をそのまま照合し、intへの変換や一致列の走査をしない。");
                    builder.AppendLine($"long __joined={lookup}.GetLongCount(__outerKey);");
                }else{
                    builder.AppendLine($"var __matches={lookup}.SelectCount(__outerKey);");
                    builder.AppendLine($"{join.ElementType} __joined=default!;");
                    builder.AppendLine(this.FuncAssignStatic(join.TransactionResult,"GroupJoin","__joined","__outer","__matches"));
                }
            }else{
                this.AppendGroupJoinResult(builder,grouping,lookup);
            }
            builder.AppendLine($"return {result}Consume(__joined);}};");
        }else{
            builder.AppendLine("if(!__joinHasKey(__outerKey)){return true;}");
            if(indexKey is not null){
                builder.AppendLine($"if(__joinUseIndex&&__joinPointProbes=={JoinPointProbeLimit}){{{探索経路の記録を生成する("Hash",",__joinPointProbes")}__joinBuildLookup();__joinUseIndex=false;}}");
                // 欠損も点検索のコストを払う。上限には成功・欠損を両方含める。
                builder.AppendLine("if(__joinUseIndex){__joinPointProbes++;if(!__joinIndex.TryGetValue(__outerKey,out var __pointInner)){return true;}");
                if(結合を計測するか){builder.AppendLine($"{結合の計測器}?.Right(__pointInner);");}
                builder.AppendLine($"{join.ElementType} __pointJoined=default!;");
                builder.AppendLine(this.FuncAssignStatic(join.TransactionResult,"Join","__pointJoined","__outer","__pointInner"));
                if(結合を計測するか){
                    builder.AppendLine($"{結合の計測器}?.Output(__pointJoined);");
                    builder.AppendLine($"var __結合の列挙を続けるか={result}Consume(__pointJoined);if(!__結合の列挙を続けるか){{{列挙を中断したか}=true;}}return __結合の列挙を続けるか;}}");
                }else{builder.AppendLine($"return {result}Consume(__pointJoined);}}");}
            }
            builder.AppendLine("// [照合/順序] 格納worker終了後、元の外側順と内側一致順で結果selectorを実行。未知のcallbackはworkerへ移さない。");
            builder.AppendLine("// [照合/大きな退避] 索引が空きメモリに載りきらないときは、外側行を預け、両方をキーで分けて後でつなぐ。結果の順は変わらない。");
            builder.AppendLine($"if({deferred}!.TryAdd(__outerKey,__outer)){{return true;}}");
            builder.AppendLine($"foreach(var __inner in {lookupAccess}.Match(__outerKey)){{");
            builder.AppendLine($"{join.ElementType} __joined=default!;");builder.AppendLine(this.FuncAssignStatic(join.TransactionResult,"Join","__joined","__outer","__inner"));
            if(結合を計測するか){builder.AppendLine($"{結合の計測器}?.Output(__joined);");}
            builder.AppendLine($"if(!{result}Consume(__joined)){{{(結合を計測するか?$"{列挙を中断したか}=true;":"")}return false;}}");builder.AppendLine("}return true;};");
        }
        builder.AppendLine(denseRange is null
            ?"// [キュー/資源] native strategyは一つのproducer callbackへ渡す。内側格納のみ有界queueと専用scopeへ分担し、usingは全workerを排出して予約/退避を返す。"
            :"// [同期/資源] 内外のselectorと件数配列は同じproducerが所有する。取消・例外でもusingで予約を返す。");
        if(deferLookup){builder.AppendLine("try{");}
        builder.AppendLine(sinks.Value.Outer.GetDirectExecutionStatement("__joinConsume","void"));
        if(deferLookup){
            builder.AppendLine($"if({deferred} is not null){{foreach(var (__outer,__inner) in {deferred}.Read()){{{join.ElementType} __joined=default!;");
            builder.AppendLine(this.FuncAssignStatic(join.TransactionResult,"Join","__joined","__outer","__inner"));
            if(結合を計測するか){builder.AppendLine($"{結合の計測器}?.Output(__joined);");}
            builder.AppendLine($"if(!{result}Consume(__joined)){{{(結合を計測するか?$"{列挙を中断したか}=true;":"")}break;}}}}}}");
            builder.AppendLine($"}}finally{{{deferred}?.Dispose();{lookup}?.Dispose();}}");
        }
        if(結合を計測するか){builder.AppendLine($"if(!{列挙を中断したか}){{{結合の計測器}?.Complete();}}");}
        this.AppendTransactionalOutputReturn(builder,result,actualTypeName,pipeline.Stages);builder.AppendLine("}));");return builder.ToString();
    }
    private static void AppendGroupJoinOwner(StringBuilder builder,JoinBase join,string scope){
        if(join is GroupJoin {BorrowsGroupOnly:false}){
            var type=$"global::Seamless.Linq.QueryGrouping.Materializer<{join.TransactionInnerKey.ReturnTypeName},{join.TransactionInner.ElementType}>";
            builder.AppendLine($"{type}? __joinGroupOwner=null;");
            builder.AppendLine($"{type} __getJoinGroupOwner()=>__joinGroupOwner??=new({scope});");
        }
    }
    private void AppendGroupJoinResult(StringBuilder builder,GroupJoin join,string lookup){
        var innerType=join.TransactionInner.ElementType;
        builder.AppendLine($"global::System.Collections.Generic.IEnumerable<{innerType}> __matches=global::System.Array.Empty<{innerType}>();");
        builder.AppendLine($"if({lookup}.FindGroup(__outerKey,out var __groupIdentity) is {{}} __matchedGroup){{");
        if(join.BorrowsGroupOnly){
            builder.AppendLine("// [GroupJoin/借用] 同期の標準集計だけ。Countは保持件数を使い、所有コピーを作らない。");
            builder.AppendLine("__matches=__matchedGroup;");
        }else{
            builder.AppendLine("// [GroupJoin/所有] callbackの前に所有化。同じgroup識別子の配列を共有し、配列とcacheを予算へ計上する。");
            builder.AppendLine("__matches=__getJoinGroupOwner().MaterializeShared(__groupIdentity,__matchedGroup);");
        }
        builder.AppendLine("}");
        builder.AppendLine($"{join.ElementType} __joined=default!;");
        builder.AppendLine(this.FuncAssignStatic(join.TransactionResult,"GroupJoin","__joined","__outer","__matches"));
    }
}
