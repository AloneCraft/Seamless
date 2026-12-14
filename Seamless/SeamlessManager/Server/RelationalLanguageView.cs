extern alias DatabaseModel;
using Microsoft.CodeAnalysis.Text;
using Model=DatabaseModel::Shared.Database.Generation;
namespace Seamless.Management.Server;
internal sealed partial class RelationalLanguageModel{
    // 段の途中やコメントを含む区切りは切り取らない。字下げで並べた段も丸括弧内で展開できる1行にする。
    private string? ViewLine(Model.RelationalPipeline pipeline,TextSpan selection){
        if(selection.Start!=pipeline.Source.Span.Start||selection.End>pipeline.Span.End){return null;}
        var parts=new List<string>{this.text.ToString(Span(pipeline.Source.Span))};
        var end=pipeline.Source.Span.End;
        foreach(var step in pipeline.Steps){
            if(step.Span.End>selection.End){break;}
            var separator=this.text.ToString(TextSpan.FromBounds(end,step.Span.Start)).Trim();
            if(separator is not ("" or "|>")){return null;}
            parts.Add(this.text.ToString(Span(step.Span)));
            end=step.Span.End;
            if(end==selection.End&&parts.All(part=>!part.Contains('\n'))){
                var selected=this.text.ToString(selection);
                return selected.Contains('\n')?string.Join(" |> ",parts):selected;
            }
        }
        return null;
    }
    // 抽出とインライン化の両方向で、指定した呼び出しを1回だけ展開して束縛済みの処理を照合する。
    private bool SameView(Model.RelationalBindResult expanded,Model.RelationalBindResult factored,string owner,string view,int start){
        var left=expanded.Declarations.FirstOrDefault(item=>item.QualifiedName==owner);
        var right=factored.Declarations.FirstOrDefault(item=>item.QualifiedName==owner);
        var body=factored.Declarations.FirstOrDefault(item=>item.QualifiedName==view);
        if(left is null||right is null||body is not{IsFunction:false}){return false;}
        var found=false;
        bool Same(Model.RelationalPlan a,Model.RelationalPlan b){
            if(!a.Heading.Columns.SequenceEqual(b.Heading.Columns)){return false;}
            if(b is Model.RelationalCallPlan call&&call.Span.Start==start&&Model.RelationalCatalog.Qualify(call.Schema,call.Name)==view){
                if(found){return false;}
                found=true;
                // 末尾以外で射影の計算を早めると、後段で除く行に対しても式を評価してしまう。
                var boundary=body.Plan;
                while(boundary is Model.RelationalFilterPlan filter){boundary=filter.Input;}
                if(!ReferenceEquals(b,right.Plan)&&boundary is not (Model.RelationalScanPlan or Model.RelationalCallPlan or Model.RelationalSetPlan)){return false;}
                return Same(a,body.Plan);
            }
            return (a,b) switch{
                (Model.RelationalScanPlan x,Model.RelationalScanPlan y)=>x.Relation==y.Relation,
                (Model.RelationalCallPlan x,Model.RelationalCallPlan y)=>x.Schema==y.Schema&&x.Name==y.Name&&SameArguments(x.Arguments,y.Arguments),
                (Model.RelationalFilterPlan x,Model.RelationalFilterPlan y)=>Same(x.Input,y.Input)&&SameExpression(x.Condition,y.Condition),
                (Model.RelationalProjectPlan x,Model.RelationalProjectPlan y)=>Same(x.Input,y.Input)&&x.Columns.Length==y.Columns.Length&&
                    x.Columns.Zip(y.Columns).All(pair=>pair.First.Name==pair.Second.Name&&SameExpression(pair.First.Expression,pair.Second.Expression)),
                (Model.RelationalRenamePlan x,Model.RelationalRenamePlan y)=>Same(x.Input,y.Input),
                (Model.RelationalSetPlan x,Model.RelationalSetPlan y)=>x.Operator==y.Operator&&x.RightOrder.SequenceEqual(y.RightOrder)&&
                    Same(x.Left,y.Left)&&Same(x.Right,y.Right),
                (Model.RelationalJoinPlan x,Model.RelationalJoinPlan y)=>x.NaturalKeys.SequenceEqual(y.NaturalKeys)&&SameExpression(x.Condition,y.Condition)&&
                    Same(x.Left,y.Left)&&Same(x.Right,y.Right),
                (Model.RelationalDividePlan x,Model.RelationalDividePlan y)=>Same(x.Left,y.Left)&&Same(x.Right,y.Right),
                (Model.RelationalGroupPlan x,Model.RelationalGroupPlan y)=>x.Keys.SequenceEqual(y.Keys)&&Same(x.Input,y.Input)&&
                    x.Aggregates.Length==y.Aggregates.Length&&x.Aggregates.Zip(y.Aggregates).All(pair=>pair.First.Name==pair.Second.Name&&
                    pair.First.Function==pair.Second.Function&&SameExpression(pair.First.Argument,pair.Second.Argument)),
                _=>false
            };
        }
        if(!Same(left.Plan,right.Plan)||!found){return false;}
        // 見出しが同じでも射影や集合演算が作る公開行型の名前は変わり得る。生成器の目録で照合する。
        string? RowType(Model.RelationalBindResult bound){
            string? row=null;
            var entry=this.definition.EntryType;
            var target=new Model.RelationalCSharpTarget(entry[..Math.Max(0,entry.LastIndexOf('.'))],"global::"+entry,"RelationalQueries",
                relation=>this.relationRowTypes[relation.QualifiedName],(_,_,type)=>row=type);
            var result=Model.RelationalCSharpWriter.Write(target,bound.Declarations,owner);
            return result.Diagnostics.IsEmpty?row:null;
        }
        return RowType(expanded) is{} type&&type==RowType(factored);
    }
    private static bool SameArguments(IReadOnlyList<Model.RelationalBoundExpression> left,IReadOnlyList<Model.RelationalBoundExpression> right)=>
        left.Count==right.Count&&left.Zip(right).All(pair=>SameExpression(pair.First,pair.Second));
    private static bool SameExpression(Model.RelationalBoundExpression? left,Model.RelationalBoundExpression? right){
        if(left?.Type!=right?.Type){return false;}
        return (left,right) switch{
            (null,null)=>true,
            (Model.RelationalBoundColumn a,Model.RelationalBoundColumn b)=>a.Name==b.Name&&a.Index==b.Index,
            (Model.RelationalBoundLiteral a,Model.RelationalBoundLiteral b)=>Equals(a.Value,b.Value),
            (Model.RelationalBoundParameter a,Model.RelationalBoundParameter b)=>a.Name==b.Name,
            (Model.RelationalBoundUnary a,Model.RelationalBoundUnary b)=>a.Operator==b.Operator&&SameExpression(a.Operand,b.Operand),
            (Model.RelationalBoundBinary a,Model.RelationalBoundBinary b)=>a.Operator==b.Operator&&a.OperandType==b.OperandType&&
                SameExpression(a.Left,b.Left)&&SameExpression(a.Right,b.Right),
            (Model.RelationalBoundScalarCall a,Model.RelationalBoundScalarCall b)=>a.Name==b.Name&&a.Schema==b.Schema&&SameArguments(a.Arguments,b.Arguments),
            _=>false
        };
    }
}
