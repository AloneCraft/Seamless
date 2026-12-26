using System.Collections.Immutable;
using System.Globalization;

namespace Seamless.Database.Oracle;

/// <summary>PL/SQL の手続きを、同じ動きになる T-SQL へ直す。</summary>
internal sealed partial class OracleReader{
    // 元の DB のエラーの番号に、T-SQL の THROW が使える 50000 を足した番号。
    private const int errors=50000;
    private const int noData=1403,tooMany=1422,wrongValue=6502,ownException=6510,noCase=6592;
    private static readonly object longText=new();
    private static readonly object message=new();
    private static readonly object rowCount=new();
    private static readonly object counted=new();
    // 訳す時に足す、CASE に当てはまらないときのエラー。
    private sealed record Unmatched:OraclePlStatement;
    // PL/SQL の手続きを訳しているか。関数と違い、エラーを出す文を書ける。
    private bool raising;
    // 全体を1つの取引にするか。
    private bool atomic;
    // SQL%ROWCOUNT を、どこかで読むか。
    private bool counts;
    // 今の所の SQL%ROWCOUNT が、式からは決まらないか。
    private bool uncounted;
    // エラーを受け止める所の中にいる深さ。
    private int guards;
    // 受け止めた例外を、RAISE でもう一度起こせるか。
    private bool caught;
    // 今の所を囲む、エラーの受け止め。その中の BEGIN … EXCEPTION の中も含む。
    private CaughtError? handling;
    // 名前の無い所では null。
    private ImmutableStack<string?> loops=[];
    // 行を返した、カーソルの引数。
    private ImmutableHashSet<string> opened=[];
    private ImmutableDictionary<string,(int? Number,int State)> exceptions=ImmutableDictionary<string,(int?,int)>.Empty;
    private ImmutableDictionary<string,(OracleCursor Cursor,ImmutableDictionary<string,Slot> Names)> cursors=ImmutableDictionary<string,(OracleCursor,ImmutableDictionary<string,Slot>)>.Empty;
    // カーソルの変数。true なら、呼んだ側へ返す引数である。
    private ImmutableDictionary<string,bool> cursorVariables=ImmutableDictionary<string,bool>.Empty;
    private readonly Dictionary<object,List<object>> pieces=new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<OracleBlock,int> firstStates=new(ReferenceEqualityComparer.Instance);
    // 何度訳しても桁が増え続ける変数の、決めた形。
    private readonly Dictionary<string,OracleValue> settled=new(StringComparer.Ordinal);

    /// <summary>手続きを、CREATE から始まる T-SQL にする。</summary>
    internal (string Definition,OracleSignature Signature) Procedure(string name,string text,OracleArgument[] parameters){
        var source=OracleSyntaxTree.Procedure(text);
        if(source.Parameters.Length!=parameters.Length){throw Refuse("引数の数が、目録と違います。");}
        this.raising=true;
        var all=Within([source.Body]).ToArray();
        var signature=new OracleSignature(name,[],Null){
            Parts=source.Parameters,
            Writes=all.Any(this.Writes),
            Commits=all.Any(statement=>statement is OracleTransaction{Kind:"COMMIT" or "ROLLBACK"}||statement is OracleCallStatement call&&this.Called(call)?.Commits==true),
            Raises=all.Any(statement=>statement is OracleBlock{Exceptions:{} own}&&own.Any(static item=>item.Number is null)||statement is OracleCallStatement call&&this.Called(call)?.Raises==true)
        };
        // 書き込みが最後の1つだけなら、その文だけで、全部が残るか、全部が消える。
        this.atomic=signature.Writes&&!(all.Count(this.Writes)==1&&source.Body is{Handlers:[],Statements:[..,var last]}&&this.Writes(last)&&last is not OracleTransaction);
        if(all.OfType<OracleCallStatement>().Any(call=>this.Called(call)?.Commits==true)&&this.atomic){throw Refuse("取引を確定する手続きを、書き込みのある手続きから呼んでいます。元の DB では、呼んだ側の書き込みまで確定します。");}
        var start=ImmutableDictionary<string,Slot>.Empty;
        var entry=ImmutableDictionary<string,OracleValue>.Empty;
        var slots=new Slot?[parameters.Length];
        var prologue=new List<string>();
        for(var index=0;index<parameters.Length;index++){
            var (parameter,mode)=(parameters[index],source.Parameters[index].Mode);
            if(parameter.Type.Name=="REF CURSOR"){
                if(mode!="OUT"){throw Refuse($"カーソルの引数 {parameter.Name} は、OUT だけを変換できます。");}
                this.cursorVariables=this.cursorVariables.Add(parameter.Name,true);
                this.Notes["RESULT_ROWS"]="カーソルの引数の代わりに、結果の行をそのまま返します。引数の数が減ります。";
                continue;
            }
            Slot slot;
            if(mode=="IN"){
                (slot,var shape)=this.Received(parameter);
                entry=entry.Add(slot.Sql,shape);
            }else{
                // 引数の型に書いた桁と長さは、元の DB では働かない。
                slot=new(parameter.Name,Variable(parameter.Name),parameter.Type.Name switch{"NUMBER"=>new("NUMBER",22),"VARCHAR2" or "NVARCHAR2"=>new(parameter.Type.Name),_=>parameter.Type});
                var shape=Declared(parameter.Type) with{Bytes=null};
                if(shape.Kind is OracleKind.Double or OracleKind.Bytes or OracleKind.Zoned){throw Refuse($"引数 {parameter.Name} の型 {parameter.Type} は、まだ変換できません。");}
                if(mode=="OUT"){prologue.Add($"SET {slot.Sql}=NULL;");}
                else{
                    this.Digits(parameter,shape);
                    if(shape.Kind==OracleKind.Text){prologue.Add($"SET {slot.Sql}=NULLIF({slot.Sql},N'');");}
                    entry=entry.Add(slot.Sql,shape);
                    if(IsOpen(slot.Type)){this.widest.Add(slot.Sql,shape);}
                }
            }
            if(!this.taken.Add(slot.Sql)){throw Refuse($"大文字と小文字だけが違う名前の引数 {parameter.Name} があります。");}
            slots[index]=slot;
            start=start.Add(Key(parameter.Name),slot).Add(Key(name,parameter.Name),slot);
        }
        var body=source.Body with{Label=name};
        for(var pass=0;;pass++){
            if(pass==12){throw Refuse("桁を書かない変数の桁が、決まりません。型に桁を書いてください。");}
            var (before,counting)=(this.widest.ToDictionary(),this.counts);
            (this.lines,this.state,this.names)=(new(),entry,start);
            (this.uncounted,this.opened)=(false,[]);
            this.declared.Clear();
            if(this.counts){this.names=this.names.Add(Key("SQL%"),this.New(rowCount,"@seamless_count",new("PLS_INTEGER")));}
            foreach(var line in prologue){this.Line(line);}
            if(this.atomic){
                this.Notes["CALLER_TRANSACTION"]="この手続きが失敗すると、呼んだ側が先に始めた取引も、全部取り消します。元の DB は、この手続きの書き込みだけを取り消します。";
                this.Line("BEGIN TRANSACTION;");
                this.Line("BEGIN TRY");
            }
            var reached=this.Run([body]);
            if(this.atomic){
                if(reached){this.Line("COMMIT TRANSACTION;");}
                this.Line("END TRY");
                this.Line("BEGIN CATCH");
                this.Line("IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;");
                this.Line("THROW;");
                this.Line("END CATCH");
            }
            var moving=this.widest.Where(item=>before.GetValueOrDefault(item.Key)!=item.Value).Select(static item=>item.Key).ToArray();
            if(moving.Length==0&&counting==this.counts&&before.Count==this.widest.Count){break;}
            // 何度訳しても桁が増えるのは、繰り返しの中で計算し続ける変数である。
            foreach(var sql in moving){
                var shape=this.widest[sql];
                if(pass<4&&(pass==0||shape.Precision<=18||shape.Kind!=OracleKind.Number)){continue;}
                if(shape.FromUnsized){this.widest[sql]=Unsized(shape.Scale==0);}
                else if(shape.Kind==OracleKind.Number&&!shape.IsUnsized){
                    this.settled[sql]=this.widest[sql]=Number("",Math.Min(digits,18+shape.Scale),shape.Scale);
                    this.Notes["NUMBER_LIMIT"]="繰り返しの中で計算する、桁を書かない数の変数は、整数18桁までにします。超えるとエラーになります。";
                }else if(shape.Kind==OracleKind.Text){this.settled[sql]=this.widest[sql]=shape with{Length=null,Bytes=null};}
            }
        }
        var shapes=slots.Select((slot,index)=>slot is null?Null:slot.Parameter?entry[slot.Sql] with{Sql="",Open=null}:this.Final(slot) is var final&&final.Kind==OracleKind.Null?binary:final with{Sql="",NotNull=false}).ToArray();
        var text_=this.lines.ToString();
        var declarations=string.Concat(this.declared.Values.Select(slot=>$"DECLARE {slot.Sql} {(this.Final(slot) is{Kind:not OracleKind.Null} type?type.TypeText:"int")};\n"));
        var listed=Enumerable.Range(0,slots.Length).Where(index=>slots[index] is not null).Select(index=>{
            var given=source.Parameters[index].Default is{} value?Default(value):null;
            if(given is null&&source.Parameters[index].Default is not null){this.Notes["PARAMETER_DEFAULT"]="引数の既定値のうち、決まった値でない物は取り込みません。呼ぶときは、その引数を渡してください。";}
            else if(given is not null){this.Notes["PARAMETER_DEFAULT_CALL"]="既定値のある引数を省けるのは、C# から呼ぶときだけです。SQL の接続から呼ぶときは、すべて渡してください。";}
            return $"{slots[index]!.Sql} {shapes[index].TypeText}{(given is null?"":"="+given)}{(source.Parameters[index].Mode=="IN"?"":" OUTPUT")}";
        });
        return ($"CREATE PROCEDURE [dbo].{Quote(name)}{(slots.All(static slot=>slot is null)?"":"("+string.Join(",",listed)+")")} AS\nBEGIN\nSET NOCOUNT ON;\n{declarations}{text_}END",signature with{Parameters=shapes});
    }
    /// <summary>引数の既定値に書ける、決まった値。</summary>
    private static string? Default(OracleExpression value)=>value switch{
        OracleLiteral{Kind:OracleLiteralKind.Null}=>"NULL",
        OracleLiteral{Kind:OracleLiteralKind.Number} number when decimal.TryParse(number.Text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var parsed)=>Fixed(parsed).Constant!.Value.ToString(CultureInfo.InvariantCulture),
        OracleLiteral{Kind:OracleLiteralKind.Text} word=>Literal(word.Text),
        OracleMinus{Operand:OracleLiteral{Kind:OracleLiteralKind.Number} number}=>"-"+Default(number),
        OracleName{Parts:["TRUE"]}=>"1",
        OracleName{Parts:["FALSE"]}=>"0",
        _=>null
    };
    private OracleSignature? Called(OracleCallStatement call)=>call.Name.Length==1||call.Name.Length==2&&call.Name[0]==context.Owner?context.Procedure(call.Name[^1]):null;
    private bool Writes(OraclePlStatement statement)=>statement is OracleInsert or OracleUpdate or OracleDelete or OracleTransaction||statement is OracleCallStatement call&&this.Called(call)?.Writes==true;
    /// <summary>入れ子の中まで、全部の文。</summary>
    private static IEnumerable<OraclePlStatement> Within(IEnumerable<OraclePlStatement> statements)=>statements.SelectMany(static statement=>Within(statement switch{
        OracleBlock block=>[..block.Statements,..block.Handlers.SelectMany(static handler=>handler.Statements)],
        OracleIf branch=>[..branch.Branches.SelectMany(static item=>item.Statements),..branch.Else??[]],
        OracleChoice choice=>[..choice.Branches.SelectMany(static item=>item.Statements),..choice.Else??[]],
        OracleLoop loop=>loop.Statements,
        _=>Array.Empty<OraclePlStatement>()
    }).Prepend(statement));

    // ---- 文 ----
    /// <returns>次の文へ進むか。</returns>
    private bool Run(OraclePlStatement[] statements){
        for(var index=0;index<statements.Length;index++){
            if(statements[index] is OracleOpen open){
                index+=this.Open(open,statements[(index+1)..]);
                continue;
            }
            // 必ず抜ける文の後ろは、実行されない。
            if(!this.Step(statements[index])){return false;}
        }
        return true;
    }
    // 何もしない並びにも、文が1つ要る。
    private bool Inner(OraclePlStatement[] statements){
        var length=this.lines.Length;
        var reached=this.Run(statements);
        if(this.lines.Length==length){this.Line("SET NOCOUNT ON;");}
        return reached;
    }
    private bool Step(OraclePlStatement statement){
        switch(statement){
            case OracleNothing:return true;
            case OracleAssignment assignment:
                this.Assign(this.Target(assignment.Target),assignment.Value);
                return true;
            case OracleReturn:
                if(this.atomic){this.Line("COMMIT TRANSACTION;");}
                this.Line("RETURN;");
                return false;
            case OracleBlock block:return this.Block(block);
            case OracleIf or OracleChoice:return this.Branch([..this.Conditions(statement).Select(branch=>(branch.Condition,(Func<bool>)(()=>this.Run(branch.Statements))))]);
            case OracleFetch fetch:
                this.Fetched(fetch);
                return true;
            case OracleLoop loop:
                this.Loop(loop);
                return true;
            case OracleJump jump:{
                if(this.loops.IsEmpty){throw Refuse("繰り返しの外に EXIT か CONTINUE があります。");}
                if(jump.Label is not null&&jump.Label!=this.loops.Peek()){throw Refuse($"外側の繰り返し {jump.Label} へ移る形は、まだ変換できません。");}
                this.Line((jump.When is null?"":$"IF {this.Condition(jump.When)} ")+(jump.Again?"CONTINUE;":"BREAK;"));
                return jump.When is not null;
            }
            case OracleRaise raise:
                this.Raise(raise);
                return false;
            case Unmatched:
                this.Throw(noCase,"CASE のどの WHEN にも当てはまらず、ELSE もありません。");
                return false;
            case OracleCallStatement call:return this.Call(call);
            case OracleInsert insert:
                this.Insert(insert);
                return true;
            case OracleUpdate update:
                this.Changed(update.Table,false,(table,relation)=>{
                    if(update.Assignments.FirstOrDefault(item=>relation.Columns.Any(column=>column.Name==item.Column&&column.Automatic)) is{Column:{} automatic}){throw Refuse($"番号を自動で付ける列 {automatic} は、書き換えられません。");}
                    var assignments=update.Assignments.Select(item=>$"{Quote(item.Column)}={this.Kept(Column(relation,item.Column),this.Translate(item.Value))}").ToArray();
                    return $"UPDATE {table.Target} SET {string.Join(",",assignments)}{table.From}{(update.Where is null?"":" WHERE "+this.Condition(update.Where))};";
                });
                return true;
            case OracleDelete delete:
                this.Changed(delete.Table,true,(table,_)=>$"DELETE FROM {table.Target}{(delete.Where is null?"":" WHERE "+this.Condition(delete.Where))};");
                return true;
            case OracleTransaction transaction:
                this.Transaction(transaction);
                return true;
            case OracleFetchRow or OracleClose:throw Refuse("カーソルは、「OPEN、LOOP の先頭で FETCH、すぐ次に EXIT WHEN カーソル%NOTFOUND、終わったら CLOSE」の形と、FOR の形だけを変換できます。");
        }
        throw Refuse("この文は、まだ変換できません。");
    }
    private void Throw(int number,string text)=>this.Line($"THROW {Text(errors+number)},{Literal(text)},1;");

    // ---- まとまりと、エラーの受け止め ----
    private bool Block(OracleBlock block){
        var (names,exceptions,cursors,variables)=(this.names,this.exceptions,this.cursors,this.cursorVariables);
        if(!this.firstStates.TryGetValue(block,out var state)){
            state=this.firstStates.Keys.Sum(static known=>known.Exceptions.Length)+1;
            this.firstStates.Add(block,state);
        }
        foreach(var (name,number) in block.Exceptions){
            // THROW の状態の番号は、1から255までである。
            if(state>255){throw Refuse("自分で作った例外が多すぎます。");}
            if(number is not(null or -1 or -1476 or (>=-20999 and <=-20000))){throw Refuse($"PRAGMA EXCEPTION_INIT の番号 {number} は、対応するエラーが決まりません。");}
            this.exceptions=this.exceptions.SetItem(name,(number,state++));
        }
        foreach(var declaration in block.Declarations){
            if(declaration.Type.Name=="SYS_REFCURSOR"){
                this.cursorVariables=this.cursorVariables.SetItem(declaration.Name,false);
                continue;
            }
            var slot=this.New(declaration,Variable(declaration.Name),this.Resolved(declaration.Type),declaration.Required);
            _=Declared(slot.Type);
            if(declaration.Default is not null){this.Assign(slot,declaration.Default);}
            else{
                // 回るたびに、始めの値へ戻る。
                if(!this.loops.IsEmpty){this.Line($"SET {slot.Sql}=NULL;");}
                this.state=this.state.Remove(slot.Sql);
            }
            this.names=this.names.SetItem(Key(declaration.Name),slot);
            if(block.Label is{} label){this.names=this.names.SetItem(Key(label,declaration.Name),slot);}
        }
        foreach(var cursor in block.Cursors){this.cursors=this.cursors.SetItem(cursor.Name,(cursor,this.names));}
        var reached=block.Handlers.Length==0?this.Run(block.Statements):this.Guarded(block);
        (this.names,this.exceptions,this.cursors,this.cursorVariables)=(names,exceptions,cursors,variables);
        return reached;
    }
    private bool Guarded(OracleBlock block){
        var (raised,within,before)=(this.caught,this.handling,this.state);
        if(block.Handlers.SelectMany(static handler=>handler.Names).Any(name=>this.exceptions.TryGetValue(name,out var own)&&own.Number is null)
            &&Within(block.Statements).OfType<OracleCallStatement>().Any(call=>this.Called(call)?.Raises==true)){throw Refuse("呼び出す手続きの中で作った例外と、この手続きで作った例外を、見分けられません。");}
        this.Line("BEGIN TRY");
        (this.caught,this.guards)=(false,this.guards+1);
        var reached=this.Inner(block.Statements);
        this.guards--;
        var after=this.state;
        this.Line("END TRY");
        this.Line("BEGIN CATCH");
        // どの文で失敗したかによって、変数の値が違う。
        this.state=this.Loosened();
        var error=new CaughtError(block);
        (this.caught,this.handling,this.uncounted)=(true,error,true);
        var start=this.lines.Length;
        var branches=new List<(string? Condition,Func<bool> Body)>();
        foreach(var handler in block.Handlers){
            var others=handler.Names.Contains("OTHERS");
            branches.Add((others?null:string.Join(" OR ",handler.Names.Select(this.Caught)),()=>this.Run(handler.Statements)));
            if(others){break;}
        }
        bool handled;
        if(branches is [(null,var only)]){
            var length=this.lines.Length;
            handled=only();
            if(this.lines.Length==length){this.Line("SET NOCOUNT ON;");}
        }else{
            if(branches[^1].Condition is not null){
                branches.Add((null,()=>{
                    this.Line("THROW;");
                    return false;
                }));
            }
            handled=this.Branch([..branches]);
        }
        this.lines.Insert(start,this.Given(error));
        this.Line("END CATCH");
        (this.caught,this.handling)=(raised,within);
        this.state=reached?handled?Joined(after,this.state):after:this.state;
        this.uncounted=true;
        return reached||handled;
    }
    /// <summary>受け止めたエラーの文と番号を入れる変数。使ったときだけ、受け止めの始めに値を入れる。</summary>
    private sealed class CaughtError(OracleBlock block){
        internal OracleBlock Block=>block;
        internal Slot? Text,Code;
    }
    /// <summary>受け止めたエラーの文。RAISE_APPLICATION_ERROR の文は元と同じ形になり、ほかの文は変わる。</summary>
    private OracleValue ErrorText(){
        if(this.handling is not{} error){throw Refuse("SQLERRM(起きたエラーの文)は、手続きのエラーの受け止めの中だけを変換できます。");}
        this.Notes["ERROR_TEXT"]="SQLERRM の文は、RAISE_APPLICATION_ERROR で付けた文だけが、元の DB と同じになります。ほかのエラーの文は変わり、先頭の「ORA-番号: 」も付きません。文を比べたり切り出したりする所を確かめてください。受け止めの中で RAISE_APPLICATION_ERROR をもう一度受け止めると、元の DB では外側の文が消えますが、取り込んだ後は残ります。";
        error.Text??=this.New(error.Block,"@seamless_error_text",new("VARCHAR2"));
        return this.widest[error.Text.Sql]=new(error.Text.Sql,OracleKind.Text,"nvarchar"){Length=512,IsWide=true,NotNull=true};
    }
    /// <summary>受け止めたエラーの番号。相手の決まるエラーは元と同じ番号になり、ほかの番号は変わる。</summary>
    private OracleValue ErrorCode(){
        if(this.handling is not{} error){throw Refuse("SQLCODE(起きたエラーの番号)は、手続きのエラーの受け止めの中だけを変換できます。");}
        this.Notes["ERROR_CODE"]="SQLCODE は、RAISE_APPLICATION_ERROR の番号、同じキー(-1)、0で割る(-1476)、行が無い(100)、行が2つ以上(-1422)、自分で作った例外(1)が、元の DB と同じになります。NULL を入れる、制約に反するなどの番号は変わります。ほかの番号と比べる所を確かめてください。";
        error.Code??=this.New(error.Block.Handlers,"@seamless_error_code",new("PLS_INTEGER"));
        return binary with{Sql=error.Code.Sql,NotNull=true};
    }
    private string Given(CaughtError error){
        var given="";
        if(error.Text is{} text){given+=$"SET {text.Sql}=LEFT(CASE WHEN ERROR_NUMBER() BETWEEN {Text(errors+20000)} AND {Text(errors+20999)} THEN CONCAT(N'ORA-',ERROR_NUMBER()-{Text(errors)},N': ',ERROR_MESSAGE()) ELSE ERROR_MESSAGE() END,512);\n";}
        // THROW の番号は、元の番号に 50000 を足してある。ほかは、取り込んだ後の DB の番号に負の印を付ける。
        if(error.Code is{} code){given+=$"SET {code.Sql}=CASE WHEN ERROR_NUMBER() IN(2601,2627) THEN -1 WHEN ERROR_NUMBER()=8134 THEN -1476 WHEN ERROR_NUMBER()={Text(errors+noData)} THEN 100 WHEN ERROR_NUMBER()={Text(errors+ownException)} THEN 1 WHEN ERROR_NUMBER()>{Text(errors)} THEN {Text(errors)}-ERROR_NUMBER() ELSE 0-ERROR_NUMBER() END;\n";}
        return given;
    }
    /// <summary>この例外を受け止める条件。</summary>
    private string Caught(string name){
        if(this.exceptions.TryGetValue(name,out var own)){
            return own.Number switch{
                null=>$"ERROR_NUMBER()={Text(errors+ownException)} AND ERROR_STATE()={Text(own.State)}",
                -1=>"ERROR_NUMBER() IN(2601,2627)",
                -1476=>"ERROR_NUMBER()=8134",
                {} number=>$"ERROR_NUMBER()={Text(errors-number)}"
            };
        }
        return name switch{
            "NO_DATA_FOUND"=>$"ERROR_NUMBER()={Text(errors+noData)}",
            "TOO_MANY_ROWS"=>$"ERROR_NUMBER()={Text(errors+tooMany)}",
            "CASE_NOT_FOUND"=>$"ERROR_NUMBER()={Text(errors+noCase)}",
            "ZERO_DIVIDE"=>"ERROR_NUMBER()=8134",
            "DUP_VAL_ON_INDEX"=>"ERROR_NUMBER() IN(2601,2627)",
            _=>throw Refuse($"例外 {name} の受け止めは、同じエラーが決まらないため、変換できません。")
        };
    }
    private void Raise(OracleRaise raise){
        if(raise.Name is not{} name){
            this.Line(this.caught?"THROW;":throw Refuse("エラーの受け止めの中の BEGIN … EXCEPTION の中で、名前の無い RAISE を使う形は、変換できません。"));
            return;
        }
        if(this.exceptions.TryGetValue(name,out var own)){
            if(own.Number is -1 or -1476){throw Refuse($"DB が起こすエラーと同じ番号の例外 {name} を RAISE で起こす形は、変換できません。");}
            this.Line(own.Number is{} number?$"THROW {Text(errors-number)},N'',1;":$"THROW {Text(errors+ownException)},{Literal(name)},{Text(own.State)};");
            return;
        }
        var (code,words)=name switch{
            "NO_DATA_FOUND"=>(noData,"行が見つかりません。"),
            "TOO_MANY_ROWS"=>(tooMany,"行が2つ以上あります。"),
            "CASE_NOT_FOUND"=>(noCase,"CASE のどの WHEN にも当てはまらず、ELSE もありません。"),
            _=>throw Refuse($"例外 {name} を起こす形は、変換できません。")
        };
        this.Throw(code,words);
    }
    /// <summary>どこまで進んだか分からない所での、変数の値の形。</summary>
    private ImmutableDictionary<string,OracleValue> Loosened(){
        var result=this.state;
        foreach(var slot in this.names.Values){
            if(slot.Parameter){continue;}
            var shape=this.Final(slot);
            result=shape.Kind==OracleKind.Null?result.Remove(slot.Sql):result.SetItem(slot.Sql,shape with{Sql="",NotNull=slot.Required,Least=null,Open=null,Word=null,Constant=null});
        }
        return result;
    }

    // ---- 繰り返し ----
    private void Loop(OracleLoop loop){
        var (names,loops)=(this.names,this.loops);
        // 中で値を受け止めた後は、どの文の行数か分からない。
        this.uncounted|=Within(loop.Statements).Any(static statement=>statement is OracleBlock{Handlers.Length:>0} or OracleCallStatement);
        if(loop.Query is{} query){this.Rows(loop,query,this.names,loop.Name!,null,loop.Statements,loop.Label);}
        else if(loop.Cursor is{} cursor){
            var (rows,visible)=this.Cursor(cursor.Name,cursor.Arguments);
            this.Rows(loop,rows,visible,loop.Name!,null,loop.Statements,loop.Label);
        }else if(loop.Name is{} name){
            // 上と下の値は、始めに1回だけ決まる。
            var (low,high)=(this.Bound(loop.Low!),this.Bound(loop.High!));
            var (index,limit)=(this.New(loop,Variable(name),new("PLS_INTEGER")) with{Parameter=true},this.New(this.Part(loop,0),"@seamless_limit",new("PLS_INTEGER")));
            var (from,to,sign)=loop.Reverse?(high,low,"+"):(low,high,"-");
            this.Line($"SET {index.Sql}={from.Sql}{sign}1;");
            this.Line($"SET {limit.Sql}={to.Sql};");
            if(!low.NotNull||!high.NotNull){
                this.Line($"IF {index.Sql} IS NULL OR {limit.Sql} IS NULL THROW {Text(errors+wrongValue)},N'FOR の範囲が NULL です。',1;");
            }
            this.state=this.Loosened().SetItem(index.Sql,binary with{Sql=index.Sql,NotNull=true});
            this.names=this.names.SetItem(Key(name),index);
            if(loop.Label is{} label){this.names=this.names.SetItem(Key(label,name),index);}
            this.Line($"WHILE {index.Sql}{(loop.Reverse?">":"<")}{limit.Sql}");
            this.Line("BEGIN");
            this.Line($"SET {index.Sql}={index.Sql}{(loop.Reverse?"-":"+")}1;");
            this.loops=this.loops.Push(loop.Label);
            this.Run(loop.Statements);
            this.Line("END");
        }else{
            this.state=this.Loosened();
            this.Line("WHILE "+(loop.While is null?"1=1":this.Condition(loop.While)));
            this.Line("BEGIN");
            this.loops=this.loops.Push(loop.Label);
            this.Inner(loop.Statements);
            this.Line("END");
        }
        (this.names,this.loops)=(names,loops);
        this.state=this.Loosened();
    }
    private OracleValue Bound(OracleExpression source){
        var value=this.Value(source);
        if(value.Kind!=OracleKind.Number){throw value.Kind==OracleKind.Null?Refuse("FOR の範囲が、いつも NULL です。"):Mixed(value);}
        var whole=Round(value,0,false);
        return whole.SqlType is "int" or "smallint"?whole:whole with{Sql=$"CAST({whole.Sql} AS int)"};
    }
    private object Part(object key,int index){
        if(!this.pieces.TryGetValue(key,out var list)){this.pieces.Add(key,list=[]);}
        while(list.Count<=index){list.Add(new());}
        return list[index];
    }
    /// <summary>宣言したカーソルの問い合わせと、そこから見える名前。引数は、ここで変数に入れる。</summary>
    private (OracleQuery Query,ImmutableDictionary<string,Slot> Names) Cursor(string[] name,OracleExpression[] arguments){
        if(name is not [var word]||!this.cursors.TryGetValue(word,out var found)){throw Refuse($"カーソル {string.Join('.',name)} の宣言が見つかりません。");}
        var (cursor,visible)=found;
        if(cursor.Parameters.Length!=arguments.Length){throw Refuse($"カーソル {word} の引数の数が違います。");}
        for(var index=0;index<arguments.Length;index++){
            // カーソルの引数の型は、桁と長さが働かない。
            var type=this.Resolved(cursor.Parameters[index].Type) switch{{Name:"NUMBER"}=>new("NUMBER",22),{Name:"VARCHAR2" or "NVARCHAR2"} text=>new(text.Name),var other=>other};
            var slot=this.New(cursor.Parameters[index],Variable(cursor.Parameters[index].Name),type);
            this.Assign(slot,arguments[index]);
            visible=visible.SetItem(Key(cursor.Parameters[index].Name),slot).SetItem(Key(word,cursor.Parameters[index].Name),slot);
        }
        return (cursor.Query,visible);
    }
    /// <summary>問い合わせの行を、1行ずつ回す。</summary>
    /// <param name="record">1行を持つ変数の名前。</param>
    /// <param name="targets">列の値を入れる変数。書いていなければ、1行を持つ変数で読む。</param>
    private void Rows(object key,OracleQuery query,ImmutableDictionary<string,Slot> visible,string? record,string[][]? targets,OraclePlStatement[] statements,string? label){
        if(!this.given.TryGetValue(this.Part(key,0),out var cursor)){
            for(var number=1;!this.taken.Add(cursor="seamless_cursor"+(number==1?"":Text(number)));number++){}
            this.given.Add(this.Part(key,0),cursor);
        }
        var names=this.names;
        this.names=visible;
        var output=this.Rowset(query);
        this.names=names;
        var fields=output.Columns.Select((column,index)=>{
            var name=record is null?"@seamless_field":"@"+record+"_"+column.Name;
            return this.New(this.Part(key,index+1),Writable().IsMatch(name[1..])?name:"@seamless_field",new("")) with{Parameter=true};
        }).ToArray();
        this.state=this.Loosened();
        for(var index=0;index<fields.Length;index++){
            var shape=output.Columns[index].Value with{Sql=fields[index].Sql,Open=null,Word=null,Constant=null,IsCondition=false,Ratio=null};
            this.shapes[fields[index].Sql]=shape;
            this.state=this.state.SetItem(fields[index].Sql,shape);
            if(record is not null){
                if(output.Columns.Take(index).Any(column=>column.Name==output.Columns[index].Name)){throw Refuse($"カーソルの列の名前 {output.Columns[index].Name} が重なっています。");}
                this.names=this.names.SetItem(Key(record,output.Columns[index].Name),fields[index]);
            }
        }
        this.Line($"DECLARE {Quote(cursor)} CURSOR LOCAL STATIC FOR {output.Sql};");
        this.Line($"OPEN {Quote(cursor)};");
        this.Line("WHILE 1=1");
        this.Line("BEGIN");
        this.Line($"FETCH NEXT FROM {Quote(cursor)} INTO {string.Join(",",fields.Select(static field=>field.Sql))};");
        this.Line("IF @@FETCH_STATUS<>0 BREAK;");
        this.loops=this.loops.Push(label);
        if(targets is not null){
            if(targets.Length!=fields.Length){throw Refuse("FETCH の変数の数が、カーソルの列の数と違います。");}
            foreach(var (target,field) in targets.Select(this.Target).Zip(fields)){
                if(target.Parameter){throw Refuse($"{target.Name} へは代入できません。");}
                var (sql,current)=this.Stored(target,this.state[field.Sql],null,fetched:true);
                this.Line($"SET {target.Sql}={sql};");
                this.state=this.state.SetItem(target.Sql,current);
            }
        }
        this.Run(statements);
        this.Line("END");
        this.Line($"CLOSE {Quote(cursor)};");
        this.Line($"DEALLOCATE {Quote(cursor)};");
    }
    /// <summary>カーソルを開く文から、閉じる文までを訳す。</summary>
    /// <returns>まとめて訳した、後ろの文の数。</returns>
    private int Open(OracleOpen open,OraclePlStatement[] rest){
        if(open.Query is{} query){
            if(open.Cursor is not [var name]||!this.cursorVariables.TryGetValue(name,out var returned)){throw Refuse($"カーソルの変数 {string.Join('.',open.Cursor)} が見つかりません。");}
            var used=returned?0:rest is [OracleCallStatement{Name:["DBMS_SQL","RETURN_RESULT"],Arguments:[{Value:OracleName{Parts:[var given]}},..]},..]&&given==name?1:throw Refuse("カーソルの変数は、OUT の引数にするか、開いたすぐ次に DBMS_SQL.RETURN_RESULT で返す形だけを変換できます。");
            if(!this.loops.IsEmpty){throw Refuse("繰り返しの中で結果の行を返す形は、まだ変換できません。");}
            if(returned&&this.opened.Contains(name)){throw Refuse($"カーソルの引数 {name} を2回開く形は、変換できません。元の DB では、最後に開いた結果だけが返ります。");}
            this.opened=this.opened.Add(name);
            this.Line(this.Rowset(query).Sql+";");
            return used;
        }
        if(rest is not [OracleLoop{While:null,Name:null,Statements:[OracleFetchRow fetch,OracleJump{Again:false,Label:null,When:OracleCall{Name:"%NOTFOUND",Arguments:[OracleName{Parts:var tested}]}},..]} loop,OracleClose close,..]
            ||!fetch.Cursor.SequenceEqual(open.Cursor)||!tested.SequenceEqual(open.Cursor)||!close.Cursor.SequenceEqual(open.Cursor)){_=this.Step(new OracleClose(open.Cursor));return 0;}
        var loops=this.loops;
        this.uncounted|=Within(loop.Statements).Any(static statement=>statement is OracleBlock{Handlers.Length:>0} or OracleCallStatement);
        var (rows,visible)=this.Cursor(open.Cursor,open.Arguments);
        this.Rows(loop,rows,visible,null,fetch.Targets,loop.Statements[2..],loop.Label);
        this.loops=loops;
        this.state=this.Loosened();
        return 2;
    }

    // ---- 行を読む ----
    /// <summary>並べ替えまで訳した問い合わせ。</summary>
    private OracleOutput Rowset(OracleQuery query){
        if(query.Order is not{} order){return this.Query(query,null);}
        if(query is OracleSelect{Distinct:false}){
            this.sorting=order;
            try{return this.Query(query,null);}finally{this.sorting=null;}
        }
        // まとめた後の列で並べる。
        return this.Arranged(this.Query(query,null),order.Value.Select(static item=>(item,item.Value)));
    }
    private OracleOutput Arranged(OracleOutput output,IEnumerable<(OracleOrder Order,OracleExpression Key)> order){
        if(output.Columns.GroupBy(static column=>column.Name,StringComparer.OrdinalIgnoreCase).Any(static group=>group.Count()>1)){throw Refuse("並べ替える問い合わせの、列の名前が重なっています。");}
        var keys=order.Select(item=>this.Sorted(item.Order,Listed(item.Key,[..output.Columns.Select(static column=>(column.Name,column.Value with{Sql="[seamless_rows]."+Quote(column.Name)}))])??throw Refuse("DISTINCT や UNION の結果は、結果の列の名前か番号だけで並べ替えられます。")));
        return output with{Sql=$"SELECT {string.Join(",",output.Columns.Select(static column=>"[seamless_rows]."+Quote(column.Name)))} FROM ({output.Sql}) AS [seamless_rows]{Sorting(keys)}"};
    }
    // 今の SELECT に付ける並べ替え。
    private Lazy<OracleOrder[]>? sorting;
    private static string Sorting(IEnumerable<string> keys)=>string.Join(",",keys.Where(static key=>key.Length!=0)) is{Length:>0} text?" ORDER BY "+text:"";
    // 番号か、結果の列の名前で書いた並べ替え。
    private static OracleValue? Listed(OracleExpression key,IReadOnlyList<(string Name,OracleValue Value)> items)=>key switch{
        OracleLiteral{Kind:OracleLiteralKind.Number} number=>int.TryParse(number.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var place)&&place>0&&place<=items.Count?items[place-1].Value:throw Refuse("ORDER BY の番号が、結果の列にありません。"),
        OracleName{Parts:[var name]}=>items.Where(item=>item.Name==name).Select(static item=>item.Value).FirstOrDefault(),
        _=>null
    };
    /// <summary>並べ替えの1つ。決まった値なら空。</summary>
    private string Sorted(OracleOrder order,OracleValue value){
        value=Whole(AsValue(value));
        if(value.Kind==OracleKind.Null||value.Constant is not null||value.Word is not null){return "";}
        if(value.Kind is OracleKind.Bytes or OracleKind.Double or OracleKind.Zoned){throw Refuse("浮動小数、バイト列、時間帯のある日時での並べ替えは、まだ変換できません。");}
        if(value is{Kind:OracleKind.Text,National:false,IsWide:true}){this.Notes["ORDER_LETTERS"]="絵文字などのある文字を並べ替えると、順が元の DB と変わることがあります。";}
        // 元の DB では、NULL は一番大きい値として並ぶ。
        var first=order.NullsFirst??order.Descending;
        // T-SQL は、NULL を一番小さい値として並べる。
        var nulls=value.NotNull||first==!order.Descending?"":$"CASE WHEN {value.Sql} IS NULL THEN {(first?0:1)} ELSE {(first?1:0)} END,";
        return nulls+value.Sql+(order.Descending?" DESC":"");
    }
    private void Fetched(OracleFetch fetch){
        if(Always(fetch.Query)){
            this.Fetch(fetch,null);
        }else{
            var rows=this.New(counted,"@seamless_rows",new("PLS_INTEGER")).Sql;
            this.Fetch(fetch,null,rows);
            this.Line($"IF {rows}=0 THROW {Text(errors+noData)},N'行が見つかりません。',1;");
            if(!this.AtMostOne(fetch.Query)){this.Line($"IF {rows}>1 THROW {Text(errors+tooMany)},N'行が2つ以上あります。',1;");}
        }
        this.Count("1");
    }

    // ---- 書き込み ----
    /// <summary>直前の文の行数を覚える。</summary>
    private void Count(string sql){
        this.uncounted=false;
        if(!this.names.TryGetValue(Key("SQL%"),out var slot)){return;}
        this.Line($"SET {slot.Sql}={sql};");
        this.state=this.state.SetItem(slot.Sql,binary with{NotNull=true});
    }
    /// <summary>SQL%ROWCOUNT など。</summary>
    private OracleValue Attribute(OracleCall call){
        if(call.Arguments is not [OracleName{Parts:["SQL"]}]||!this.raising){throw Refuse($"カーソルの {call.Name[1..]} のこの使い方は、まだ変換できません。");}
        if(this.uncounted){throw Refuse($"エラーを受け止めた後か、手続きを呼んだ後の SQL{call.Name} は、どの文の行数か決まりません。");}
        // 読むことが分かったら、始めから訳し直して、行数を覚える。
        this.counts=true;
        if(!this.names.TryGetValue(Key("SQL%"),out var slot)){
            return call.Name=="%ROWCOUNT"?Null:Truth("1=NULL");
        }
        var value=this.Read(slot);
        return call.Name switch{
            "%ROWCOUNT"=>value,
            "%FOUND" or "%NOTFOUND"=>value.Kind==OracleKind.Null?Truth("1=NULL"):Truth(value.Sql+(call.Name=="%FOUND"?">0":"=0")),
            _=>throw Refuse($"SQL{call.Name} は、変換できません。")
        };
    }
    private OracleRelation Relation(OracleTableSource table){
        if(table.Schema is not null&&table.Schema!=context.Owner){throw Refuse($"別の利用者の表 {table.Schema}.{table.Name} へ書き込みます。");}
        var relation=context.Relation(table.Name)??throw Refuse($"表 {table.Name} を取り込まないため、これに書き込む手続きも取り込みません。");
        return relation.IsView?throw Refuse($"ビュー {table.Name} への書き込みは、まだ変換できません。"):relation;
    }
    private static OracleColumn Column(OracleRelation relation,string name)=>relation.Columns.FirstOrDefault(column=>column.Name==name)??throw Refuse($"列 {name} が {relation.Name} にありません。");
    // 行を消す表の名前。元の文で別名を付けているときだけ持つ。
    private string? removing;
    private void Changed(OracleTableSource table,bool remove,Func<(string Target,string From),OracleRelation,string> write){
        var relation=this.Relation(table);
        this.scope=new(null);
        string sql;
        try{
            this.removing=remove&&table.Alias!=table.Name?relation.Name:null;
            var source=this.Source(table);
            sql=write(remove||table.Alias==table.Name?("[dbo]."+Quote(relation.Name),""):(Quote(table.Alias)," FROM "+source),relation);
        }finally{(this.scope,this.removing)=(null,null);}
        this.Line(sql);
        this.Count("@@ROWCOUNT");
    }
    private void Insert(OracleInsert insert){
        var relation=this.Relation(insert.Table);
        if(insert.Columns.Length==0&&relation.Columns.Any(static column=>column.Hidden)){throw Refuse("SELECT * に出ない列のある表へ、列を書かずに足しています。列を書いてください。");}
        var columns=insert.Columns.Length==0?[..relation.Columns]:insert.Columns.Select(name=>Column(relation,name)).ToArray();
        if(columns.FirstOrDefault(static column=>column.Automatic) is{} automatic){throw Refuse($"番号を自動で付ける列 {automatic.Name} へ、値を書いています。");}
        var omitted=relation.Columns.Where(column=>!columns.Contains(column)&&!column.Automatic&&!column.Filled).ToArray();
        if(omitted.FirstOrDefault(static column=>column.Unfilled) is{} missing){throw Refuse($"列 {missing.Name} の既定値を取り込んでいないので、値を省いて足すと、結果が変わります。");}
        // NULL を空の文字列として持つ列は、省くと NULL になってしまう。
        OracleColumn[] empty=[..omitted.Where(static column=>column.Marked)],written=[..columns,..empty];
        var target=$"INSERT INTO [dbo].{Quote(relation.Name)}({string.Join(",",written.Select(static column=>Quote(column.Name)))}) ";
        if(insert.Values is{} values){
            if(values.Length!=columns.Length){throw Refuse("INSERT の列と値の数が違います。");}
            this.Line(target+$"VALUES({string.Join(",",values.Select((value,index)=>this.Kept(columns[index],this.Translate(value))).Concat(empty.Select(column=>this.Kept(column,Null))))});");
        }else{
            var query=insert.Query!;
            if(empty.Length!=0){
                query=query is OracleSelect{Distinct:false} select?select with{Items=[..select.Items,..empty.Select(static column=>new OracleItem(new OracleLiteral(OracleLiteralKind.Null),column.Name))]}
                    :throw Refuse($"NULL を空の文字列として取り込んだ列 {empty[0].Name} を省いて、まとめた結果を足す形は、変換できません。列を書いてください。");
            }
            if(query.Ordered&&relation.Columns.Any(static column=>column.Automatic)){throw Refuse("並べ替えた順に番号を付けて足す形は、順が決まらないため、変換できません。");}
            var output=this.Query(query,(index,value)=>{
                var column=index<written.Length?written[index]:throw Refuse("INSERT の列と値の数が違います。");
                var sql=this.Kept(column,value);
                return value with{Sql=sql=="NULL"?$"CAST(NULL AS {Shape(column.Type).TypeText})":sql,IsCondition=false,Ratio=null};
            },[..written.Select(static column=>column.Name)]);
            if(output.Columns.Count!=written.Length){throw Refuse("INSERT の列と値の数が違います。");}
            this.Line(target+output.Sql+";");
        }
        this.Count("@@ROWCOUNT");
        foreach(var (value,into) in insert.Returning){
            if(value is not OracleName{Parts:var parts}||relation.Columns.FirstOrDefault(column=>column.Name==parts[^1]) is not{Automatic:true} number){throw Refuse("RETURNING は、番号を自動で付ける列だけを変換できます。");}
            var slot=this.Target(into);
            if(slot.Parameter){throw Refuse($"{slot.Name} へは代入できません。");}
            var shape=Shape(number.Type);
            var (sql,current)=this.Stored(slot,shape with{Sql=$"CAST(SCOPE_IDENTITY() AS {shape.TypeText})",NotNull=true},null,fetched:true);
            this.Line($"SET {slot.Sql}={sql};");
            this.state=this.state.SetItem(slot.Sql,current);
        }
    }
    /// <summary>列へ入れる値を、列の型にする。</summary>
    private string Kept(OracleColumn column,OracleValue value){
        value=AsValue(value);
        var type=Shape(column.Type);
        if(value.Kind==OracleKind.Null){return !column.Marked?"NULL":type.Kind==OracleKind.Bytes?"0x":"N''";}
        switch(type.Kind){
            case OracleKind.Number when value.Kind==OracleKind.Number:return Narrow(value,column.Type.Precision!.Value,column.Type.Scale??0).Sql;
            case OracleKind.Text when value.Kind is OracleKind.Text or OracleKind.Number:{
                var words=value.Padded&&type.Padded&&value.Length==type.Length?value:this.AsText(value);
                if(type.Length is{} limit&&!(words.Length<=limit)&&!words.Trimmed){this.Notes["LONG_SPACES"]="列の長さを超える分が空白だけの文字を書き込むと、元の DB はエラーにします。取り込んだ後は、空白を切って入れます。";}
                return !column.Marked||words.NotNull?words.Sql:words.Open??$"COALESCE({words.Sql},N'')";
            }
            case OracleKind.Date when value.Kind==OracleKind.Date||value is{Kind:OracleKind.Timestamp,Scale:0}:return value.Sql;
            case OracleKind.Timestamp when value.Kind is OracleKind.Date or OracleKind.Timestamp&&value.Scale<=type.Scale:return value.Sql;
            case OracleKind.Boolean when value.Kind==OracleKind.Boolean:return value.Sql;
            case OracleKind.Bytes when value.Kind==OracleKind.Bytes:return !column.Marked||value.NotNull?value.Sql:$"COALESCE({value.Sql},0x)";
            case OracleKind.Double or OracleKind.Zoned when value.Kind==type.Kind&&value.TypeText==type.TypeText:return value.Sql;
        }
        throw type.Kind==OracleKind.Number&&value.Kind==OracleKind.Text?Mixed(value):Refuse($"列 {column.Name} ({column.Type}) へ、種類か桁の違う値を書いています。CAST で型をそろえてください。");
    }
    private void Transaction(OracleTransaction transaction){
        if(transaction.Name is{Length:>32}){throw Refuse($"取引の途中の印 {transaction.Name} の名前が長すぎます。");}
        switch(transaction.Kind){
            case "SAVEPOINT":
                this.Line($"SAVE TRANSACTION {Quote(transaction.Name!)};");
                return;
            case "ROLLBACK TO":
                this.Line($"ROLLBACK TRANSACTION {Quote(transaction.Name!)};");
                this.Count("0");
                return;
        }
        // 呼んだ側の取引まで、確定したり取り消したりしない。
        this.Line($"IF @@TRANCOUNT<>1 THROW {Text(errors)},N'取引の中からは呼べません。元の DB では、呼んだ側の取引まで終わります。',1;");
        this.Line($"{transaction.Kind} TRANSACTION;");
        this.Line("BEGIN TRANSACTION;");
        this.Count("0");
    }

    // ---- 呼び出し ----
    /// <returns>次の文へ進むか。</returns>
    private bool Call(OracleCallStatement call){
        switch(call.Name){
            case ["RAISE_APPLICATION_ERROR"]:{
                if(call.Arguments is not [(null,var number),(null,var words),..]||call.Arguments.Length>2&&call.Arguments[2] is not(null,OracleName{Parts:["FALSE"]})){throw Refuse("RAISE_APPLICATION_ERROR のこの形は、変換できません。");}
                if(this.Value(number).Constant is not{} code||code!=decimal.Truncate(code)||code is < -20999 or > -20000){throw Refuse("RAISE_APPLICATION_ERROR の番号は、決まった -20000 から -20999 だけを変換できます。");}
                var value=this.AsText(this.Value(words));
                string sql;
                if(value.Kind==OracleKind.Null){sql="N''";}
                else if(value.Word is{Length:<=2048} word){sql=Literal(word);}
                else{
                    var slot=this.New(message,"@seamless_message",new("VARCHAR2"));
                    this.widest[slot.Sql]=new("",OracleKind.Text,"nvarchar"){Length=2048};
                    this.Line($"SET {slot.Sql}={(value.NotNull?value.Sql:value.Open??$"COALESCE({value.Sql},N'')")};");
                    sql=slot.Sql;
                }
                this.Line($"THROW {Text(errors-(int)code)},{sql},1;");
                return false;
            }
            case ["DBMS_OUTPUT","PUT_LINE"] when call.Arguments is [(null,var line)]:{
                var value=this.AsText(this.Value(line));
                this.Line($"PRINT {(value.Kind==OracleKind.Null?"N''":value.NotNull?value.Sql:value.Open??$"COALESCE({value.Sql},N'')")};");
                this.Notes["OUTPUT"]="DBMS_OUTPUT.PUT_LINE の文は、接続へのメッセージになります。";
                return true;
            }
            case ["DBMS_OUTPUT",..] or ["SYS",..]:throw Refuse($"{string.Join('.',call.Name)} は、変換できません。");
        }
        var target=this.Called(call)??throw Refuse($"手続き {string.Join('.',call.Name)} を取り込まないため、これを呼ぶ手続きも取り込みません。");
        if(target.Parts.Zip(target.Parameters).Any(static item=>item.Second.Kind==OracleKind.Null)){throw Refuse($"結果の行を返す手続き {target.Name} を呼ぶ形は、まだ変換できません。");}
        if(this.guards>0&&target.Writes){throw Refuse($"エラーを受け止める所の中で、書き込む手続き {target.Name} を呼んでいます。失敗すると、元の DB より多くの書き込みが消えます。");}
        var given=new OracleExpression?[target.Parts.Length];
        for(var index=0;index<call.Arguments.Length;index++){
            var (name,value)=call.Arguments[index];
            var at=name is null?index:Array.FindIndex(target.Parts,part=>part.Name==name);
            if(at<0||at>=given.Length||given[at] is not null){throw Refuse($"手続き {target.Name} の引数が合いません。");}
            given[at]=value;
        }
        var (arguments,returned)=(new List<string>(),new List<(Slot Target,OracleValue Value)>());
        for(var index=0;index<given.Length;index++){
            var (part,shape)=(target.Parts[index],target.Parameters[index]);
            if(given[index] is not{} source){
                if(part.Mode!="IN"||part.Default is null||Default(part.Default) is not{} omitted){throw Refuse($"手続き {target.Name} の引数 {part.Name} を省いています。既定値が、決まった値ではありません。");}
                arguments.Add($"{Variable(part.Name)}={omitted}");
                continue;
            }
            var held=this.New(this.Part(call,index),"@seamless_argument",new(""));
            this.shapes[held.Sql]=shape;
            if(part.Mode!="OUT"){
                var value=Whole(AsValue(this.Translate(source)));
                if(!Fits(shape,value)){throw Refuse($"手続き {target.Name} の引数 {part.Name} へ、型に入らないことのある値を渡しています。");}
                this.Line($"SET {held.Sql}={(value.Kind==OracleKind.Null?"NULL":value.Sql)};");
            }
            if(part.Mode!="IN"){
                var slot=source is OracleName{Parts:var parts}?this.Target(parts):throw Refuse($"手続き {target.Name} の結果を受け取る引数 {part.Name} には、変数を書いてください。");
                if(slot.Parameter){throw Refuse($"{slot.Name} へは代入できません。");}
                returned.Add((slot,shape with{Sql=held.Sql,NotNull=false}));
            }
            arguments.Add($"{Variable(part.Name)}={held.Sql}{(part.Mode=="IN"?"":" OUTPUT")}");
        }
        this.Line($"EXECUTE [dbo].{Quote(target.Name)}{(arguments.Count==0?"":" "+string.Join(",",arguments))};");
        foreach(var (slot,value) in returned){
            var (sql,current)=this.Stored(slot,value,null,fetched:true);
            this.Line($"SET {slot.Sql}={sql};");
            this.state=this.state.SetItem(slot.Sql,current);
        }
        this.uncounted=true;
        return true;
    }
}
