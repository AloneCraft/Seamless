using System.Globalization;
using System.Text;
using Seamless.Database.Rdbms;
namespace Seamless.Database.SqlTranslation;
/// <summary>
/// 束縛済みの中間表現から C# の式を作る。重ならない行の演算は Seamless.Linq.Set(ISet を受けて ISet を返す。GROUP BY は Set.GroupBy)を使い、
/// 重なりうる行の演算と、集約や副問い合わせの中の列挙は System.Linq.Enumerable を静的に呼ぶ(ISet の Select の重複除去を通さないため)。
/// どちらになるかは <see cref="RowRepetition"/> が決める。
/// 値と条件は、できるだけ普通の C# の式にする(CSharpEmitter.Plain.cs)。.NET と結果が違うものだけ、関数の部品を呼ぶ。
/// </summary>
internal sealed partial class CSharpEmitter(bool tableRoutine=false,bool offerImportedLeftPrimaryKey=false){
    private const string F="global::Seamless.Database.SqlServer.Functions";
    private const string Enumerable="global::System.Linq.Enumerable";
    private const string Set="global::Seamless.Linq.Set";
    /// <summary>
    /// 問い合わせの行を、どの形の C# にするか。Rows は重なりを残す IEnumerable、Set は重なりを除く ISet。
    /// </summary>
    private enum RowShape{Rows,Set}
    private int counter;
    private string? generatedViewType;
    private bool generatedViewUsesClrTypes;
    /// <summary>範囲ごとの、いまの行の変数と、その変数が表す FROM の部分の道のり。Groups は集約する行の集まりの式。</summary>
    private sealed record RowContext(string Variable,List<PathSegment> Prefix,bool InRollup=false,bool HasRows=false,string Inside=""){
        /// <summary>2つの表を結んだ行を、左の行と右の行の2つの変数で受けるときの、右の行の変数。</summary>
        internal string? Right{get;init;}
    }
    private sealed class Context{
        public Dictionary<BoundScope,RowContext> Rows{get;}=[];
        public Dictionary<BoundScope,string> Groups{get;}=[];
        /// <summary>どの範囲の行に、どの OVER の組が付いているか。Code は、組の中の位置を読む式。</summary>
        public (BoundScope Scope,IReadOnlyList<(BoundWindow Window,string Code)> Places)? Windows{get;private init;}
        public Context With(BoundScope scope,RowContext row){
            var copy=this.Copy();
            copy.Rows[scope]=row;
            return copy;
        }
        public Context WithGroup(BoundScope scope,string group,RowContext row){
            var copy=this.With(scope,row);
            copy.Groups[scope]=group;
            return copy;
        }
        public Context WithWindows(BoundScope scope,IReadOnlyList<(BoundWindow Window,string Code)> places)=>this.Copy((scope,places));
        private Context Copy((BoundScope Scope,IReadOnlyList<(BoundWindow Window,string Code)> Places)? windows=null){
            var copy=new Context{Windows=windows??this.Windows};
            foreach(var pair in this.Rows){
                copy.Rows[pair.Key]=pair.Value;
            }
            foreach(var pair in this.Groups){
                copy.Groups[pair.Key]=pair.Value;
            }
            return copy;
        }
    }
    /// <summary>利用者の付けた名前。式の中で作る変数は、この名前を避ける。</summary>
    internal IReadOnlySet<string>? ReservedNames{get;init;}
    internal string Variable(string prefix){
        string name;
        do{name=prefix+(++this.counter).ToString(CultureInfo.InvariantCulture);}while(this.ReservedNames?.Contains(name)==true);
        return name;
    }
    // ---- 問い合わせ ----
    /// <summary>ビューの本体の問い合わせを、行を rowType の値にした式にする。asSet なら重なりを除いた ISet、そうでなければ重なりを残す IEnumerable。</summary>
    internal string Query(BoundQuery query,string rowType,IReadOnlyList<SqlTypeDescriptor> columnTypes,bool asSet,bool useClrResultTypes)=>
        this.ViewQuery(query,rowType,columnTypes,asSet?RowShape.Set:RowShape.Rows,useClrResultTypes,returned:!asSet);
    private string ViewQuery(BoundQuery query,string rowType,IReadOnlyList<SqlTypeDescriptor> columnTypes,RowShape shape,bool useClrResultTypes,bool returned){
        var previous=this.generatedViewType;
        var previousClrTypes=this.generatedViewUsesClrTypes;
        this.generatedViewType??=rowType;
        this.generatedViewUsesClrTypes=useClrResultTypes;
        try{
            return this.Query(query,codes=>$"new {rowType}({string.Join(",",codes.Select((code,index)=>ViewOutput(code,columnTypes[index],useClrResultTypes)))})",new Context(),shape,returned);
        }finally{this.generatedViewType=previous;this.generatedViewUsesClrTypes=previousClrTypes;}
    }
    internal string ScalarResult(BoundExpression expression)=>Output(this.ScalarValue(expression),expression.Type);
    internal string ScalarValue(BoundExpression expression)=>this.Expression(expression,new Context());
    private const string ResultSet="global::Seamless.Database.ResultSet";
    /// <summary>手続きが返す行と、表へ入れる行。行は、値が2つ以上なら値の組、1つならその値そのもの。project は、問い合わせの列から、行に入れる値を作る。</summary>
    /// <param name="row">値の式の並びから、1行を作る式。無ければ、値の組か1つの値にする。渡したときの値は、式の中の型のまま。</param>
    internal string ProcedureRows(BoundQuery query,Func<IReadOnlyList<BoundExpression>,IEnumerable<BoundExpression>>? project=null,Func<IReadOnlyList<string>,string>? row=null){
        switch(query){
            case BoundSelect{Distinct:false} select:
                return this.Select(select,new Context(),(_,inner)=>Row([..select.Items.Select(static item=>item.Expression)],inner));
            case BoundSetQuery{Operation:SetOperation.Union,All:true} set:
                return $"{Enumerable}.Concat({this.ConcatInput(set.Left,this.ProcedureRows(set.Left,project,row),false)},{this.ConcatInput(set.Right,this.ProcedureRows(set.Right,project,row),false)})";
            default:{
                // 重複を除く問い合わせは、値の組の集合を作ってから、行にする。
                SqlTypeDescriptor[] types=[..query.Items.Select(static item=>SqlTypeRules.IsNull(item.Expression.Type)?SqlTypeRules.Int:item.Expression.Type)];
                var source=this.Query(query,codes=>TupleValue(types,codes),new Context(),RowShape.Set,returned:false);
                var value=this.Variable("row");
                return $"{Enumerable}.Select({source},{value}=>{Row([..types.Select((type,index)=>new BoundLiteral($"{value}.Item{(index+1).ToString(CultureInfo.InvariantCulture)}",type))],new Context())})";
            }
        }

        string Row(BoundExpression[] items,Context context){
            var values=project?.Invoke(items)??items;
            return row is null?RowValue([..values.Select(item=>Typed(Output(this.Expression(item,context),item.Type),RowType(item.Type)))])
                :row([..values.Select(item=>SqlTypeRules.IsNull(item.Type)?"null":this.Expression(item,context))]);
        }
    }
    /// <summary>1行。列が2つ以上なら値の組、1つならその値そのもの、無ければ ValueTuple。</summary>
    internal static string RowValue(IReadOnlyList<string> values)=>values.Count switch{
        0=>"default(global::System.ValueTuple)",
        1=>values[0],
        _=>$"({string.Join(",",values)})"
    };
    /// <summary>手続きが返す行と、表へ入れる行の中の、値の C# の型。</summary>
    internal static string RowType(SqlTypeDescriptor type)=>
        SqlTypeRules.IsNull(type)?"int?":type.Name is "hierarchyid" or "geometry" or "geography"?SqlTypeRules.ClrType(type):OutputType(type);
    /// <summary>1行の C# の型。列が2つ以上なら値の組、1つならその値の型。</summary>
    internal static string RowTypeOf(IEnumerable<SqlTypeDescriptor> types){
        string[] names=[..types.Select(RowType)];
        return names.Length==1?names[0]:$"({string.Join(",",names)})";
    }
    /// <summary>行に入れる値。行の型が値の書き方で変わらないように、型を書く。文字と2進は、NULL のほかは、いつも同じ型になる。</summary>
    internal static string Typed(string code,string type){
        if(code=="null"){return $"({type})null";}
        if(type is "string?" or "byte[]?"){return code;}
        if(code.StartsWith($"({type})",StringComparison.Ordinal)&&IsPrimary(code[(type.Length+2)..])){return code;}
        return $"({type})({code})";
    }
    // 名前をたどるだけの式か、全体がかっこの中にある式か。
    private static bool IsPrimary(string code){
        if(PathCode().IsMatch(code)){return true;}
        if(!code.StartsWith('(')||!code.EndsWith(')')||code.Contains('"')||code.Contains('\'')){return false;}
        var depth=0;
        for(var index=0;index<code.Length-1;index++){
            depth+=code[index] switch{'('=>1,')'=>-1,_=>0};
            if(depth==0){return false;}
        }
        return true;
    }
    [global::System.Text.RegularExpressions.GeneratedRegex(@"^(@?\w+::)?@?\w+(\??\.@?\w+)*$")]
    private static partial global::System.Text.RegularExpressions.Regex PathCode();
    /// <summary>結果の列の名前と型。</summary>
    internal static string ColumnText(string name,SqlTypeDescriptor type,bool nullable,string? clr=null){
        if(SqlTypeRules.IsNull(type)){type=SqlTypeRules.Int;}
        return $"global::Seamless.Database.ResultColumn.FromSql<{(clr??OutputType(type)).TrimEnd('?')}>({CSharpNames.String(name)},{(nullable?"true":"false")},{CSharpNames.String(type.Name)},"+
            $"{Number(type.Length)},{Number(type.Precision)},{Number(type.Scale)},{(type.Collation is{} collation?CSharpNames.String(collation):"null")})";

        static string Number(int? value)=>value?.ToString(CultureInfo.InvariantCulture)??"null";
    }
    /// <summary>行に、列の名前と型を付ける。</summary>
    internal static string ResultRows(IEnumerable<(string Name,SqlTypeDescriptor Type)> columns,string rows)=>
        $"{ResultSet}.Of([{string.Join(",",columns.Select(static column=>ColumnText(column.Name,column.Type,true)))}],{rows})";
    /// <summary>並べ替えだけに使う後ろの列を除いて、先頭の列だけを残す式。</summary>
    internal static string ShownColumns(string row,int count)=>$"{row}=>{RowValue([..global::System.Linq.Enumerable.Range(1,count).Select(index=>string.Create(CultureInfo.InvariantCulture,$"{row}.Item{index}"))])}";
    /// <summary>
    /// その場で読み終える行。行ごとの式の中でほかの表を読むときは、結果セットを通す。公開前の検査(SDB010)は、そうして製品の部品へ直接つながる列挙だけを認める。
    /// </summary>
    internal static string ReadRows(IEnumerable<(string Name,SqlTypeDescriptor Type)> columns,string rows)=>ReadsInside(rows)?ResultRows(columns,rows)+".Rows":rows;
    // 集合の Where の条件は、ほかの表を読んでいても検査に通る。
    private static bool ReadsOtherTables(string rows)=>Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseExpression(rows).DescendantNodes()
        .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax>().Any(static lambda=>!IsSetFilter(lambda)&&ReadsInside(lambda));
    private static bool IsSetFilter(Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax lambda)=>
        lambda.Parent?.Parent?.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax{Expression:Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Where"} filter}
            &&filter.Expression.ToString().StartsWith("q.",StringComparison.Ordinal);
    private static bool ReadsInside(string rows)=>Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseExpression(rows).DescendantNodes()
        .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax>().Any(static lambda=>ReadsInside(lambda));
    private static bool ReadsInside(Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax lambda)=>lambda.DescendantNodes()
        .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax>().Any(static name=>name.Identifier.ValueText=="q"
            &&!(name.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax access&&access.Name==name));
    /// <summary>1つの表の行を選ぶ条件と、その行から求める値。行の変数は共通。</summary>
    /// <param name="internalValues">値を、式の中の型のままにするか。</param>
    internal (string Row,string Predicate,string[] Values) TargetRow(BoundSelect select,bool internalValues=false){
        var row=this.Variable("row");
        var context=new Context().With(select.Scope,new(row,[]));
        return(row,select.Where is null?"true":$"{this.Test(select.Where,context)}",
            [..select.Items.Select(item=>this.Expression(item.Expression,context) is var code&&internalValues?code:VariableOutput(code,item.Expression.Type))]);
    }
    // ---- 照合して書く文 ----
    // 左の表の行と、右の表の行を、別々の変数で受ける。right が null なら、1つの表だけを見る。
    private static Context PairContext(BoundSelect select,string row,string? right)=>new Context().With(select.Scope,new(row,[]){Right=right});
    internal string MergeRows(BoundSelect source)=>this.From(source.From,new Context(),source.Scope);
    internal string MergeTest(BoundExpression test,BoundSelect select,string row,string? right)=>this.Test(test,PairContext(select,row,right));
    internal string MergeValue(BoundExpression value,BoundSelect select,string row,string? right,bool internalValue=false)=>
        this.Expression(value,PairContext(select,row,right)) is var code&&internalValue?code:VariableOutput(code,value.Type);
    /// <summary>照合の条件の中の、両側を = で結ぶ部分。無ければ null。</summary>
    internal (string Row,string Item)? MergeKeys(BoundSelect pair,BoundExpression on,string row,string item){
        var join=(BoundJoinFrom)pair.From;
        var (left,right)=(BoundTree.RowsUnder(join.Left),BoundTree.RowsUnder(join.Right));
        (string Left,string Right)[] keys=[..BoundTree.Conjuncts(on).OfType<BoundComparison>().Where(static test=>test.Operation=="Equal")
            .Select(test=>this.EquiKeys(test,pair.Scope,left,right,join,new Context(),row,item)).OfType<(string,string)>()];
        return keys switch{
            []=>null,
            [var single]=>single,
            _=>($"{F}.SqlJoinKey.Of({string.Join(",",keys.Select(static key=>key.Left))})",$"{F}.SqlJoinKey.Of({string.Join(",",keys.Select(static key=>key.Right))})")
        };
    }
    /// <summary>手続きの引数と変数が持つ C# の型の値にする。</summary>
    internal string VariableResult(BoundExpression expression)=>VariableOutput(this.ScalarValue(expression),expression.Type);
    private string VariableOutput(string code,SqlTypeDescriptor type)=>type.Name is "hierarchyid" or "geometry" or "geography"
        ?ViewOutput(code,type,false):Output(code,type);
    internal string RecursiveCteRows(BoundSelect select,IReadOnlyList<SqlTypeDescriptor> types)=>this.Select(select,new Context(),(_,inner)=>
        TupleValue(types,[..select.Items.Select(item=>this.Expression(item.Expression,inner))]));
    /// <param name="sized">長さの決まった文字の列の型。長すぎる値は、行を作るときに止める。</param>
    internal string TableRoutineRows(BoundSelect select,string rowType,IReadOnlyList<DatabaseType> columns,IReadOnlyList<SqlTypeDescriptor?>? sized=null){
        return this.Select(select,new Context(),(_,inner)=>TableRoutineRow(select,rowType,columns,sized,[..select.Items.Select(item=>this.Expression(item.Expression,inner))]));
    }
    /// <summary>その場で読み終える、関数の結果の行。<see cref="ReadRows"/> と同じ理由で、要るときだけ結果セットを通し、読んだ値の組から行を作る。</summary>
    internal string ReadTableRoutineRows(BoundSelect select,string rowType,IReadOnlyList<DatabaseType> columns,IReadOnlyList<SqlTypeDescriptor?>? sized=null){
        var rows=this.TableRoutineRows(select,rowType,columns,sized);
        if(ReadsInside(rows)){
            var row=this.Variable("row");
            var count=global::System.Linq.Enumerable.Count(select.Items);
            string[] values=count==1?[row]:[..global::System.Linq.Enumerable.Range(1,count).Select(index=>string.Create(CultureInfo.InvariantCulture,$"{row}.Item{index}"))];
            return $"{Enumerable}.Select({this.ReadAssignmentRows(select)},{row}=>{TableRoutineRow(select,rowType,columns,sized,values)})";
        }else{
            return rows;
        }
    }
    private string TableRoutineRow(BoundSelect select,string rowType,IReadOnlyList<DatabaseType> columns,IReadOnlyList<SqlTypeDescriptor?>? sized,string[] codes){
        var values=select.Items.Select((item,index)=>{
            var value=Output(codes[index],item.Expression.Type);
            var column=columns[index];
            if(sized?[index] is{Length:{} length} type){
                var width=length.ToString(CultureInfo.InvariantCulture);
                if(type.Name=="nvarchar"){value=$"{F}.ConversionFunctions.FitString({value},{width})";}
                else{value=$"{F}.ConversionFunctions.FitString({value},{CSharpNames.String(type.Name)},{width},{Collation(type.Collation)})";}
            }
            if(!column.IsNullable){
                value=$"({value}??throw new global::Seamless.Database.Query.SqlQueryException(\"Cannot insert NULL into a non-nullable function result column.\",515))";
            }
            if(column.RuntimeType!=typeof(SqlServer.Types.Bit)){return value;}
            const string bit="global::Seamless.Database.SqlServer.Types.Bit";
            if(column.IsNullable){return $"({value} switch{{true=>{bit}.One,false=>{bit}.Zero,_=>({bit}?)null}})";}
            return $"({value}?{bit}.One:{bit}.Zero)";
        });
        return $"new {rowType}({string.Join(",",values)})";
    }
    /// <summary>その場で読んで、変数へ入れる行。<see cref="ReadRows"/> と同じ理由で、要るときだけ結果セットを通す。</summary>
    internal string ReadAssignmentRows(BoundSelect select){
        var rows=this.ScalarAssignmentRows(select);
        return ReadsInside(rows)?$"{ResultSet}.Of([{string.Join(",",select.Items.Select(static item=>ColumnText(item.Name,item.Expression.Type,true,AssignedType(item.Expression.Type))))}],{rows}).Rows":rows;
    }
    private static string AssignedType(SqlTypeDescriptor type)=>SqlTypeRules.IsNull(type)?"int?":SqlTypeRules.ClrType(type);
    /// <summary>変数へ入れる行。値は、式の中と同じ C# の型で持つ。</summary>
    internal string ScalarAssignmentRows(BoundSelect select){
        var context=new Context();
        if(select.HasAggregates||select.GroupBy.Count!=0||HasWindows(select)){return this.Select(select,context,(_,inner)=>Projection(inner));}
        var rows=this.Filtered(select,context,out var row);
        return $"{Enumerable}.Select({rows},{row}=>{Projection(context.With(select.Scope,new(row,[])))})";

        string Projection(Context inner){
            return RowValue([..select.Items.Select(item=>Typed(this.Expression(item.Expression,inner),AssignedType(item.Expression.Type)))]);
        }
    }
    // 問い合わせを shape の式にする。行は、列の式の並びから build で作る。
    // returned は、重なりうるビューの本体がそのまま返す並びを作っているか。順序を約束しない列のまま Concat でつなげるのは、ここだけ(SEAMLINQ001)。
    private string Query(BoundQuery query,Func<IReadOnlyList<string>,string> build,Context context,RowShape shape,bool returned){
        switch(query){
            case BoundSetQuery set:{
                var operand=set.All?RowShape.Rows:RowShape.Set;
                var left=this.Query(set.Left,build,context,operand,returned);
                // 重なりを除く演算の右側は、そのまま返す並びではない。
                var right=this.Query(set.Right,build,context,operand,returned&&operand==RowShape.Rows);
                if(operand!=RowShape.Rows){return $"{left}.{set.Operation}({right})";}
                return this.Shaped($"{Enumerable}.Concat({this.ConcatInput(set.Left,left,returned)},{this.ConcatInput(set.Right,right,returned)})",shape);
            }
            case BoundSelect select:
                // DISTINCT は、重なりを残す並びの中でも、自分の行の重なりを除く。
                if(select.Distinct){shape=RowShape.Set;}
                if(!select.Distinct&&AppContext.TryGetSwitch(SqlViewTranslator.CorrelatedIntegerCountSwitch,out var compareCount)
                    &&compareCount&&this.TryProjectCorrelatedIntegerCount(select,context,build) is{} counted){
                    return this.Shaped(counted,shape);
                }
                return this.Select(select,context,(_,inner)=>build([..select.SelectItems.Select(item=>this.Expression(item.Expression,inner))]),shape,returned);
            default:
                throw new InvalidOperationException(query.GetType().Name);
        }
    }
    // UNION ALL の片側の行。そのまま返す並びの外では、読んだ順に並んだ列として扱うことを AsEnumerable で書く。
    private string ConcatInput(BoundQuery query,string rows,bool returned)=>
        returned||query is BoundSetQuery{Operation:SetOperation.Union,All:true}?rows:this.Ordered(rows);
    // 順序を約束しない列を、順序のある列を受け取る所(SelectMany のラムダの戻り値、Concat)へ渡すための印。関数の中の表には、読む所で付いている。
    private string Ordered(string rows)=>tableRoutine?rows:$"{Enumerable}.AsEnumerable({rows})";
    // 重なりうる行(IEnumerable)を shape の式にする。関数の中では、重なりを除いた行も IEnumerable のまま扱う。
    private string Shaped(string rows,RowShape shape){
        if(shape!=RowShape.Set){return rows;}
        if(tableRoutine){return $"{rows}.Distinct()";}
        return $"{Set}.Distinct({rows})";
    }
    // 行の式が IEnumerable になるか。関数の中では、いつも IEnumerable への拡張呼び出しで書くので、分けない。
    private bool Repeats(BoundFrom from)=>!tableRoutine&&RowRepetition.Repeats(from);
    private bool Repeats(BoundSelect select)=>!tableRoutine&&(select.Top is not null||RowRepetition.Repeats(select.From));
    // 行の並びに演算を1つつなぐ。IEnumerable を Set の演算へ渡すと重なる行が減るので、System.Linq.Enumerable を静的に呼ぶ。
    private static string Step(string rows,bool repeats,string operation,string arguments){
        if(repeats){return $"{Enumerable}.{operation}({rows},{arguments})";}
        return $"{rows}.{operation}({arguments})";
    }
    private string Project(string rows,bool repeats,string projection,RowShape shape,bool distinct=false){
        if(!tableRoutine&&shape==RowShape.Rows){return $"{Enumerable}.Select({rows},{projection})";}
        var projected=Step(rows,repeats,"Select",projection);
        // 関数の中の IEnumerable への Select は重なりを残す。DISTINCT のときだけ除く。
        if(repeats||tableRoutine&&distinct){return this.Shaped(projected,shape);}
        return projected;
    }
    private string? TryProjectCorrelatedIntegerCount(BoundSelect select,Context context,Func<IReadOnlyList<string>,string> build){
        if(select is not{From:BoundTableFrom{AsOf:null,Row:{LocalSource:null,Relation.IsView:false}} outer,Where:null,
            Distinct:false,HasAggregates:false,Having:null,GroupBy.Count:0}){
            return null;
        }
        var index=-1;
        BoundSelect? correlation=null;
        BoundExpression? outerKey=null;
        BoundExpression? innerKey=null;
        for(var column=0;column<select.Items.Count;column++){
            var value=select.Items[column].Expression;
            if(value is BoundColumn){continue;}
            if(index>=0||value is not BoundScalarSubquery{Query:var subquery}
                ||subquery is not{From:BoundTableFrom{AsOf:null,Row:{LocalSource:null,Relation.IsView:false}} inner,
                    HasAggregates:true,Distinct:false,Having:null,GroupBy.Count:0,
                    Where:BoundComparison{Operation:"Equal"} equality}
                ||subquery.Items is not [{Expression:BoundAggregate{Kind:"COUNT",Argument:null,Distinct:false,Type.Name:"int"}}]){
                return null;
            }
            if(IsBoundIntegerColumn(equality.Left,outer.Row)&&IsBoundIntegerColumn(equality.Right,inner.Row)){
                outerKey=equality.Left;
                innerKey=equality.Right;
            }else if(IsBoundIntegerColumn(equality.Right,outer.Row)&&IsBoundIntegerColumn(equality.Left,inner.Row)){
                outerKey=equality.Right;
                innerKey=equality.Left;
            }else{
                return null;
            }
            index=column;
            correlation=subquery;
        }
        if(correlation is null||outerKey is null||innerKey is null){return null;}
        var x=this.Variable("c");
        var y=this.Variable("c");
        var count=this.Variable("count");
        var left=this.From(outer,context,select.Scope);
        var right=this.From(correlation.From,context,correlation.Scope);
        var leftContext=context.With(select.Scope,new(x,[]));
        var rightContext=context.With(correlation.Scope,new(y,[]));
        var values=select.Items.Select(item=>this.Expression(item.Expression,leftContext)).ToArray();
        var scalar=build(values);
        values[index]=count;
        var grouped=build(values);
        return $"{F}.SqlProjection.ProjectCorrelatedIntegerCount({left},{right},{x}=>{this.Expression(outerKey,leftContext)},{y}=>{this.Expression(innerKey,rightContext)},({x},{count})=>{grouped},{x}=>{scalar})";
    }
    private static bool IsBoundIntegerColumn(BoundExpression expression,RowBinding row)=>
        expression.Type.Name=="int"&&IntegerInput(expression) is BoundColumn column&&ReferenceEquals(column.Row,row);

    /// <summary>派生表の行の型。1列は ValueTuple&lt;T&gt;、2列以上はタプルの書き方(列は Item1・Item2…)。</summary>
    internal static string TupleType(IReadOnlyList<SqlTypeDescriptor> types){
        if(types.Count==1){return $"global::System.ValueTuple<{SqlTypeRules.ClrType(types[0])}>";}
        return $"({string.Join(",",types.Select(SqlTypeRules.ClrType))})";
    }
    private static string TupleValue(IReadOnlyList<SqlTypeDescriptor> types,IReadOnlyList<string> codes){
        if(codes.Count==1){return $"new {TupleType(types)}({codes[0]})";}
        return $"({TupleType(types)})({string.Join(",",codes)})";
    }
    // GROUP BY の無い集約は、表が空でも1行を返す。1つの要素の集合から、絞り込んだ行の全体を集約する。
    private (string Rows,string Unit,Context Whole) WholeGroup(BoundSelect select,Context context){
        var source=this.Filtered(select,context,out _);
        var unit=this.Variable("u");
        var whole=context.WithGroup(select.Scope,source,new(unit,[]));
        var start=$"{Set}.Of(0)";
        if(select.Having is not null){
            start=$"{start}.Where({unit}=>{this.Test(select.Having,whole)})";
        }
        return (start,unit,whole);
    }
    // FROM・WHERE・GROUP BY・HAVING を行の演算に、行の作り方を project にする。
    private string Select(BoundSelect select,Context context,Func<string,Context,string> project,RowShape shape=RowShape.Rows,bool returned=false){
        if(select.GroupBy.Count==0&&select.HasAggregates){
            var (start,unit,whole)=this.WholeGroup(select,context);
            return Step(start,shape!=RowShape.Set,"Select",$"{unit}=>{project(unit,whole)}");
        }
        var source=this.Filtered(select,context,out var x,returned);
        var repeats=this.Repeats(select);
        if(select.GroupBy.Count==0&&HasWindows(select)){
            (source,x,var numbered)=this.Numbered(select,source,x,context);
            return this.Project(source,!tableRoutine,$"{x}=>{project(x,numbered)}",shape,select.Distinct);
        }
        if(select.GroupBy.Count==0){
            return this.Project(source,repeats,$"{x}=>{project(x,context.With(select.Scope,new(x,[])))}",shape,select.Distinct);
        }
        // GROUP BY: Set.GroupBy で元の行を1回読んで組を作る。文字列のキーは照合順序で等しいものを同じにする(GroupKey)。
        // 集約は組の行を列挙する。GROUP BY の列は組の最初の行から読む(キーは照合順序で揃えた値なので、出力には元の行の値を使う)。
        // 組は行を重複を除かずに持つので、同じ値の行も集約に数える。HAVING は組の Where にする。
        var scope=select.Scope;
        var key=this.Key(select,context.With(scope,new(x,[])));
        var g=this.Variable("g");
        var first=this.Variable("f");
        if(scope.RollupKeys is{} keys){
            var contextWithRow=context.With(scope,new(x,[]));
            var keyParts=keys.Select(item=>{
                var value=this.Expression(item,contextWithRow);
                return SqlTypeRules.IsString(item.Type)?$"{Collation(item.Type.Collation)}.GroupKey({value})":value;
            });
            var grouped=$"{F}.SqlRollup.Group({source},{keys.Count.ToString(CultureInfo.InvariantCulture)},{x}=>{RowValue([..keyParts])})";
            var inner=context.WithGroup(scope,g,new(first,[],InRollup:true));
            return this.Shaped($"{Enumerable}.Select({grouped},{g}=>{{var {first}={Enumerable}.FirstOrDefault({g});return {project(first,inner)};}})",shape);
        }
        var groupContext=context.WithGroup(scope,g,new(first,[],HasRows:true));
        var groups=Step(source,repeats,"GroupBy",$"{x}=>{key}");
        if(select.Having is not null){
            groups=Step(groups,repeats,"Where",$"{g}=>{{var {first}={Enumerable}.First({g});return {this.Test(select.Having,groupContext)};}}");
        }
        return this.Project(groups,repeats,$"{g}=>{{var {first}={Enumerable}.First({g});return {project(first,groupContext)};}}",shape,select.Distinct);
    }
    private string Filtered(BoundSelect select,Context context,out string variable,bool returned=false){
        // 先頭だけを取る部品と、小計を作る部品は、ふつうの引数として行を受け取る。
        var from=this.From(select.From,context,select.Scope,returned&&select.Top is null&&select.Scope.RollupKeys is null);
        variable=this.Variable("x");
        if(select.Where is not null){
            from=Step(from,this.Repeats(select.From),"Where",$"{variable}=>{this.Test(select.Where,context.With(select.Scope,new(variable,[])))}");
        }
        if(select.Top is not{} top){return from;}
        // 並べるキーが無いときや同じ順位のときは、読んだ順の先頭を取る。
        from=this.Ordered(from);
        // 並べ替えて先頭を取った行も、元の行の型のまま次へ渡す。
        var row=variable;
        var keys=top.Order.Select(item=>this.OrderKey(item,row,context.With(select.Scope,new(row,[]))));
        var count=top.Count is BoundConvert{Operand:BoundLiteral literal}&&literal.Code.All(static character=>char.IsAsciiDigit(character)||character=='.')?literal.Code:this.Expression(top.Count,context);
        return $"{F}.SqlTop.{(top.Percent?"TakePercent":"Take")}({from},{count}{string.Concat(keys)})";
    }
    private string OrderKey((BoundExpression Key,bool Descending) item,string row,Context context)=>
        $",({row}=>{this.Expression(item.Key,context)},{(item.Descending?"true":"false")},{(SqlTypeRules.IsString(item.Key.Type)?Collation(item.Key.Type.Collation):"null")})";
    private string Key(BoundSelect select,Context context)=>this.Key(select.GroupBy,context);
    private string Key(IReadOnlyList<BoundExpression> keys,Context context){
        var parts=keys.Select(expression=>{
            var code=this.Expression(expression,context);
            if(SqlTypeRules.IsString(expression.Type)){
                return $"{Collation(expression.Type.Collation)}.GroupKey({code})";
            }
            return code;
        }).ToList();
        if(parts.Count==1){
            return parts[0];
        }
        return $"({string.Join(",",parts)})";
    }
    // ---- FROM ----
    private string From(BoundFrom from,Context context,BoundScope scope,bool returned=false){
        switch(from){
            case BoundUnitFrom:
                return tableRoutine?"new int[]{0}":$"{Set}.Of(0)";
            case BoundTableFrom table:{
                var source=table.Row.LocalSource??"q."+table.Row.Relation.Access;
                if(table.AsOf is{} asOf){
                    source=$"global::Seamless.Database.SqlServer.Functions.SecurityFunctions.RestoreTemporalAsOf({source},{this.Expression(asOf,context)})";
                }
                // SQL 関数では結合結果の行全体をハッシュせず、参照していない計算列も評価しない。
                return tableRoutine?$"{Enumerable}.AsEnumerable({source})":source;
            }
            case BoundFilteredTableFrom filtered:{
                var table=this.From(filtered.Table,context,scope);
                var variable=this.Variable("f");
                return Step(table,this.Repeats(filtered.Table),"Where",$"{variable}=>{this.Test(filtered.Predicate,context.With(scope,new(variable,filtered.Prefix)))}");
            }
            case BoundExpandedViewFrom view:
                return this.ViewQuery(view.Query,view.Row.Relation.RowType,[..view.Row.Relation.Columns.Select(static column=>column.Type)],RowShape.Rows,
                    // 展開したビューの行も、公開したビューの行型と同じ列の型で作る。
                    this.generatedViewUsesClrTypes,returned);
            case BoundDerivedFrom derived:
                return this.Query(derived.Query,codes=>TupleValue(derived.Types,codes),context,RowRepetition.IsSet(derived.Query)?RowShape.Set:RowShape.Rows,returned);
            case BoundJoinFrom join:{
                var left=this.From(join.Left,context,scope,returned);
                var l=this.Variable("l");
                var r=this.Variable("r");
                var j=this.Variable("j");
                if(join.Right is BoundNodesFrom nodes){
                    return this.Apply(join,nodes,left,context,scope,l,r);
                }
                var right=this.From(join.Right,context,scope);
                var rightRepeats=this.Repeats(join.Right);
                var repeats=this.Repeats(join);
                // 重なりうる左の行ごとに右の行を返すラムダは、順序のある列を返す決まりなので、右を AsEnumerable にする。
                string Pairs(string projection){
                    if(repeats){return $"{Enumerable}.Select({this.Ordered(right)},{projection})";}
                    return Step(right,rightRepeats,"Select",projection);
                }
                string CrossJoin()=>!tableRoutine&&join.Left is BoundTableFrom{Row:{LocalSource:not null,Relation.IsWorkTable:false}}
                    &&join.Right is BoundTableFrom{AsOf:null,Row:{LocalSource:null,Relation.IsView:false}}
                    ?$"{F}.SqlRecursiveCte.CrossJoin({left},()=>{right})"
                    :Step(left,repeats,"SelectMany",$"{l}=>{Pairs($"{r}=>({l},{r})")}");
                if(join.Kind==JoinKind.Left){
                    var tuple=$"({join.Left.ElementType},{join.Right.ElementType}?)";
                    if(this.HashLeftJoin(join,left,right,tuple,context,scope,l,r) is{} hashed){
                        return hashed;
                    }
                    // = で結べない条件(左右にまたがる不等式など)は、左の行ごとに右を全部見る。
                    var condition="true";
                    if(join.Condition is not null){
                        condition=this.Test(join.Condition,context.With(scope,new(j,join.Prefix)));
                    }
                    var pairs=Step(Pairs($"{r}=>({tuple})({l},{r})"),repeats,"Where",$"{j}=>{condition}");
                    return Step(left,repeats,"SelectMany",$"{l}=>{Enumerable}.DefaultIfEmpty({pairs},({tuple})({l},null))");
                }
                if(join.Condition is null){
                    return CrossJoin();
                }
                // 左右の表を = で結ぶ条件は、Set.Join(右側をキーで引く)のキーにする。残りの条件は結んだあとに絞る。
                var leftRows=BoundTree.RowsUnder(join.Left);
                var rightRows=BoundTree.RowsUnder(join.Right);
                var leftKeys=new List<string>();
                var rightKeys=new List<string>();
                var residual=new List<BoundExpression>();
                var enableEarlyRight=!tableRoutine
                    &&join.Kind==JoinKind.Inner
                    &&join.Right is BoundTableFrom{AsOf:null,Row:{LocalSource:null,Relation.IsView:false}}
                    &&AppContext.TryGetSwitch(SqlViewTranslator.EarlyIntegerJoinPredicateSwitch,out var earlyEnabled)
                    &&earlyEnabled;
                foreach(var conjunct in BoundTree.Conjuncts(join.Condition)){
                    if(conjunct is BoundComparison{Operation:"Equal"} equal&&this.EquiKeys(equal,scope,leftRows,rightRows,join,context,l,r) is{} keys){
                        leftKeys.Add(keys.Left);
                        rightKeys.Add(keys.Right);
                        enableEarlyRight&=IntegerInput(equal.Left) is BoundColumn&&IntegerInput(equal.Right) is BoundColumn;
                    }else{
                        residual.Add(conjunct);
                    }
                }
                if(enableEarlyRight&&leftKeys.Count!=0&&residual.Count!=0
                    &&residual.All(c=>IsEarlyIntegerJoinPredicate(c,rightRows))){
                    var filter=residual.Aggregate(static (x,y)=>new BoundLogical('&',x,y));
                    var predicate=this.Test(filter,context.With(scope,new(r,join.Right.Prefix)));
                    right=$"{right}.Where({r}=>{predicate})";
                    residual.Clear();
                }
                string joined;
                if(leftKeys.Count==0){
                    joined=CrossJoin();
                }else{
                    var leftKey=leftKeys[0];
                    var rightKey=rightKeys[0];
                    if(leftKeys.Count>1){
                        leftKey=$"{F}.SqlJoinKey.Of({string.Join(",",leftKeys)})";
                        rightKey=$"{F}.SqlJoinKey.Of({string.Join(",",rightKeys)})";
                    }
                    if(!tableRoutine&&PhysicalTableSets(join)){
                        joined=$"{left}.JoinPairs({right},{l}=>{leftKey},{r}=>{rightKey})";
                    }else{
                        var a=this.Variable("l");
                        var b=this.Variable("r");
                        joined=Step(left,repeats,"Join",$"{right},{l}=>{leftKey},{r}=>{rightKey},({a},{b})=>({a},{b})");
                    }
                }
                if(residual.Count==0){
                    return joined;
                }
                var rest=residual.Aggregate(static (x,y)=>new BoundLogical('&',x,y));
                return Step(joined,repeats,"Where",$"{j}=>{this.Test(rest,context.With(scope,new(j,join.Prefix)))}");
            }
            default:
                throw new InvalidOperationException(from.GetType().Name);
        }
    }
    private static bool IsEarlyIntegerJoinPredicate(BoundExpression expression,HashSet<RowBinding> rightRows){
        if(expression is not BoundComparison comparison){return false;}
        return IsColumnWithLiteral(comparison.Left,comparison.Right,rightRows)
            ||IsColumnWithLiteral(comparison.Right,comparison.Left,rightRows);

        static bool IsColumnWithLiteral(BoundExpression column,BoundExpression constant,HashSet<RowBinding> rows)=>
            IntegerInput(column) is BoundColumn reference&&rows.Contains(reference.Row)
            &&IntegerInput(constant) is BoundLiteral;
    }
    private static BoundExpression? IntegerInput(BoundExpression expression){
        static int Width(SqlTypeDescriptor type)=>type.Name switch{
            "tinyint"=>1,"smallint"=>2,"int"=>4,"bigint"=>8,_=>0,
        };
        while(expression is BoundConvert conversion){
            var sourceWidth=Width(conversion.Operand.Type);
            if(sourceWidth==0||sourceWidth>Width(conversion.Type)){return null;}
            expression=conversion.Operand;
        }
        return Width(expression.Type)>0?expression:null;
    }
    private static bool PhysicalTableSets(BoundFrom from)=>from switch{
        BoundFilteredTableFrom filtered=>PhysicalTableSets(filtered.Table),
        BoundTableFrom{AsOf:null,Row:{LocalSource:null,Relation.IsView:false}}=>true,
        BoundJoinFrom join=>PhysicalTableSets(join.Left)&&PhysicalTableSets(join.Right),
        _=>false,
    };
    // CROSS APPLY・OUTER APPLY の nodes()。左の行ごとに、選んだ節を右の行にした組を作る。OUTER は節が無ければ右を null にする。
    private string Apply(BoundJoinFrom join,BoundNodesFrom nodes,string left,Context context,BoundScope scope,string l,string r){
        var source=this.Expression(nodes.Source,context.With(scope,new(l,join.Left.Prefix)));
        var call=$"{F}.XmlFunctions.Nodes({source},{CSharpNames.String(nodes.Query)})";
        var element=nodes.ElementType;
        var repeats=this.Repeats(join.Left);
        if(join.Kind==JoinKind.Left){
            var tuple=$"({join.Left.ElementType},{element}?)";
            return Step(left,repeats,"SelectMany",$"{l}=>{Enumerable}.DefaultIfEmpty({Enumerable}.Select({call},{r}=>({tuple})({l},new {element}({r}))),({tuple})({l},null))");
        }
        return Step(left,repeats,"SelectMany",$"{l}=>{Enumerable}.Select({call},{r}=>({l},new {element}({r})))");
    }
    /// <summary>
    /// 左外部結合を Set.LeftJoin(右側をキーで引く)で出す。ON の条件は、左右を = で結ぶもの(キー)と、右の表だけを見るもの(先に右を絞る)に分けられるときだけ使う。
    /// それ以外の条件を含むときは null を返す(呼び出し側が総当たりで出す)。
    /// </summary>
    private string? HashLeftJoin(BoundJoinFrom join,string left,string right,string tuple,Context context,BoundScope scope,string l,string r){
        if(join.Condition is null){
            return null;
        }
        var leftRows=BoundTree.RowsUnder(join.Left);
        var rightRows=BoundTree.RowsUnder(join.Right);
        var uniquePairs=!tableRoutine&&PhysicalTableSets(join);
        var rightRow=r;
        if(!uniquePairs){rightRow=$"{r}.Value";}
        var leftKeys=new List<string>();
        var rightKeys=new List<string>();
        var rightOnly=new List<BoundExpression>();
        foreach(var conjunct in BoundTree.Conjuncts(join.Condition)){
            if(conjunct is BoundComparison{Operation:"Equal"} equal&&this.EquiKeys(equal,scope,leftRows,rightRows,join,context,l,rightRow) is{} keys){
                leftKeys.Add(keys.Left);
                rightKeys.Add(keys.Right);
                continue;
            }
            var rows=BoundTree.RowsOf(conjunct,scope);
            if(rows.IsSubsetOf(rightRows)&&!ContainsSubquery(conjunct)){
                rightOnly.Add(conjunct);
                continue;
            }
            return null;
        }
        if(leftKeys.Count==0){
            return null;
        }
        var source=right;
        if(rightOnly.Count>0){
            var v=this.Variable("r");
            var predicate=rightOnly.Aggregate(static (x,y)=>new BoundLogical('&',x,y));
            source=Step(right,this.Repeats(join.Right),"Where",$"{v}=>{this.Test(predicate,context.With(scope,new(v,join.Right.Prefix)))}");
        }
        var leftKey=leftKeys[0];
        var rightKey=rightKeys[0];
        if(leftKeys.Count>1){
            leftKey=$"{F}.SqlJoinKey.Of({string.Join(",",leftKeys)})";
            rightKey=$"{F}.SqlJoinKey.Of({string.Join(",",rightKeys)})";
        }
        if(uniquePairs){
            if(this.generatedViewType is{} view
                &&(offerImportedLeftPrimaryKey
                   ||AppContext.TryGetSwitch(SqlViewTranslator.ImportedLeftPrimaryKeySwitch,out var compare)&&compare)
                &&join.Condition is BoundComparison{Operation:"Equal"} equal
                &&join.Right is BoundTableFrom{Row.Relation.IntegralPrimaryKey:{} primary} table
                &&leftKeys.Count==1&&rightOnly.Count==0
                &&IsExactIntegralPrimaryKey(equal,table.Row,primary.Column)){
                var id=global::System.Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(view+"|"+r)));
                return $"global::Seamless.Linq.Set.LeftJoinPairsWithPrimaryKey({left},{source},{l}=>{leftKey},{r}=>{rightKey},static k=>new {primary.KeyType}(k),{CSharpNames.String("LeftJoin:"+id)})";
            }
            return $"{left}.LeftJoinPairs({source},{l}=>{leftKey},{r}=>{rightKey})";
        }
        // 右の行は Nullable にして渡す(対応の無い左の行で、右が既定値の構造体ではなく null になるように)。
        var n=this.Variable("r");
        var a=this.Variable("l");
        var b=this.Variable("r");
        var nullable=Step(source,this.Repeats(join.Right),"Select",$"{n}=>({join.Right.ElementType}?){n}");
        return Step(left,this.Repeats(join),"LeftJoin",$"{nullable},{l}=>{leftKey},{r}=>{rightKey},({a},{b})=>({tuple})({a},{b})");
    }
    private static bool IsExactIntegralPrimaryKey(BoundComparison equal,RowBinding row,string keyName)=>
        IsExactIntegralPrimaryKey(equal.Left,equal.Right,row,keyName)
        ||IsExactIntegralPrimaryKey(equal.Right,equal.Left,row,keyName);

    private static bool IsExactIntegralPrimaryKey(BoundExpression stored,BoundExpression probe,RowBinding row,string keyName)=>
        IntegerInput(stored) is BoundColumn column&&ReferenceEquals(column.Row,row)&&column.Column.Name==keyName
        &&stored.Type.Name==column.Type.Name&&probe.Type.Name==column.Type.Name
        &&IntegerInput(probe) is BoundColumn;

    private static bool ContainsSubquery(BoundExpression expression){
        var found=false;
        BoundTree.Visit(expression,node=>{
            if(node is BoundExists or BoundInSubquery or BoundScalarSubquery){
                found=true;
            }
        });
        return found;
    }
    // = の片側が左の表だけ、もう片側が右の表だけを参照していれば、両側のキーの式を返す。文字列は照合順序で等しいものを同じキーにする。
    private (string Left,string Right)? EquiKeys(BoundComparison equal,BoundScope scope,HashSet<RowBinding> leftRows,HashSet<RowBinding> rightRows,BoundJoinFrom join,Context context,string l,string r){
        var a=BoundTree.RowsOf(equal.Left,scope);
        var b=BoundTree.RowsOf(equal.Right,scope);
        BoundExpression leftSide;
        BoundExpression rightSide;
        if(a.Count>0&&b.Count>0&&a.IsSubsetOf(leftRows)&&b.IsSubsetOf(rightRows)){
            leftSide=equal.Left;
            rightSide=equal.Right;
        }else if(a.Count>0&&b.Count>0&&a.IsSubsetOf(rightRows)&&b.IsSubsetOf(leftRows)){
            leftSide=equal.Right;
            rightSide=equal.Left;
        }else{
            return null;
        }
        if(SqlTypeRules.IsBinary(leftSide.Type)||leftSide.Type.Name=="hierarchyid"){
            return null;
        }
        var leftKey=this.Expression(leftSide,context.With(scope,new(l,join.Left.Prefix)));
        var rightKey=this.Expression(rightSide,context.With(scope,new(r,join.Right.Prefix)));
        if(SqlTypeRules.IsString(leftSide.Type)){
            leftKey=$"{Collation(equal.Collation)}.GroupKey({leftKey})";
            rightKey=$"{Collation(equal.Collation)}.GroupKey({rightKey})";
        }
        return (leftKey,rightKey);
    }
    // ---- 式 ----
    private string Code(BoundExpression expression,Context context){
        switch(expression){
            case BoundColumn column:
                if(context.Rows.TryGetValue(column.Row.Scope,out var row)&&row.InRollup&&column.Row.Scope.RollupKeys is{} keys){
                    for(var index=0;index<keys.Count;index++){
                        if(keys[index]==column){
                            return $"{F}.SqlRollup.Value({context.Groups[column.Row.Scope]},{index.ToString(CultureInfo.InvariantCulture)},()=>{this.Column(column,context)})";
                        }
                    }
                }
                return this.Column(column,context);
            case BoundGrouping grouping:
                return $"{F}.SqlRollup.Grouping({context.Groups[grouping.Scope]},{grouping.Index.ToString(CultureInfo.InvariantCulture)})";
            case BoundLiteral literal:
                return literal.Code;
            case BoundConvert convert:
                return this.Convert(convert,context);
            case BoundArithmetic arithmetic:{
                var name=arithmetic.Operation switch{
                    '+'=>"Add",
                    '-'=>"Subtract",
                    '*'=>"Multiply",
                    '/'=>"Divide",
                    _=>"Modulo"
                };
                var code=$"{F}.SqlArithmetic.{name}({this.Expression(arithmetic.Left,context)},{this.Expression(arithmetic.Right,context)})";
                if(arithmetic.Operation=='/'&&arithmetic.Type.Name is "money" or "smallmoney"){
                    var (precision,scale)=SqlTypeRules.Shape(arithmetic.Type);
                    return $"{F}.SqlArithmetic.FitTruncated({code},{precision},{scale})";
                }
                return arithmetic.Keeps?code:FitDecimal(code,arithmetic.Type);
            }
            case BoundConcat concat:
                return $"{F}.SqlArithmetic.Concat({this.Expression(concat.Left,context)},{this.Expression(concat.Right,context)})";
            case BoundNegate negate:
                return FitDecimal($"{F}.SqlArithmetic.Negate({this.Expression(negate.Operand,context)})",negate.Type);
            case BoundScalarSubquery scalar:{
                var query=scalar.Query;
                var item=query.SelectItems[0].Expression;
                var source=this.Filtered(query,context,out var y);
                if(query.HasAggregates){
                    // 集約だけの副問い合わせは、絞り込んだ行の全体を1つの組として集約する(行が無くても1行になる)。
                    var inner=context.WithGroup(query.Scope,source,new(y,[]));
                    return this.Expression(item,inner);
                }
                var rowContext=context.With(query.Scope,new(y,[]));
                var type=SqlTypeRules.ClrType(item.Type);
                var values=$"{Enumerable}.Select({source},{y}=>{this.Expression(item,rowContext)})";
                return $"{F}.SqlSubquery.Scalar<{type}>({(query.Distinct?$"{Enumerable}.Distinct({values})":values)})";
            }
            case BoundCase @case:{
                var type=SqlTypeRules.ClrType(@case.Type);
                var code=$"({type})null";
                if(@case.Else is not null){
                    code=this.Expression(@case.Else,context);
                }
                for(var index=@case.Branches.Count-1;index>=0;index--){
                    var (when,then)=@case.Branches[index];
                    code=$"({this.Test(when,context)}?({type})({this.Expression(then,context)}):({type})({code}))";
                }
                return code;
            }
            case BoundCoalesce coalesce:{
                var value="("+string.Join("??",coalesce.Items.Select(item=>this.Expression(item,context)))+")";
                return tableRoutine&&coalesce.IsSqlServerIsNull?$"{F}.SqlArithmetic.IsNullResult({value})":value;
            }
            case BoundNullIf nullIf:{
                var left=this.Expression(nullIf.Left,context);
                var type=SqlTypeRules.ClrType(nullIf.Type);
                return $"({this.Compare("Equal",nullIf.Left,nullIf.Right,nullIf.Collation,context,context).Code}?({type})null:{left})";
            }
            case BoundCall call:{
                var arguments=call.Arguments.Select(argument=>{
                    if(argument.Code is not null){
                        return argument.Code;
                    }
                    var code=this.Expression(argument.Expression!,context);
                    if(argument.Cast is not null){
                        return $"({argument.Cast})({code})";
                    }
                    return code;
                });
                var result=$"{call.Method}({string.Join(",",arguments)})";
                return Normalize($"({SqlTypeRules.ClrType(call.Type)})({result})",call.Type);
            }
            case BoundAggregate aggregate:
                return this.Aggregate(aggregate,context);
            case BoundWindow window:
                return this.Window(window,context);
            default:
                throw new InvalidOperationException(expression.GetType().Name);
        }
    }
    private string CompareCall(BoundExpression left,BoundExpression right,string? collation,Context context,Context rightContext){
        var a=this.Expression(left,context);
        var b=this.Expression(right,rightContext);
        if(left.Type.Name=="hierarchyid"){
            return $"{F}.SqlHierarchyFunctions.Compare({a},{b})";
        }
        if(SqlTypeRules.IsString(left.Type)){
            return $"{F}.SqlCompare.Compare({a},{b},{Collation(collation)})";
        }
        return $"{F}.SqlCompare.Compare({a},{b})";
    }
    private string Column(BoundColumn column,Context context){
        var (value,nullable)=this.ColumnPath(column,context);
        if(column.Row.Relation.InternalValues){
            return value;
        }
        if(column.Column.IsTypedSqlServerValue){
            return $"{F}.SqlServerUdtBinary.ToBinary({value})";
        }
        if(column.Column.IsXmlValue){return $"global::Seamless.Database.SqlXmlValue.ToText({value})";}
        return column.Column.Type.Name switch{
            "date"=>$"{F}.SqlTemporal.FromDateOnly({value})",
            "real"=>$"(float?)({value})",
            "char" or "varchar" or "text" or "nchar" or "nvarchar" or "ntext" or "xml" or "binary" or "varbinary" or "image" or "timestamp" or "rowversion"=>value,
            _=>$"({SqlTypeRules.ClrType(column.Column.Type)})({value})"
        };
    }
    private (string Path,bool Nullable) ColumnPath(BoundColumn column,Context context){
        if(!context.Rows.TryGetValue(column.Row.Scope,out var row)){
            throw new InvalidOperationException($"列 {column.Column.Name} の範囲の行が無い。");
        }
        var path=column.Row.Path;
        if(path.Count<row.Prefix.Count){
            throw new InvalidOperationException($"列 {column.Column.Name} が、いまの FROM の部分の外にある。");
        }
        var (code,start)=(new StringBuilder(row.Variable),row.Prefix.Count);
        if(row.Right is not null){
            if(path[start].Member=="Item2"){code=new(row.Right);}
            start++;
        }
        var nullable=false;
        for(var index=start;index<path.Count;index++){
            code.Append(Access(nullable)).Append(path[index].Member);
            nullable=path[index].Nullable;
        }
        return(code.Append(Access(nullable)).Append(column.Column.CSharpName).ToString(),nullable);
    }
    private static string Access(bool nullable){
        if(nullable){
            return "?.";
        }
        return ".";
    }
    // ---- 集約 ----
    private string Aggregate(BoundAggregate aggregate,Context context){
        var scope=context.Groups.Keys.Last();
        if(aggregate.Argument is not null){
            scope=FindScope(aggregate.Argument,context);
        }
        if(!context.Groups.TryGetValue(scope,out var group)){
            throw new InvalidOperationException("集約の組が無い。");
        }
        // 公開前の検査(SDB010)は、行ごとの式の中でほかの表を読む行を、製品の集約だけに渡させる。
        var reads=ReadsOtherTables(group);
        if(aggregate.Argument is null){
            if(reads){
                var one=$"{F}.AggregateFunctions.Count({Enumerable}.Select({group},{this.Variable("y")}=>(int?)1))";
                if(aggregate.Type.Name=="bigint"){return $"(long?){one}";}
                return $"(int?){one}";
            }
            if(aggregate.Type.Name=="bigint"){
                return $"(long?){Enumerable}.LongCount({group})";
            }
            return $"(int?){Enumerable}.Count({group})";
        }
        var y=this.Variable("y");
        var inner=context.With(scope,new(y+(context.Rows.TryGetValue(scope,out var grouped)?grouped.Inside:""),[]));
        // GROUP BY の組には、必ず1行はある。
        if(!reads&&this.PlainAggregate(aggregate,group,y,inner,grouped?.HasRows==true) is{} plain){return plain;}
        var value=this.Expression(aggregate.Argument,inner);
        var collation=aggregate.Argument.Type.Collation;
        var values=$"{Enumerable}.Select({group},{y}=>{value})";
        if(aggregate.Distinct){
            if(SqlTypeRules.IsString(aggregate.Argument.Type)&&aggregate.Kind=="COUNT"){
                values=$"{Enumerable}.Select({group},{y}=>{Collation(collation)}.GroupKey({value}))";
            }
            values=$"{Enumerable}.Distinct({values})";
        }
        switch(aggregate.Kind){
            case "COUNT":{
                var count=$"{F}.AggregateFunctions.Count({values})";
                if(aggregate.Type.Name=="bigint"){
                    return $"(long?){count}";
                }
                return $"(int?){count}";
            }
            case "SUM":{
                // 合計の型は、足す値より桁が多い。C# の decimal の合計と同じ値になる。
                return $"{F}.AggregateFunctions.Sum({values})";
            }
            case "AVG":{
                if(SqlTypeRules.IsDecimal(aggregate.Argument.Type)){
                    var scale=aggregate.Argument.Type.Scale??SqlTypeRules.Shape(aggregate.Argument.Type).Scale;
                    return FitDecimal($"{F}.AggregateFunctions.Avg({values},(byte){scale})",aggregate.Type);
                }
                return $"{F}.AggregateFunctions.Avg({values})";
            }
            case "MIN" or "MAX":{
                var method="Max";
                if(aggregate.Kind=="MIN"){
                    method="Min";
                }
                if(SqlTypeRules.IsString(aggregate.Argument.Type)){
                    return $"{F}.AggregateFunctions.{method}({values},{Collation(collation)})";
                }
                if(SqlTypeRules.IsBinary(aggregate.Argument.Type)){
                    throw new TranslationUnsupportedException("SQLT121",$"バイト列の {aggregate.Kind}",0,0);
                }
                return $"{F}.AggregateFunctions.{method}({values})";
            }
            case "STRING_AGG":
                return $"{F}.AggregateFunctions.StringAgg({values},{this.Expression(aggregate.Separator!,context)})";
            default:
                throw new InvalidOperationException(aggregate.Kind);
        }
    }
    // 集約の引数が参照する範囲(その中で一番内側のもの)。
    private static BoundScope FindScope(BoundExpression expression,Context context){
        var scopes=new List<BoundScope>();
        Collect(expression,scopes);
        foreach(var scope in context.Groups.Keys.Reverse()){
            if(scopes.Count==0||scopes.Contains(scope)){
                return scope;
            }
        }
        return context.Groups.Keys.Last();
    }
    private static void Collect(BoundExpression expression,List<BoundScope> scopes){
        switch(expression){
            case BoundColumn column:
                scopes.Add(column.Row.Scope);
                break;
            case BoundConvert convert:
                Collect(convert.Operand,scopes);
                break;
            case BoundArithmetic arithmetic:
                Collect(arithmetic.Left,scopes);
                Collect(arithmetic.Right,scopes);
                break;
            case BoundConcat concat:
                Collect(concat.Left,scopes);
                Collect(concat.Right,scopes);
                break;
            case BoundNegate negate:
                Collect(negate.Operand,scopes);
                break;
            case BoundCall call:
                foreach(var argument in call.Arguments){
                    if(argument.Expression is not null){
                        Collect(argument.Expression,scopes);
                    }
                }
                break;
            case BoundCoalesce coalesce:
                foreach(var item in coalesce.Items){
                    Collect(item,scopes);
                }
                break;
            case BoundCase @case:
                foreach(var (when,then) in @case.Branches){
                    Collect(when,scopes);
                    Collect(then,scopes);
                }
                if(@case.Else is not null){
                    Collect(@case.Else,scopes);
                }
                break;
            case BoundComparison comparison:
                Collect(comparison.Left,scopes);
                Collect(comparison.Right,scopes);
                break;
            case BoundLogical logical:
                Collect(logical.Left,scopes);
                Collect(logical.Right,scopes);
                break;
            case BoundNot not:
                Collect(not.Operand,scopes);
                break;
            case BoundIsNull isNull:
                Collect(isNull.Operand,scopes);
                break;
            case BoundNullIf nullIf:
                Collect(nullIf.Left,scopes);
                Collect(nullIf.Right,scopes);
                break;
        }
    }
    // ---- 変換 ----
    private string Convert(BoundConvert convert,Context context){
        var source=convert.Operand.Type;
        var target=convert.Target;
        var targetClr=SqlTypeRules.ClrType(target);
        if(SqlTypeRules.IsNull(source)){
            return $"({targetClr})null";
        }
        var value=this.Expression(convert.Operand,context);
        if(convert.Style==-1){
            return value;
        }
        var style=convert.Style;
        if(SqlTypeRules.IsString(target)){
            // 数と識別子は、入りきらなければエラーになるので、文字にするときに型と長さを渡す。
            var sized="";
            if(target.Length is >0 and var limit){
                sized=FormattableString.Invariant($",\"{target.Name}\",{limit}");
            }
            string text;
            if(SqlTypeRules.IsString(source)){
                text=value;
            }else if(SqlTypeRules.IsInteger(source)){
                var converter=target.Name is "nvarchar" or "nchar"&&target.Length is >0?"IntegerToUnicodeString":"IntegerToString";
                // 暗黙の CLR 変換に任せ、書き戻しで元の SQL 整数型を識別できるようにする。
                return Fit($"{F}.ConversionFunctions.{converter}(({value}),{target.Length??-1})",target,false);
            }else if(source.Name=="bit"){
                text=$"{F}.ConversionFunctions.BitToString({value})";
            }else if(source.Name is "money" or "smallmoney"){
                return $"{F}.ConversionFunctions.MoneyToString({value},{style}{(sized.Length==0?"":$",\"{source.Name}\"{sized}")})";
            }else if(source.Name=="decimal"){
                return $"{F}.ConversionFunctions.DecimalToString({value},{source.Scale??0}{sized})";
            }else if(source.Name is "float" or "real"){
                return $"{F}.ConversionFunctions.FloatToString({value},{style}{sized})";
            }else if(source.Name=="uniqueidentifier"&&sized.Length>0){
                return $"{F}.ConversionFunctions.GuidToString({value}{sized})";
            }else if(source.Name=="uniqueidentifier"){
                text=$"{F}.ConversionFunctions.GuidToString({value})";
            }else if(SqlTypeRules.IsBinary(source)){
                text=$"{F}.ConversionFunctions.BinaryToString({value},{SqlTypeRules.IsUnicode(target).ToString().ToLowerInvariant()},{Collation(target.Collation)})";
            }else if(SqlTypeRules.IsTemporal(source)){
                text=$"{F}.ConversionFunctions.DateTimeToString({value},{F}.SqlTemporalType.{TemporalType(source)},{style},{source.Scale??7})";
            }else{
                throw new TranslationUnsupportedException("SQLT110",$"{source} から {target} への変換",0,0);
            }
            if(target.Name=="nvarchar"&&target.Length is >0 and var width&&!SqlTypeRules.IsBinary(source)&&!SqlTypeRules.IsTemporal(source)){
                return $"{F}.ConversionFunctions.TruncateUnicode({text},{width})";
            }
            return Fit(text,target,true);
        }
        if(SqlTypeRules.IsInteger(target)){
            var (minimum,maximum)=target.Name switch{
                "tinyint"=>("0","255"),
                "smallint"=>("-32768","32767"),
                "int"=>("-2147483648","2147483647"),
                _=>("-9223372036854775808","9223372036854775807")
            };
            if(SqlTypeRules.IsInteger(source)){
                if(SqlTypeRules.Precedence(source)<=SqlTypeRules.Precedence(target)){
                    return $"({targetClr})({value})";
                }
                return $"({targetClr}){F}.ConversionFunctions.ToInteger(({(source.Name=="bigint"?"decimal":"int")}?)({value}),{minimum},{maximum},\"{target.Name}\")";
            }
            if(SqlTypeRules.IsDecimal(source)){
                if(source.Name is "money" or "smallmoney"){
                    var small=source.Name=="smallmoney"?"true":"false";
                    return $"({targetClr}){F}.ConversionFunctions.MoneyToInteger({value},{minimum},{maximum},\"{target.Name}\",{small})";
                }
                return $"({targetClr}){F}.ConversionFunctions.ToInteger({value},{minimum},{maximum},\"{target.Name}\")";
            }
            if(source.Name is "float" or "real"){
                return $"({targetClr}){F}.ConversionFunctions.ToInteger({value},{minimum},{maximum},\"{target.Name}\")";
            }
            if(source.Name=="bit"){
                return $"({targetClr}){F}.ConversionFunctions.BitToInteger({value})";
            }
            if(SqlTypeRules.IsString(source)){
                if(target.Name=="int"){
                    return $"{F}.ConversionFunctions.StringToInt32({value})";
                }
                return $"({targetClr}){F}.ConversionFunctions.ToInteger((decimal?){F}.ConversionFunctions.StringToInt64({value}),{minimum},{maximum},\"{target.Name}\")";
            }
        }
        if(SqlTypeRules.IsDecimal(target)){
            var (precision,scale)=SqlTypeRules.Shape(target);
            string number;
            if(SqlTypeRules.IsExactNumeric(source)){
                number=$"(decimal?)({value})";
            }else if(source.Name is "float" or "real"){
                number=$"{F}.ConversionFunctions.ToDecimal({value})";
            }else if(source.Name=="bit"){
                number=$"(decimal?){F}.ConversionFunctions.BitToInteger({value})";
            }else if(SqlTypeRules.IsString(source)){
                number=$"{F}.ConversionFunctions.StringToDecimal({value},{scale})";
            }else{
                throw new TranslationUnsupportedException("SQLT110",$"{source} から {target} への変換",0,0);
            }
            if(target.Name is "money" or "smallmoney"){
                var small=target.Name=="smallmoney"?"true":"false";
                return $"{F}.ConversionFunctions.ToMoney({number},{small})";
            }
            return $"{F}.SqlArithmetic.Fit({number},{precision},{scale})";
        }
        if(target.Name is "float" or "real"){
            var cast="(double?)";
            if(target.Name=="real"){
                cast="(float?)";
            }
            if(SqlTypeRules.IsNumeric(source)){
                // 桁の決まった小数の列(FixedDecimal)は、decimal を通さないと double にできない。
                return $"{cast}{(SqlTypeRules.IsDecimal(source)?"(decimal?)":"")}({value})";
            }
            if(source.Name=="bit"){
                return $"{cast}{F}.ConversionFunctions.BitToInteger({value})";
            }
            if(SqlTypeRules.IsString(source)){
                return $"{cast}{F}.ConversionFunctions.StringToDouble({value})";
            }
        }
        if(target.Name=="bit"){
            if(source.Name=="bit"){
                return value;
            }
            if(source.Name is "float" or "real"){
                return $"{F}.ConversionFunctions.ToBit({value})";
            }
            if(SqlTypeRules.IsNumeric(source)){
                return $"{F}.ConversionFunctions.ToBit((decimal?)({value}))";
            }
            if(SqlTypeRules.IsString(source)){
                return $"{F}.ConversionFunctions.StringToBit({value})";
            }
        }
        if(SqlTypeRules.IsTemporal(target)){
            if(SqlTypeRules.IsString(source)){
                // 読めないときのエラーの番号が、datetime と smalldatetime だけ違う。
                var kind=target.Name is "datetime" or "smalldatetime"?$",{F}.SqlTemporalType.{TemporalType(target)}":"";
                return Normalize($"{F}.ConversionFunctions.StringToDateTime({F}.SqlSession.Default,{value},{style}{kind})",target);
            }
            if(SqlTypeRules.IsTemporal(source)){
                return Normalize(value,target);
            }
        }
        if(target.Name=="time"){
            if(SqlTypeRules.IsString(source)){
                return $"{F}.ConversionFunctions.StringToTime({value},{target.Scale??7}{(style>0?","+style.ToString(CultureInfo.InvariantCulture):"")})";
            }
            if(source.Name=="time"){
                return (source.Scale??7)<=(target.Scale??7)?value:$"{F}.SqlTemporal.ToTime({value},{target.Scale??7})";
            }
        }
        if(target.Name=="uniqueidentifier"){
            if(source.Name=="uniqueidentifier"){
                return value;
            }
            if(SqlTypeRules.IsString(source)){
                return $"{F}.ConversionFunctions.StringToGuid({value})";
            }
        }
        if(SqlTypeRules.IsBinary(target)){
            if(SqlTypeRules.IsBinary(source)){
                return value;
            }
            if(SqlTypeRules.IsString(source)){
                return $"{F}.ConversionFunctions.StringToBinary({value},{SqlTypeRules.IsUnicode(source).ToString().ToLowerInvariant()},{Collation(source.Collation)})";
            }
        }
        throw new TranslationUnsupportedException("SQLT110",$"{source} から {target} への変換",0,0);
    }
    // 文字列の型の長さへ。char・nchar は空白で埋める。
    // 空白で埋める関数。char と nchar で分け、書き戻しで元の型が分かるようにする。
    private static string FixedName(SqlTypeDescriptor target)=>target.Name=="nchar"?"FixedUnicode":"FixedAnsi";
    private static string Fit(string text,SqlTypeDescriptor target,bool truncate){
        if(target.Name is "char" or "nchar"&&target.Length is{} fixedLength&&fixedLength>0){
            return $"{F}.ConversionFunctions.{FixedName(target)}({text},{fixedLength})";
        }
        if(truncate&&target.Length is{} length&&length>=0){
            if(target.Name=="varchar"&&length>0){return $"{F}.ConversionFunctions.TruncateAnsi({text},{length})";}
            return $"{F}.ConversionFunctions.Truncate({text},{length})";
        }
        return text;
    }
    // 日付の型の精度へ丸める。
    private static string Normalize(string code,SqlTypeDescriptor type)=>type.Name switch{
        "datetime"=>$"{F}.SqlTemporal.ToDateTime({code})",
        "smalldatetime"=>$"{F}.SqlTemporal.ToSmallDateTime({code})",
        "datetime2"=>$"{F}.SqlTemporal.ToDateTime2({code},{type.Scale??7})",
        "date"=>$"{F}.SqlTemporal.ToDate({code})",
        _=>code
    };
    private static string FitDecimal(string code,SqlTypeDescriptor type){
        if(!SqlTypeRules.IsDecimal(type)){
            return code;
        }
        var (precision,scale)=SqlTypeRules.Shape(type);
        return $"{F}.SqlArithmetic.Fit({code},{precision},{scale})";
    }
    private static string TemporalType(SqlTypeDescriptor type)=>type.Name switch{
        "datetime"=>"DateTime",
        "smalldatetime"=>"SmallDateTime",
        "date"=>"Date",
        _=>"DateTime2"
    };
    internal static string Collation(string? name)=>$"{F}.SqlCollation.Get({CSharpNames.String(name??"SQL_Latin1_General_CP1_CI_AS")})";
    private static string CharLiteral(char value){
        if(value is '\''or '\\'){
            return "'\\"+value+"'";
        }
        return "'"+value+"'";
    }
    // ---- 出力 ----
    /// <summary>ビューの行の列の C# の型(NULL 許容)。date は DateOnly?、real は float?、time は TimeOnly?。</summary>
    public static string OutputType(SqlTypeDescriptor type)=>type.Name switch{
        "date"=>"global::System.DateOnly?",
        "real"=>"float?",
        "hierarchyid"=>"global::Microsoft.SqlServer.Types.SqlHierarchyId?",
        "geometry"=>"global::Microsoft.SqlServer.Types.SqlGeometry?",
        "geography"=>"global::Microsoft.SqlServer.Types.SqlGeography?",
        _=>SqlTypeRules.ClrType(type)
    };
    private string ViewOutput(string code,SqlTypeDescriptor type,bool useClrResultTypes)=>type.Name switch{
        "xml" when useClrResultTypes=>$"global::Seamless.Database.SqlXmlValue.FromText({code})",
        "money" when useClrResultTypes=>$"(global::Seamless.Database.SqlServer.Types.Money?)({code})",
        "smallmoney" when useClrResultTypes=>$"(global::Seamless.Database.SqlServer.Types.SmallMoney?)({code})",
        "hierarchyid"=>$"{F}.SqlServerUdtBinary.Hierarchy({code})",
        "geometry"=>$"{F}.SqlServerUdtBinary.Geometry({code})",
        "geography"=>$"{F}.SqlServerUdtBinary.Geography({code})",
        _=>Output(code,type)
    };
    private string Output(string code,SqlTypeDescriptor type){
        if(type.Name=="real"){return $"(float?)({code})";}
        if(type.Name!="date"){return code;}
        // 日付だけの値は、日付と時刻の形に直さずにそのまま返す。
        const string narrow=F+".SqlTemporal.ToDate(";
        return DateOnlyCode(code.StartsWith(narrow+F+".SqlTemporal.FromDateOnly(",StringComparison.Ordinal)&&code.EndsWith("))",StringComparison.Ordinal)?code[narrow.Length..^1]:code)
            ??$"{F}.SqlTemporal.ToDateOnly({code})";
    }
    // 全体が FromDateOnly(…) なら、かっこの中の DateOnly の式。
    private static string? DateOnlyCode(string code){
        const string call=F+".SqlTemporal.FromDateOnly(";
        if(!code.StartsWith(call,StringComparison.Ordinal)||!code.EndsWith(')')||code.Contains('"')){return null;}
        var depth=1;
        for(var index=call.Length;index<code.Length-1;index++){
            depth+=code[index] switch{'('=>1,')'=>-1,_=>0};
            if(depth==0){return null;}
        }
        return code[call.Length..^1];
    }
}
