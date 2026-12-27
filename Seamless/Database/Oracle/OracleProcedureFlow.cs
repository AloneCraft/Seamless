using System.Collections.Immutable;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

/// <summary>
/// 手続きの文の流れを調べ、同じ結果にならない形を断る。
/// SQL Server は、取引の外の文を1つずつ確定する。Oracle は、手続きの外までエラーが出ると、その呼び出しが書いた行をすべて取り消す。
/// 手続きの中で受け止めたエラーなら、失敗した文だけが取り消され、前の書き込みは SQL Server と同じく残る。
/// </summary>
/// <param name="triggered">書き込むとトリガーが動く表。</param>
/// <param name="numbers">行を足す表のうち、番号の列がある表と、その列の型。</param>
/// <param name="callee">呼び出す手続きの形。手続きを呼べない定義では null。</param>
/// <param name="stops">どのエラーでも取引を確定できなくする設定(XACT_ABORT)を、自分か、呼んだ側が使っているか。</param>
internal sealed partial class OracleProcedureFlow(NativeTypeSource source,NativeExpressionTypes types,OracleTextStates states,IReadOnlySet<(string Schema,string Table)> triggered,IReadOnlyDictionary<string,SqlTypeDescriptor> numbers,
    Func<NativeProcedureCall,OracleProcedureShape>? callee=null,bool stops=false){
    private readonly Dictionary<string,NativeProcedureCursorOpen> cursors=new(StringComparer.Ordinal);
    /// <summary>照合して書く文ごとの、相手の列を型の決まった変数に置き換えた文。</summary>
    internal IReadOnlyDictionary<NativeProcedureMerge,NativeProcedureMerge> Merges{private get;init;}=new Dictionary<NativeProcedureMerge,NativeProcedureMerge>();
    // 中のエラーを受け取る TRY。TRY の外では null。
    private Guard? guard;
    // 繰り返しの1周が終わった所の状態。繰り返しの外では null。
    private State? loop;
    // CATCH で受け取ったエラーが、取引を確定できなくする種類でありうるか。THROW でもう一度起こすときに要る。
    private bool caught;
    // ここまでに分かった、この手続きの形。
    private OracleProcedureShape shape=new();
    private enum Rollback{None,WhenOpen,Always}
    private sealed class Guard(Rollback rollback){
        internal Rollback Rollback=>rollback;
        // 失敗して CATCH へ移るときの状態。取引が開いているときと、開いていないとき。
        internal State? Open{get;set;}
        internal State? Closed{get;set;}
        internal bool Breaks{get;set;}
    }
    /// <param name="Kept">SQL Server では、もう確定した書き込みがある。</param>
    /// <param name="Pending">開いている取引の中に、書き込みがある。</param>
    /// <param name="Depth">開いている取引の数。</param>
    /// <param name="Returned">開いている取引の中で、行を返した。</param>
    /// <param name="Late">返した行の計算が、読むときに失敗しうる。</param>
    /// <param name="Variables">開いている取引の中で、表変数へ書いた。</param>
    /// <param name="Cursors">開いているカーソルの数。</param>
    /// <param name="Early">開いている取引は、最後に開いたカーソルより前に始めた。</param>
    /// <param name="Points">最後に開いたカーソルより後に作った、取り消す場所。</param>
    /// <param name="Marks">開いている取引の中に必ずある、取り消す場所。作った順に並ぶ。</param>
    /// <param name="Broken">受け止めたエラーで、開いている取引を確定できなくなっていることがある。</param>
    /// <param name="Cleared">CATCH の中で、別のエラーを受け止めた。</param>
    /// <param name="Undone">取引の全体を取り消した。取引の中から呼ばれたときにだけ取り消す場合も含む。</param>
    private record struct State(bool Kept,bool Pending,int Depth,bool Returned,bool Late,bool Variables,int Cursors,bool Early,ImmutableHashSet<string>? Points,ImmutableList<string>? Marks,bool Broken,bool Cleared,bool Undone);

    internal static bool IsZero(NativeExpression value)=>value is NativeConstantExpression{Value:null or 0};
    /// <summary>0 でない戻り値を返すことがあるか。</summary>
    internal static bool ReturnsStatus(ImmutableArray<NativeScalarStatement> statements)=>All(statements).Any(static statement=>statement is NativeProcedureExit{Value:{} value}&&!IsZero(value));
    /// <summary>入れ子の中まで、すべての文。</summary>
    internal static IEnumerable<NativeScalarStatement> All(ImmutableArray<NativeScalarStatement> statements)=>statements.SelectMany(static statement=>statement is NativeProcedureLocal local?All([local.Statement]):(statement switch{
        NativeScalarIf branch=>All(branch.WhenTrue).Concat(All(branch.WhenFalse)),
        NativeProcedureWhile loop=>All(loop.Body),
        NativeProcedureCatch guarded=>All(guarded.Body).Concat(All(guarded.Handler)),
        _=>[]
    }).Prepend(statement));
    /// <summary>何もしない印。元の行の番号、次の文が使う WITH、次の文が読む表。</summary>
    internal static bool IsMark(NativeScalarStatement statement)=>statement is NativeProcedurePosition or NativeProcedureWith or NativeScalarIf{Condition:NativeSqlOperator{Operator:NativeProcedureLocal.Reads}};
    // CATCH の最初で、取引の全体を取り消しているか。
    private static Rollback StartsWithRollback(ImmutableArray<NativeScalarStatement> handler)=>handler.FirstOrDefault(static statement=>statement is not NativeProcedurePosition) switch{
        NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}=>Rollback.Always,
        NativeScalarIf{Condition:NativeBinaryExpression{Operator:">" or "!=",Left:NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"TRANCOUNT"}]},Right:NativeConstantExpression{Value:0}},WhenFalse:[]} branch
            when branch.WhenTrue.Where(static statement=>statement is not NativeProcedurePosition).ToArray() is [NativeProcedureTransaction{Action:NativeTransactionAction.Rollback}]=>Rollback.WhenOpen,
        _=>Rollback.None
    };

    /// <summary>同じ結果にならない形を断る。式の型が決まった後に呼ぶ。</summary>
    internal OracleProcedureShape Check(ImmutableArray<NativeScalarStatement> statements){
        var state=new State();
        if(this.Run(statements,0,ref state)){this.End(state);}
        return this.shape;
    }
    /// <summary>どのエラーでも取引を確定できなくする設定(XACT_ABORT)を使っているか。</summary>
    internal static bool Stops(ImmutableArray<NativeScalarStatement> statements)=>All(statements).Any(static statement=>statement is NativeProcedureOption{Setting:NativeProcedureSetting.StopOnError,On:true});
    private void End(State state){
        if(state.Depth!=0){throw new NotSupportedException("取引を開いたまま終わる手続きは、Oracle の形で書けません。");}
        this.shape=this.shape with{Keeps=this.shape.Keeps||state.Kept,Late=this.shape.Late||state.Late,Undoes=this.shape.Undoes||state.Undone};
    }
    // 失敗しうる文に来た。breaks は、取引を確定できなくする種類のエラーが起きうるか。
    private void Fail(State state,bool breaks){
        breaks|=stops;
        if(this.guard is not{} current){
            this.shape=this.shape with{Fails=true,Breaks=this.shape.Breaks||breaks,LeavesOpen=this.shape.LeavesOpen||state.Depth!=0};
            if(state.Kept){throw new NotSupportedException("途中で失敗したとき、前の書き込みが SQL Server では残り、Oracle では消える手続きです。書き込みを1つの取引に入れてください。");}
            return;
        }
        current.Breaks|=breaks;
        if(state.Depth==0){current.Closed=current.Closed is{} closed?Join(closed,state):state;}
        else{
            state=state with{Broken=state.Broken||breaks};
            current.Open=current.Open is{} open?Join(open,state):state;
        }
    }
    // 取引を確定できなくなっているかもしれない所では、SQL Server は書き込みと確定を断る。Oracle は断らない。
    private static void Usable(State state){
        if(state.Broken){throw new NotSupportedException("取引の中のエラーを受け止めた後、取引の全体を取り消さずに続ける手続きは、Oracle の形で書けません。文字からほかの型への変換などの失敗は、SQL Server では取引を確定できなくします。");}
    }
    private static NotSupportedException Invalidated()=>new("取り消すことのある取引の中で行を返す手続きは、Oracle の形で書けません。取り消すと、返した行も読めなくなります。");
    private void Use(State state,NativeExpression expression){if(!this.IsSafe(expression)){this.Fail(state,this.Breaks(expression));}}
    // 続きの文へ進むなら true。
    private bool Run(ImmutableArray<NativeScalarStatement> list,int start,ref State state){
        for(var index=start;index<list.Length;index++){
            if(IsMark(list[index])){continue;}
            if(state.Late&&list[index] is not (NativeProcedureOption or NativeProcedureExit{Value:null or NativeConstantExpression})){
                throw new NotSupportedException("返す行の計算が失敗しうるとき、その後にも文がある手続きは、Oracle の形で書けません。Oracle では、手続きが終わって行を読むときに失敗します。");
            }
            if(!this.Run(list[index],ref state)){return false;}
        }
        return true;
    }
    private bool Run(NativeScalarStatement statement,ref State state){
        switch(statement){
            // 開いている取引の数は、いつも決まっている。
            case NativeScalarIf counted when IsCounted(counted):{
                var depth=state.Depth;
                var chosen=Compared(counted,depth);
                // 取引の中から呼ばれると、数が増える。
                if(Enumerable.Range(1,maximumDepth).Any(more=>Compared(counted,depth+more)!=chosen)){
                    if(StartsWithRollback([counted])==Rollback.WhenOpen){state=state with{Undone=true};}
                    else{this.shape=this.shape with{Counts=true};}
                }
                return this.Run(chosen?counted.WhenTrue:counted.WhenFalse,0,ref state);
            }
            case NativeProcedureOption or NativeProcedureDeclare or NativeProcedureExplicitNumbers:return true;
            case NativeProcedureLocal local:return this.Run(local.Statement,ref state);
            case NativeProcedureWorkTable or NativeProcedureNumberedWorkTable:
                if(this.loop is not null||this.guard is not null){throw new NotSupportedException("繰り返しか TRY の中で作る一時表は、Oracle の形で書けません。手続きの初めで作ってください。");}
                return true;
            case NativeProcedureCursorOpen open:
                this.cursors[open.Name]=open;
                if(!this.IsSafe(open.Rows)){
                    this.Fail(state,true);
                    if(this.guard is not null){throw new NotSupportedException("TRY の中で、計算の失敗しうる行を1行ずつ読む手続きは、Oracle の形で書けません。何行目まで進んでから失敗するかが違います。");}
                }
                state=state with{Cursors=state.Cursors+1,Early=state.Depth!=0,Points=[]};
                return true;
            case NativeProcedureCursorFetch fetch:{
                this.Repeat(state);
                var rows=this.cursors[fetch.Name].Rows;
                // Oracle は、行を読むときに計算する。
                if(!this.IsSafe(rows)||fetch.Targets.Where((target,index)=>!this.Fits(rows.Items[index],types.Variables[target])).Any()){this.Fail(state,this.Breaks(rows)||fetch.Targets.Where((target,index)=>this.Breaks(rows.Items[index],types.Variables[target])).Any());}
                return true;
            }
            case NativeProcedureCursorClose:
                state=state with{Cursors=state.Cursors-1};
                return true;
            case NativeScalarSet assignment:
                this.Use(state,assignment.Value);
                if(!this.Fits(assignment.Value,types.Variables[assignment.Name])){this.Fail(state,this.Breaks(assignment.Value,types.Variables[assignment.Name]));}
                return true;
            case NativeScalarIf branch:{
                this.Use(state,branch.Condition);
                var other=state;
                var first=this.Run(branch.WhenTrue,0,ref state);
                var second=this.Run(branch.WhenFalse,0,ref other);
                if(first&&second){state=Join(state,other);}
                else if(second){state=other;}
                return first||second;
            }
            case NativeProcedureWhile repeated:{
                // 2周目は、1周目の書き込みの後になる。何周しても状態が変わらなくなるまで調べる。
                State before;
                do{
                    before=state;
                    this.Use(state,repeated.Condition);
                    var inner=state;
                    var enclosing=this.loop;
                    this.loop=state;
                    if(this.Run(repeated.Body,0,ref inner)){this.Repeat(inner);}
                    state=this.loop.Value;
                    this.loop=enclosing;
                }while(!Same(before,state));
                return true;
            }
            case NativeProcedureLoopExit:this.Repeat(state);return false;
            case NativeScalarReturn:return false;
            case NativeProcedureExit exit:
                if(exit.Value is{} value){
                    this.Use(state,value);
                    if(!this.Fits(value,SqlTypeRules.Int)){this.Fail(state,this.Breaks(value,SqlTypeRules.Int));}
                }
                this.End(state);
                return false;
            case NativeProcedureTransaction transaction:
                this.shape=this.shape with{Transacts=true,Marks=transaction.Action==NativeTransactionAction.Save?this.shape.Marks.Add(transaction.Savepoint!):this.shape.Marks};
                Run(transaction,ref state);
                return true;
            case NativeProcedureThrow error:
                // RAISE_APPLICATION_ERROR のエラーを受け止めると、Oracle は、外側で受け止めていたエラーを忘れる(ORA-21002)。
                if(error.Number is null&&state.Cleared){throw new NotSupportedException("CATCH の中で別のエラーを受け止めた後に、元のエラーをもう一度起こす手続きは、Oracle の形で書けません。元のエラーが消えていることがあります。");}
                this.Fail(state,error.Number is null?this.caught:new[]{error.Number,error.Message,error.State}.Any(value=>this.Breaks(value!)));
                return false;
            case NativeProcedureCatch guarded:return this.Guarded(guarded,ref state);
            case NativeProcedureResult result:
                // 開いたままの問い合わせの数には、DB の設定で決まる上限がある。
                if(this.loop is not null){throw new NotSupportedException("繰り返しの中で行を返す手続きは、Oracle の形で書けません。返せる結果の数に上限があります。");}
                if(!this.IsSafe(result.Rows)||result.Columns.Where((column,index)=>!this.Fits(result.Rows.Items[index],NativeTypeSource.Parse(column.SqlType))).Any()){
                    if(this.guard is not null){throw new NotSupportedException("TRY の中で、計算の失敗しうる行を返す手続きは、Oracle の形で書けません。手続きが終わって行を読むときに失敗するので、CATCH が動きません。");}
                    state=state with{Late=true};
                }
                state=state with{Returned=state.Returned||state.Depth!=0};
                this.shape=this.shape with{Returns=true};
                return true;
            case NativeProcedurePrint print:this.Use(state,print.Value);return true;
            case NativeProcedureCall call:this.Call(call,callee!(call),ref state);return true;
            case NativeProcedureAssignment assignment:
                if(!this.IsSafe(assignment.Rows)||assignment.Targets.Where((target,index)=>!this.Fits(assignment.Rows.Items[index],types.Variables[target])).Any()){
                    this.Fail(state,this.Breaks(assignment.Rows)||assignment.Targets.Where((target,index)=>this.Breaks(assignment.Rows.Items[index],types.Variables[target])).Any());
                }
                return true;
            case NativeProcedureInsertRows{Schema:"",Table:var name}:
                // SQL Server は、失敗した追加でも番号を使う。
                if(this.guard is not null&&numbers.ContainsKey(name)){throw new NotSupportedException("番号の列がある一時表か表変数へ TRY の中で行を足す手続きは、失敗した後の番号が違うため、Oracle の形で書けません。");}
                return this.WriteWork(statement,name,ref state);
            case NativeProcedureUpdate{Schema:"",Table:var name}:return this.WriteWork(statement,name,ref state);
            case NativeProcedureDelete{Schema:"",Table:var name}:return this.WriteWork(statement,name,ref state);
            case NativeProcedureMerge{Schema:"",Table:var name}:return this.WriteWork(statement,name,ref state);
            case NativeProcedureTruncate{Schema:"",Table:var name}:return this.WriteWork(statement,name,ref state);
            case NativeProcedureInsertRows or NativeProcedureUpdate or NativeProcedureDelete or NativeProcedureMerge:{
                Usable(state);
                var fires=triggered.Contains(statement switch{
                    NativeProcedureInsertRows insert=>(insert.Schema,insert.Table),
                    NativeProcedureUpdate update=>(update.Schema,update.Table),
                    NativeProcedureDelete delete=>(delete.Schema,delete.Table),
                    NativeProcedureMerge merge=>(merge.Schema,merge.Table),
                    _=>throw new InvalidOperationException(statement.GetType().Name)
                });
                // SQL Server は、トリガーが失敗すると取引の全体を取り消す。CATCH が続けると、呼んだ側は、前の書き込みが残っていることに気付けない。
                if(fires&&state.Depth==0&&this.guard is{Rollback:Rollback.None}){throw new NotSupportedException("トリガーのある表へ TRY の中で書き込み、CATCH の最初で取り消さない手続きは、Oracle の形で書けません。");}
                this.Fail(state,fires||this.Breaks(statement));
                this.shape=this.shape with{Writes=true,Fires=this.shape.Fires||fires};
                state=state.Depth==0?state with{Kept=true}:state with{Pending=true};
                return true;
            }
            // 書く側が先に断る。
            default:throw new InvalidOperationException(statement.GetType().Name);
        }
    }
    // 別の手続きを呼ぶ文に来た。呼ばれる手続きだけの問題は、その手続きを書くときに、取引の外から呼んだとして調べてある。
    private void Call(NativeProcedureCall call,OracleProcedureShape target,ref State state){
        var given=call.Arguments.Select((argument,index)=>argument.Name is{} name?target.Parameters.First(parameter=>parameter.Name.Equals(name.TrimStart('@'),StringComparison.OrdinalIgnoreCase)).Type:target.Parameters[index].Type).ToArray();
        foreach(var (argument,type) in call.Arguments.Zip(given)){
            this.Use(state,argument.Value);
            if(!this.Fits(argument.Value,type)){this.Fail(state,this.Breaks(argument.Value,type));}
        }
        if(state.Depth!=0){
            // 中の確定は何もせず、中の取り消しは、呼んだ側の取引まで全部を取り消す。
            if(target.Undoes){throw new NotSupportedException("取引を取り消してから普通に終わることのある手続きを、取引の中から呼ぶ手続きは、Oracle の形で書けません。SQL Server では、呼んだ側の取引まで取り消します。 "+call.Name);}
            if(target.Counts){throw new NotSupportedException("開いている取引の数で動きが変わる手続きを、取引の中から呼ぶ手続きは、Oracle の形で書けません。 "+call.Name);}
            if(target is{Transacts:true,Fails:true}&&this.guard is not null and not{Rollback:Rollback.WhenOpen}){
                throw new NotSupportedException("取引を使う手続きを、取引の中の TRY から呼ぶ手続きは、CATCH の最初で、@@TRANCOUNT を調べてから取り消す形だけ、Oracle の形で書けます。 "+call.Name);
            }
            if(target.Dooms){throw new NotSupportedException("中でエラーを受け止めて続ける手続きを、取引の中から呼ぶ手続きは、Oracle の形で書けません。文字からほかの型への変換などの失敗は、SQL Server では取引を確定できなくします。 "+call.Name);}
        }
        if(this.guard is not null){
            if(target.LeavesOpen&&state.Depth==0){throw new NotSupportedException("取引を開いたまま失敗しうる手続きを、TRY の中で呼ぶ手続きは、Oracle の形で書けません。SQL Server では開いたまま残ります。 "+call.Name);}
            if(target.Late){throw new NotSupportedException("計算の失敗しうる行を返す手続きを、TRY の中で呼ぶ手続きは、Oracle の形で書けません。手続きが終わって行を読むときに失敗するので、CATCH が動きません。 "+call.Name);}
            if(target.Fires&&state.Depth==0&&this.guard.Rollback==Rollback.None){throw new NotSupportedException("トリガーのある表へ書き込む手続きを TRY の中で呼び、CATCH の最初で取り消さない手続きは、Oracle の形で書けません。 "+call.Name);}
        }
        if(target.Returns&&this.loop is not null){throw new NotSupportedException("行を返す手続きを、繰り返しの中で呼ぶ手続きは、Oracle の形で書けません。返せる結果の数に上限があります。 "+call.Name);}
        Usable(state);
        // 同じ名前の場所を呼んだ先が作ると、Oracle では前の場所が消える。
        if(state.Marks?.FirstOrDefault(target.Marks.Contains) is{} mark){throw new NotSupportedException("取り消す場所と同じ名前の場所を作る手続きを呼ぶ手続きは、Oracle の形で書けません。 "+call.Name+" "+mark);}
        // 途中で失敗したときも、呼んだ先が書いた行と返した行は、開いている取引に残る。
        if(state.Depth!=0){state=state with{Pending=state.Pending||target.Writes,Returned=state.Returned||target.Returns};}
        if(target.Fails){
            this.Fail(state,target.Breaks);
            this.shape=this.shape with{LeavesOpen=this.shape.LeavesOpen||target.LeavesOpen};
        }
        this.shape=this.shape with{Returns=this.shape.Returns||target.Returns,Writes=this.shape.Writes||target.Writes,Catches=this.shape.Catches||target.Catches,Dooms=this.shape.Dooms||target.Dooms,
            Fires=this.shape.Fires||target.Fires,Transacts=this.shape.Transacts||target.Transacts,Counts=this.shape.Counts||target.Counts,Marks=this.shape.Marks.Union(target.Marks)};
        state=state with{Kept=state.Kept||state.Depth==0&&target.Keeps,Late=target.Late,Cleared=state.Cleared||target.Catches,Undone=state.Undone||target.Undoes};
        // 受け取った値が変数に入らなければ、呼んだ後の失敗になる。
        foreach(var (argument,type) in call.Arguments.Zip(given)){
            if(argument is{IsOutput:true,Value:NativeParameterExpression variable}){this.Receive(type,variable.Name,state);}
        }
        if(call.Status is{} status){this.Receive(target.ReturnsStatus?SqlTypeRules.Int:new("tinyint"),status,state);}
    }
    private void Receive(SqlTypeDescriptor from,string variable,State state){
        var to=types.Variables[variable];
        if(!this.Fits(from,to)){this.Fail(state,Parses(from,to));}
    }
    // 手続きの中だけの表へ書く文に来た。手続きが失敗すれば読めなくなるので、確定した書き込みには数えない。
    private bool WriteWork(NativeScalarStatement statement,string name,ref State state){
        var variable=name.StartsWith('@');
        if(!variable){Usable(state);}
        this.Fail(state,this.Breaks(statement));
        if(variable&&state.Depth!=0){state=state with{Variables=true};}
        return true;
    }
    private static NotSupportedException Kept()=>new("取り消すことのある取引の中で表変数へ書く手続きは、SQL Server では行が残り、Oracle では消えるため書けません。");
    private static void Run(NativeProcedureTransaction transaction,ref State state){
        switch(transaction.Action){
            case NativeTransactionAction.Begin:
                if(state.Depth!=0){throw new NotSupportedException("取引の中で、もう一度取引を始める手続きは、Oracle の形で書けません。");}
                state=state with{Depth=1,Pending=false,Early=false,Points=[],Marks=[]};
                return;
            case NativeTransactionAction.Commit:
                if(state.Depth!=1){throw Unmatched();}
                Usable(state);
                state=state with{Depth=0,Kept=state.Kept||state.Pending,Pending=false,Returned=false,Variables=false};
                return;
            case NativeTransactionAction.Save:
                if(state.Depth!=1){throw Unmatched();}
                Usable(state);
                state=state with{Points=(state.Points??[]).Add(transaction.Savepoint!),Marks=(state.Marks??[]).Remove(transaction.Savepoint!).Add(transaction.Savepoint!)};
                return;
            case NativeTransactionAction.RollbackToSavepoint:
                if(state.Depth!=1){throw Unmatched();}
                Usable(state);
                // 前の取引で作った同じ名前の場所が残っていると、Oracle はそこまで取り消す。
                var place=state.Marks?.IndexOf(transaction.Savepoint!)??-1;
                if(place<0){throw new NotSupportedException("取り消す場所を、まだ作っていないことのある手続きは、Oracle の形で書けません。 "+transaction.Savepoint);}
                if(state.Returned){throw Invalidated();}
                if(state.Variables){throw Kept();}
                state=state with{Marks=state.Marks!.GetRange(0,place+1)};
                if(state.Cursors!=0&&state.Points?.Contains(transaction.Savepoint!)!=true){throw Closed();}
                return;
            default:
                if(state.Depth!=1){throw Unmatched();}
                if(state.Returned){throw Invalidated();}
                if(state.Variables){throw Kept();}
                if(state.Cursors!=0&&state.Early){throw Closed();}
                state=state with{Depth=0,Pending=false,Broken=false,Undone=true};
                return;
        }
        static NotSupportedException Closed()=>new("行を1行ずつ読む繰り返しの中で、繰り返しより前に始めた取引を取り消す手続きは、Oracle の形で書けません。続きの行を読めなくなります。");
        static NotSupportedException Unmatched()=>new("始めた取引と、確定か取り消しをする取引が対応しない手続きは、Oracle の形で書けません。");
    }
    private void Repeat(State state)=>this.loop=Join(this.loop!.Value,state);
    private static State Join(State left,State right)=>left.Depth==right.Depth
        ?new(left.Kept||right.Kept,left.Pending||right.Pending,left.Depth,left.Returned||right.Returned,left.Late||right.Late,left.Variables||right.Variables,Math.Max(left.Cursors,right.Cursors),left.Early||right.Early,
            left.Points?.Intersect(right.Points??[]),Common(left.Marks??[],right.Marks??[]),left.Broken||right.Broken,left.Cleared||right.Cleared,left.Undone||right.Undone)
        :throw new NotSupportedException("場合によって取引を開いたり閉じたりする手続きは、Oracle の形で書けません。");
    // どちらの道でも作ってある場所。道によって順番が違うと、片方へ取り消したときに、もう片方が残るかどうかが決まらない。
    private static ImmutableList<string> Common(ImmutableList<string> left,ImmutableList<string> right){
        var both=left.RemoveAll(mark=>!right.Contains(mark));
        return both.SequenceEqual(right.RemoveAll(mark=>!left.Contains(mark)))?both:[];
    }
    private static bool Same(State left,State right)=>left with{Points=null,Marks=null}==right with{Points=null,Marks=null}
        &&(left.Points??[]).SetEquals(right.Points??[])&&(left.Marks??[]).SequenceEqual(right.Marks??[]);
    // SQL Server が、手続きの呼び出しを重ねられる数。
    private const int maximumDepth=32;
    /// <summary>開いている取引の数を、定数と比べる IF か。</summary>
    internal static bool IsCounted(NativeScalarIf branch)=>branch.Condition is NativeBinaryExpression{Operator:"==" or "!=" or ">" or ">=" or "<" or "<=",
        Left:NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"TRANCOUNT"}]},Right:NativeConstantExpression{Value:int}};
    private static bool Compared(NativeScalarIf branch,int depth){
        var condition=(NativeBinaryExpression)branch.Condition;
        var count=(int)((NativeConstantExpression)condition.Right).Value!;
        return condition.Operator switch{"=="=>depth==count,"!="=>depth!=count,">"=>depth>count,">="=>depth>=count,"<"=>depth<count,_=>depth<=count};
    }
    private bool Guarded(NativeProcedureCatch guarded,ref State state){
        var enclosing=this.guard;
        var current=this.guard=new(StartsWithRollback(guarded.Handler));
        var inner=state;
        var completes=this.Run(guarded.Body,0,ref inner);
        this.guard=enclosing;
        if(current is{Closed:not null,Rollback:Rollback.Always}){throw new NotSupportedException("取引が始まっていないときにも CATCH で取り消す手続きは、Oracle の形で書けません。@@TRANCOUNT を調べてから取り消してください。");}
        State? after=completes?inner:null;
        var raised=this.caught;
        this.caught=current.Breaks;
        if(current.Open is not null||current.Closed is not null){this.shape=this.shape with{Catches=true};}
        // 取引の中から呼ばれたとき、取り消さずに続けると、SQL Server では書き込みと確定ができない。
        var continues=All(guarded.Handler).Any(static statement=>statement is NativeProcedureInsertRows or NativeProcedureUpdate or NativeProcedureDelete or NativeProcedureMerge or NativeProcedureTruncate or NativeProcedureCall or NativeProcedureTransaction);
        // 失敗しない TRY の CATCH は動かない。
        foreach(var failed in new[]{current.Open,current.Closed}){
            if(failed is not{} handled){continue;}
            // TRY の中の繰り返しは、もう終わっている。
            handled=handled with{Cursors=state.Cursors,Cleared=false};
            var ended=!this.Run(guarded.Handler,0,ref handled);
            if(current is{Breaks:true,Rollback:Rollback.None}&&(continues||!ended)){this.shape=this.shape with{Dooms=true};}
            if(ended){continue;}
            if(after is{} other&&other.Depth!=handled.Depth){throw new NotSupportedException("TRY の中で始めた取引を、CATCH で終わらせない手続きは、Oracle の形で書けません。SQL Server では開いたまま残ります。");}
            handled=handled with{Cleared=true};
            after=after is{} joined?Join(joined,handled):handled;
        }
        this.caught=raised;
        if(after is not{} next){return false;}
        state=next;
        return true;
    }

    // ---- 失敗しない式 ----
    private bool IsSafe(NativeProcedureRows rows)=>rows.Items.All(this.IsSafe)&&this.IsSafe(rows.Source);
    /// <summary>どんな行でもエラーにならない問い合わせ。</summary>
    internal bool IsSafe(NativeQuery query)=>query is{RecursiveCte:null,SystemTimeAsOf:null}&&query.Stages.All(stage=>stage switch{
        NativeFilter filter=>this.IsSafe(filter.Predicate),
        NativeSelect select=>select.Columns.All(column=>this.IsSafe(column.Expression)),
        NativeOrder order=>this.IsSafe(order.Ordering.Expression),
        NativeTake=>true,
        _=>false
    });
    /// <summary>どんな値でもエラーにならない式。分からない式は、失敗しうると見なす。</summary>
    private bool IsSafe(NativeExpression expression)=>expression switch{
        NativeConstantExpression or NativeParameterExpression or NativeColumnExpression=>true,
        NativeUnaryExpression{Operator:"!"} not=>this.IsSafe(not.Operand),
        NativeLocalExpression local=>this.IsSafe(local.Expression),
        _ when ReadsIdentity(expression)=>true,
        NativeBinaryExpression{Operator:"&&" or "||"} both=>this.IsSafe(both.Left)&&this.IsSafe(both.Right),
        // 文字と数を比べると、文字を数に変換する所で失敗しうる。長い文字どうしは、比べられずにエラーになることがある。
        NativeBinaryExpression binary=>this.IsSafe(binary.Left)&&this.IsSafe(binary.Right)&&types.Find(binary.Left) is{} left&&types.Find(binary.Right) is{} right
            &&(SqlTypeRules.IsString(left)==SqlTypeRules.IsString(right)||SqlTypeRules.IsNull(left)||SqlTypeRules.IsNull(right))&&!(states.Get(binary.Left).Long&&states.Get(binary.Right).Long),
        NativeSqlConversion{Style:null} conversion=>this.IsSafe(conversion.Operand)&&types.Find(conversion.Operand) is not null&&types.Find(conversion) is{} to&&this.Fits(conversion.Operand,to),
        // 番号が決まらずに止まるのは、SQL Server では起きないエラー。CATCH も受け止めない。
        NativeSqlOperator{Operator:"GlobalVariable" or "ErrorNumber" or "ErrorState" or "ErrorMessage"}=>true,
        NativeSqlOperator{Operator:"IsNull"} missing=>missing.Operands.All(this.IsSafe),
        // 文字どうしをつなぐ。長すぎて止まるのは、SQL Server では起きないエラー。CATCH も受け止めない。
        NativeSqlOperator{Operator:"Concat"} joined=>joined.Operands.All(operand=>this.IsSafe(operand)&&types.Find(operand) is{} type&&(SqlTypeRules.IsString(type)||SqlTypeRules.IsNull(type))),
        _=>false
    };
    private static bool ReadsIdentity(NativeExpression expression)=>expression is NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"IDENTITY"}]}
        or NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"SCOPE_IDENTITY"}]}
        // 番号は整数なので、丸めても変わらない。
        ||expression is NativeSqlOperator{Operator:"Round",Operands:[var rounded,..]}&&ReadsIdentity(rounded);
    // 最後に付けた番号の型は decimal(38,0) でも、値は番号の列の型に入っている。
    private bool Fits(NativeExpression value,SqlTypeDescriptor to)=>ReadsIdentity(value)?numbers.Values.All(type=>this.Fits(type,to)):this.Fits(types.Get(value),to);
    // from の値が、必ず to に入るか。
    private bool Fits(SqlTypeDescriptor from,SqlTypeDescriptor to){
        if(SqlTypeRules.IsNull(from)){return true;}
        if(SqlTypeRules.IsString(from)&&SqlTypeRules.IsString(to)){
            // varchar に無い文字は、実行したときのエラーになる。
            return (SqlTypeRules.IsUnicode(to)||!SqlTypeRules.IsUnicode(from))&&from.Length is>0&&from.Length<=OracleWriter.Capacity(to);
        }
        if(from.Name==to.Name&&from.Name!="decimal"){return !SqlTypeRules.IsBinary(from)&&(from.Scale??7)<=(to.Scale??7);}
        return Digits(from) is{} digits&&Digits(to) is{} limit&&digits<=limit||to.Name=="decimal"&&(from.Name=="decimal"?Whole(from)<=Whole(to)&&from.Scale<=to.Scale:Places(from)<=Whole(to));

        static int? Digits(SqlTypeDescriptor type)=>type.Name switch{"bit"=>0,"tinyint"=>1,"smallint"=>2,"int"=>3,"bigint"=>4,_=>null};
        static int? Places(SqlTypeDescriptor type)=>type.Name switch{"bit"=>1,"tinyint"=>3,"smallint"=>5,"int"=>10,"bigint"=>19,_=>null};
        static int Whole(SqlTypeDescriptor type)=>(type.Precision??18)-(type.Scale??0);
    }
}
