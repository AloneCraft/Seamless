using System.Text;
using System.Text.RegularExpressions;

namespace Seamless.Database.MySql;

/// <summary>目録にある、手続きか関数。</summary>
/// <param name="Mode">作ったときの sql_mode。動くときも、この設定になる。</param>
/// <param name="DatabaseCollation">型に照合順序を書かない変数の、照合順序。</param>
internal sealed record MySqlRoutine(MySqlSignature Signature,string Body,MySqlMode Mode,string DatabaseCollation);

internal sealed partial class MySqlReader{
    private const string result="@seamless_result";
    private readonly StringBuilder lines=new();
    // 関数では、変数の宣言を全部先頭に置く。
    private readonly StringBuilder declarations=new();
    private readonly Stack<(string? Label,bool IsLoop)> labels=new();
    private MySqlRoutine routine=null!;
    private int temporaries;
    private int handlers;
    private bool begins;
    // 取引が開いているか。分からなければ NULL。
    private bool? open;
    // TRY の中の深さ。
    private int caught;
    // 外側の受け止めが要るかを確かめるために、外して訳しているか。
    private bool trial;
    private bool exposed;
    private bool ends;
    // 直前の文が、行を足すか消した文か。
    private bool counted;
    // この手続きが、番号を自動で付けた行を1つだけ足した後か。
    private bool numbered;
    // 1つの文に戻した UPDATE か。どの値も、書き換える前の行から求める。
    private bool staged;
    private const string refusesOpen="IF @@TRANCOUNT>0 THROW 50000,N'取引の中からは呼べません。元の DB では、開いている取引が確定します。',1;";
    private void Line(string text)=>this.lines.Append(text).Append('\n');
    [GeneratedRegex(@"\A[\p{L}_][\p{L}\p{Nd}_$]*\z",RegexOptions.CultureInvariant)]private static partial Regex Names();
    internal static string Variable(string name)=>Names().IsMatch(name)&&!name.StartsWith("seamless_",StringComparison.OrdinalIgnoreCase)?"@"+name:throw Refuse($"変数の名前 {name} は、そのまま使えません。");

    /// <summary>手続きか関数を、CREATE から始まる T-SQL にする。</summary>
    internal string Routine(MySqlRoutine source){
        this.routine=source;
        var signature=source.Signature;
        var parameters=signature.Parameters.Select(parameter=>{
            this.Define(parameter.Name!,parameter.Type);
            return Variable(parameter.Name!)+" "+Shape(parameter.Type).TypeText+(parameter.Mode=="IN"?"":" OUTPUT");
        }).ToArray();
        var statement=MySqlSyntax.Statement(source.Body,source.Mode);
        // char の引数は、受け取ったときに後ろの空白が消える。
        foreach(var parameter in signature.Parameters.Where(static parameter=>parameter.Mode!="OUT"&&parameter.Type.Name=="char")){
            this.Line($"SET {Variable(parameter.Name!)}=RTRIM({Variable(parameter.Name!)});");
        }
        var head=$"CREATE {(signature.IsFunction?"FUNCTION":"PROCEDURE")} [dbo].{Quote(signature.Name)}{(signature.IsFunction||parameters.Length!=0?"("+string.Join(",",parameters)+")":"")} ";
        if(signature.IsFunction){
            var type=Shape(signature.Returns!.Value).TypeText;
            if(this.lines.Length==0&&statement is MySqlReturn{Value:var only}){return head+$"RETURNS {type} AS BEGIN RETURN {this.Returned(only)} END";}
            if(Inside([statement]).Any(static inner=>inner is MySqlLoop)){
                this.Repeating(statement);
                return head+$"RETURNS {type} AS BEGIN\n{this.declarations}{this.lines}END";
            }
            this.Flow([statement]);
            return head+$"RETURNS {type} AS BEGIN\nDECLARE {result} {type};\n{this.declarations}{this.lines}RETURN {result}\nEND";
        }
        foreach(var parameter in signature.Parameters.Where(static parameter=>parameter.Mode=="OUT")){this.Line($"SET {Variable(parameter.Name!)}=NULL;");}
        if(statement is MySqlBlock body){this.Block(this.Unwrapped(body),outermost:true);}
        else{this.Statement(statement);}
        if(this.begins&&!this.ends){throw Refuse("取引を始めた後、確定も取り消しもしないで終わります。");}
        return head+"AS BEGIN\nSET NOCOUNT ON;\n"+this.declarations+this.lines+"END";
    }
    private void Define(string name,MySqlColumnType type){
        this.types[name]=type;
        this.variables[name]=Shape(type) with{Sql=this.Named(name),Label=null};
    }
    /// <summary>宣言に書いた型を、目録の型と同じ形にする。</summary>
    internal static MySqlColumnType Declared(MySqlDeclaredType type,string collation){
        var text=type.Name is "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext";
        if(type.CharacterSet is not null and not "utf8mb4"&&type.Collation is null){throw Refuse($"文字コード {type.CharacterSet} の、既定の照合順序が分かりません。");}
        return new(type.Name,type.Name+(type.Length is{} length?"("+length.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+")":"")+(type.Unsigned?" unsigned":""),
            type.Name is "tinytext"?255:type.Length??(type.Name is "char" or "binary"?1:null),type.Name=="decimal"?(int)(type.Length??10):type.Name=="bit"?(int)(type.Length??1):null,
            type.Name=="decimal"?type.Scale??0:type.Scale,type.Name is "datetime" or "time" or "timestamp"?(int)(type.Length??0):null,
            text?type.Collation??(type.CharacterSet is null?collation:"utf8mb4_0900_ai_ci"):null);
    }

    // ---- 値を入れる ----
    // エラーになる計算が、NULL ではなくエラーになる文の中で訳す。
    private T Failing<T>(Func<T> translate){
        this.fails=this.routine.Mode.DivisionFails;
        try{return translate();}
        finally{this.fails=false;}
    }
    /// <summary>変数か列へ入れたときの値にする。元の DB が、入らない値をエラーにしないで変える設定なら、必ず入る形だけを通す。</summary>
    /// <param name="check">文字の長さを、入れる前に調べる必要があるか。</param>
    private string Stored(MySqlValue value,MySqlColumnType type,bool strict,string place,out bool check){
        check=false;
        var target=Shape(type);
        value=AsNumber(value);
        if(value.Kind==MySqlKind.Null){return "NULL";}
        if(value.Kind==MySqlKind.Text&&value.Literal is{} literal&&target.Kind!=MySqlKind.Text){
            // はっきり1通りに読める文字だけを、数や日付にする。
            value=target.IsNumber&&PlainNumbers().IsMatch(literal.Text)?this.Expression(MySqlSyntax.Expression(literal.Text,default))
                :(target.Kind is MySqlKind.Date?Temporal(literal.Text,MySqlKind.Date):null)??(target.Kind is MySqlKind.Date or MySqlKind.DateTime?Temporal(literal.Text,MySqlKind.DateTime):target.Kind==MySqlKind.Time?Temporal(literal.Text,MySqlKind.Time):null)
                ??throw Refuse($"{place} へ入れる文字を、数や日付に直す決まりが違います。");
        }
        if(value.Kind==MySqlKind.Bytes&&value.Literal is not null&&target.IsNumber){value=HexNumber(value);}
        if(target.Kind==MySqlKind.Integer&&value.Kind is MySqlKind.Integer or MySqlKind.Decimal){
            if(value.OnlyShown&&value.Scale<=(value.Shown??0)){throw Rounded();}
            var written=value.Literal is{Kind:MySqlLiteralKind.Integer};
            if(target.SqlType=="bit"){
                return written&&value.Sql is "0" or "1"||value.SqlType=="bit"?value.Sql:throw Refuse($"{place} の型 bit(1) に入らない数は、元の DB ではエラーになります。");
            }
            // 符号の無い列や、狭い型は、元の DB より広い型になっている。
            if(type.Name is "tinyint" or "mediumint"||target.Unsigned){this.Notes["WIDER_VARIABLE"]="符号の無い数と、tinyint・mediumint の変数は、元の DB より広い範囲の数が入ります。元の DB では範囲の外でエラーになる値が、エラーになりません。";}
            var narrow=value.Precision-value.Scale+(value.Scale>0?1:0)>target.Precision;
            if(narrow&&!strict&&!written){throw Refuse($"{place} に入らない数を、黙って変える設定(strict でない sql_mode)です。");}
            return value.Kind==MySqlKind.Decimal?$"CAST({Round(value,0).Sql} AS {target.TypeText})":narrow&&!written?$"CAST({value.Sql} AS {target.TypeText})":value.Sql;
        }
        if(target.Kind==MySqlKind.Decimal&&value.IsExact){
            if(value.OnlyShown&&value.Scale<=target.Scale){throw Rounded();}
            if(!strict&&value.Literal is null&&value.Precision-value.Scale+(value.Scale>target.Scale?1:0)>target.Precision-target.Scale){throw Refuse($"{place} に入らない数を、黙って変える設定(strict でない sql_mode)です。");}
            return Fixed(value,target.Precision,target.Scale).Sql;
        }
        if(target.Kind==MySqlKind.Double&&value.IsNumber&&!value.OnlyShown){return target.SqlType=="real"?$"CAST({value.Sql} AS real)":Double(value).Sql;}
        // 入れるときは、秒より下の桁を先に丸める。年月日だけの列でも、翌日になることがある。
        if(target.Kind is MySqlKind.Date or MySqlKind.DateTime&&value.Kind==MySqlKind.DateTime&&value.Scale>target.Scale){value=this.Shorter(value,target.Scale);}
        if(target.Kind is MySqlKind.Date or MySqlKind.DateTime&&value.Kind is MySqlKind.Date or MySqlKind.DateTime){return value.TypeText==target.TypeText?value.Sql:$"CAST({value.Sql} AS {target.TypeText})";}
        if(target.Kind==value.Kind&&target.Kind is MySqlKind.Time or MySqlKind.Timestamp){return value.Sql;}
        if(target.Kind==MySqlKind.Text&&value.Kind!=MySqlKind.Bytes){
            // 文字の列や変数に入れるときは、数字になる。
            value=this.AsText(AsDigits(value));
            check=target.Length is{} size&&!(value.Length<=size);
            if(check&&!strict){throw Refuse($"{place} に入らない文字を、黙って切る設定(strict でない sql_mode)です。");}
            if(check){this.NoteWide(value);}
            // char の後ろの空白は、読むときに消える。
            return type.Name=="char"?$"RTRIM({value.Sql})":value.Sql;
        }
        throw Refuse($"{place} へ、種類の違う値を入れる決まりが違います。");
    }
    private void Assign(string name,MySqlExpression expression){
        if(this.numbers.ContainsKey(name)){throw UnknownCounter(name);}
        if(!this.variables.TryGetValue(name,out var target)){throw Refuse($"変数 {name} が見つかりません。設定の変数は変えられません。");}
        if(target.Sql.StartsWith("@@",StringComparison.Ordinal)){throw Refuse($"変数 {name} への代入が、Seamless の書いた形と違うため、意味が分かりません。");}
        var type=this.types[name];
        // 書き出しが足した、行の数の変数。
        if(name==rowCount&&this.counted&&expression is MySqlCall{Name:"ROW_COUNT",Arguments:[]}){
            this.Line($"SET {target.Sql}=@@ROWCOUNT;");
            return;
        }
        var text=this.Failing(()=>(Sql:this.Stored(this.Translate(expression),type,this.routine.Mode.Strict,"変数 "+name,out var check),Check:check));
        if(!text.Check){
            this.Line($"SET {target.Sql}={text.Sql};");
            return;
        }
        if(this.routine.Signature.IsFunction){throw Refuse($"関数の変数 {name} へ、長さを超えうる文字を入れています。元の DB ではエラーになりますが、同じエラーを出せません。");}
        var temporary=this.Temporary("nvarchar(max)");
        this.Line($"SET {temporary}={text.Sql};");
        // varchar の変数では、はみ出した分が空白だけでもエラーになる。char は、後ろの空白を先に消してある。
        this.Line($"IF DATALENGTH({temporary})/2>{Text(target.Length!.Value)} THROW 50000,{Literal($"Data too long for column '{name}'")},1;");
        this.Line($"SET {target.Sql}={temporary};");
    }
    private Dictionary<string,MySqlColumnType> types=new(StringComparer.OrdinalIgnoreCase);
    private string Temporary(string type){
        var name="@seamless_value"+Text(++this.temporaries);
        this.declarations.Append($"DECLARE {name} {type};\n");
        return name;
    }

    // ---- 文 ----
    private void Block(MySqlBlock block,bool outermost=false){
        this.labels.Push((block.Label,false));
        // 中の変数とカーソルは、外からは見えない。同じ名前なら、中では中の物が見える。
        var outside=(this.variables,this.types,this.cursors,this.missing);
        this.variables=new(this.variables,StringComparer.OrdinalIgnoreCase);
        this.types=new(this.types,StringComparer.OrdinalIgnoreCase);
        this.cursors=new(this.cursors,StringComparer.OrdinalIgnoreCase);
        MySqlHandler? handler=null;
        var index=0;
        for(;index<block.Statements.Length&&block.Statements[index] is MySqlDeclare or MySqlHandler or MySqlCursor;index++){
            if(block.Statements[index] is MySqlDeclare declare){this.Declare(declare);}
            else if(block.Statements[index] is MySqlCursor cursor){this.cursors[cursor.Name]=cursor.Query;}
            else if(this.missing==outside.missing&&Missing((MySqlHandler)block.Statements[index]) is{} flag){
                // 行の無い SELECT … INTO でも動く受け止めなので、FETCH のほかに動かす文があれば断る。
                if(Inside(block.Statements).Any(static statement=>statement is MySqlQueryStatement{Query.Into.Length:>0} or MySqlCallStatement)){throw Refuse("行が無いことの受け止め(NOT FOUND)が、SELECT … INTO や CALL でも動きます。FETCH だけを囲んだ BEGIN … END の中に書いてください。");}
                this.missing=flag;
            }
            else{
                if(handler is not null){throw Refuse("エラーの受け止め(HANDLER)を2つ以上書いた形は、変換できません。");}
                handler=(MySqlHandler)block.Statements[index];
                if(handler.Action!="EXIT"){throw Refuse("エラーの後に次の文へ進む受け止め(CONTINUE HANDLER)は、変換できません。");}
                if(handler.Conditions is not ["SQLEXCEPTION"]){throw Refuse($"エラーの受け止めは、SQLEXCEPTION だけを変換できます。{string.Join(",",handler.Conditions)} は変換できません。");}
            }
        }
        var rest=block.Statements[index..];
        if(handler is null){this.Statements(rest,outermost);}
        else{
            var before=this.open;
            this.Line("BEGIN TRY");
            this.caught++;
            this.Statements(rest,outermost);
            this.caught--;
            this.Line("END TRY");
            this.Line("BEGIN CATCH");
            this.handlers++;
            this.numbered=false;
            var after=this.open;
            this.open=Changes(rest)?null:before;
            this.Statements([handler.Body]);
            if(Leaves([handler.Body])||this.open==after){this.open=after;}else{this.open=null;}
            this.handlers--;
            this.Line("END CATCH");
            this.numbered=false;
        }
        this.labels.Pop();
        (this.variables,this.types,this.cursors,this.missing)=outside;
    }
    private void Declare(MySqlDeclare declare){
        var type=Declared(declare.Type,this.routine.DatabaseCollation);
        // 開いている取引の数は、そのまま読める。ほかは、決まった形の中だけで使う印。
        if(declare.Names is ["@@trancount"]&&IsNumber(declare.Default,"0")){
            this.types["@@trancount"]=type;
            this.variables["@@trancount"]=Shape(type) with{Sql="@@TRANCOUNT"};
            return;
        }
        if(declare is{Names:["@@leave"],Type:{Name:"int",Unsigned:false}}&&IsNumber(declare.Default,"0")||declare is{Names:["@@alone" or "@@checks" or "@@number"],Type:{Name:"int",Unsigned:false},Default:null}
            ||declare is{Names:["@@message"],Type:{Name:"varchar",Length:128,CharacterSet:"utf8mb4",Collation:null},Default:null} or{Names:["@@state"],Type:{Name:"varchar",Length:64},Default:null}){return;}
        if(declare.Names is ["@@leave" or "@@alone" or "@@checks" or "@@number" or "@@message" or "@@state"]){throw Refuse($"変数 {declare.Names[0]} の宣言が、Seamless の書いた形と違うため、意味が分かりません。");}
        if(declare.Names is [var counter]&&NumberVariables().IsMatch(counter)){
            // 番号は T-SQL が数える。
            this.numbers.Add(counter,(declare.Type,declare.Default));
            if(counter.StartsWith("@@given",StringComparison.Ordinal)?!this.IsCounter(counter,"0"):counter=="@@identity"&&!this.IsCounter(counter,null)){throw UnknownCounter(counter);}
            if(counter=="@@identity"){
                this.types[counter]=type;
                this.variables[counter]=Shape(type) with{Sql="SCOPE_IDENTITY()"};
            }
            return;
        }
        foreach(var name in declare.Names){
            this.Define(name,type);
            if(IsNumber(declare.Default,"0")){this.cleared[name]=this.labels.Count(static label=>label.IsLoop);}else{this.cleared.Remove(name);}
            // 行が無くなった印は、カーソルの繰り返しの形になって消える。
            if(name.StartsWith("@@end",StringComparison.Ordinal)||name=="@@done"){return;}
            this.declarations.Append($"DECLARE {this.variables[name].Sql} {Shape(type).TypeText};\n");
        }
        // 繰り返しの中の宣言は、回るたびに始めの値へ戻る。
        foreach(var name in declare.Names){
            if(declare.Default is not null){this.Assign(name,declare.Default);}
            else if(this.labels.Any(static label=>label.IsLoop)&&!name.StartsWith("@@",StringComparison.Ordinal)){this.Line($"SET {this.variables[name].Sql}=NULL;");}
        }
    }
    [GeneratedRegex(@"\A@@(?:(?:last|start|step|given)[#@].+|number\d+|identity)\z",RegexOptions.CultureInvariant|RegexOptions.Singleline)]private static partial Regex NumberVariables();
    private void Statements(MySqlStatement[] statements,bool outermost=false){
        this.counted=false;
        for(var index=0;index<statements.Length;index++){
            var statement=statements[index];
            if(this.Returning(statements,ref index,outermost)){continue;}
            // 取引が開いているかもしれない所で、受け止めない文がある。
            if(this.caught==0&&this.open!=false&&statement is not (MySqlTransaction or MySqlBlock)&&!IsUndo(statement)){this.exposed=true;}
            if(statement is MySqlOpen opened){this.Cursor(opened,statements,ref index);}
            else{this.Statement(statement);}
            if(this.recursion is not null){throw Refuse("再帰する WITH は、文の初めにある形だけを変換できます。");}
            if(statement is not MySqlRefresh){this.fresh.Clear();}
            this.counted=statement is MySqlInsert or MySqlNumbered or MySqlDelete or MySqlStaged or MySqlUpdate{CountsMatched:true};
        }
        this.counted=false;
    }
    // 中の文。空なら、何もしない文を置く。
    private void Nested(MySqlStatement[] statements){
        this.Line("BEGIN");
        if(statements.Length==0){this.Line("SET NOCOUNT ON;");}
        this.Statements(statements);
        this.Line("END");
    }
    private static MySqlIf Branches(MySqlCaseStatement choice)=>new([..choice.Branches.Select(branch=>(choice.Input is null?branch.When:new MySqlBinary("=",choice.Input,branch.When),branch.Statements))],choice.Else);
    private void Statement(MySqlStatement statement){
        if(this.routine.Signature.IsFunction&&!this.repeats&&statement is not(MySqlSet or MySqlQueryStatement{Query.Into.Length:>0})){throw Refuse("関数の中では、変数への代入と IF と RETURN だけを変換できます。");}
        switch(statement){
            case MySqlBlock block:
                this.Line("BEGIN");
                if(block.Statements.Length==0){this.Line("SET NOCOUNT ON;");}
                this.Block(block);
                this.Line("END");
                return;
            case MySqlSet set:
                foreach(var (name,value) in set.Assignments){this.Assign(name,value);}
                return;
            case MySqlCaseStatement choice:
                this.If(Branches(choice),choice.Else is null);
                return;
            case MySqlIf branch:
                this.If(branch,false);
                return;
            case MySqlLoop loop:{
                this.labels.Push((loop.Label,true));
                var before=this.numbered;
                this.numbered=false;
                this.Line($"WHILE {(loop.Kind=="WHILE"?this.Condition(loop.Condition!):"1=1")}");
                this.Line("BEGIN");
                if(Changes(loop.Statements)){this.open=null;}
                if(loop.Statements.Length==0){this.Line("SET NOCOUNT ON;");}
                this.Statements(loop.Statements);
                if(loop.Kind=="REPEAT"){this.Line($"IF {this.Condition(loop.Condition!)} BREAK;");}
                this.Line("END");
                if(Changes(loop.Statements)){this.open=null;}
                this.numbered&=before;
                this.labels.Pop();
                return;
            }
            case MySqlJump jump:{
                var inner=this.labels.FirstOrDefault(static label=>label.IsLoop);
                if(inner.IsLoop&&jump.Label.Equals(inner.Label,StringComparison.OrdinalIgnoreCase)){this.Line(jump.Again?"CONTINUE;":"BREAK;");}
                else if(!jump.Again&&this.labels.Count>0&&this.labels.Last() is{IsLoop:false} outermost&&jump.Label.Equals(outermost.Label,StringComparison.OrdinalIgnoreCase)){this.Line("RETURN;");}
                else{throw Refuse($"{(jump.Again?"ITERATE":"LEAVE")} {jump.Label} は、外側の繰り返しか、途中の BEGIN … END へ移るため、変換できません。");}
                return;
            }
            case MySqlReturn exit:
                this.Line($"RETURN {this.Returned(exit.Value)};");
                return;
            case MySqlQueryStatement{Query:var query}:
                this.Read(query);
                return;
            case MySqlInsert insert:
                this.Insert(insert);
                return;
            case MySqlNumbered numbered:
                this.Numbered(numbered);
                return;
            case MySqlNumbersGiven given:
                if(!given.Table.StartsWith('#')||!this.works.TryGetValue(this.routine.Signature.Name+given.Table,out var switched)||switched.Identity is null||!this.numbers.ContainsKey("@@given"+given.Table)){throw UnknownNumbers(given.Table);}
                this.Line($"SET IDENTITY_INSERT {switched.Text} {(given.Allow?"ON":"OFF")};");
                return;
            case MySqlUpdate update:{
                var (relation,row)=this.Written(update.Schema,update.Table,update.Alias);
                this.Failing(()=>{
                    this.changed=new(StringComparer.OrdinalIgnoreCase);
                    var assignments=update.Assignments.Select(assignment=>{
                        var type=Column(relation,assignment.Column);
                        if(assignment.Column.Equals(relation.Identity,StringComparison.OrdinalIgnoreCase)){throw Refuse($"番号を自動で付ける列 {assignment.Column} は、書き換えられません。");}
                        var sql=this.Stored(this.Translate(assignment.Value),type,true,"列 "+assignment.Column,out _);
                        if(!this.staged){this.changed!.Add(assignment.Column);}
                        return $"{Quote(assignment.Column)}={sql}";
                    }).ToArray();
                    this.changed=null;
                    RefuseTouched(relation,update.Assignments.Select(static assignment=>assignment.Column));
                    this.Line($"UPDATE {relation.Text} SET {string.Join(",",assignments)}{(update.Where is null?"":" WHERE "+this.Condition(update.Where))};");
                    return row;
                });
                this.scope=null;
                return;
            }
            case MySqlDelete delete:{
                var (relation,_)=this.Written(delete.Schema,delete.Table,delete.Alias);
                this.Line($"DELETE FROM {relation.Text}{(delete.Where is null?"":" WHERE "+this.Failing(()=>this.Condition(delete.Where)))};");
                this.scope=null;
                return;
            }
            case MySqlTransaction transaction:
                switch(transaction.Kind){
                    case "PROBE":
                        this.Line(refusesOpen);
                        this.open=false;
                        return;
                    case "BEGIN":
                        this.begins=true;
                        this.open=true;
                        this.Line("BEGIN TRANSACTION;");
                        return;
                    case "START":
                        // MySQL は、開いている取引を黙って確定してから始める。同じ動きにできないので、エラーにする。
                        this.begins=true;
                        this.Line(refusesOpen);
                        this.open=true;
                        this.Line("BEGIN TRANSACTION;");
                        return;
                    case "SAVEPOINT":this.Line($"SAVE TRANSACTION {Quote(transaction.Name!)};");return;
                    case "ROLLBACK TO":this.Line($"ROLLBACK TRANSACTION {Quote(transaction.Name!)};");return;
                    default:
                        this.ends=true;
                        this.Line($"{(this.open==true?"":"IF @@TRANCOUNT>0 ")}{transaction.Kind} TRANSACTION;");
                        this.open=false;
                        return;
                }
            case MySqlSignal signal:
                this.Signal(signal);
                return;
            case MySqlCallStatement call:
                this.Execute(call);
                this.open=null;
                return;
            case MySqlThrow error:
                this.Throw(error);
                return;
            case MySqlRowLimit limit:
                // 負の数と NULL は、TOP がエラーにする。
                this.Assign(limit.Name,limit.Value);
                return;
            case MySqlTemporaryTable table:
                this.TemporaryTable(table);
                return;
            case MySqlRefresh refresh:
                this.Refresh(refresh);
                return;
            case MySqlStaged write:
                this.Staged(write);
                return;
            case MySqlOpen or MySqlFetch or MySqlClose:throw Refuse(cursorForm);
            case MySqlDropTemporary:throw Refuse("手続きの途中で一時表を消す文は、変換できません。");
        }
        throw Refuse("この文は、まだ変換できません。");
    }
    private void If(MySqlIf branch,bool failsOtherwise){
        var before=this.numbered;
        var after=true;
        // どの枝を通っても同じときだけ、取引が開いているかが分かる。
        var opened=this.open;
        var ends=new List<bool?>();
        var asks=IsUndo(branch);
        for(var index=0;index<branch.Branches.Length;index++){
            this.Line((index==0?"IF ":"ELSE IF ")+this.Condition(branch.Branches[index].Condition));
            this.counted=false;
            this.numbered=before;
            this.open=asks?true:opened;
            this.Nested(branch.Branches[index].Statements);
            if(!Leaves(branch.Branches[index].Statements)){ends.Add(this.open);}
            after&=this.numbered;
        }
        this.open=asks?false:opened;
        this.numbered=before;
        if(failsOtherwise){this.Line("ELSE THROW 50000,N'Case not found for CASE statement',1;");}
        else if(branch.Else is not null){
            this.Line("ELSE");
            this.Nested(branch.Else);
        }
        if(!failsOtherwise&&(branch.Else is null||!Leaves(branch.Else))){ends.Add(this.open);}
        this.open=ends.Distinct().ToArray() is [var same]?same:null;
        this.numbered&=after;
    }
    // 取引が開いているときだけ動く枝。
    private static bool IsUndo(MySqlStatement statement)=>statement is MySqlIf{Branches:[(MySqlBinary{Operator:">" or "<>",Left:var count,Right:var zero},[MySqlTransaction,..])],Else:null}&&IsVariable(count,"@@trancount")&&IsNumber(zero,"0");
    private static bool Leaves(MySqlStatement[] statements)=>statements is [..,MySqlJump or MySqlThrow or MySqlSignal]||statements is [..,MySqlBlock{Statements:var inner}]&&Leaves(inner);
    private static bool Changes(MySqlStatement[] statements)=>Inside(statements).Any(static statement=>statement is MySqlTransaction{Kind:not ("SAVEPOINT" or "ROLLBACK TO")} or MySqlCallStatement);

    // ---- 読む文 ----
    private void Read(MySqlQuery query){
        if(query.Into.Length==0){
            this.Line(this.Headed(this.Query(query,static (_,value)=>Typed(Show(value)),ordered:true).Sql)+";");
            return;
        }
        if(query is not MySqlSelect select){throw Refuse("UNION の結果を INTO で変数へ入れる形は、まだ変換できません。");}
        if(select.Distinct){throw Refuse("DISTINCT の結果を INTO で変数へ入れる形は、まだ変換できません。");}
        var single=this.IsSingle(select);
        if(!single&&this.routine.Signature.IsFunction){throw Refuse("関数の中の SELECT … INTO は、行が1つに決まるときだけ変換できます。行が2つ以上なら、元の DB ではエラーになります。");}
        this.Into(select,select.Into);
        if(!single){this.Line("IF @@ROWCOUNT>1 THROW 50000,N'Result consisted of more than one row',1;");}
    }
    // 行ごとに変数へ入れる。行が多ければ、最後の行の値になる。
    private void Into(MySqlSelect select,string[] into){
        var sql=this.Failing(()=>this.Select(select with{Into=[]},null,null,true,values=>{
            if(values.Length!=into.Length){throw Refuse("INTO の変数の数が、列の数と違います。");}
            return string.Join(",",values.Select((value,index)=>{
                var name=into[index];
                if(!this.types.TryGetValue(name,out var type)){throw Refuse($"変数 {name} が見つかりません。");}
                var stored=this.Stored(value,type,this.routine.Mode.Strict,"変数 "+name,out var check);
                return check?throw Refuse($"SELECT … INTO で、変数 {name} の長さを超えうる文字を入れています。元の DB ではエラーになりますが、同じエラーを出せません。"):$"{this.variables[name].Sql}={stored}";
            }));
        }).Sql);
        this.Line(sql+";");
    }
    // 結果が、必ず1行以下になるか。
    private bool IsSingle(MySqlSelect select){
        if(select.Count is MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:"0" or "1"}||select.From is null){return true;}
        if(select.GroupBy.Length==0&&select.Items.All(static item=>item.Expression is{} expression&&Totals(expression))){return true;}
        if(select.From is MySqlDerivedSource{Query:MySqlSelect inner}&&this.IsSingle(inner)){return true;}
        if(select.From is not MySqlTableSource{Schema:null} table||this.Relation(table.Name) is not{PrimaryKey:{Length:>0} primary}||select.Where is null){return false;}
        var fixedColumns=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Collect(select.Where);
        return primary.All(fixedColumns.Contains);

        void Collect(MySqlExpression condition){
            if(condition is MySqlBinary{Operator:"AND"} both){
                Collect(both.Left);
                Collect(both.Right);
            }else if(condition is MySqlBinary{Operator:"="} equal){
                foreach(var (column,other) in new[]{(equal.Left,equal.Right),(equal.Right,equal.Left)}){
                    if(column is MySqlName name&&!this.variables.ContainsKey(name.Parts[^1])&&(other is MySqlLiteral||other is MySqlName{Parts:[var variable]}&&this.variables.ContainsKey(variable))){fixedColumns.Add(name.Parts[^1]);}
                }
            }
        }
        static bool Totals(MySqlExpression expression)=>expression switch{
            MySqlCall{Name:"COUNT" or "SUM" or "AVG" or "MIN" or "MAX",Schema:null}=>true,
            MySqlCall call=>call.Arguments.Any(Totals),
            MySqlOver over=>over.Call.Arguments.Concat(over.Window.Partition).Concat(over.Window.Order.Select(static key=>key.Expression)).Any(Totals),
            MySqlBinary binary=>Totals(binary.Left)||Totals(binary.Right),
            MySqlUnary unary=>Totals(unary.Operand),
            MySqlCast cast=>Totals(cast.Operand),
            _=>false
        };
    }

    // ---- 書く文 ----
    private (MySqlRelation Relation,Row Row) Written(string? schema,string table,string alias){
        if(!this.routine.Mode.Strict){throw Refuse("入らない値を黙って変える設定(strict でない sql_mode)で作った手続きの書き込みは、変換できません。");}
        if(schema is not null&&!schema.Equals(context.Database,StringComparison.OrdinalIgnoreCase)){throw Refuse($"別の DB の表 {schema}.{table} へ書き込みます。");}
        var relation=this.Relation(table)??throw Refuse($"表 {table} を取り込まないため、これに書き込む手続きも取り込みません。");
        if(this.copies.ContainsKey(table)){throw Refuse($"表の写し {table} への書き込みは、変換できません。");}
        if(relation.IsView){throw Refuse($"ビュー {table} への書き込みは、変換できません。");}
        // 書き込む表に別名は付けられないので、表の名前で読む。表変数も [@t].[列] と書く。列の名前だけでは、中の SELECT の表の列と区別できない。
        var row=new Row(alias,null);
        foreach(var (name,type) in relation.Columns){row.Columns.Add((name,Shape(type) with{Sql=Quote(relation.Name)+"."+Quote(name)}));}
        this.scope=new(null);
        this.scope.Rows.Add(row);
        return (relation,row);
    }
    private static MySqlColumnType Column(MySqlRelation relation,string name)=>
        relation.Columns.Where(column=>column.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).Select(static column=>(MySqlColumnType?)column.Type).FirstOrDefault()??throw Refuse($"列 {name} が {relation.Name} にありません。");
    private static void RefuseTouched(MySqlRelation relation,IEnumerable<string> written){
        if(relation.Touched.Except(written,StringComparer.OrdinalIgnoreCase).Any()){throw Refuse($"行を書き換えると今の時刻に変わる列({string.Join(", ",relation.Touched)})があります。取り込んだ後は変わりません。");}
    }
    private static void RefuseUnfilled(MySqlRelation relation,IEnumerable<string> written){
        if(relation.Unfilled.Except(written,StringComparer.OrdinalIgnoreCase).FirstOrDefault() is{} missing){throw Refuse($"列 {missing} の既定値を取り込んでいないので、値を省いて足すと結果が変わります。");}
    }
    /// <param name="numbers">番号の列のある一時表へ足すか。番号の列は、番号を自分で書くときだけある。</param>
    private void Insert(MySqlInsert insert,bool numbers=false){
        var (relation,_)=this.Written(insert.Schema,insert.Table,insert.Table);
        this.scope=null;
        var columns=insert.Columns.Length!=0?insert.Columns:[..relation.Columns.Select(static column=>column.Name)];
        if(insert.Columns.Length==0){insert=insert with{Rows=[..insert.Rows.Select(row=>row.Length==0?new MySqlExpression?[columns.Length]:row)]};}
        var types=columns.Select(column=>Column(relation,column)).ToArray();
        if(!numbers&&relation is{Work:not null,Identity:not null}){throw UnknownNumbers(relation.Name);}
        if(insert.Numbers is{} remembered&&remembered!=relation.Identity is not null||insert is{Numbers:true,Query:not null}){throw Refuse("最後に付けた番号の覚え方が、Seamless の書いた形と違うため、意味が分かりません。");}
        var identity=numbers||relation.Identity is null?-1:Array.FindIndex(columns,column=>column.Equals(relation.Identity,StringComparison.OrdinalIgnoreCase));
        if(insert.Query is null&&insert.Rows.Any(row=>row.Length!=columns.Length)){throw Refuse("INSERT の列と値の数が違います。");}
        if(identity>=0){
            // 番号の列に NULL か 0 を書くと、番号が自動で付く。
            if(insert.Query is not null||insert.Rows.Any(row=>row[identity] is not(null or MySqlLiteral{Kind:MySqlLiteralKind.Null} or MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:"0"}))){throw Refuse($"番号を自動で付ける列 {relation.Identity} へ、値を書いて足す形は変換できません。");}
        }
        // どの行も DEFAULT の列は、書かないのと同じ。
        var kept=Enumerable.Range(0,columns.Length).Where(index=>index!=identity&&(insert.Query is not null||insert.Rows.Any(row=>row[index] is not null))).ToArray();
        RefuseUnfilled(relation,kept.Select(index=>columns[index]));
        if(kept.Length==0&&insert.Rows.Length!=1){throw Refuse("値を1つも書かない行を、1つの INSERT でいくつも足す形は、対応する文がありません。1行ずつの INSERT に分けてください。");}
        var target=$"INSERT INTO {relation.Text}({string.Join(",",kept.Select(index=>Quote(columns[index])))}) ";
        if(kept.Length==0){this.Line($"INSERT INTO {relation.Text} DEFAULT VALUES;");}
        else if(insert.Query is not null){
            if(insert.Query.Order.Length!=0&&insert.Query.Count is null){
                if(!numbers&&relation.Identity is not null){throw Refuse("並べ替えた順に番号を付けて足す形は、順が決まらないため、変換できません。");}
            }
            var output=this.Failing(()=>this.Query(insert.Query,(index,value)=>value with{Sql=this.Stored(value,types[index<types.Length?index:throw Refuse("INSERT の列と値の数が違います。")],true,"列 "+columns[index],out _),IsCondition=false,Shown=null,OnlyShown=false},ordered:numbers));
            this.Line(this.Headed(target+output.Sql)+";");
        }else{
            var rows=insert.Rows.Select(row=>"("+string.Join(",",kept.Select(index=>row[index] is{} value?this.Failing(()=>this.Stored(this.Translate(value),types[index],true,"列 "+columns[index],out _))
                :throw Refuse("一部の行だけの DEFAULT は変換できません。")))+")").ToArray();
            this.Line(target+"VALUES "+string.Join(",",rows)+";");
        }
        if(!numbers&&relation.Identity is not null){this.numbered=insert.Query is null&&insert.Rows.Length==1;}
    }
    private void Signal(MySqlSignal signal){
        if(signal.State is null){
            this.Line(this.handlers>0?"THROW;":throw Refuse("エラーの受け止めの外の RESIGNAL は、変換できません。"));
            return;
        }
        if(signal.State[..Math.Min(2,signal.State.Length)] is "00" or "01" or "02"){throw Refuse($"SQLSTATE '{signal.State}' はエラーではなく警告なので、変換できません。");}
        var number=signal.Number switch{
            null=>"50000",
            MySqlLiteral{Kind:MySqlLiteralKind.Integer} literal=>int.TryParse(literal.Text,out var written)&&written>=50000?literal.Text:"50000",
            _=>throw Refuse("SIGNAL の MYSQL_ERRNO は、決まった数だけを変換できます。")
        };
        if(signal.Number is not MySqlLiteral{Text:var original}||original!=number){this.Notes["ERROR_NUMBER"]="SIGNAL で起こすエラーの番号は、50000 になります。文は同じです。";}
        var message=signal.Message is null?new(Literal("Unhandled user-defined exception condition"),MySqlKind.Text,"nvarchar"):this.Translate(signal.Message);
        if(message.Kind!=MySqlKind.Text||message.Literal is{Text.Length:>128}||message.Length is null or >128&&message.Literal is null){throw Refuse("SIGNAL の文は、128 文字までの文字だけを変換できます。");}
        this.Line($"THROW {number},{message.Sql},1;");
    }
    private void Execute(MySqlCallStatement call){
        if(call.Schema is not null&&!call.Schema.Equals(context.Database,StringComparison.OrdinalIgnoreCase)||context.Routine(call.Name) is not{IsFunction:false} target){throw Refuse($"手続き {call.Name} が見つかりません。");}
        var status="";
        if(target.ReturnsStatus&&call.Arguments is [..var others,var last]){
            status=last is MySqlName{Parts:[var received]}&&this.types.TryGetValue(received,out var whole)&&whole.Name=="int"?this.variables[received].Sql+"=":throw Refuse($"手続き {call.Name} の戻り値を受け取る引数には、int の変数を書いてください。");
            call=call with{Arguments=others};
        }
        if(target.Parameters.Length!=call.Arguments.Length){throw Refuse($"手続き {call.Name} の引数の数が違います。");}
        var arguments=call.Arguments.Select((argument,index)=>{
            var parameter=target.Parameters[index];
            if(parameter.Mode!="IN"){
                if(argument is not MySqlName{Parts:[var name]}||!this.types.TryGetValue(name,out var type)){throw Refuse($"手続き {call.Name} の結果を受け取る引数には、変数を書いてください。");}
                return Shape(type).TypeText==Shape(parameter.Type).TypeText?$"{Variable(parameter.Name!)}={this.variables[name].Sql} OUTPUT":throw Refuse($"手続き {call.Name} の引数 {parameter.Name} と、受け取る変数の型が違います。");
            }
            var value=this.Failing(()=>(Sql:this.Stored(this.Translate(argument),parameter.Type,true,$"引数 {parameter.Name}",out var check),Check:check));
            if(value.Check){throw Refuse($"手続き {call.Name} の引数 {parameter.Name} へ、長さを超えうる文字を渡しています。");}
            var temporary=this.Temporary(Shape(parameter.Type).TypeText);
            this.Line($"SET {temporary}={value.Sql};");
            return $"{Variable(parameter.Name!)}={temporary}";
        }).ToArray();
        this.Line($"EXECUTE {status}[dbo].{Quote(target.Name)}{(arguments.Length==0?"":" "+string.Join(",",arguments))};");
        this.numbered=false;
    }

    // ---- 関数の流れ ----
    private string Returned(MySqlExpression value){
        var sql=this.Failing(()=>(Sql:this.Stored(this.Translate(value),this.routine.Signature.Returns!.Value,this.routine.Mode.Strict,"戻り値",out var check),Check:check));
        return sql.Check?throw Refuse("戻り値の長さを超えうる文字を返しています。元の DB ではエラーになりますが、同じエラーを出せません。"):sql.Sql;
    }
    // くり返しのある関数か。
    private bool repeats;
    private static NotSupportedException ReadsInLoop()=>Refuse("くり返しのある関数の中で、表を読む形は、まだ変換できません。たとえば SELECT … INTO や、SET n=(SELECT …) です。");
    /// <summary>くり返しのある関数を、文の並びのまま訳す。くり返しの途中の RETURN も、その場所に書く。</summary>
    private void Repeating(MySqlStatement body){
        foreach(var statement in Inside([body])){
            switch(statement){
                case MySqlDeclare or MySqlSet or MySqlIf or MySqlLoop or MySqlJump or MySqlReturn or MySqlBlock{Statements.Length:>0} or MySqlCaseStatement{Else:not null} or MySqlQueryStatement{Query:MySqlSelect{From:null,Into.Length:>0}}:continue;
                case MySqlHandler:throw Refuse("関数の中のエラーの受け止め(HANDLER)は、変換できません。");
                case MySqlCaseStatement:throw Refuse("関数の中の、ELSE の無い CASE 文は、当てはまらないときのエラーを出せません。");
                case MySqlBlock:throw Refuse("くり返しのある関数の中の、空の BEGIN … END は変換できません。消しても、答えは変わりません。");
                case MySqlQueryStatement:throw ReadsInLoop();
                default:throw Refuse("くり返しのある関数の中では、変数への代入、IF、CASE、くり返し、RETURN だけを変換できます。");
            }
        }
        if(!Ends([body])){throw Refuse("RETURN に届かないで終わることがあります。元の DB ではエラーになります。最後に RETURN を書くと、取り込めます。");}
        this.repeats=true;
        var last=body;
        if(body is MySqlBlock block){
            if(Inside(block.Statements).Any(statement=>statement is MySqlJump{Again:false,Label:var label}&&label.Equals(block.Label,StringComparison.OrdinalIgnoreCase))){throw Refuse($"LEAVE {block.Label} は、値を返さないで関数を終えます。元の DB ではエラーになります。");}
            this.Block(block);
            last=block.Statements[^1];
        }else{this.Statement(body);}
        // T-SQL の関数は、最後の文が RETURN でなければならない。ここへは届かない。
        if(last is not MySqlReturn){this.Line("RETURN NULL;");}
    }
    // どの道を通っても、最後に RETURN するか。
    private static bool Ends(MySqlStatement[]? statements)=>statements is [..,var last]&&last switch{
        MySqlReturn=>true,
        MySqlBlock block=>Ends(block.Statements),
        MySqlIf branch=>Ends(branch.Else)&&branch.Branches.All(static item=>Ends(item.Statements)),
        MySqlCaseStatement choice=>Ends(choice.Else)&&choice.Branches.All(static item=>Ends(item.Statements)),
        _=>false
    };
    // C# へ訳す部品は、最後に1つだけ RETURN のある関数を読む。途中で返す形は、残りの文を、返さない側の枝へ移す。
    private void Flow(MySqlStatement[] statements){
        for(var index=0;index<statements.Length;index++){
            var rest=statements[(index+1)..];
            switch(statements[index]){
                case MySqlReturn exit:
                    this.Line($"SET {result}={this.Returned(exit.Value)};");
                    return;
                case MySqlDeclare declare:
                    this.Declare(declare);
                    continue;
                case MySqlBlock block:
                    this.Flow([..block.Statements,..rest]);
                    return;
                case MySqlHandler:
                    throw Refuse("関数の中のエラーの受け止め(HANDLER)は、変換できません。");
                case MySqlCaseStatement{Else:null}:
                    throw Refuse("関数の中の、ELSE の無い CASE 文は、当てはまらないときのエラーを出せません。");
                case MySqlCaseStatement choice:
                    this.Flow([Branches(choice),..rest]);
                    return;
                case MySqlIf branch:
                    for(var at=0;at<branch.Branches.Length;at++){
                        this.Line((at==0?"IF ":"ELSE IF ")+this.Condition(branch.Branches[at].Condition));
                        this.Line("BEGIN");
                        this.Flow([..branch.Branches[at].Statements,..rest]);
                        this.Line("END");
                    }
                    this.Line("ELSE");
                    this.Line("BEGIN");
                    this.Flow([..branch.Else??[],..rest]);
                    this.Line("END");
                    return;
            }
            this.Statement(statements[index]);
        }
        throw Refuse("RETURN に届かないで終わることがあります。元の DB ではエラーになります。");
    }
}
