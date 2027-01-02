using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator{
    internal sealed partial class GenerationPipeline{
        /// <summary>
        /// <c>foreach</c> の列挙対象にある LINQ を展開する。結果は一覧に集めず、1件ずつ取り出す手順のまま変数に置く。
        /// 展開できないときは途中の出力を戻して <c>false</c> を返し、呼び出し側が元の式を書き写す。
        /// </summary>
        private bool TryRenderForEachQuery(ForEachStatementSyntax statement,SemanticModel semanticModel,INamedTypeSymbol containingType,ref int uniqueNumber,bool methodIsStatic,
            ref string staticMethods,List<string> unsafeAccessorCollector,List<Fragment> generatedFragments,StringBuilder builder,ref int linqInvocationCount,HashSet<string> usedNames,out string rendered,out bool streams){
            rendered=string.Empty;
            streams=false;
            if(!statement.AwaitKeyword.IsKind(SyntaxKind.None)){return false;}
            var (number,methods,fragments,length,count)=(uniqueNumber,staticMethods,generatedFragments.Count,builder.Length,linqInvocationCount);
            ExpressionSyntax expression=statement.Expression;
            if(TryLowerQueriesToExtensionMethods(expression,semanticModel,containingType,out var lowered,out var loweredModel,out var loweredType)){
                (expression,semanticModel,containingType)=(lowered,loweredModel,loweredType);
            }
            if(this.外側LINQ呼び出し取得_式(expression,semanticModel).Count==0){return false;}
            bool succeeded;
            if(this.WholeQuery(expression,semanticModel) is{} window&&semanticModel.GetSymbolInfo(window).Symbol is IMethodSymbol method&&IsWindowProjection(method.ReducedFrom??method)){
                // ウィンドウの射影は部品にせず、WindowExpansion の呼び出しとして展開する。
                rendered=RenderExpressionForGeneratedMethod(expression,semanticModel,containingType,unsafeAccessorCollector);
                linqInvocationCount++;
                return true;
            }
            if(this.WholeQuery(expression,semanticModel) is null){
                // 条件で分かれる式や引数の中の LINQ は、元の評価位置で実行する。
                succeeded=this.RenderConditionQueries(expression,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames,out rendered);
            }else{
                if(TryOptimizeGlobalFixedPoint(expression,semanticModel,containingType,out var optimized,out var optimizedModel,out var optimizedType)){
                    (expression,semanticModel,containingType)=(optimized,optimizedModel,optimizedType);
                }
                succeeded=this.WholeQuery(expression,semanticModel) is{} invocation
                    &&this.RenderWholeForEachQuery(invocation,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,usedNames,out rendered,out streams);
                if(succeeded){linqInvocationCount++;}
            }
            if(succeeded&&linqInvocationCount!=count){return true;}
            (uniqueNumber,staticMethods,builder.Length,linqInvocationCount)=(number,methods,length,count);
            streams=false;
            generatedFragments.RemoveRange(fragments,generatedFragments.Count-fragments);
            return false;
        }

        /// <summary>式の全体が一つの LINQ の連鎖なら、その最後の呼び出しを返す。</summary>
        private InvocationExpressionSyntax? WholeQuery(ExpressionSyntax expression,SemanticModel semanticModel){
            var calls=this.外側LINQ呼び出し取得_式(expression,semanticModel);
            return calls.Count==1&&括弧除去(expression)==calls[0]?calls[0]:null;
        }

        private bool RenderWholeForEachQuery(InvocationExpressionSyntax invocation,SemanticModel semanticModel,INamedTypeSymbol containingType,ref int uniqueNumber,bool methodIsStatic,
            ref string staticMethods,List<string> unsafeAccessorCollector,List<Fragment> generatedFragments,StringBuilder builder,HashSet<string> usedNames,out string name,out bool streams){
            streams=false;
            name=AllocateName(usedNames,ResultNameFor(invocation));
            if(!呼び出し式からフラグメント生成(semanticModel,invocation,containingType,ref uniqueNumber,out var fragment,out var invocationMethods,unsafeAccessorCollector)){return false;}
            if(!methodIsStatic){
                fragment.ApplyRenderContext(fragment.RenderContext.WithContainingTypeName(containingType.ToDisplayString(完全修飾形式),this.state.ResolveOuterTypeParameters(containingType).ToImmutableArray()));
            }
            ApplyCounterInstrumentation(fragment,semanticModel,invocation);
            this.生成フラグメントを記録(fragment,invocation,generatedFragments);
            var type=semanticModel.GetTypeInfo(invocation).Type?.ToDisplayString(完全修飾形式)??"object";
            staticMethods=静的メソッドコード連結(staticMethods,invocationMethods);
            staticMethods=静的メソッドコード連結(staticMethods,スカラー対応補助メンバー取得(fragment,name,type));
            streams=fragment is Enumerable and not DirectExecutionFragment;
            return フラグメント実行文追加(builder,fragment,name,type,usedNames);
        }

        /// <summary>
        /// 1件ずつ取り出すループを書く。<c>IEnumerator&lt;T&gt;</c> を通さず、取り出す手順の型のまま呼ぶ。
        /// ループ変数は反復ごとに新しく宣言し、途中で抜けても例外でも必ず破棄する。
        /// </summary>
        private bool RenderStreamingLoop(ForEachStatementSyntax statement,string typeName,string query,SemanticModel semanticModel,INamedTypeSymbol containingType,ref int uniqueNumber,bool methodIsStatic,
            ref string staticMethods,List<string> unsafeAccessorCollector,List<Fragment> generatedFragments,StringBuilder builder,ref int linqInvocationCount,HashSet<string> usedNames){
            var info=semanticModel.GetForEachStatementInfo(statement);
            var enumerator=AllocateName(usedNames,query+"Enumerator");
            var current=AllocateName(usedNames,query+"Current");
            var value=current;
            if(!info.ElementConversion.IsIdentity&&typeName!="var"){value=$"({typeName}){current}";}
            builder.AppendLine($"var {enumerator}={query}.Enumerator;");
            builder.AppendLine("try{");
            builder.AppendLine($"while({enumerator}.TryGetNext(out var {current})){{");
            builder.AppendLine($"{typeName} {statement.Identifier}={value};");
            if(!本体文生成(statement.Statement,semanticModel,containingType,ref uniqueNumber,methodIsStatic,ref staticMethods,unsafeAccessorCollector,generatedFragments,builder,ref linqInvocationCount,usedNames)){return false;}
            builder.AppendLine("}");
            builder.AppendLine($"}}finally{{{enumerator}.Dispose();}}");
            return true;
        }
    }
}
