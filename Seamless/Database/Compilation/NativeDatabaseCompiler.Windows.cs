using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Immutable;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

public sealed partial class NativeDatabaseCompiler{
    private sealed partial class Binding{
        // ---- 行に番号や集計を付ける(OVER) ----
        // 今の行が入らない範囲を集計しているか。1行も無いことがある。
        private bool readsEmptyFrame;

        /// <summary>SqlWindow.Over(行,組に分ける値,並べ方…)。行は変わらず、番号や集計は、射影の中で読んだ所で式にする。Over でなければ null。</summary>
        private NativeQuery? WindowRows(InvocationExpressionSyntax call){
            if(this.Function(call,"SqlWindow") is not{Name:"Over",Arguments:[var rows,..]}||this.Symbol(call) is not IMethodSymbol{TypeArguments:[var row]}){return null;}
            if(UnwrapNullable(row).SpecialType!=SpecialType.None){throw Unnumbered("1つの値だけの行には、OVER の番号を付けられません。値の組か、行の型にしてください。",call);}
            var query=this.Query(rows);
            return Grouping(query) is null?query:throw Unnumbered("まとめた組に OVER の番号を付けるときは、先に Select で値の組にしてください。",call);
        }
        // 番号を付けた行の、元の行を読む .Row を外す。
        private ExpressionSyntax WithoutWindow(ExpressionSyntax value){
            while(Peel(value) is MemberAccessExpressionSyntax access&&this.Symbol(access) is IPropertySymbol{Name:"Row"} property&&IsWindowRow(property.ContainingType)){value=access.Expression;}
            return value;
        }
        private static bool IsWindowRow(INamedTypeSymbol? type)=>type is{Name:"WindowRow",Arity:1}&&type.ContainingNamespace.ToDisplayString()=="Seamless.Database.SqlServer.Functions";
        private static Unsupported Unnumbered(string message,SyntaxNode node)=>new("NATIVE_SQL_WINDOW",message,node);

        // 番号を付けた行の、番号・前後の行の値・集計。ほかは null。
        private NativeExpression? WindowExpression(ExpressionSyntax expression){
            if(expression is MemberAccessExpressionSyntax member&&this.Symbol(member) is IPropertySymbol number&&IsWindowRow(number.ContainingType)){
                var function=number.Name switch{"RowNumber"=>"ROW_NUMBER","Rank"=>"RANK","DenseRank"=>"DENSE_RANK",_=>throw Unnumbered("行の全体は、SQL の値にできません。",expression)};
                var (partition,order)=this.WindowOf(member.Expression);
                return new NativeWindowFunction(function,[],partition,order.IsEmpty?throw Unnumbered("番号を付けるには、SqlWindow.Over に並べ方を書いてください。",expression):order,null,0);
            }
            if(expression is not InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax receiver} call||this.Symbol(call) is not IMethodSymbol method||!IsWindowRow(method.ContainingType)){return null;}
            var arguments=call.ArgumentList.Arguments.Select(static argument=>argument.Expression).ToArray();
            if(call.ArgumentList.Arguments.Any(static argument=>argument.NameColon is not null)){throw Unnumbered("引数は、名前を付けずに順に書いてください。",call);}
            var (keys,sorting)=this.WindowOf(receiver.Expression);
            if(method.Name is "Lag" or "Lead"){
                if(sorting.IsEmpty){throw Unnumbered("前後の行を読むには、SqlWindow.Over に並べ方を書いてください。",call);}
                if(arguments is not [LambdaExpressionSyntax{ExpressionBody:{} body} value,var distance,var missing]||this.ConstantOf(distance) is not(int offset and >=0)){
                    throw Unnumbered("何行離れた行を読むかは、0 以上の定数で書いてください。",call);
                }
                return new NativeWindowFunction(method.Name=="Lag"?"LAG":"LEAD",[this.WithRow(value,()=>this.Expression(body)),this.Expression(missing)],keys,sorting,null,offset);
            }
            if(arguments[^1] is not LambdaExpressionSyntax{ExpressionBody:{} total} rows||Parameters(rows) is not [var parameter]||this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken) is not{} group){
                throw Unnumbered("集計は、1つの式のラムダで書いてください。",call);
            }
            var frame=method.Name switch{
                "Rows"=>new NativeWindowFrame(true,Edge(arguments[0]),Edge(arguments[1])),
                "Range"=>new NativeWindowFrame(false,Whole(arguments[0]),Whole(arguments[1])),
                _=>null
            };
            if(frame is{First:null,Last:null}){frame=null;}
            if(frame is not null&&sorting.IsEmpty){throw Unnumbered("範囲を決めて集計するには、SqlWindow.Over に並べ方を書いてください。",call);}
            var enclosing=this.readsEmptyFrame;
            this.readsEmptyFrame=frame is{Rows:true}&&(frame.First>0||frame.Last<0);
            this.groupRows.Add(group,this.activeRow!);
            try{
                var found=false;
                var result=NativeExpressionMap.Map(this.Expression(total),(value,depth)=>{
                    if(depth!=0||value is not NativeGroupedAggregate aggregate){return null;}
                    if(aggregate.IsDistinct){throw Unnumbered("重なりを除いた集計は、SQL の OVER では書けません。",call);}
                    found=true;
                    return new NativeWindowFunction(aggregate.Function,aggregate.Operand is{} operand?[operand]:[],keys,frame is null?[]:sorting,frame,0);
                });
                return found?result:throw Unnumbered("渡された行の集計(Count・Sum・Average・Min・Max)だけを、SQL の OVER にできます。",call);
            }finally{
                this.groupRows.Remove(group);
                this.readsEmptyFrame=enclosing;
            }

            int? Edge(ExpressionSyntax value)=>this.IsNullLiteral(value)?null:this.ConstantOf(value) is int edge?edge:throw Unnumbered("範囲は、定数か null で書いてください。",value);
            int? Whole(ExpressionSyntax value)=>this.ConstantOf(value) is bool all?all?null:0:throw Unnumbered("範囲は、true か false で書いてください。",value);
        }
        // 番号を付けた行 place を作った Over の、組に分ける値と並べ方。
        private (ImmutableArray<NativeExpression> Partition,ImmutableArray<NativeOrdering> Order) WindowOf(ExpressionSyntax place){
            var arguments=this.OverCall(place).ArgumentList.Arguments;
            ImmutableArray<NativeExpression> partition=this.IsNullLiteral(arguments[1].Expression)?[]
                :arguments[1].Expression is LambdaExpressionSyntax{ExpressionBody:{} key} lambda?this.WithRow(lambda,()=>
                    (Peel(key) is TupleExpressionSyntax tuple?tuple.Arguments.Select(static item=>item.Expression):[key]).Select(this.GroupKey).ToImmutableArray())
                :throw Unnumbered("組に分ける値は、1つの式のラムダか null で書いてください。",arguments[1]);
            return(partition,this.Orderings(arguments.Skip(2)));
        }
        private InvocationExpressionSyntax OverCall(ExpressionSyntax place){
            place=Peel(place);
            ExpressionSyntax? rows=null;
            if(place is MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Row",Expression:var outside}){rows=this.OverCall(outside).ArgumentList.Arguments[0].Expression;}
            else if(this.Symbol(place) is IParameterSymbol parameter&&SymbolEqualityComparer.Default.Equals(parameter,this.activeRow)
                &&parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken).FirstAncestorOrSelf<LambdaExpressionSyntax>() is{Parent:ArgumentSyntax{Parent.Parent:InvocationExpressionSyntax select}}
                &&this.Symbol(select) is IMethodSymbol{Name:"Select" or "ProjectRows"} method){
                rows=this.RowCall(select,method)?.Rows;
            }
            return rows is not null&&Peel(rows) is InvocationExpressionSyntax over&&this.Function(over,"SqlWindow") is{Name:"Over"}?over
                :throw Unnumbered("OVER の番号や集計は、SqlWindow.Over のすぐ後の Select の中だけで読めます。絞り込みや並べ替えに使うときは、先に Select で値の組にしてください。",place);
        }
        private ImmutableArray<NativeOrdering> Orderings(IEnumerable<ArgumentSyntax> arguments)=>arguments.Select(argument=>{
            if(argument.Expression is not TupleExpressionSyntax{Arguments:[{Expression:LambdaExpressionSyntax key},var direction,var collation]}
                ||this.Model(direction.Expression).GetConstantValue(direction.Expression,cancellationToken).Value is not bool descending){
                throw new Unsupported("NATIVE_UNSUPPORTED_LINQ","並べ替えの指定を読み取れません。",argument);
            }
            var value=this.Lambda(key);
            return new NativeOrdering(this.CollationOf(collation.Expression) is{} name&&value is not NativeColumnExpression?Collated(value,name):value,descending);
        }).ToImmutableArray();
    }
}
