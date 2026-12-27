using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

/// <summary>
/// Oracle で NULL になる値の、元の意味。Oracle は、長さ0の文字とバイト列を NULL として扱う。
/// </summary>
/// <param name="Null">元の値が NULL になりうる。</param>
/// <param name="Empty">元の値が空の文字列(長さ0のバイト列)になりえて、Oracle では NULL になる。</param>
/// <param name="Large">CLOB か BLOB。長さ0の値を、NULL と別に持てる。</param>
/// <param name="Long">大文字と小文字などを区別しない比べ方で、比べる値が途中で切られるほど長くなりうる。表の列は、表の CHECK で防ぐので、当てはまらない。</param>
/// <param name="Solid">長い文字(Large)が、空の文字列にならないと分かっている。短い文字に直しても、NULL にならない。</param>
internal readonly record struct OracleTextState(bool Null,bool Empty,bool Large=false,bool Long=false,bool Solid=false){
    /// <summary>NULL を見ても、元が NULL か空かが分からない。</summary>
    internal bool IsAmbiguous=>this.Null&&this.Empty;
    /// <summary>空の文字列にならないと分かっているか。</summary>
    internal bool IsSolid=>this.Large?this.Solid:!this.Empty;
}

/// <summary>
/// 意味の並びの式ごとに、Oracle の NULL が何を表すかを求める。
/// filled は、空の文字列を持たない列。
/// 列は、C# の型で決まる。NULL を許さない列の NULL は空の文字列。NULL を許す列に空の文字列がある表は、行を書く前に断るので、NULL は NULL。
/// </summary>
internal sealed class OracleTextStates(NativeTypeSource source,NativeExpressionTypes types,IReadOnlySet<(string Schema,string Table,string Column)>? filled=null){
    private static readonly OracleTextState Missing=new(true,false);
    private readonly Dictionary<NativeExpression,OracleTextState> states=new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object,Dictionary<string,OracleTextState>> rows=new(ReferenceEqualityComparer.Instance);
    private readonly List<Dictionary<string,OracleTextState>> outer=[];
    private HashSet<NativeScalarFunction> calling=[];
    private Dictionary<string,OracleTextState> row=[];
    // まとめた結果の中か。まとまりには必ず行があるので、集めた値が「行が無いための NULL」にならない。
    private bool grouped;
    internal Dictionary<string,OracleTextState> Parameters{get;}=new(StringComparer.OrdinalIgnoreCase);

    /// <summary>手続きの呼び出しが値を入れる変数と、その値の意味。</summary>
    internal Func<NativeProcedureCall,IEnumerable<(string Name,OracleTextState State)>>? Received{get;set;}

    internal static OracleTextState Parameter(NativeParameter parameter)=>parameter.ClrType is "System.String" or "System.Byte[]"?new(parameter.IsNullable,!parameter.IsNullable,Long:true):Missing;
    internal OracleTextState Get(NativeExpression expression)=>this.states.TryGetValue(expression,out var state)?state:this.Of(expression);
    internal IReadOnlyDictionary<string,OracleTextState> Before(NativeQueryStage stage)=>this.rows.GetValueOrDefault(stage)??[];
    internal IReadOnlyDictionary<string,OracleTextState> After(NativeQuery query)=>this.rows.GetValueOrDefault(query)??[];
    /// <summary>2つのどちらかの値。片方が長い文字なら、書く側はもう片方も長い文字にし、空の文字列を長さ0で持つ。</summary>
    internal static OracleTextState Either(OracleTextState left,OracleTextState right)=>new(left.Null||right.Null,!left.Large&&!right.Large&&(left.Empty||right.Empty),left.Large||right.Large,left.Long||right.Long,(left.Large||right.Large)&&left.IsSolid&&right.IsSolid);
    private static bool HoldsText(SqlTypeDescriptor? type)=>type is not null&&(SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type));
    private OracleTextState Column(NativeTable table,NativeColumn column){
        var type=source.Column(table.Schema,table.Name,column);
        if(!HoldsText(type)){return new(column.IsNullable,false);}
        var large=OracleWriter.IsLarge(type!);
        // キーの列に空の文字列がある表は、行を書く前に断る。長さの決まった文字は、空白で埋めて持つ。
        var never=large||filled?.Contains((table.Schema,table.Name,column.Name))==true||type!.Name is "char" or "nchar" or "binary"
            // 手続きの中だけの表は、行を先に調べられない。キーの列にも空の文字列が入りうる。
            ||table.Schema.Length!=0&&table.PrimaryKey.Contains(column.Name)
            ||source.Catalog?.Schemas.FirstOrDefault(schema=>schema.Name==table.Schema)?.Tables.Any(item=>item.Name==table.Name)==true&&source.IsUnique(table.Schema,table.Name,column.Name);
        return new(column.IsNullable,!column.IsNullable&&!never,large);
    }

    // ---- 問い合わせ ----
    internal Dictionary<string,OracleTextState> Query(NativeQuery query){
        var enclosing=(this.row,this.grouped);
        try{
            this.grouped=false;
            if(query.RecursiveCte is{} cte){this.Recursion(cte,[..cte.Columns.Select(types.Query(cte.Anchor).GetValueOrDefault)]);}
            this.row=query.Singleton is not null?new(StringComparer.Ordinal){["Value"]=default}
                :!query.RecursiveSourceColumns.IsDefault?query.RecursiveSourceColumns.ToDictionary(static name=>name,this.recursive.GetValueOrDefault,StringComparer.Ordinal)
                :query.Table is{} table?this.Columns(table):[];
            foreach(var stage in query.Stages){this.Stage(stage);}
            return this.rows[query]=query.VisibleResultColumns is{} count&&count<this.row.Count?this.row.Take(count).ToDictionary(StringComparer.Ordinal):this.row;
        }finally{(this.row,this.grouped)=enclosing;}
    }
    // 再帰の問い合わせの、前の段の行の列。
    private Dictionary<string,OracleTextState> recursive=[];
    /// <summary>再帰の問い合わせの列の意味を、始まりの行と次の段の行から集める。次の段は自分の列を読むので、変わらなくなるまで繰り返す。</summary>
    internal void Recursion(NativeRecursiveCte cte,IReadOnlyList<SqlTypeDescriptor?> kinds){
        var known=Held(this.Query(cte.Anchor));
        while(true){
            this.recursive=known;
            var next=Held(this.Query(cte.Step));
            var merged=known.ToDictionary(static pair=>pair.Key,pair=>Either(pair.Value,next[pair.Key]),StringComparer.Ordinal);
            if(merged.All(pair=>pair.Value==known[pair.Key])){return;}
            known=merged;
        }
        Dictionary<string,OracleTextState> Held(Dictionary<string,OracleTextState> values)=>cte.Columns.Select((name,index)=>KeyValuePair.Create(name,kinds[index] is{} type?OracleTextStates.Held(values[name],type):values[name])).ToDictionary(StringComparer.Ordinal);
    }
    /// <summary>問い合わせの行を1行ずつ使う式。</summary>
    internal void Rows(NativeQuery query,IEnumerable<NativeExpression> items)=>this.Row(this.Query(query),items);
    /// <summary>1行を使う式。</summary>
    internal void Row(Dictionary<string,OracleTextState> values,IEnumerable<NativeExpression> items){
        var enclosing=(this.row,this.grouped);
        (this.row,this.grouped)=(values,false);
        try{foreach(var item in items){_=this.Of(item);}}finally{(this.row,this.grouped)=enclosing;}
    }
    /// <summary>表の列。</summary>
    internal Dictionary<string,OracleTextState> Columns(NativeTable table)=>table.Columns.ToDictionary(static column=>column.Name,column=>table is{Schema:"",Name:OracleWriter.Recursive}?this.recursive.GetValueOrDefault(column.Name):this.Column(table,column),StringComparer.Ordinal);
    private void Stage(NativeQueryStage stage){
        // 同じ段の実体が2か所にあり、行が違えば、どちらの意味もありうる。
        this.rows[stage]=this.rows.TryGetValue(stage,out var known)
            ?this.row.ToDictionary(static pair=>pair.Key,pair=>known.TryGetValue(pair.Key,out var other)?Either(pair.Value,other):pair.Value,StringComparer.Ordinal):this.row;
        switch(stage){
            case NativeFilter filter:_=this.Of(filter.Predicate);break;
            case NativeSelect select:{
                var result=new Dictionary<string,OracleTextState>(StringComparer.Ordinal);
                foreach(var column in select.Columns){result[column.Name]=this.Of(column.Expression);}
                (this.row,this.grouped)=(result,false);
                break;
            }
            case NativeOrder order:_=this.Of(order.Ordering.Expression);break;
            case NativeLimit limit:
                _=this.Of(limit.Count);
                foreach(var key in limit.Order){_=this.Of(key.Expression);}
                break;
            case NativeGroup group:
                foreach(var key in group.Keys){
                    var state=this.Of(key);
                    // 小計の行では、キーが NULL になる。
                    if(group.Rollup){this.states[key]=state with{Null=true};}
                }
                this.grouped=!group.Keys.IsEmpty&&!group.Rollup;
                if(group.Rollup){this.row=this.row.ToDictionary(static pair=>pair.Key,static pair=>pair.Value with{Null=true},StringComparer.Ordinal);}
                break;
            case NativeAggregate aggregate:
                this.row=new(StringComparer.Ordinal){["Value"]=aggregate.Expression is{} value?this.Of(value) with{Null=true}:Missing};
                break;
            case NativeJoin join:{
                var left=this.row;
                foreach(var key in join.Keys){_=this.Of(key.Left);}
                var right=this.Query(join.Right);
                this.row=right;
                foreach(var key in join.Keys){_=this.Of(key.Right);}
                this.row=Joined(left,right);
                if(join.On is{} on){_=this.Of(on);}
                // 相手の行が無ければ、右側の列はどれも NULL になる。
                if(join.IsLeft){this.row=Joined(left,right.ToDictionary(static pair=>pair.Key,static pair=>pair.Value with{Null=true},StringComparer.Ordinal));}
                break;
            }
            case NativeSetOperation set:{
                var right=this.Query(set.Right);
                this.row=this.row.ToDictionary(static pair=>pair.Key,pair=>right.TryGetValue(pair.Key,out var other)&&set.Operator!="Except"?Either(pair.Value,other):pair.Value,StringComparer.Ordinal);
                break;
            }
            case NativeXmlApply:this.row=[];break;
        }
        static Dictionary<string,OracleTextState> Joined(Dictionary<string,OracleTextState> left,Dictionary<string,OracleTextState> right)=>
            left.Select(static pair=>KeyValuePair.Create("Item1."+pair.Key,pair.Value)).Concat(right.Select(static pair=>KeyValuePair.Create("Item2."+pair.Key,pair.Value))).ToDictionary(StringComparer.Ordinal);
    }

    // ---- 式 ----
    private OracleTextState Of(NativeExpression expression){
        var state=this.Compute(expression);
        // 型の長さが短ければ、どんな値でも切られない。
        if(state.Long&&types.Find(expression) is{Length:>0 and<=OracleCollation.SafeLength}){state=state with{Long=false};}
        if(this.states.TryGetValue(expression,out var known)){state=Either(state,known);}
        return this.states[expression]=state;
    }
    private OracleTextState Compute(NativeExpression expression){
        switch(expression){
            case NativeColumnExpression column:
                return (column.OuterDepth==0?this.row:column.OuterDepth<=this.outer.Count?this.outer[^column.OuterDepth]:[]).GetValueOrDefault(column.Name,Missing);
            case NativeParameterExpression parameter:return this.Parameters.GetValueOrDefault(parameter.Name,Missing);
            case NativeConstantExpression constant:return new(constant.Value is null,constant.Value is ""||constant.Value is byte[]{Length:0},Long:constant.Value is string{Length:>OracleCollation.SafeLength});
            case NativeUnaryExpression unary:return this.Of(unary.Operand) with{Empty=false};
            case NativeBinaryExpression binary:
                _=this.Of(binary.Left);
                _=this.Of(binary.Right);
                return Missing;
            case NativeGroupedAggregate aggregate:{
                if(aggregate.Operand is null){return default;}
                var state=this.Of(aggregate.Operand);
                return aggregate.Function is "COUNT" or "COUNT_BIG"?default:aggregate.Function is "MIN" or "MAX"?state with{Null=state.Null||!this.grouped}:Missing;
            }
            case NativeWindowFunction window:{
                var values=window.Operands.Select(this.Of).ToArray();
                foreach(var key in window.Partition.Concat(window.Order.Select(static key=>key.Expression))){_=this.Of(key);}
                return window.Function switch{
                    "LAG" or "LEAD"=>Either(values[0],values[1]),
                    "MIN" or "MAX"=>values[0] with{Null=true},
                    "SUM" or "AVG"=>Missing,
                    _=>default
                };
            }
            case NativeSqlConversion conversion:{
                var state=this.Of(conversion.Operand);
                var to=NativeTypeSource.Parse(conversion.Type);
                if(!HoldsText(to)){return state with{Empty=false,Large=false};}
                if(to.Name is "char" or "nchar" or "binary"){return state with{Empty=false,Large=false};}
                // 長さの決まった文字は後ろの空白も持つので、変換しても空にならない。
                return state.Large&&!OracleWriter.IsLarge(to)?Shortened(state):state;
            }
            case NativeScalarQuery scalar:
                this.outer.Add(this.row);
                try{return this.Query(scalar.Query).Values.FirstOrDefault(Missing) with{Null=true};}finally{this.outer.RemoveAt(this.outer.Count-1);}
            case NativeScalarCall call:
                foreach(var argument in call.Arguments){_=this.Of(argument);}
                return source.Function(call.Schema,call.Name) is{} function?this.Function(function):Missing;
            case NativeSqlOperator operation:return this.Operator(operation);
            case NativeLocalExpression local:return this.Of(local.Expression);
            default:return Missing;
        }
    }
    /// <summary>関数の戻り値。</summary>
    internal OracleTextState Function(NativeScalarFunction function){
        var type=NativeTypeSource.Parse(function.ReturnSqlType);
        // 自分を呼ぶ関数の途中では決まらない。文字を返すときは、どちらの意味もありうるとする。
        if(!this.calling.Add(function)){return new(true,HoldsText(type));}
        // 関数の中の引数と変数は、呼ぶ側の物と別である。
        var inside=new OracleTextStates(source,new(source),filled){calling=this.calling};
        try{return inside.Returned(function,type);}finally{this.calling.Remove(function);}
    }
    private OracleTextState Returned(NativeScalarFunction function,SqlTypeDescriptor type){
        foreach(var parameter in function.Parameters){
            types.Variables[parameter.Name]=OracleWriter.ParameterType(parameter);
            this.Parameters[parameter.Name]=Parameter(parameter);
        }
        var statements=Steps(function);
        this.Variables(statements,function.Result);
        // 途中の RETURN と、最後の RETURN の、どの値も返りうる。
        return Held(OracleProcedureFlow.All(statements).OfType<NativeScalarReturn>().Select(static exit=>exit.Value).Append(function.Result).Select(value=>{
            _=types.Of(value);
            return this.Of(value);
        }).Aggregate(Either),type);
    }
    /// <summary>長い文字を短い文字に直した値。空の文字列は NULL になる。</summary>
    internal static OracleTextState Shortened(OracleTextState state)=>new(state.Null,!state.Solid,Long:true);
    /// <summary>型 type の変数や戻り値に入れた後の意味。</summary>
    internal static OracleTextState Held(OracleTextState state,SqlTypeDescriptor type){
        if(OracleWriter.IsLarge(type)&&SqlTypeRules.IsString(type)){return new(state.Null,false,Large:true,Long:true,state.IsSolid);}
        if(state.Large){state=Shortened(state);}
        // 長さの決まった文字は、空白で埋めて持つ。
        if(!HoldsText(type)||type.Name is "char" or "nchar" or "binary"){state=state with{Empty=false};}
        return type.Length is>0 and<=OracleCollation.SafeLength?state with{Long=false}:state;
    }
    // ---- 変数 ----
    /// <summary>変数に入りうる値を、すべての代入から集める。値は別の変数からも来るので、変わらなくなるまで繰り返す。</summary>
    /// <param name="last">文の後に計算する値。</param>
    internal void Variables(ImmutableArray<NativeScalarStatement> statements,NativeExpression? last=null){
        // 長さの決まっていない変数は、長い文字(CLOB)の値が入るときだけ、長い文字にする。短い文字なら、比べることもできる。
        // 式の型は1度しか決められないので、入る値を別の実体で先に調べる。長い文字にした変数から、別の変数へも入る。
        var wide=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(OracleProcedureFlow.All(statements).OfType<NativeProcedureDeclare>().Any(static declaration=>IsOpen(NativeTypeSource.Parse(declaration.SqlType)))){
            int known;
            do{
                known=wide.Count;
                var trial=new NativeExpressionTypes(source);
                foreach(var (name,type) in types.Variables){trial.Variables[name]=type;}
                var inside=new OracleTextStates(source,trial,filled){calling=this.calling,Received=this.Received};
                foreach(var (name,state) in this.Parameters){inside.Parameters[name]=state;}
                wide.UnionWith(inside.Assigned(statements,last,wide));
            }while(wide.Count!=known);
        }
        _=this.Assigned(statements,last,wide);
    }
    private static bool IsOpen(SqlTypeDescriptor type)=>type.Name is "nvarchar" or "varchar"&&type.Length is not>0;
    // 長い文字の値が入る、長さの決まっていない変数を返す。
    private HashSet<string> Assigned(ImmutableArray<NativeScalarStatement> statements,NativeExpression? last,HashSet<string> wide){
        var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all=OracleProcedureFlow.All(statements).ToArray();
        foreach(var declaration in all.OfType<NativeProcedureDeclare>()){
            var type=NativeTypeSource.Parse(declaration.SqlType);
            types.Variables[declaration.Name]=type=wide.Contains(declaration.Name)?OracleWriter.Widened(type):type;
            // まだ値を入れていない変数は NULL で、空の文字列ではない。
            var large=SqlTypeRules.IsString(type)&&OracleWriter.IsLarge(type);
            this.Parameters[declaration.Name]=new(OracleInitialValues.AreRead(statements,declaration.Name,last),false,Large:large,Solid:large);
        }
        var cursors=new Dictionary<string,ImmutableArray<NativeExpression>>(StringComparer.Ordinal);
        bool changed;
        do{
            changed=false;
            foreach(var statement in all){
                switch(statement){
                    case NativeProcedureCursorOpen open:
                        types.Rows(open.Rows.Source,open.Rows.Items);
                        this.Rows(open.Rows.Source,open.Rows.Items);
                        cursors[open.Name]=open.Rows.Items;
                        break;
                    case NativeProcedureCursorFetch fetch:
                        for(var index=0;index<fetch.Targets.Length;index++){Add(fetch.Targets[index],cursors[fetch.Name][index]);}
                        break;
                    case NativeScalarSet assignment:
                        _=types.Of(assignment.Value);
                        this.Row([],[assignment.Value]);
                        Add(assignment.Name,assignment.Value);
                        break;
                    case NativeProcedureAssignment assignment:
                        types.Rows(assignment.Rows.Source,assignment.Rows.Items);
                        this.Rows(assignment.Rows.Source,assignment.Rows.Items);
                        for(var index=0;index<assignment.Targets.Length;index++){Add(assignment.Targets[index],assignment.Rows.Items[index]);}
                        break;
                    case NativeProcedureCall call:
                        foreach(var (name,state) in this.Received!(call)){Join(name,state);}
                        break;
                }
            }
        }while(changed);
        return found;

        void Add(string name,NativeExpression value){
            var type=types.Variables[name];
            if(this.Get(value).Large&&IsOpen(type)&&all.OfType<NativeProcedureDeclare>().Any(item=>item.Name.Equals(name,StringComparison.OrdinalIgnoreCase))){found.Add(name);}
            Join(name,this.Get(value));
        }
        void Join(string name,OracleTextState state){
            state=Held(state,types.Variables[name]);
            var known=this.Parameters[name];
            var joined=Either(known,state);
            if(joined!=known){(this.Parameters[name],changed)=(joined,true);}
        }
    }
    /// <summary>関数の文を、手続きの文と同じ並びに直す。</summary>
    internal static ImmutableArray<NativeScalarStatement> Steps(NativeScalarFunction function){
        return [..function.Statements.SelectMany(Parts)];

        static IEnumerable<NativeScalarStatement> Parts(NativeScalarStatement statement)=>statement switch{
            NativeScalarDeclare declaration=>[new NativeProcedureDeclare(declaration.Name,declaration.SqlType),new NativeScalarSet(declaration.Name,declaration.Initial)],
            NativeScalarSelectAssignment{Query.Stages:[..,NativeSelect select]} assignment=>[new NativeProcedureAssignment(
                new(assignment.Query,[..select.Columns.Select(static column=>new NativeColumnExpression(column.Name))]),assignment.Targets)],
            NativeProcedureWhile loop=>[loop with{Body=[..loop.Body.SelectMany(Parts)]}],
            NativeScalarIf branch=>[branch with{WhenTrue=[..branch.WhenTrue.SelectMany(Parts)],WhenFalse=[..branch.WhenFalse.SelectMany(Parts)]}],
            _=>[statement]
        };
    }
    private OracleTextState Operator(NativeSqlOperator operation){
        var name=operation.Operator;
        var operands=operation.Operands.Select(this.Of).ToArray();
        if(name=="Function"&&operation.Operands[0] is NativeConstantExpression{Value:string function}){
            name=function;
            operands=operands[1..];
        }
        var expressions=name==operation.Operator?operation.Operands:operation.Operands[1..];
        var first=operands.Length>0?operands[0]:Missing;
        var any=operands.Any(static state=>state.Null);
        switch(name.ToUpperInvariant()){
            // 空白だけの文字は、空になる。
            case "LTRIM" or "RTRIM" or "TRIM":return first with{Empty=!first.Large,Solid=false};
            case "UPPER" or "LOWER":return first;
            case "COLLATE" or "GROUPCOLLATION":return first;
            // 先頭から取り出すなら、空でない値からは空にならない。
            case "SUBSTRING":return new(any,!first.Large&&(first.Empty||Whole(expressions[1]) is not 1||Whole(expressions[2]) is not>0),first.Large,first.Long&&Whole(expressions[2]) is not<=OracleCollation.SafeLength);
            case "LEFT" or "RIGHT":return new(any,!first.Large&&(first.Empty||Whole(expressions[1]) is not>0),first.Large,first.Long&&Whole(expressions[1]) is not<=OracleCollation.SafeLength);
            case "REPLICATE":return new(any||Whole(expressions[1]) is not>=0,!first.Large&&(first.Empty||Whole(expressions[1]) is not>0),first.Large,Long:true);
            case "SPACE":return new(any,Whole(expressions[0]) is not>0,Long:true);
            case "REPLACE":return new(any,!first.Large&&(first.Empty||operands[2].Empty||operands[2].Large),first.Large,Long:true);
            case "CONCAT" when operation.Operator=="Concat":return new(any,operands.All(static state=>state.Empty),operands.Any(static state=>state.Large),Long:true,operands.Any(static state=>state.Large)&&operands.Any(static state=>!state.Null&&state.IsSolid));
            case "CONCAT" or "CONCATSTRINGS":return new(false,operands.All(static state=>!state.Large&&(state.Null||state.Empty)),operands.Any(static state=>state.Large),Long:true,operands.Any(static state=>state.Large)&&operands.Any(static state=>!state.Null&&state.IsSolid));
            case "CASE":{
                var result=Either(operands[1],operands[2]);
                // 「式 != "" ? 式 : null」と「式 == "" ? null : 式」の式は、空を返さない。
                return result with{Empty=!result.Large&&(operands[1].Empty&&!this.ExcludesEmpty(operation.Operands[0],operation.Operands[1],true)||operands[2].Empty&&!this.ExcludesEmpty(operation.Operands[0],operation.Operands[2],false))};
            }
            case "INTEGERSWITCH":return operands.Where((_,index)=>index%2==1||index==operands.Length-1).Aggregate(Either);
            case "COALESCE" or "ISNULLVALUE" or "NONNULLLITERAL":return Either(first,operands[1]) with{Null=first.Null&&operands[1].Null};
            // 空の文は、読む所で止める。
            case "ERRORMESSAGE":return new(false,false,Long:true);
            case "ISNULL" or "EXISTS" or "BOOLEANVALUE" or "GROUPING" or "GETDATE" or "GETUTCDATE" or "SYSDATETIME" or "SYSUTCDATETIME":return default;
            // 残りは、どれかの引数が NULL なら NULL になる計算。文字を返す物は、書く側が知っている形だけ。
            default:return new(any||name is "SQRT" or "NULLIF",false);
        }
    }
    /// <summary>整数の定数の値。定数でなければ null。</summary>
    internal static long? Whole(NativeExpression expression)=>expression is NativeConstantExpression{Value:(byte or short or int or long) and var value}?Convert.ToInt64(value,global::System.Globalization.CultureInfo.InvariantCulture)
        :expression is NativeUnaryExpression{Operator:"-",Operand:NativeConstantExpression operand}?-Whole(operand):null;
    /// <summary>条件が holds のとき、値が空の文字列でないと分かるか。</summary>
    private bool ExcludesEmpty(NativeExpression condition,NativeExpression value,bool holds)=>condition switch{
        NativeUnaryExpression{Operator:"!"} not=>this.ExcludesEmpty(not.Operand,value,!holds),
        NativeBinaryExpression{Operator:"&&" or "||"} both=>both.Operator=="&&"==holds?this.ExcludesEmpty(both.Left,value,holds)||this.ExcludesEmpty(both.Right,value,holds)
            :this.ExcludesEmpty(both.Left,value,holds)&&this.ExcludesEmpty(both.Right,value,holds),
        NativeBinaryExpression{Operator:"!=",Right:NativeConstantExpression{Value:""}} different=>holds&&(Same(different.Left,value)||Ends(different,value)),
        NativeBinaryExpression{Operator:"!=",Left:NativeConstantExpression{Value:""}} different=>holds&&Same(different.Right,value),
        NativeBinaryExpression{Operator:"==",Right:NativeConstantExpression{Value:""}} equal=>!holds&&(Same(equal.Left,value)||Ends(equal,value)),
        _=>false
    };
    /// <summary>「式 == "" ? null : 式」の式。Oracle では、空の文字列は NULL なので、式だけで同じ意味になる。空白だけの文字なども "" と等しくなる比べ方は、当てはまらない。</summary>
    internal NativeExpression? NullIfEmpty(NativeSqlOperator operation)=>operation is{Operator:"Case",Operands:[NativeBinaryExpression{Operator:"==",Right:NativeConstantExpression{Value:""}} equal,NativeConstantExpression{Value:null},var value]}
        &&(equal.OrdinalText||equal.Text is{} text&&(!text.IgnoresTrailingSpaces||Ends(equal,value))&&types.Find(value) is{} type&&SqlTypeRules.IsString(type)&&type.Name is not("char" or "nchar")&&SqlCollation.Get(text.Collation??type.Collation??source.DefaultCollation).IsBinary)
        &&!this.Get(value).Large&&(Same(equal.Left,value)||Ends(equal,value))?value:null;
    // 後ろの空白を無視する比べ方で比べた式の、後ろの空白を取った値か。
    private static bool Ends(NativeBinaryExpression compared,NativeExpression value)=>compared.Text is{IgnoresTrailingSpaces:true}
        &&value is NativeSqlOperator{Operator:"RTrim",Operands.Length:1} or NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"RTRIM"},_]}&&Same(compared.Left,((NativeSqlOperator)value).Operands[^1]);
    // 同じ形の式か。並びの入れ物は中身で比べないので、文字にして比べる。
    private static bool Same(NativeExpression left,NativeExpression right)=>ReferenceEquals(left,right)||Text(left)==Text(right);
    private static string Text(NativeExpression expression)=>expression switch{
        NativeColumnExpression column=>"列 "+column.OuterDepth+" "+column.Name,
        NativeParameterExpression parameter=>"引数 "+parameter.Name,
        NativeConstantExpression constant=>FormattableString.Invariant($"定数 {constant.Value?.GetType()} {(constant.Value as string)?.Length} {constant.Value}"),
        NativeSqlConversion conversion=>"変換 "+conversion.Type+" "+conversion.Style+"("+Text(conversion.Operand)+")",
        NativeUnaryExpression unary=>unary.Operator+"("+Text(unary.Operand)+")",
        NativeBinaryExpression{Text:null,SqlCollation:null} binary=>"("+Text(binary.Left)+")"+binary.Operator+" "+binary.OrdinalText+"("+Text(binary.Right)+")",
        NativeSqlOperator operation=>operation.Operator+"("+string.Join("|",operation.Operands.Select(Text))+")",
        _=>Guid.NewGuid().ToString()
    };
    /// <summary>式の型が文字かバイト列か。</summary>
    internal bool IsText(NativeExpression expression)=>HoldsText(types.Find(expression));
}
