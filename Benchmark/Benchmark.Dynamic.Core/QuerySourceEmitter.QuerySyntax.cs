using System.Text;
using System.Text.RegularExpressions;

namespace Benchmark.Dynamic.Core;

// QuerySyntax の書き方。続けて書ける演算子を、FLinq の2経路だけ、1つのクエリ式(from … select)にまとめる。
// クエリ式で書けない演算子(Take や Distinct など)は、そこまでの式を括弧で閉じ、メソッドで続ける。
// 範囲変数の名前は qv1,qv2… と一意にする。入力側の式の中のラムダが value や group を使うので、同じ名前を避けるため。
public sealed partial class QuerySourceEmitter{
    private int querySerial;

    private static bool UsesQuerySyntax(ExecutionPath path)=>
        currentStyle==QueryEmissionStyle.QuerySyntax&&path is ExecutionPath.FLinqNoOptimizations or ExecutionPath.FLinqOptimized;

    // group が範囲変数やラムダの引数の名前として出てくる式は、クエリ式の中ではキーワードと読まれて壊れる。
    private static readonly Regex BareGroupName=new(@"\bgroup\s*(=>|[.,)])|[(,]\s*group\b",RegexOptions.CultureInvariant);

    private static readonly Regex ValueName=new(@"(?<![\w.@])value(?!\w)",RegexOptions.CultureInvariant);

    private string NextQueryName(string prefix)=>$"{prefix}{++this.querySerial}";

    private sealed class QueryChain(string source,string range,string? fromType){
        public string Source{get;}=source;
        public string Range{get;}=range;
        public string? FromType{get;}=fromType;
        /// <summary>いまの要素を表す式。範囲変数、let の変数、匿名型のメンバーのどれか。</summary>
        public string Element{get;set;}=range;
        public List<string> Parts{get;}=[];
        /// <summary>まだ閉じていない select / group の本体。次の句が続くときは「into 変数」を付けて閉じる。</summary>
        public string? Pending{get;set;}
        public int OrderIndex{get;set;}=-1;

        public bool IsPlain=>this.Parts.Count==0&&this.Pending is null&&this.FromType is null;
    }

    private QueryChain PlainChain(string source,string? fromType=null)=>new(source,this.NextQueryName("qv"),fromType);

    private string CloseChain(QueryChain chain){
        if(chain.IsPlain){
            return chain.Source;
        }
        var builder=new StringBuilder("(from ");
        if(chain.FromType is not null){
            builder.Append(chain.FromType).Append(' ');
        }
        builder.Append(chain.Range).Append(" in ").Append(chain.Source);
        foreach(var part in chain.Parts){
            builder.Append(' ').Append(part);
        }
        builder.Append(' ').Append(chain.Pending??$"select {chain.Element}").Append(')');
        return builder.ToString();
    }

    private void FlushPending(QueryChain chain,string? member=null){
        if(chain.Pending is null){
            return;
        }
        var next=this.NextQueryName("qv");
        chain.Parts.Add($"{chain.Pending} into {next}");
        chain.Pending=null;
        chain.Element=member is null?next:$"{next}.{member}";
        chain.OrderIndex=-1;
    }

    private static string Substitute(string body,string element)=>ValueName.Replace(body,element);

    // "value=>本体" か "static value=>本体" の本体だけを返す。ブロック本体や別の引数名は対象外。
    private static string? LambdaBody(string lambda){
        const string Static="static ";
        if(lambda.StartsWith(Static,StringComparison.Ordinal)){
            lambda=lambda[Static.Length..];
        }
        const string Prefix="value=>";
        if(!lambda.StartsWith(Prefix,StringComparison.Ordinal)){
            return null;
        }
        var body=lambda[Prefix.Length..];
        return body.StartsWith('{')?null:body;
    }

    // 同じ IR からは必ず同じ変種になるよう、ノード名から決める(string.GetHashCode は実行ごとに変わる)。
    private static int Variant(QueryNode node){
        var sum=0;
        foreach(var c in node.NodeId){
            sum=sum*31+c;
        }
        return (sum&int.MaxValue)%3;
    }

    private QueryChain EmitChain(QueryNode node,ElementTypeDescriptor element,ExecutionPath path){
        switch(node){
            case UnaryQueryNode unary:{
                var chain=this.EmitChain(unary.Input,element,path);
                return this.TryAppendUnary(chain,unary,element)??this.PlainChain(this.EmitUnaryMethod(unary,this.CloseChain(chain),element,path));
            }
            case NestedQueryNode nested:{
                var chain=this.EmitChain(nested.Outer,element,path);
                var inner=this.EmitSequence(nested.Inner,element,path);
                if(this.TryAppendNested(chain,nested,inner,element)){
                    return chain;
                }
                return this.PlainChain(this.EmitNestedMethod(nested,this.CloseChain(chain),inner,element,path));
            }
            default:
                return this.PlainChain(this.EmitSequence(node,element,path));
        }
    }

    // 追加できたら、伸ばした(または作り直した)式を返す。できなければ null。
    private QueryChain? TryAppendUnary(QueryChain chain,UnaryQueryNode node,ElementTypeDescriptor element){
        if(BareGroupName.IsMatch(chain.Source)){
            return null;
        }
        switch(node.Arguments){
            case WhereOperatorArguments where when LambdaBody(element.EmitPredicate(where.Predicate)) is { }body:
                this.FlushPending(chain);
                chain.Parts.Add($"where {Substitute(body,chain.Element)}");
                return chain;
            case SelectOperatorArguments select when LambdaBody(element.EmitSelector(select.Selector)) is { }body:
                this.FlushPending(chain);
                switch(Variant(node)){
                    case 0:
                        chain.Pending=$"select {Substitute(body,chain.Element)}";
                        break;
                    case 1:{
                        var local=this.NextQueryName("qt");
                        chain.Parts.Add($"let {local} = {Substitute(body,chain.Element)}");
                        chain.Element=local;
                        break;
                    }
                    default:
                        chain.Pending=$"select new{{V={Substitute(body,chain.Element)}}}";
                        this.FlushPending(chain,"V");
                        break;
                }
                chain.OrderIndex=-1;
                return chain;
            case OrderByOperatorArguments order:
                this.FlushPending(chain);
                chain.Parts.Add($"orderby {chain.Element}{(order.Descending?" descending":string.Empty)}");
                chain.OrderIndex=chain.Parts.Count-1;
                return chain;
            case ThenByOperatorArguments thenBy when chain.OrderIndex>=0&&chain.OrderIndex==chain.Parts.Count-1&&chain.Pending is null:
                chain.Parts[chain.OrderIndex]+=$", {chain.Element}{(thenBy.Descending?" descending":string.Empty)}";
                return chain;
            case OrderByKeyOperatorArguments orderBy when LambdaBody(EmitModuloKey(element,orderBy.Modulus)) is { }body:
                this.FlushPending(chain);
                chain.Parts.Add($"orderby {Substitute(body,chain.Element)}{(orderBy.Descending?" descending":string.Empty)}");
                chain.OrderIndex=chain.Parts.Count-1;
                return chain;
            case GroupByAggregateOperatorArguments group when LambdaBody(EmitModuloKey(element,group.Modulus)) is { }body:{
                this.FlushPending(chain);
                var key=Substitute(body,chain.Element);
                var g=this.NextQueryName("qg");
                var result=group.Kind switch{
                    GroupByAggregateKind.Sum=>$"(int)({g}.Key+{g}.Sum(static item=>(long)item))",
                    GroupByAggregateKind.Count=>$"{g}.Key*10+{g}.Count()",
                    _=>$"{g}.Key",
                };
                chain.Pending=$"group {chain.Element} by {key} into {g} select {result}";
                return chain;
            }
            case CastOperatorArguments:
                return this.PlainChain($"({this.CloseChain(chain)}).Cast<object>()",element.ClrTypeName);
            default:
                return null;
        }
    }

    private bool TryAppendNested(QueryChain chain,NestedQueryNode node,string inner,ElementTypeDescriptor element){
        if(BareGroupName.IsMatch(chain.Source)||BareGroupName.IsMatch(inner)){
            return false;
        }
        switch(node.Arguments.Kind){
            case QueryNestedKind.SelectManyXor:{
                this.FlushPending(chain);
                var innerName=this.NextQueryName("qi");
                chain.Parts.Add($"from {innerName} in {inner}");
                chain.Pending=$"select {chain.Element}^{innerName}";
                return true;
            }
            case QueryNestedKind.JoinXor:{
                this.FlushPending(chain);
                var innerName=this.NextQueryName("qi");
                chain.Parts.Add($"join {innerName} in {inner} on {chain.Element} equals {innerName}");
                chain.Pending=$"select {element.JoinResult(chain.Element,innerName)}";
                return true;
            }
            case QueryNestedKind.GroupJoinXorCount:{
                this.FlushPending(chain);
                var innerName=this.NextQueryName("qi");
                var g=this.NextQueryName("qg");
                chain.Parts.Add($"join {innerName} in {inner} on ({chain.Element}%8+8)%8 equals ({innerName}%8+8)%8 into {g}");
                chain.Pending=$"select {chain.Element}^global::Benchmark.Dynamic.Core.DynamicQueryMaterializer.CountWithLimit({g})";
                return true;
            }
            default:
                return false;
        }
    }
}
