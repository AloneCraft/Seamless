using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

/// <summary>書いた手続きの形。呼び出す側が、呼び方と、同じ結果になるかを決めるのに使う。</summary>
internal sealed record OracleProcedureShape{
    /// <summary>引数の型。宣言の順に並ぶ。</summary>
    internal ImmutableArray<(string Name,SqlTypeDescriptor Type)> Parameters{get;init;}=[];
    /// <summary>出力引数の値の意味。</summary>
    internal IReadOnlyDictionary<string,OracleTextState> Outputs{get;init;}=new Dictionary<string,OracleTextState>();
    /// <summary>0 でない戻り値を返すことがあるか。</summary>
    internal bool ReturnsStatus{get;init;}
    /// <summary>行を返すことがあるか。</summary>
    internal bool Returns{get;init;}
    /// <summary>返した行の計算が、読むときに失敗しうるか。</summary>
    internal bool Late{get;init;}
    /// <summary>表へ書き込むことがあるか。</summary>
    internal bool Writes{get;init;}
    /// <summary>取引の外から呼ぶと、終わったときに確定した書き込みが残ることがあるか。</summary>
    internal bool Keeps{get;init;}
    /// <summary>エラーを外へ出すことがあるか。</summary>
    internal bool Fails{get;init;}
    /// <summary>外へ出すエラーが、取引を確定できなくする種類でありうるか。</summary>
    internal bool Breaks{get;init;}
    /// <summary>自分で始めた取引を開いたまま、エラーを外へ出すことがあるか。</summary>
    internal bool LeavesOpen{get;init;}
    /// <summary>中でエラーを受け止めることがあるか。</summary>
    internal bool Catches{get;init;}
    /// <summary>取引を確定できなくする種類のエラーを、中で受け止め、取り消さずに続けることがあるか。</summary>
    internal bool Dooms{get;init;}
    /// <summary>トリガーのある表へ書き込むか。</summary>
    internal bool Fires{get;init;}
    /// <summary>取引を使うか。</summary>
    internal bool Transacts{get;init;}
    /// <summary>取引の全体を取り消してから、エラーを出さずに終わることがあるか。取引の中から呼ばれると、呼んだ側の取引まで取り消す。</summary>
    internal bool Undoes{get;init;}
    /// <summary>開いている取引の数で動きが変わるか。</summary>
    internal bool Counts{get;init;}
    /// <summary>作ることのある、取り消す場所の名前。</summary>
    internal ImmutableHashSet<string> Marks{get;init;}=[];
    /// <summary>手続きの呼び出しの深さ。呼ばない手続きは0。</summary>
    internal int Height{get;init;}
}

// 別の手続きの呼び出しと PRINT を書く。
// 呼んだ先のエラーを受け止めたとき、失敗した文より前の書き込みが残り、出力引数が変わらないのは、SQL Server と同じ。
internal sealed partial class OracleWriter{
    // DBMS_OUTPUT が、呼ぶ側の決めた上限を超えたときの番号。
    private const int outputFull=-20000;
    /// <summary>書き出さない物の名前。</summary>
    internal IReadOnlySet<string> Excluded{private get;init;}=new HashSet<string>();
    /// <summary>書いた手続きの形。</summary>
    private OracleProcedureShape shape=new();
    // この手続きを呼んでいる途中の手続き。
    private ImmutableArray<NativeQueryDefinition> callers=[];
    // どのエラーでも取引を確定できなくする設定(XACT_ABORT)を、呼んだ側が使っているか。呼ばれた手続きにも効く。
    private bool inheritsStop;
    // 書いている手続きか、呼んだ側が、その設定を使っているか。
    private bool stopsOnError;
    private readonly Dictionary<NativeQueryDefinition,OracleProcedureShape> callees=[];
    // 開いている取引の数を、取り消すかどうかを決めるほかに読んだ回数。
    private int countReads;
    // 引数、戻り値、出す文を持つ変数の数。
    private int passed;

    private NativeQueryDefinition Target(NativeProcedureCall call)=>source.Procedure(call.Schema,call.Name)??throw new NotSupportedException("呼び出す手続きの宣言が見つかりません。 "+call.Schema+"."+call.Name);
    private OracleProcedureShape Callee(NativeProcedureCall call){
        var target=this.Target(call);
        if(this.callees.TryGetValue(target,out var known)){return known;}
        var name=target.Schema+"."+target.Name;
        if(this.Excluded.Contains(name)){throw new NotSupportedException("呼び出す手続き "+name+" を、書き出しません。");}
        // 手続きの中だけの表を、呼び出しごとに分けられない。
        if(this.callers.Contains(target)){throw new NotSupportedException("自分か、互いを呼び合う手続きは、まだ Oracle の形で書けません。 "+name);}
        var writer=new OracleWriter(source,filled,owners){Triggered=this.Triggered,UniqueIndexes=this.UniqueIndexes,Excluded=this.Excluded,callers=this.callers.Add(target),inheritsStop=this.stopsOnError};
        try{_=writer.Routine(target,writer.SelectOf(target));}
        catch(NotSupportedException error){throw new NotSupportedException("呼び出す手続き "+name+" を書き出せません。 "+error.Message);}
        return this.callees[target]=writer.shape;
    }
    // 呼び出しが値を入れる変数と、その値の意味。
    private IEnumerable<(string Name,OracleTextState State)> Received(NativeProcedureCall call){
        var outputs=this.Callee(call).Outputs;
        foreach(var (parameter,argument) in this.Given(call)){
            if(argument is{IsOutput:true,Value:NativeParameterExpression variable}){yield return (variable.Name,outputs[parameter.Name]);}
        }
        if(call.Status is{} status){yield return (status,default);}
    }
    // 宣言の順の引数と、渡す値。省いた引数の値は null。
    private (NativeParameter Parameter,NativeProcedureArgument? Argument)[] Given(NativeProcedureCall call){
        var target=this.Target(call);
        var given=new Dictionary<string,NativeProcedureArgument>(StringComparer.OrdinalIgnoreCase);
        for(var index=0;index<call.Arguments.Length;index++){
            var name=call.Arguments[index].Name?.TrimStart('@')??target.Parameters.ElementAtOrDefault(index)?.Name;
            if(name is null||!target.Parameters.Any(parameter=>parameter.Name.Equals(name,StringComparison.OrdinalIgnoreCase))||!given.TryAdd(name,call.Arguments[index])){
                throw new NotSupportedException("呼び出す手続きの引数と合いません。 "+target.Name+" "+name);
            }
        }
        if(target.Parameters.FirstOrDefault(parameter=>!parameter.IsOutput&&given.GetValueOrDefault(parameter.Name)?.IsOutput==true) is{} input){
            throw new NotSupportedException("出力でない引数から、値を受け取ろうとしています。 "+target.Name+" "+input.Name);
        }
        return [..target.Parameters.Select(parameter=>(parameter,given.GetValueOrDefault(parameter.Name)))];
    }
    private void Execute(NativeProcedureCall call){
        var (target,called)=(this.Target(call),this.Callee(call));
        var (items,received)=(new List<string>(),new List<(NativeParameterExpression From,string To)>());
        foreach(var (parameter,argument) in this.Given(call)){
            if(argument is null){
                // 省いた引数は、宣言の既定値になる。
                if(parameter.IsOutput||parameter.DefaultValue is null){throw new NotSupportedException("呼び出しに、省けない引数がありません。 "+target.Name+" "+parameter.Name);}
                continue;
            }
            var type=ParameterType(parameter);
            var variable=this.Pass(type,parameter.IsOutput?called.Outputs[parameter.Name]:default);
            this.Line("SELECT "+this.Passed(target,parameter,argument.Value,type)+" INTO "+this.Parameter(variable.Name)+" FROM dual;");
            items.Add(this.Quote(parameter.Name)+"=>"+this.Parameter(variable.Name));
            if(argument is{IsOutput:true,Value:NativeParameterExpression output}){received.Add((variable,output.Name));}
        }
        NativeExpression returned=new NativeConstantExpression(0);
        if(called.ReturnsStatus){
            var variable=this.Pass(SqlTypeRules.Int,default);
            items.Add(status+"=>"+this.Parameter(variable.Name));
            returned=variable;
        }
        this.Line(this.Relation(target.Schema,target.Name)+(items.Count==0?"":"("+string.Join(",",items)+")")+";");
        foreach(var (from,to) in received){Receive(from,to);}
        if(call.Status is{} result){Receive(returned,result);}

        void Receive(NativeExpression from,string to)=>this.Line("SELECT "+this.Value(from,this.types.Variables[to])+" INTO "+this.Parameter(to)+" FROM dual;");
    }
    // 値を1つ持つ、新しい変数。
    private NativeParameterExpression Pass(SqlTypeDescriptor type,OracleTextState state){
        var name=FormattableString.Invariant($"@@pass{++this.passed}");
        (this.types.Variables[name],this.states.Parameters[name],this.parameters[name])=(type,state,this.Quote(name));
        this.Declare(this.Quote(name)+" "+VariableType(type)+";");
        return new(name);
    }
    // 引数に渡す値。呼んだ先は、宣言だけを見て、NULL が何を表すかを決める。
    private string Passed(NativeQueryDefinition target,NativeParameter parameter,NativeExpression value,SqlTypeDescriptor type){
        var text=this.Value(value,type);
        var state=this.states.Get(value);
        if(!SqlTypeRules.IsString(type)&&!SqlTypeRules.IsBinary(type)){return text;}
        if(state.Large&&type.Length is not>0){throw new NotSupportedException("長い文字(CLOB)は、長さの決まっていない引数へ渡せません。 "+target.Name+" "+parameter.Name);}
        state=OracleTextStates.Held(state,type);
        var expected=OracleTextStates.Parameter(parameter);
        if(state.Empty&&!expected.Empty){throw new NotSupportedException("空の文字列になりうる値は、NULL を許す引数へ渡せません。呼んだ先では NULL になります。 "+target.Name+" "+parameter.Name);}
        if(state.Null&&!expected.Null){throw new NotSupportedException("NULL になりうる値は、NULL を許さない引数へ渡せません。呼んだ先では空の文字列になります。 "+target.Name+" "+parameter.Name);}
        return text;
    }
    // 呼んだ先の文も含む、すべての文。
    private IEnumerable<NativeScalarStatement> Reached(ImmutableArray<NativeScalarStatement> statements)=>OracleProcedureFlow.All(statements).SelectMany(statement=>
        statement is NativeProcedureCall call?this.Target(call).ProcedureStatements is{IsDefault:false} called?this.Reached(called):[]:[statement]);

    // ---- PRINT ----
    // 文は、手続きが終わった後に、呼んだ側が DBMS_OUTPUT から読む。取り消しても残るのは、SQL Server と同じ。
    private void Print(NativeExpression value){
        _=this.types.Of(value);
        this.states.Row([],[value]);
        var from=this.types.Get(value);
        var national=SqlTypeRules.IsString(from)&&!SqlTypeRules.IsNull(from)&&SqlTypeRules.IsUnicode(from);
        var type=new SqlTypeDescriptor(national?"nvarchar":"varchar",-1,null,null,from.Collation);
        if(this.states.Get(value).Large){type=Widened(type);}
        var variable=this.Pass(type,default);
        this.Line("SELECT "+this.Value(value,type)+" INTO "+this.Parameter(variable.Name)+" FROM dual;");
        var text=this.Parameter(variable.Name);
        // SQL Server は、nvarchar なら4000文字、varchar なら8000文字で切る。空の文は、空白1つになる。
        if(IsLarge(type)){text="DBMS_LOB.SUBSTR("+text+","+(national?4000:8000).ToString(CultureInfo.InvariantCulture)+",1)";}
        this.Line("DBMS_OUTPUT.PUT_LINE(NVL("+text+",' '));");
    }
}
