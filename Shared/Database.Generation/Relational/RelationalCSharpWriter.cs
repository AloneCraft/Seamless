using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
namespace Shared.Database.Generation;

/// <summary>
/// C# を書き出す先の DB。<see cref="Namespace"/> は DB の型の名前空間(無ければ空)、<see cref="DatabaseType"/> は <c>global::</c> で始まる DB の型の名前。
/// <see cref="RowTypeOf"/> は Relation の行型(<c>global::</c> で始まる名前)を返す。
/// </summary>
internal sealed record RelationalCSharpTarget(string Namespace,string DatabaseType,string ExtensionClass,Func<RelationalCatalogObject,string>RowTypeOf,
    Action<RelationalBoundDeclaration,string,string>? RegisterQuery=null,Func<string,string>? ReaderType=null,bool HideIntermediateRows=true,bool ExpandCallsForDisplay=false);

/// <summary>書き出した C#。訳せなかった定義は <see cref="Diagnostics"/> に入り、<see cref="Source"/> には入らない。</summary>
internal sealed record RelationalCSharpOutput(string Source,ImmutableArray<RelationalDiagnostic>Diagnostics,int MemberCount);

/// <summary>
/// 論理プランを C# のビュー・関数(読み取り入口への拡張メンバー)に訳す(言語仕様7章、連携設計の2)。
/// 集合の演算は拡張メソッドの書き方(<c>q.商品.Where(…)</c>)で出す。FLinq が展開するのはこの書き方だけである。
/// 本体は式1つにし、FLinq が呼び出し側へ取り込めるようにする。Relation・ビュー・関数を表す式は、必ず集合の演算の引数として渡す(言語仕様7.4)。
/// <c>project</c>・<c>rename</c> は列の取り出し方を書き換えるだけにし、元の行を持ち回る。実際に <c>Select</c> で行型を作るのは、
/// <c>group</c>・集合演算・<c>divide</c> の前と、定義の結果だけ(言語仕様7.4)。
/// 再帰(<c>rec</c>)は Set.Recursive に訳す。再帰項が2つ以上の物を読む形はまだ訳さない(REL0901)。
/// </summary>
internal sealed class RelationalCSharpWriter{
    private const string SetType="global::Seamless.Collections.ISet";
    private const string Enumerable="global::System.Linq.Enumerable";
    // 列の取り出し方の中で、行の変数の位置を表す印。書き出すときに変数の名前に置き換える。
    private const string Row="\u0001";
    private static readonly HashSet<string>Keywords=new(StringComparer.Ordinal){
        "abstract","as","base","bool","break","byte","case","catch","char","checked","class","const","continue","decimal","default","delegate","do","double","else",
        "enum","event","explicit","extern","false","finally","fixed","float","for","foreach","goto","if","implicit","in","int","interface","internal","is","lock","long",
        "namespace","new","null","object","operator","out","override","params","private","protected","public","readonly","ref","return","sbyte","sealed","short",
        "sizeof","stackalloc","static","string","struct","switch","this","throw","true","try","typeof","uint","ulong","unchecked","unsafe","ushort","using","virtual",
        "void","volatile","while",
    };

    private readonly RelationalCSharpTarget target;
    private readonly Dictionary<string,RelationalBoundDeclaration>declarations=new(StringComparer.Ordinal);
    private readonly Dictionary<string,bool>emittable=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string>resultTypes=new(StringComparer.Ordinal);
    private readonly List<RelationalDiagnostic>diagnostics=[];
    // 行型を置く名前空間(DB の名前空間からの相対)ごとの宣言。
    private readonly SortedDictionary<string,StringBuilder>rowTypes=new(StringComparer.Ordinal);
    // 読み取り入口の型(スキーマ)ごとの拡張メンバー。
    private readonly SortedDictionary<string,StringBuilder>members=new(StringComparer.Ordinal);
    private Stack<RelationalBoundDeclaration>? pending;
    private int memberCount;

    private RelationalCSharpWriter(RelationalCSharpTarget target,ImmutableArray<RelationalBoundDeclaration>declarations){
        this.target=target;
        foreach(var declaration in declarations){
            this.declarations[declaration.QualifiedName]=declaration;
        }
    }

    public static RelationalCSharpOutput Write(RelationalCSharpTarget target,ImmutableArray<RelationalBoundDeclaration>declarations,string? displayEntry=null){
        var writer=new RelationalCSharpWriter(target,declarations);
        foreach(var declaration in declarations){
            if((displayEntry is null||declaration.QualifiedName==displayEntry)&&writer.IsEmittable(declaration)){
                writer.WriteDeclaration(declaration);
            }
        }
        return writer.Output();
    }

    // 一時クエリの実行用。出力中に参照したビュー・関数だけをたどり、式内のスカラー呼び出しも含める。
    internal static RelationalCSharpOutput WriteQuery(RelationalCSharpTarget target,ImmutableArray<RelationalBoundDeclaration>declarations,string entry){
        var writer=new RelationalCSharpWriter(target,declarations){pending=new()};
        var written=new HashSet<string>(StringComparer.Ordinal);
        writer.pending.Push(writer.declarations[entry]);
        while(writer.pending.Count>0){
            var declaration=writer.pending.Pop();
            if(written.Add(declaration.QualifiedName)&&writer.IsEmittable(declaration)){
                writer.WriteDeclaration(declaration);
            }
        }
        return writer.Output();
    }

    private RelationalCSharpOutput Output()=>new(this.Render(),this.diagnostics.ToImmutableArray(),this.memberCount);

    // 訳せるか。訳せない演算と、訳せない定義の呼び出しは REL0901(定義ごとに1つ)。
    private bool IsEmittable(RelationalBoundDeclaration declaration){
        if(this.emittable.TryGetValue(declaration.QualifiedName,out var known)){
            return known;
        }
        // 再帰は束縛で弾いてあるが、念のため途中の値を偽にしておく。
        this.emittable[declaration.QualifiedName]=false;
        var problem=this.FindUnsupported(declaration.Plan);
        if(problem is not null){
            this.diagnostics.Add(new RelationalDiagnostic("REL0901",problem.Value.Message,problem.Value.Span,declaration.Path));
            return false;
        }
        this.emittable[declaration.QualifiedName]=true;
        return true;
    }

    private (string Message,RelationalSpan Span)? FindUnsupported(RelationalPlan plan){
        switch(plan){
            case RelationalScanPlan:
            case RelationalScalarPlan:
                return null;
            case RelationalCallPlan call:
                if(!this.declarations.TryGetValue(RelationalCatalog.Qualify(call.Schema,call.Name),out var callee)||!this.IsEmittable(callee)){
                    return ("使っている定義 `"+RelationalCatalog.Qualify(call.Schema,call.Name)+"` を C# に訳せないので、この定義も訳せない",call.Span);
                }
                return null;
            case RelationalFilterPlan filter:
                return this.FindUnsupported(filter.Input);
            case RelationalProjectPlan project:
                return this.FindUnsupported(project.Input);
            case RelationalRenamePlan rename:
                return this.FindUnsupported(rename.Input);
            case RelationalGroupPlan group:
                return this.FindUnsupported(group.Input);
            case RelationalJoinPlan join:
                return this.FindUnsupported(join.Left)??this.FindUnsupported(join.Right);
            case RelationalSetPlan set:
                return this.FindUnsupported(set.Left)??this.FindUnsupported(set.Right);
            case RelationalDividePlan divide:
                return this.FindUnsupported(divide.Left)??this.FindUnsupported(divide.Right);
            case RelationalRecursiveReferencePlan:
                return null;
            case RelationalRecursivePlan recursive:{
                var inner=this.FindUnsupported(recursive.Base)??this.FindUnsupported(recursive.Step);
                if(inner is not null){
                    return inner;
                }
                // Set.Recursive に渡せる変わらない入力は1つ。再帰項の中で DB を直接読むと、ラムダの中の集合の式になる(言語仕様7.4・10.3)。
                if(StepSources(recursive.Step).Select(SourceKey).Distinct().Count()>1){
                    return ("`rec` の再帰項が2つ以上の Relation・定義を読む形は、まだ C# に訳せない(Set.Recursive に渡せる変わらない入力は1つ)",recursive.Span);
                }
                return null;
            }
            default:
                return ("`"+plan.GetType().Name+"` はまだ C# に訳せない",plan.Span);
        }
    }

    // 再帰項が読む物(Relation・定義の呼び出し)。自分の名前(差分)は含まない。
    private static IEnumerable<RelationalPlan> StepSources(RelationalPlan plan){
        switch(plan){
            case RelationalScanPlan:
            case RelationalCallPlan:
                return [plan];
            case RelationalFilterPlan filter:
                return StepSources(filter.Input);
            case RelationalProjectPlan project:
                return StepSources(project.Input);
            case RelationalRenamePlan rename:
                return StepSources(rename.Input);
            case RelationalGroupPlan group:
                return StepSources(group.Input);
            case RelationalJoinPlan join:
                return StepSources(join.Left).Concat(StepSources(join.Right));
            case RelationalSetPlan set:
                return StepSources(set.Left).Concat(StepSources(set.Right));
            case RelationalDividePlan divide:
                return StepSources(divide.Left).Concat(StepSources(divide.Right));
            case RelationalRecursivePlan recursive:
                return StepSources(recursive.Base).Concat(StepSources(recursive.Step));
            default:
                return [];
        }
    }

    // 引数は書いた位置を含めず、値で比べる(再帰の定義は引数を持てないので、引数はリテラルだけ)。
    private static string ArgumentKey(RelationalBoundExpression argument){
        if(argument is RelationalBoundLiteral literal){
            return literal.Type.Name+":"+Literal(literal);
        }
        return argument.GetType().Name;
    }

    // 同じ物を2回読むときは同じ入力にする。定義の呼び出しは引数(リテラル)まで同じときだけ同じ物。
    private static string SourceKey(RelationalPlan plan){
        switch(plan){
            case RelationalScanPlan scan:
                return "R:"+scan.Relation.QualifiedName;
            case RelationalCallPlan call:
                return "C:"+RelationalCatalog.Qualify(call.Schema,call.Name)+"("+string.Join(",",call.Arguments.Select(ArgumentKey))+")";
            default:
                throw new InvalidOperationException("読む物ではない: "+plan.GetType().Name);
        }
    }

    private void WriteDeclaration(RelationalBoundDeclaration declaration){
        var context=this.NewContext(declaration);
        if(declaration.Plan is RelationalScalarPlan scalar){
            var members=this.MembersOf(declaration.Schema);
            members.Append("        [global::Seamless.Database.RelationalDefinition]\n");
            members.Append("#line ").Append(declaration.Span.Line.ToString(CultureInfo.InvariantCulture)).Append(" \"").Append(declaration.Path).Append("\"\n");
            members.Append("        public ").Append(scalar.ReturnType.Name).Append(' ').Append(Identifier(declaration.Name)).Append('(')
                .Append(string.Join(",",declaration.Parameters.Select(parameter=>parameter.Type.Name+" "+Identifier(parameter.Name))))
                .Append(")=>").Append(this.Expression(scalar.Expression,[],context).Text).Append(";\n#line default\n");
            this.target.RegisterQuery?.Invoke(declaration,"ScalarFunction",scalar.ReturnType.Name);
            this.memberCount++;
            return;
        }
        var stage=this.Result(declaration,context);
        foreach(var type in context.RowTypes){
            this.AppendRowType(declaration,type.Name,type.Heading,type.Intermediate);
        }
        var builder=this.MembersOf(declaration.Schema);
        // 目録が出どころ(.rel)を見分ける目印(RelationalDefinitionAttribute)。
        builder.Append("        [global::Seamless.Database.RelationalDefinition]\n");
        builder.Append("#line ").Append(declaration.Span.Line.ToString(CultureInfo.InvariantCulture)).Append(" \"").Append(declaration.Path).Append("\"\n");
        builder.Append("        public ").Append(SetType).Append('<').Append(stage.Type).Append("> ").Append(Identifier(declaration.Name));
        if(declaration.IsFunction){
            builder.Append('(');
            builder.Append(string.Join(",",declaration.Parameters.Select(parameter=>parameter.Type.Name+" "+Identifier(parameter.Name))));
            builder.Append(')');
        }
        // 式形式のメンバーで最初に停止できるのは本体。署名の改行分を REL の行に加算しない。
        builder.Append("=>\n#line ").Append(declaration.Span.Line.ToString(CultureInfo.InvariantCulture)).Append(" \"").Append(declaration.Path).Append("\"\n");
        builder.Append(stage.Code).Append(";\n");
        builder.Append("#line default\n");
        this.target.RegisterQuery?.Invoke(declaration,declaration.IsFunction?"TableFunction":"View",stage.Type);
        this.memberCount++;
    }

    private Context NewContext(RelationalBoundDeclaration declaration)=>new(declaration,new Names(declaration,this.ReaderName(declaration.Schema??"")));

    // 定義の結果。行をそのまま通すだけなら元の行型、それ以外は定義の名前の行型を作る。
    private Stage Result(RelationalBoundDeclaration declaration,Context context){
        var finalType=this.RowTypeName(declaration,"");
        var stage=this.Build(declaration.Plan,context,finalType);
        if(stage.Identity&&stage.Exact){
            return stage;
        }
        return this.Materialize(stage,context,finalType,declaration.Plan.Heading,false);
    }

    // 呼ばれる定義の結果の型。呼ぶ側の書き出しには使わず、型だけを求める。
    private string ResultType(RelationalBoundDeclaration declaration){
        if(!this.resultTypes.TryGetValue(declaration.QualifiedName,out var type)){
            type=this.Result(declaration,this.NewContext(declaration)).Type;
            this.resultTypes.Add(declaration.QualifiedName,type);
        }
        return type;
    }

    /// <param name="hint">この節の結果に行型を作るときに使う名前(定義の結果になる節だけ)。null なら途中の行型を作る。</param>
    private Stage Build(RelationalPlan plan,Context context,string? hint){
        // 再帰項の中で、変わらない入力として渡した物は、入力の変数で読む。
        if(context.Recursion is{InputKey:{} key}&&plan is RelationalScanPlan or RelationalCallPlan&&SourceKey(plan)==key){
            return Stage.Of(context.Names.Input,this.SourceType(plan),plan.Heading);
        }
        switch(plan){
            case RelationalScanPlan scan:
                return Stage.Of(this.Access(context,scan.Relation.Schema,scan.Relation.Name),this.target.RowTypeOf(scan.Relation),scan.Heading);
            case RelationalCallPlan call:
                return this.BuildCall(call,context);
            case RelationalFilterPlan filter:{
                // 絞り込みは行型を変えないので、結果の行型の名前を下へ渡す(group・集合演算の後の where が、途中の行型 `名前_1` を返さないように)。
                var input=this.Build(filter.Input,context,hint);
                var condition=this.Expression(filter.Condition,input.Columns,context);
                return input with{Code=input.Code+"\n                .Where("+this.Lambda(context,condition)+")"};
            }
            case RelationalProjectPlan project:{
                var input=this.Build(project.Input,context,null);
                var columns=project.Columns.Select(column=>this.Expression(column.Expression,input.Columns,context)).ToImmutableArray();
                return input with{Columns=columns,Heading=project.Heading,Exact=false,Identity=false};
            }
            case RelationalRenamePlan rename:{
                var input=this.Build(rename.Input,context,null);
                return input with{Heading=rename.Heading,Identity=false};
            }
            case RelationalJoinPlan join:
                return this.BuildJoin(join,context);
            case RelationalSetPlan set:
                return this.BuildSet(set,context,hint);
            case RelationalDividePlan divide:
                return this.BuildDivide(divide,context,hint);
            case RelationalGroupPlan group:
                return this.BuildGroup(group,context,hint);
            case RelationalRecursiveReferencePlan reference:
                return Stage.Of(context.Names.Delta,context.Recursion!.Type,reference.Heading);
            case RelationalRecursivePlan recursive:
                return this.BuildRecursive(recursive,context,hint);
            default:
                throw new InvalidOperationException("訳せない演算: "+plan.GetType().Name);
        }
    }

    private string SourceType(RelationalPlan plan){
        if(plan is RelationalScanPlan scan){
            return this.target.RowTypeOf(scan.Relation);
        }
        var call=(RelationalCallPlan)plan;
        return this.ResultType(this.declarations[RelationalCatalog.Qualify(call.Schema,call.Name)]);
    }

    // 再帰は Set.Recursive(基底, [変わらない入力,] (差分[, 入力]) => 再帰項, [上限])(言語仕様10.3)。
    // 基底と再帰項は、どちらも定義の行型に詰め直す。再帰項の中の自分の名前は、前の回で増えた行(差分)。
    private Stage BuildRecursive(RelationalRecursivePlan recursive,Context context,string? hint){
        var type=this.TypeFor(context,hint,recursive.Heading);
        var seed=this.Materialize(this.Build(recursive.Base,context,null),context,type,recursive.Heading,hint is null);
        var sources=StepSources(recursive.Step).GroupBy(SourceKey).Select(static group=>group.First()).ToList();
        string? input=null;
        var outer=context.Recursion;
        if(sources.Count==1){
            input=this.Build(sources[0],context,null).Code;
            context.Recursion=new RecursionScope(type,SourceKey(sources[0]));
        }else{
            context.Recursion=new RecursionScope(type,null);
        }
        Stage step;
        try{
            step=this.Materialize(this.Build(recursive.Step,context,null),context,type,recursive.Heading,hint is null);
        }finally{
            context.Recursion=outer;
        }
        var delta=context.Names.Delta;
        var arguments=seed.Code+",\n                ";
        var head="static "+delta+"=>";
        if(input is not null){
            arguments+=input+",\n                ";
            head="static ("+delta+","+context.Names.Input+")=>";
        }
        var code="global::Seamless.Linq.Set.Recursive("+arguments+head+step.Code;
        if(recursive.Limit is int limit){
            code+=","+limit.ToString(CultureInfo.InvariantCulture);
        }
        return Stage.Of(code+")",type,recursive.Heading);
    }

    private Stage BuildCall(RelationalCallPlan call,Context context){
        var access=this.Access(context,call.Schema,call.Name);
        var callee=this.declarations[RelationalCatalog.Qualify(call.Schema,call.Name)];
        this.pending?.Push(callee);
        var type=this.ResultType(callee);
        if(this.ExpandCall(callee,call.Arguments,[],context) is{} expanded){
            return Stage.Of(expanded,type,call.Heading);
        }
        if(!callee.IsFunction){
            return Stage.Of(access,type,call.Heading);
        }
        // 関数の引数はリテラルと引数だけ(束縛の決まり)なので、行の変数は使わない。
        var arguments=call.Arguments.Select(argument=>this.Expression(argument,ImmutableArray<Expr>.Empty,context).Text);
        return Stage.Of(access+"("+string.Join(",",arguments)+")",type,call.Heading);
    }

    private string? ExpandCall(RelationalBoundDeclaration callee,ImmutableArray<RelationalBoundExpression> arguments,ImmutableArray<Expr> columns,Context caller){
        if(!this.target.ExpandCallsForDisplay){return null;}
        for(var ancestor=caller;ancestor is not null;ancestor=ancestor.Caller){
            if(ancestor.Declaration.QualifiedName==callee.QualifiedName){return null;}
        }
        var bindings=callee.Parameters.Zip(arguments,(parameter,argument)=>(parameter.Name,Value:this.Expression(argument,columns,caller)))
            .ToDictionary(item=>item.Name,item=>item.Value,StringComparer.Ordinal);
        var schema=callee.Schema??"";
        var receiver=caller.Names.Reader;
        if(schema!=(caller.Declaration.Schema??"")){
            if(!string.IsNullOrEmpty(caller.Declaration.Schema)){receiver+=".Database";}
            if(schema.Length>0){receiver+="."+string.Join(".",schema.Split('.').Select(Identifier));}
        }
        var context=new Context(callee,new Names(callee,receiver,caller.Names.Reserved)){Bindings=bindings,Caller=caller};
        return callee.Plan is RelationalScalarPlan scalar
            ?this.Expression(scalar.Expression,[],context).Text
            :this.Result(callee,context).Code;
    }
    // 結合は JoinPairs(キーで引く結合)。キーの無い結合は定数のキーにする。結果は左右の行の組。
    private Stage BuildJoin(RelationalJoinPlan join,Context context){
        var left=this.Build(join.Left,context,null);
        var right=this.Build(join.Right,context,null);
        var lifted=new List<Expr>();
        foreach(var column in left.Columns){
            lifted.Add(column.Lift(".Item1"));
        }
        var leftKeys=new List<Expr>();
        var rightKeys=new List<Expr>();
        var rest=new List<RelationalBoundExpression>();
        if(join.Condition is null){
            // 自然結合：右の列のうち左に無いものを後ろに足す。
            for(var i=left.Heading.Columns.Length;i<join.Heading.Columns.Length;i++){
                lifted.Add(right.Columns[right.Heading.IndexOf(join.Heading.Columns[i].Name)].Lift(".Item2"));
            }
            foreach(var (l,r) in join.NaturalKeys){
                leftKeys.Add(left.Columns[l]);
                rightKeys.Add(right.Columns[r]);
            }
        }else{
            foreach(var column in right.Columns){
                lifted.Add(column.Lift(".Item2"));
            }
            // 条件の中の「左の列 == 右の列」を結合のキーにし、残りは結合の後の条件にする(言語仕様7.3の結合キーの取り出し)。
            var count=left.Heading.Columns.Length;
            foreach(var conjunct in Conjuncts(join.Condition)){
                if(conjunct is RelationalBoundBinary{Operator:RelationalBinaryOperator.Equal,Left:RelationalBoundColumn a,Right:RelationalBoundColumn b} equal
                    &&(a.Index<count)!=(b.Index<count)&&equal.OperandType.Category!=RelationalTypeCategory.Other){
                    var (l,r)=(a,b);
                    if(a.Index>=count){
                        (l,r)=(b,a);
                    }
                    leftKeys.Add(Cast(left.Columns[l.Index],l.Type,equal.OperandType));
                    rightKeys.Add(Cast(right.Columns[r.Index-count],r.Type,equal.OperandType));
                }else if(conjunct is not RelationalBoundLiteral{Value:true}){
                    // `on true`(総当たり)と、最適化で条件を全部片側へ移した結合の true は、絞り込みにしない。
                    rest.Add(conjunct);
                }
            }
        }
        var code=left.Code+"\n                .JoinPairs("+right.Code+","+this.Lambda(context,Tuple(leftKeys))+","+this.Lambda(context,Tuple(rightKeys))+")";
        var stage=new Stage(code,"("+left.Type+","+right.Type+")",lifted.ToImmutableArray(),join.Heading,left.Exact&&right.Exact,false);
        foreach(var conjunct in rest){
            var condition=this.Expression(conjunct,stage.Columns,context);
            stage=stage with{Code=stage.Code+"\n                .Where("+this.Lambda(context,condition)+")"};
        }
        return stage;
    }

    private static IEnumerable<RelationalBoundExpression> Conjuncts(RelationalBoundExpression expression){
        if(expression is RelationalBoundBinary{Operator:RelationalBinaryOperator.And} and){
            return Conjuncts(and.Left).Concat(Conjuncts(and.Right));
        }
        return [expression];
    }

    private static Expr Cast(Expr value,RelationalType from,RelationalType to){
        if(from==to){
            return value;
        }
        return new Expr("(("+to.Name+")"+value.Text+")",value.Parameters);
    }

    // キーが無ければ定数、1つならその値、2つ以上なら組。
    private static Expr Tuple(List<Expr> keys){
        if(keys.Count==0){
            return new Expr("0",false);
        }
        if(keys.Count==1){
            return keys[0];
        }
        return new Expr("("+string.Join(",",keys.Select(key=>key.Text))+")",keys.Any(key=>key.Parameters));
    }

    // 和・共通部分・差は、左右を同じ行型にそろえてから行う。どちらも元の行型のままで並びも同じなら、そろえない。
    private Stage BuildSet(RelationalSetPlan set,Context context,string? hint){
        var left=this.Build(set.Left,context,null);
        var right=this.Build(set.Right,context,null);
        var ordered=set.RightOrder.Select((index,position)=>index==position).All(same=>same);
        if(!(left.Identity&&left.Exact&&right.Identity&&right.Exact&&ordered&&left.Type==right.Type)){
            var type=this.TypeFor(context,hint,set.Heading);
            left=this.Materialize(left,context,type,set.Heading,hint is null);
            var reordered=right with{Columns=set.RightOrder.Select(index=>right.Columns[index]).ToImmutableArray(),Heading=set.Heading,Identity=false};
            right=this.Materialize(reordered,context,type,set.Heading,hint is null);
        }
        var name=set.Operator.ToString();
        return left with{Code=left.Code+"\n                ."+name+"("+right.Code+")"};
    }

    // 商は定義どおり π_A(L) − π_A((π_A(L) × R) − L)(言語仕様7.4)。L は左を左の見出しの行型にしたもの。
    private Stage BuildDivide(RelationalDividePlan divide,Context context,string? hint){
        var left=this.Build(divide.Left,context,null);
        var right=this.Build(divide.Right,context,null);
        var leftType=this.TypeFor(context,null,divide.Left.Heading);
        var whole=this.Materialize(left,context,leftType,divide.Left.Heading,true);
        var answerType=this.TypeFor(context,hint,divide.Heading);
        var answer=divide.Heading.Columns.Select(column=>whole.Columns[divide.Left.Heading.IndexOf(column.Name)]).ToImmutableArray();
        var narrowed=whole with{Columns=answer,Heading=divide.Heading,Identity=false,Exact=false};
        var candidates=this.Materialize(narrowed,context,answerType,divide.Heading,hint is null);
        // 答えの候補と右の総当たりを、左の行型で作る。答えの列は候補から、右の列は右から。
        var pair=context.Names.Pair;
        var arguments=divide.Left.Heading.Columns.Select(column=>{
            var index=divide.Heading.IndexOf(column.Name);
            if(index>=0){
                return candidates.Columns[index].Lift(".Item1");
            }
            return right.Columns[right.Heading.IndexOf(column.Name)].Lift(".Item2");
        }).ToList();
        var product=candidates.Code+"\n                .JoinPairs("+right.Code+",static "+context.Names.Row+"=>0,static "+context.Names.Row+"=>0)"
            +"\n                .Select("+this.LambdaHead(context,pair,arguments.Any(argument=>argument.Parameters))+"new "+leftType+"("+string.Join(",",arguments.Select(argument=>argument.Render(pair)))+"))";
        var missing=product+"\n                .Except("+whole.Code+")";
        // 欠けている組(左の行型)から答えの列を取り出す。取り出し方は whole と同じ(どちらも左の行型)。
        var missingAnswers=this.Materialize(new Stage(missing,leftType,answer,divide.Heading,false,false),context,answerType,divide.Heading,false);
        return candidates with{Code=candidates.Code+"\n                .Except("+missingAnswers.Code+")"};
    }

    // グループ集約は GroupBy。集約の中の列挙は System.Linq.Enumerable(ISet の Select は重複を除くので、値だけを取り出すと合計が変わる)。
    private Stage BuildGroup(RelationalGroupPlan group,Context context,string? hint){
        var input=this.Build(group.Input,context,null);
        if(!input.Exact){
            // 重複のある途中の行のまま数えると、集約の答えが変わる。
            input=this.Materialize(input,context,this.TypeFor(context,null,group.Input.Heading),group.Input.Heading,true);
        }
        var type=this.TypeFor(context,hint,group.Heading);
        var keys=group.Keys.Select(index=>input.Columns[index]).ToList();
        var keyName=context.Names.Key;
        var groupName=context.Names.Group;
        var arguments=new List<string>();
        var parameters=false;
        for(var i=0;i<keys.Count;i++){
            if(keys.Count==1){
                arguments.Add(keyName);
            }else{
                arguments.Add(keyName+".Item"+(i+1).ToString(CultureInfo.InvariantCulture));
            }
        }
        foreach(var aggregate in group.Aggregates){
            if(aggregate.Function==RelationalAggregateFunction.Count){
                arguments.Add(Enumerable+".LongCount("+groupName+")");
                continue;
            }
            var value=this.Expression(aggregate.Argument!,input.Columns,context);
            parameters|=value.Parameters;
            arguments.Add(Enumerable+"."+AggregateMethod(aggregate.Function)+"("+groupName+","+this.Lambda(context,value)+")");
        }
        if(hint is null){
            context.RowTypes.Add((LocalName(type),group.Heading,true));
        }else{
            context.RowTypes.Add((LocalName(type),group.Heading,false));
        }
        var head="static ";
        if(parameters){
            head="";
        }
        var code=input.Code+"\n                .GroupBy("+this.Lambda(context,Tuple(keys))+","+head+"("+keyName+","+groupName+")=>new "+type+"("+string.Join(",",arguments)+"))";
        return Stage.Of(code,type,group.Heading);
    }

    private static string AggregateMethod(RelationalAggregateFunction function){
        switch(function){
            case RelationalAggregateFunction.Sum:
                return "Sum";
            case RelationalAggregateFunction.Min:
                return "Min";
            case RelationalAggregateFunction.Max:
                return "Max";
            case RelationalAggregateFunction.Avg:
                return "Average";
            default:
                throw new InvalidOperationException("集約: "+function);
        }
    }

    // 途中の行を、行型を作る Select で集合にする(重複が消える)。行型は列の名前で読めるようになる。
    private Stage Materialize(Stage stage,Context context,string type,RelationalHeading heading,bool intermediate){
        if(stage.Identity&&stage.Exact&&stage.Type==type){
            return stage;
        }
        if(!context.RowTypes.Any(item=>item.Name==LocalName(type))){
            context.RowTypes.Add((LocalName(type),heading,intermediate));
        }
        var row=context.Names.Row;
        var parameters=stage.Columns.Any(column=>column.Parameters);
        var code=stage.Code+"\n                .Select("+this.LambdaHead(context,row,parameters)+"new "+type+"("+string.Join(",",stage.Columns.Select(column=>column.Render(row)))+"))";
        return Stage.Of(code,type,heading);
    }

    // 行型の名前。定義の結果になる節は hint、途中は「定義名_番号」。
    private string TypeFor(Context context,string? hint,RelationalHeading heading){
        if(hint is not null){
            return hint;
        }
        context.Counter++;
        return this.RowTypeName(context.Declaration,"_"+context.Counter.ToString(CultureInfo.InvariantCulture));
    }

    private static string LocalName(string type)=>type.Substring(type.LastIndexOf('.')+1);

    private string RowTypeName(RelationalBoundDeclaration declaration,string suffix){
        var prefix="global::";
        if(this.target.Namespace.Length>0){
            prefix+=this.target.Namespace+".";
        }
        return prefix+RowNamespace(declaration)+"."+Identifier(declaration.Name+suffix);
    }

    // 行型の名前空間(DB の名前空間からの相対)。ビューは Views、関数は Functions、スキーマがあればその下。
    private static string RowNamespace(RelationalBoundDeclaration declaration){
        var space="Views";
        if(declaration.IsFunction){
            space="Functions";
        }
        if(!string.IsNullOrEmpty(declaration.Schema)){
            space+="."+string.Join(".",declaration.Schema!.Split('.').Select(Identifier));
        }
        return space;
    }

    private void AppendRowType(RelationalBoundDeclaration declaration,string name,RelationalHeading heading,bool intermediate){
        var space=RowNamespace(declaration);
        if(!this.rowTypes.TryGetValue(space,out var builder)){
            builder=new StringBuilder();
            this.rowTypes.Add(space,builder);
        }
        if(intermediate&&this.target.HideIntermediateRows){
            builder.Append("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");
        }
        builder.Append("    public readonly record struct ").Append(name).Append('(');
        builder.Append(string.Join(",",heading.Columns.Select(column=>column.Type.Name+" "+Identifier(column.Name))));
        builder.Append(");\n");
    }

    private string Lambda(Context context,Expr body)=>this.LambdaHead(context,context.Names.Row,body.Parameters)+body.Render(context.Names.Row);

    // 引数を使わないラムダは static にして、捕捉を作らない。
    private string LambdaHead(Context context,string variable,bool parameters){
        var head=variable+"=>";
        if(!parameters){
            head="static "+head;
        }
        return head;
    }

    // 読み取り入口から物への道。同じスキーマならそのまま、違えばルートの入口から辿る。
    private string Access(Context context,string? schema,string name){
        var reader=context.Names.Reader;
        var own=context.Declaration.Schema??"";
        var other=schema??"";
        if(string.Equals(own,other,StringComparison.Ordinal)){
            return reader+"."+Identifier(name);
        }
        var path=reader;
        if(own.Length>0){
            path+=".Database";
        }
        if(other.Length>0){
            path+="."+string.Join(".",other.Split('.').Select(Identifier));
        }
        return path+"."+Identifier(name);
    }

    private Expr Expression(RelationalBoundExpression expression,ImmutableArray<Expr> columns,Context context){
        switch(expression){
            case RelationalBoundColumn column:
                return columns[column.Index];
            case RelationalBoundParameter parameter:
                return context.Bindings is{} bindings&&bindings.TryGetValue(parameter.Name,out var value)?value:new Expr(Identifier(parameter.Name),true);
            case RelationalBoundLiteral literal:
                return new Expr(Literal(literal),false);
            case RelationalBoundUnary unary:{
                var operand=this.Expression(unary.Operand,columns,context);
                if(unary.Operator==RelationalUnaryOperator.Not){
                    return operand.Wrap("!(",")");
                }
                if(IsInteger(unary.Type)){
                    return operand.Wrap("checked(-(","))");
                }
                return operand.Wrap("-(",")");
            }
            case RelationalBoundBinary binary:
                return this.Binary(binary,columns,context);
            case RelationalBoundScalarCall call:
                if(this.declarations.TryGetValue(RelationalCatalog.Qualify(call.Schema,call.Name),out var callee)){
                    this.pending?.Push(callee);
                    if(this.ExpandCall(callee,call.Arguments,columns,context) is{} expanded){
                        return new Expr("("+expanded+")",true);
                    }
                }
                return new Expr(this.Access(context,call.Schema,call.Name)+"("+
                    string.Join(",",call.Arguments.Select(argument=>this.Expression(argument,columns,context).Text))+")",true);
            default:
                throw new InvalidOperationException("訳せない式: "+expression.GetType().Name);
        }
    }

    private Expr Binary(RelationalBoundBinary binary,ImmutableArray<Expr> columns,Context context){
        var left=this.Expression(binary.Left,columns,context);
        var right=this.Expression(binary.Right,columns,context);
        var parameters=left.Parameters||right.Parameters;
        switch(binary.Operator){
            case RelationalBinaryOperator.Or:
                return new Expr("("+left.Text+"||"+right.Text+")",parameters);
            case RelationalBinaryOperator.And:
                return new Expr("("+left.Text+"&&"+right.Text+")",parameters);
            case RelationalBinaryOperator.Equal:
            case RelationalBinaryOperator.NotEqual:{
                var text="("+left.Text+Symbol(binary.Operator)+right.Text+")";
                // 演算子を持つとは限らない型(列挙型以外の構造体など)は、既定の等しさで比べる。
                if(binary.OperandType.Category==RelationalTypeCategory.Other){
                    text="global::System.Collections.Generic.EqualityComparer<"+binary.OperandType.Name+">.Default.Equals("+left.Text+","+right.Text+")";
                    if(binary.Operator==RelationalBinaryOperator.NotEqual){
                        text="!"+text;
                    }
                }
                return new Expr(text,parameters);
            }
            case RelationalBinaryOperator.Add:
            case RelationalBinaryOperator.Subtract:
            case RelationalBinaryOperator.Multiply:
                // 整数のあふれは例外にする(言語仕様6.6)。decimal はもともと例外になる。
                if(IsInteger(binary.Type)){
                    return new Expr("checked("+left.Text+Symbol(binary.Operator)+right.Text+")",parameters);
                }
                return new Expr("("+left.Text+Symbol(binary.Operator)+right.Text+")",parameters);
            default:
                return new Expr("("+left.Text+Symbol(binary.Operator)+right.Text+")",parameters);
        }
    }

    private static bool IsInteger(RelationalType type)=>type.IsNumeric&&type.NumericRank<=2;

    private static string Symbol(RelationalBinaryOperator op){
        switch(op){
            case RelationalBinaryOperator.Equal:
                return "==";
            case RelationalBinaryOperator.NotEqual:
                return "!=";
            case RelationalBinaryOperator.Less:
                return "<";
            case RelationalBinaryOperator.LessOrEqual:
                return "<=";
            case RelationalBinaryOperator.Greater:
                return ">";
            case RelationalBinaryOperator.GreaterOrEqual:
                return ">=";
            case RelationalBinaryOperator.Add:
                return "+";
            case RelationalBinaryOperator.Subtract:
                return "-";
            case RelationalBinaryOperator.Multiply:
                return "*";
            case RelationalBinaryOperator.Divide:
                return "/";
            case RelationalBinaryOperator.Remainder:
                return "%";
            default:
                throw new InvalidOperationException("演算子: "+op);
        }
    }

    private static string Literal(RelationalBoundLiteral literal){
        switch(literal.Value){
            case bool value:
                if(value){
                    return "true";
                }
                return "false";
            case string value:
                return StringLiteral(value);
            case int value:
                return value.ToString(CultureInfo.InvariantCulture);
            case long value:
                return value.ToString(CultureInfo.InvariantCulture)+"L";
            case decimal value:
                return value.ToString(CultureInfo.InvariantCulture)+"m";
            case double value:
                return value.ToString("R",CultureInfo.InvariantCulture)+"d";
            case DateTime value:
                return FormattableString.Invariant($"new global::System.DateTime({value.Year},{value.Month},{value.Day})");
            default:
                throw new InvalidOperationException("リテラル: "+literal.Value.GetType().Name);
        }
    }

    private static string StringLiteral(string value){
        var builder=new StringBuilder("\"");
        foreach(var character in value){
            switch(character){
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\0':
                    builder.Append("\\0");
                    break;
                default:
                    if(char.IsControl(character)){
                        builder.Append("\\u").Append(((int)character).ToString("x4",CultureInfo.InvariantCulture));
                    }else{
                        builder.Append(character);
                    }
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    internal static string Identifier(string name){
        if(Keywords.Contains(name)){
            return "@"+name;
        }
        return name;
    }

    private StringBuilder MembersOf(string? schema){
        var key=schema??"";
        if(!this.members.TryGetValue(key,out var builder)){
            builder=new StringBuilder();
            this.members.Add(key,builder);
        }
        return builder;
    }

    private static string ReaderInterface(string schema){
        if(schema.Length==0){
            return "IReader";
        }
        return "Readers."+string.Join(".",schema.Split('.').Select(Identifier))+".IReader";
    }
    private string ReaderType(string schema)=>this.target.ReaderType?.Invoke(schema)??this.target.DatabaseType+"."+ReaderInterface(schema);

    private string Render(){
        if(this.memberCount==0){
            return "";
        }
        var builder=new StringBuilder();
        builder.Append("// <auto-generated/>\n#nullable enable\nusing Seamless.Linq;\n");
        var outer="";
        if(this.target.Namespace.Length>0){
            outer=this.target.Namespace+".";
        }
        foreach(var pair in this.rowTypes){
            builder.Append("namespace ").Append(outer).Append(pair.Key).Append("{\n").Append(pair.Value).Append("}\n");
        }
        if(this.target.Namespace.Length>0){
            builder.Append("namespace ").Append(this.target.Namespace).Append("{\n");
        }
        builder.Append("public static partial class ").Append(Identifier(this.target.ExtensionClass)).Append("{\n");
        foreach(var pair in this.members){
            var reader=this.ReaderName(pair.Key);
            builder.Append("    extension(").Append(this.ReaderType(pair.Key)).Append(' ').Append(reader).Append("){\n");
            builder.Append(pair.Value);
            builder.Append("    }\n");
        }
        builder.Append("}\n");
        if(this.target.Namespace.Length>0){
            builder.Append("}\n");
        }
        return builder.ToString();
    }

    // 1つの拡張ブロックの受け手の名前。そのブロックの定義の引数と重ならない名前にする。
    private string ReaderName(string schema){
        var taken=new HashSet<string>(StringComparer.Ordinal);
        foreach(var declaration in this.declarations.Values.Where(item=>string.Equals(item.Schema??"",schema,StringComparison.Ordinal))){
            foreach(var parameter in declaration.Parameters){
                taken.Add(parameter.Name);
            }
        }
        return Names.Pick("q",taken);
    }

    /// <summary>C# の式の断片。<see cref="Parameters"/> は定義の引数を使うか(使うラムダは static にできない)。<see cref="Text"/> の中の行の変数は印 <see cref="Row"/>。</summary>
    private readonly record struct Expr(string Text,bool Parameters){
        public string Render(string variable)=>this.Text.Replace(Row,variable);

        // 組の片方(Item1・Item2)から取り出す形にする。
        public Expr Lift(string item)=>new(this.Text.Replace(Row,Row+item),this.Parameters);

        public Expr Wrap(string before,string after)=>new(before+this.Text+after,this.Parameters);
    }

    /// <summary>
    /// 途中の結果。<see cref="Code"/> は <c>ISet&lt;Type&gt;</c> の C# の式、<see cref="Columns"/> は見出しの列ごとの取り出し方。
    /// <see cref="Exact"/> は要素と見出しの行が1対1(重複が無い)か。<see cref="Identity"/> は要素の型のメンバーが見出しの列そのものか。
    /// </summary>
    private sealed record Stage(string Code,string Type,ImmutableArray<Expr>Columns,RelationalHeading Heading,bool Exact,bool Identity){
        public static Stage Of(string code,string type,RelationalHeading heading){
            var columns=heading.Columns.Select(column=>new Expr(Row+"."+Identifier(column.Name),false)).ToImmutableArray();
            return new Stage(code,type,columns,heading,true,true);
        }
    }

    /// <summary>定義の中で使う変数の名前。読み取り入口は拡張ブロックの受け手の名前。ほかは引数と受け手の名前に重ならないようにする。</summary>
    private sealed class Names{
        public Names(RelationalBoundDeclaration declaration,string reader,HashSet<string>? reserved=null){
            var taken=reserved is null?new HashSet<string>(StringComparer.Ordinal):new(reserved,StringComparer.Ordinal);
            foreach(var parameter in declaration.Parameters){
                taken.Add(parameter.Name);
            }
            this.Reader=reader;
            taken.Add(this.Reader);
            this.Row=Pick("行",taken);
            taken.Add(this.Row);
            this.Pair=Pick("組",taken);
            taken.Add(this.Pair);
            this.Key=Pick("キー",taken);
            taken.Add(this.Key);
            this.Group=Pick("グループ",taken);
            taken.Add(this.Group);
            this.Delta=Pick("差分",taken);
            taken.Add(this.Delta);
            this.Input=Pick("入力",taken);
            taken.Add(this.Input);
            this.Reserved=taken;
        }
        public HashSet<string> Reserved{get;}

        public string Reader{get;}

        public string Row{get;}

        public string Pair{get;}

        public string Key{get;}

        public string Group{get;}

        public string Delta{get;}

        public string Input{get;}

        public static string Pick(string name,HashSet<string>taken){
            var result=name;
            while(taken.Contains(result)){
                result+="_";
            }
            return result;
        }
    }

    private sealed class Context(RelationalBoundDeclaration declaration,Names names){
        public RelationalBoundDeclaration Declaration{get;}=declaration;
        public Names Names{get;}=names;
        public Context? Caller{get;init;}
        public Dictionary<string,Expr>? Bindings{get;init;}
        public int Counter{get;set;}
        public List<(string Name,RelationalHeading Heading,bool Intermediate)>RowTypes{get;}=[];
        // 再帰項を組み立てている間だけ持つ。差分の行型と、変わらない入力として渡した物の印。
        public RecursionScope? Recursion{get;set;}
    }

    private sealed record RecursionScope(string Type,string? InputKey);
}
