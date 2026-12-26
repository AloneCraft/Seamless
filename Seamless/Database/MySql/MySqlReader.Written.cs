using System.Globalization;
using System.Text.RegularExpressions;

namespace Seamless.Database.MySql;

// 書き出した手続きの決まった形と、カーソル、手続きの中だけの表、再帰の WITH を、元の T-SQL へ戻す。
internal sealed partial class MySqlReader{
    private const string main="@@main";
    private const string rowCount="@@rowcount";
    // もう使った T-SQL の変数の名前。
    private readonly HashSet<string> used=new(StringComparer.OrdinalIgnoreCase);
    // 0 で始まる変数と、宣言した所を囲む繰り返しの数。行が無くなった印に使える。
    private readonly Dictionary<string,int> cleared=new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string,MySqlQuery> cursors=new(StringComparer.OrdinalIgnoreCase);
    private int openings;
    // 行が無いときに 1 になる変数。
    private string? missing;
    // 手続きの中だけの表と、その写し。値を先に求める表は、行の形だけを持つ。
    private readonly Dictionary<string,MySqlRelation> works=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> copies=new(StringComparer.Ordinal);
    private readonly Dictionary<string,MySqlTemporaryTable> stages=new(StringComparer.Ordinal);
    // 番号の列のある表ごとの、番号の列と、始まりと、増え方。
    private readonly Dictionary<string,string> counters=new(StringComparer.Ordinal);
    private readonly Dictionary<string,MySqlDeclaredType> counterTypes=new(StringComparer.Ordinal);
    private readonly Dictionary<string,(MySqlDeclaredType Type,MySqlExpression? Default)> numbers=new(StringComparer.Ordinal);
    // すぐ前の文で作り直した写し。元の表と同じ行を持つ。
    private readonly HashSet<string> fresh=new(StringComparer.Ordinal);
    // 文の初めに書く WITH と、終わりに書く上限。
    private (string Head,string Tail)? recursion;
    [GeneratedRegex(@" \d+\z",RegexOptions.CultureInvariant)]private static partial Regex Copy();

    /// <summary>変数の、T-SQL での名前。書き出しが足した変数は @@ で始まる。別の範囲の同じ名前とは、番号で分ける。</summary>
    private string Named(string name){
        var text=name.StartsWith("@@",StringComparison.Ordinal)?Variable("own_"+name[2..].Replace(' ','_')).Replace("@own_","@seamless__",StringComparison.Ordinal):Variable(name);
        var result=text;
        for(var number=2;!this.used.Add(result);number++){result=text+"_"+Text(number);}
        return result;
    }
    /// <summary>表かビュー。手続きの中だけの表と、作り直したばかりの写しも読める。</summary>
    private MySqlRelation? Relation(string name){
        if(this.works.TryGetValue(name,out var work)){return work;}
        if(this.copies.TryGetValue(name,out var source)){return this.fresh.Contains(name)?this.Relation(source):throw Refuse($"表の写し {name} が、読む文のすぐ前で作り直されていないため、いつの行を読むのか分かりません。");}
        return context.Relation(name);
    }
    private string Headed(string sql){
        if(this.recursion is not var (head,tail)){return sql;}
        this.recursion=null;
        return head+sql+tail;
    }
    private static bool IsNumber(MySqlExpression? expression,string number)=>expression is MySqlLiteral{Kind:MySqlLiteralKind.Integer} literal&&literal.Text==number||expression is MySqlLiteral{Kind:var kind}&&kind==(number=="0"?MySqlLiteralKind.False:MySqlLiteralKind.True);
    private static bool IsVariable(MySqlExpression expression,string name)=>expression is MySqlName{Parts:[var part]}&&part.Equals(name,StringComparison.OrdinalIgnoreCase);
    private static IEnumerable<MySqlStatement> Inside(IEnumerable<MySqlStatement> statements)=>statements.SelectMany(static statement=>Inside(statement switch{
        MySqlBlock block=>block.Statements,
        MySqlHandler handler=>[handler.Body],
        MySqlIf branch=>[..branch.Branches.SelectMany(static item=>item.Statements),..branch.Else??[]],
        MySqlCaseStatement choice=>[..choice.Branches.SelectMany(static item=>item.Statements),..choice.Else??[]],
        MySqlLoop loop=>loop.Statements,
        _=>[]
    }).Prepend(statement));

    // ---- 手続きの外側 ----
    // 書き出しが足した、手続きの中だけの表の後始末と、受け止めないエラーで取引を取り消す決まりを外す。
    private MySqlBlock Unwrapped(MySqlBlock block){
        foreach(var numbered in Inside([block]).OfType<MySqlNumbered>()){
            if(!this.counters.TryAdd(numbered.Table,numbered.Column)&&this.counters[numbered.Table]!=numbered.Column){throw UnknownNumbers(numbered.Table);}
        }
        var statements=block.Statements.ToList();
        if(statements is [..,MySqlDropTemporary last]&&this.Owns(last)){statements.RemoveAt(statements.Count-1);}
        var first=statements.FindIndex(static statement=>statement is MySqlDropTemporary);
        if(first>=0&&this.Owns((MySqlDropTemporary)statements[first])&&statements.Take(first).All(static statement=>statement is MySqlDeclare or MySqlHandler or MySqlCursor or MySqlTransaction{Kind:"PROBE"})){statements.RemoveAt(first);}
        var at=statements.FindIndex(static statement=>statement is MySqlHandler);
        if(at>=0&&statements[at] is MySqlHandler{Action:"EXIT",Conditions:["SQLEXCEPTION"],Body:MySqlBlock{Statements:[..var before,MySqlSignal{State:null}]}} handler){
            var undo=before is [MySqlIf{Branches:[(MySqlBinary{Operator:"<>",Left:var count,Right:var zero},[MySqlTransaction{Kind:"ROLLBACK"}])],Else:null},..]&&IsVariable(count,"@@trancount")&&IsNumber(zero,"0");
            if(before.Length==(undo?1:0)||before.Length==(undo?2:1)&&before[^1] is MySqlDropTemporary drop&&this.Owns(drop)){
                // 中に別の受け止めがあると、XACT_ABORT では、受け止めた後に取引を続けられない。
                if(!undo&&before.Length!=0){statements.RemoveAt(at);}
                else if(undo&&!Inside(statements.Where(statement=>statement!=handler)).OfType<MySqlHandler>().Any(static inner=>inner.Conditions.Contains("SQLEXCEPTION"))){
                    statements.RemoveAt(at);
                    this.declarations.Append("SET XACT_ABORT ON;\n");
                }else if(undo&&(this.trial||this.IsSettled())){statements.RemoveAt(at);}
                else{statements[at]=handler with{Body=new MySqlBlock(null,[..before.Where(static statement=>statement is not MySqlDropTemporary),new MySqlSignal(null,null,null)])};}
            }
        }
        // 途中で終わるときも後始末へ来るように、本体だけを囲んだブロック。
        return statements is [..,MySqlBlock{Label:main} body]&&block.Label is null?new(main,[..statements.SkipLast(1),..body.Statements]):block with{Statements=[..statements]};
    }
    // 取引を開いている間の文が、どれも中の受け止めに入っているか。それなら、外側の受け止めは何もしない。
    private bool IsSettled(){
        var other=new MySqlReader(context,connectionCollation){trial=true};
        try{other.Routine(this.routine);}catch(NotSupportedException){return false;}
        return !other.exposed;
    }
    private bool Owns(MySqlDropTemporary drop)=>drop.Names.All(name=>this.Kind(name) is not null);
    // この手続きの中だけの表の、名前の後ろ。
    private string? Kind(string name)=>name.Length>this.routine.Signature.Name.Length&&name.StartsWith(this.routine.Signature.Name,StringComparison.Ordinal)&&name[this.routine.Signature.Name.Length] is '#' or '@' or ' '?name[this.routine.Signature.Name.Length..]:null;

    /// <summary>戻り値を入れて終わる並びなら、RETURN にする。</summary>
    private bool Returning(MySqlStatement[] statements,ref int index,bool outermost){
        if(!this.routine.Signature.ReturnsStatus&&statements[index] is not MySqlSet{Assignments:[("@@leave",_)]}){return false;}
        MySqlExpression? value=null;
        var next=index;
        if(statements[next] is MySqlSet{Assignments:[("@@return",var given)]}){
            if(outermost&&IsNumber(given,"0")){return true;}
            value=given is MySqlCall{Name:"COALESCE",Arguments:[var only,var zero]}&&IsNumber(zero,"0")?only:throw Unknown();
            next++;
        }
        if(statements.ElementAtOrDefault(next) is MySqlSet{Assignments:[("@@leave",var one)]}){
            // 受け止めの中からは、印を付けて受け止めを出てから、外へ抜ける。
            if(!IsNumber(one,"1")||this.handlers==0||statements.ElementAtOrDefault(next+1) is not MySqlJump{Again:false,Label:var caught}||!caught.StartsWith("@@catch",StringComparison.Ordinal)){throw Unknown();}
            next+=2;
        }else if(value is null){return false;}
        else if(statements.ElementAtOrDefault(next) is MySqlJump{Again:false,Label:main}){next++;}
        else if(!outermost||next<statements.Length){throw Unknown();}
        this.Line(value is null?"RETURN;":$"RETURN {this.Failing(()=>this.Stored(this.Translate(value),Whole,true,"戻り値",out _))};");
        index=next-1;
        return true;

        static NotSupportedException Unknown()=>Refuse("Seamless の書き出した手続きに似ていますが、戻り値を返す形が違うため、意味が分かりません。");
    }
    private static MySqlColumnType Whole=>Declared(new("int"),"");
    private void Throw(MySqlThrow error){
        var texts=new[]{(Value:error.Number,Type:Whole),(Value:error.Message,Type:Declared(new("varchar",128,CharacterSet:"utf8mb4"),"")),(Value:error.State,Type:Whole)}.Select(part=>{
            var value=this.Failing(()=>this.Translate(part.Value));
            if(value.Literal is{Kind:MySqlLiteralKind.Integer or MySqlLiteralKind.Text}){return value.Sql;}
            var temporary=this.Temporary(Shape(part.Type).TypeText);
            this.Line($"SET {temporary}={this.Failing(()=>this.Stored(value,part.Type,true,"エラーの内容",out _))};");
            return temporary;
        }).ToArray();
        this.Line($"THROW {string.Join(",",texts)};");
    }

    // ---- 手続きの中だけの表 ----
    private void TemporaryTable(MySqlTemporaryTable table){
        var kind=this.Kind(table.Name)??throw Refuse($"一時表 {table.Name} は、手続きが終わっても接続に残り、後の文から読めるため、変換できません。");
        if(kind.StartsWith("@@",StringComparison.Ordinal)){
            this.stages.Add(table.Name,table);
            return;
        }
        if(table.Source is{} source){
            if(kind[0]!=' '||!Copy().IsMatch(kind)||table.Selected is not null){throw Refuse($"一時表 {table.Name} のこの作り方は、変換できません。");}
            this.copies.Add(table.Name,source);
            return;
        }
        if(Copy().Match(table.Name) is{Success:true} number&&this.works.TryGetValue(table.Name[..number.Index],out var original)){
            if(!original.Columns.SequenceEqual(table.Columns.Select(column=>(column.Name,Declared(column.Type,this.routine.DatabaseCollation))))){throw Refuse($"表の写し {table.Name} の列の名前か型が、元の表と違います。");}
            this.copies.Add(table.Name,table.Name[..number.Index]);
            return;
        }
        if(kind[0]==' '||kind.Length==1||kind[0]=='@'&&!Names().IsMatch(kind[1..])||!this.used.Add(kind)){throw Refuse($"手続きの中だけの表の名前 {table.Name} は、そのまま使えません。");}
        (string Name,MySqlColumnType Type)[] columns=[..table.Columns.Select(column=>(column.Name,Declared(column.Type,this.routine.DatabaseCollation)))];
        var counter=this.numbers.ContainsKey("@@last"+kind)?this.counters.GetValueOrDefault(kind)??throw Refuse($"番号の列のある一時表 {table.Name} へ行を足す文が無いため、どの列に番号が付くのか分かりません。"):null;
        var counting="";
        if(counter is not null){
            if(!table.Columns.Any(column=>column.Name==counter&&column.Required)||this.NumberOf("@@start"+kind) is not{} from||this.NumberOf("@@step"+kind) is not{} by||by==0||!this.IsCounter("@@last"+kind,null)){throw UnknownNumbers(kind);}
            this.counterTypes[kind]=table.Columns.First(column=>column.Name==counter).Type;
            counting=string.Create(CultureInfo.InvariantCulture,$" IDENTITY({from:0},{by:0})");
        }
        var relation=new MySqlRelation(kind,columns,table.PrimaryKey,new HashSet<string>()){Identity=counter,Work=kind[0]=='@'?kind:Quote(kind)};
        this.scope=new(null);
        var row=new Row(kind,null);
        foreach(var (name,type) in columns){row.Columns.Add((name,Shape(type) with{Sql=Quote(name)}));}
        this.scope.Rows.Add(row);
        string Keys(string[] names)=>"("+string.Join(",",names.Select(name=>columns.Any(column=>column.Name==name)?Quote(name):throw Refuse($"キーの列 {name} が {table.Name} にありません。")))+")";
        string[] parts=[..columns.Zip(table.Columns,(column,written)=>Quote(column.Name)+" "+Shape(column.Type).TypeText+(Shape(column.Type) is{Kind:MySqlKind.Text,Label:var collation}?" COLLATE "+collation:"")+(column.Name==counter?counting:"")+(written.Required?" NOT NULL":" NULL")),
            ..table.PrimaryKey.Length==0?Array.Empty<string>():["PRIMARY KEY "+Keys(table.PrimaryKey)],..table.UniqueKeys.Select(key=>"UNIQUE "+Keys(key)),..table.Checks.Select(check=>"CHECK ("+this.Condition(check)+")")];
        this.scope=null;
        this.Line((kind[0]=='@'?$"DECLARE {kind} TABLE":$"CREATE TABLE {Quote(kind)}")+"("+string.Join(",",parts)+");");
        this.works.Add(table.Name,relation);
    }
    // 番号を数える変数の宣言が、決まった型か。
    private bool IsCounter(string name,string? value)=>this.numbers.TryGetValue(name,out var declared)&&(value is null?declared is{Type:{Name:"decimal",Length:38,Scale:0,Unsigned:false},Default:null}:declared.Type is{Name:"int",Unsigned:false}&&IsNumber(declared.Default,value));
    private decimal? NumberOf(string name)=>this.numbers.TryGetValue(name,out var declared)&&declared.Type is{Name:"decimal",Length:38,Scale:0,Unsigned:false}
        &&(declared.Default is MySqlUnary{Operator:"-",Operand:var positive}?(positive,-1):(declared.Default,1)) is (MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:var text},var sign)&&decimal.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var number)?number*sign:null;
    private static NotSupportedException UnknownNumbers(string table)=>Refuse($"番号の列のある一時表 {table} の、番号の数え方が、Seamless の書いた形と違うため、意味が分かりません。");
    private static NotSupportedException UnknownCounter(string variable)=>Refuse($"番号を数える変数 {variable} の使い方が、Seamless の書いた形と違うため、意味が分かりません。");
    /// <summary>番号の列のある一時表へ、行を足す。番号は T-SQL が付ける。</summary>
    private void Numbered(MySqlNumbered numbered){
        var insert=numbered.Insert;
        if(!insert.Table.Equals(this.routine.Signature.Name+numbered.Table,StringComparison.Ordinal)||!this.works.TryGetValue(insert.Table,out var relation)||relation.Identity!=numbered.Column
            ||numbered.Descends is{} down&&down!=this.NumberOf("@@step"+numbered.Table)<0||insert.Columns.Contains(numbered.Column)!=numbered.Given
            ||numbered.Variables.Any(variable=>!this.numbers.TryGetValue(variable,out var declared)||declared!=(this.counterTypes[numbered.Table],null))){throw UnknownNumbers(numbered.Table);}
        if(insert.Columns.Length!=0){
            this.Insert(insert,true);
            return;
        }
        if(insert.Rows.Length!=1){throw UnknownNumbers(numbered.Table);}
        this.Line($"INSERT INTO {relation.Text} DEFAULT VALUES;");
    }
    private void Refresh(MySqlRefresh refresh){
        if(!this.copies.TryGetValue(refresh.Copy,out var source)||source!=refresh.Source){throw Refuse($"表 {refresh.Source} の行を {refresh.Copy} へ写す文は、Seamless の書いた形と違うため、変換できません。");}
        this.fresh.Add(refresh.Copy);
    }

    // ---- カーソル ----
    private const string cursorForm="カーソルは、「OPEN のすぐ後の繰り返しの先頭で FETCH し、行が無ければ LEAVE で抜けて、CLOSE する」形だけを変換できます。";
    /// <summary>OPEN から CLOSE までをまとめて訳す。</summary>
    private void Cursor(MySqlOpen open,MySqlStatement[] statements,ref int index){
        if(!this.cursors.TryGetValue(open.Name,out var query)){throw Refuse($"カーソル {open.Name} が見つかりません。");}
        if(statements.ElementAtOrDefault(index+1) is not MySqlLoop{Label:{} label,Statements:[var head,MySqlIf{Branches:[(var test,[MySqlJump{Again:false,Label:var exit}])],Else:null},..var body]} loop||!exit.Equals(label,StringComparison.OrdinalIgnoreCase)
            ||!(loop.Kind=="LOOP"||loop.Kind=="WHILE"&&(IsNumber(loop.Condition,"1")||loop.Condition is MySqlBinary{Operator:"=",Left:var one,Right:var same}&&IsNumber(one,"1")&&IsNumber(same,"1")))
            ||statements.ElementAtOrDefault(index+2) is not MySqlClose{Name:var closed}||!closed.Equals(open.Name,StringComparison.OrdinalIgnoreCase)){throw Refuse(cursorForm);}
        var (flag,fetch)=head switch{
            MySqlFetch direct when this.missing is{} outer=>(outer,direct),
            MySqlBlock{Statements:[MySqlHandler inner,MySqlFetch direct]} when Missing(inner) is{} name=>(name,direct),
            _=>throw Refuse(cursorForm)
        };
        if(!fetch.Name.Equals(open.Name,StringComparison.OrdinalIgnoreCase)||!Ended(test)||!this.cleared.TryGetValue(flag,out var depth)
            // 宣言より内側の繰り返しで開くと、2回目は印が立ったままで、1行も読まない。
            ||depth!=this.labels.Count(static item=>item.IsLoop)
            // 印を、ほかの所でも読むか書くと、行が無くなったことだけを表さない。
            ||!flag.StartsWith("@@",StringComparison.Ordinal)&&MySqlSyntax.Count(this.routine.Body,this.routine.Mode,flag)!=3){throw Refuse(cursorForm+$" 印の変数 {flag} は、DEFAULT 0 で宣言し、ほかの所で使わないでください。");}
        index+=2;
        // 全部の行を順に変数へ入れるだけなら、最後の行を入れる SELECT と同じ。
        if(flag.StartsWith("@@",StringComparison.Ordinal)&&query is MySqlSelect{Distinct:false,Tables:[]} select&&body is [MySqlSet set,..var rest]&&set.Assignments.Length==fetch.Into.Length&&set.Assignments.Zip(fetch.Into).All(static pair=>IsVariable(pair.First.Value,pair.Second))
            &&set.Assignments.Select(static item=>item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()==fetch.Into.Length
            &&(rest.Length==0||rest is [MySqlSet{Assignments:[(rowCount,MySqlBinary{Operator:"+",Left:var before,Right:var added})]}]&&IsVariable(before,rowCount)&&IsNumber(added,"1"))){
            this.Into(select,[..set.Assignments.Select(static item=>item.Name)]);
            if(rest.Length!=0){this.Line($"SET {this.variables[rowCount].Sql}=@@ROWCOUNT;");}
            return;
        }
        var targets=fetch.Into.Select(name=>this.types.TryGetValue(name,out var type)?(Name:name,Type:type):throw Refuse($"変数 {name} が見つかりません。")).ToArray();
        // 型を変えないと入らない値は、行を読んだ後に変える。入らないときのエラーが、その行まで進んだ後に出るように。
        var into=targets.Select(target=>this.variables[target.Name].Sql).ToArray();
        var later=new List<string>();
        var rows=this.Failing(()=>this.Query(query,(at,value)=>{
            if(at>=targets.Length){throw Refuse("FETCH の変数の数が、カーソルの列の数と違います。");}
            var (name,type)=targets[at];
            if(value.Kind==MySqlKind.Null){return new("CAST(NULL AS "+Shape(type).TypeText+")",MySqlKind.Null,"");}
            if(Store(value)==value.Sql){return Typed(value);}
            var read=Typed(Show(value));
            into[at]=this.Temporary(read.TypeText);
            later.Add($"SET {this.variables[name].Sql}={Store(read with{Sql=into[at],Literal=null})};");
            return read;

            string Store(MySqlValue from){
                var stored=this.Stored(from,type,this.routine.Mode.Strict,"変数 "+name,out var check);
                return check?throw Refuse($"FETCH で、変数 {name} の長さを超えうる文字を入れています。元の DB ではエラーになりますが、同じエラーを出せません。"):stored;
            }
        },ordered:true));
        if(rows.Columns.Count!=targets.Length){throw Refuse("FETCH の変数の数が、カーソルの列の数と違います。");}
        var cursor="seamless_cursor"+Text(++this.openings);
        this.Line($"DECLARE {cursor} CURSOR LOCAL STATIC FOR {this.Headed(rows.Sql)};");
        this.Line($"OPEN {cursor};");
        this.Line("WHILE 1=1");
        this.Line("BEGIN");
        this.Line($"FETCH NEXT FROM {cursor} INTO {string.Join(",",into)};");
        this.Line("IF @@FETCH_STATUS<>0 BREAK;");
        foreach(var line in later){this.Line(line);}
        if(Changes(body)){this.open=null;}
        var counts=this.numbered;
        this.numbered=false;
        this.fresh.Clear();
        this.labels.Push((label,true));
        this.Statements(body);
        this.labels.Pop();
        if(Changes(body)){this.open=null;}
        this.numbered&=counts;
        this.Line("END;");
        this.Line($"CLOSE {cursor};");
        this.Line($"DEALLOCATE {cursor};");

        bool Ended(MySqlExpression condition)=>IsVariable(condition,flag)||condition is MySqlBinary{Operator:"=" or "<>",Left:var left,Right:var right} compared&&IsVariable(left,flag)&&IsNumber(right,compared.Operator=="="?"1":"0")
            ||condition is MySqlIs{What:"TRUE",Not:false,Operand:var tested}&&IsVariable(tested,flag);
    }
    // 行が無いときに、変数を 1 にするだけの受け止めなら、その変数。
    private static string? Missing(MySqlHandler handler)=>handler is{Action:"CONTINUE",Conditions:["NOT FOUND" or "SQLSTATE 02000"],Body:MySqlSet{Assignments:[var (name,value)]}}&&IsNumber(value,"1")?name
        :handler.Body is MySqlBlock{Statements:[MySqlSet only]}?Missing(handler with{Body=only}):null;

    // ---- 再帰の WITH ----
    private static bool Mentions(MySqlQuery query,string name){
        return query switch{
            MySqlSetQuery set=>Mentions(set.Left,name)||Mentions(set.Right,name),
            MySqlSelect{From:{} from}=>From(from),
            _=>false
        };

        bool From(MySqlSource source)=>source switch{
            MySqlTableSource table=>table.Schema is null&&table.Name.Equals(name,StringComparison.OrdinalIgnoreCase),
            MySqlDerivedSource derived=>Mentions(derived.Query,name),
            MySqlJoin join=>From(join.Left)||From(join.Right),
            _=>false
        };
    }
    private void Recursive(MySqlCommonTable table,Scope scope){
        if(table.Query is not MySqlSetQuery{Operator:"UNION",All:true,Order:[],Count:null,Offset:null} set||Mentions(set.Left,table.Name)){throw Refuse("再帰する WITH は、「始まりの行 UNION ALL 次の行」の形だけを変換できます。");}
        if(scope.Outer is not null||this.recursion is not null){throw Refuse("再帰する WITH は、文の初めに1つだけある形を変換できます。");}
        if(table.Depth is not{} depth){throw Refuse("再帰する WITH の回数の上限が、接続の設定(cte_max_recursion_depth)で変わります。SELECT /*+ SET_VAR(cte_max_recursion_depth=101) */ のように、文の中に上限を書いてください。");}
        var limit=depth==uint.MaxValue?0:depth-1;
        if(limit>short.MaxValue||limit==0&&depth!=uint.MaxValue){throw Refuse($"再帰する WITH の回数の上限 {depth.ToString(global::System.Globalization.CultureInfo.InvariantCulture)} は、変換できません。");}
        var anchor=this.Query(set.Left,static (_,value)=>Plain(value),table.Columns.Length==0?null:table.Columns);
        if(table.Columns.Length!=0&&table.Columns.Length!=anchor.Columns.Count){throw Refuse("列の名前の数が、問い合わせの列の数と違います。");}
        scope.Tables.Add(table.Name,anchor with{Sql=Quote(table.Name),IsNamed=true});
        // 次の段の値は、始まりの行と同じ型でなければならない。
        var step=this.Query(set.Right,(index,value)=>{
            var type=index<anchor.Columns.Count?anchor.Columns[index].Value:throw Refuse("UNION の、列の数が違います。");
            value=Plain(value);
            if(value.Kind==MySqlKind.Null){return type with{Sql="CAST(NULL AS "+type.TypeText+")"};}
            if(value.Kind!=type.Kind||value.Kind==MySqlKind.Text&&(value.Label!=type.Label||type.Length is not null&&!(value.Length<=type.Length))){throw Refuse($"再帰する WITH の列 {anchor.Columns[index].Name} の型が、始まりの行と次の段の行とで違います。");}
            return value.TypeText==type.TypeText?value:type with{Sql="CAST("+value.Sql+" AS "+type.TypeText+")"};
        });
        if(step.Columns.Count!=anchor.Columns.Count){throw Refuse("UNION の、列の数が違います。");}
        this.recursion=($"WITH {Quote(table.Name)}({string.Join(",",anchor.Columns.Select(static column=>Quote(column.Name)))}) AS ({anchor.Sql} UNION ALL {step.Sql}) ",limit==100?"":$" OPTION(MAXRECURSION {Text((int)limit)})");

        static MySqlValue Plain(MySqlValue value)=>value.Shown is not null||value.OnlyShown?throw Refuse("再帰する WITH の列に、割り算の結果があります。先に ROUND か CAST で桁を決めてください。"):Typed(Show(value)) with{Literal=null};
    }

    // ---- 全部の値を先に求めてから書く文 ----
    // 途中の表の列の型と、参照の検査が、書く表の今の決まりと合うか。合わなければ、書く値かエラーが元の1つの文と違う。
    private void Match(MySqlStaged staged,MySqlRelation relation){
        static NotSupportedException Different(string text)=>Refuse("Seamless の書き出した MERGE か UPDATE に似ていますが、"+text+"が、書く表の今の決まりと違うため、意味が分かりません。");
        (string Name,MySqlColumnType Type)[] keys=[..staged.Keys.Select((name,index)=>("@@k"+Text(index+1),Column(relation,name)))];
        if(!Holds(staged.Stage,[("@@rule",Whole),..keys,..staged.Columns.Select((name,index)=>("@@v"+Text(index+1),Column(relation,name)))])||staged.Found is{} found&&!Holds(found,keys)){throw Different("途中の表の列");}
        // 別名 q の行は、主キーで1つに決まる。行を足すだけなら、キーは無い。
        if(staged.Keys.Length!=0&&!staged.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(relation.PrimaryKey)){throw Different("行を選ぶキー");}
        if(staged.Rows is{} rows&&(!this.stages.TryGetValue(rows,out var remade)||remade.Source!=staged.Table||remade.Selected is not{} names||!names.SequenceEqual(staged.Remade,StringComparer.Ordinal)
            ||!names.SequenceEqual(relation.Columns.Select(static column=>column.Name).Where(name=>!relation.Computed.Contains(name)),StringComparer.Ordinal))){throw Different("途中の表の列");}
        string[] changed=[..staged.Rules.Where(static rule=>rule.Action=="Update").SelectMany(static rule=>rule.Values).Select(static pair=>pair.Column)];
        if(staged.Rows is null&&changed.Intersect(relation.PrimaryKey,StringComparer.OrdinalIgnoreCase).Any()){throw Different("主キーの書き直し方");}
        // 検査を止めている間に参照が切れうる外部キーは、どれも自分で調べる。
        static string Named((string Table,string[] Columns) item)=>item.Table+"("+string.Join(",",item.Columns.Order(StringComparer.Ordinal))+")";
        var needed=relation.Incoming.Where(item=>staged.DeletesUnchecked||staged.Rows is not null&&item.Columns.Intersect(changed,StringComparer.OrdinalIgnoreCase).Any()).Select(Named);
        if(needed.Except(staged.Checked.Select(Named),StringComparer.OrdinalIgnoreCase).Any()){throw Different("ほかの表から参照されている値の検査");}

        bool Holds(string name,(string Name,MySqlColumnType Type)[] expected)=>this.stages.TryGetValue(name,out var stage)&&stage.Source is null&&stage.PrimaryKey.Length+stage.UniqueKeys.Length+stage.Checks.Length==0
            &&stage.Columns.Select(column=>(column.Name,Form(Declared(column.Type,this.routine.DatabaseCollation)))).SequenceEqual(expected.Select(static column=>(column.Name,Form(column.Type))));
        static string Form(MySqlColumnType type)=>type.Name+" "+Shape(type).TypeText+" "+Shape(type).Label;
    }
    private void Staged(MySqlStaged staged){
        foreach(var copy in staged.Copies){this.Refresh(copy);}
        var written=this.Relation(staged.Table);
        if(written is not null){this.Match(staged,written);}
        if(staged.Source is not{} source){
            var only=staged.Rules.Single();
            this.staged=true;
            this.Statement(only.Action=="Delete"?new MySqlDelete(null,staged.Table,"q",only.Test):new MySqlUpdate(null,staged.Table,"q",only.Values,only.Test){CountsMatched=true});
            this.staged=false;
            return;
        }
        if(!this.stages.TryGetValue(source.Table,out var stage)||stage.Source is not null||!stage.Columns.Select(static column=>column.Name).SequenceEqual(source.Columns,StringComparer.Ordinal)){throw Refuse($"MERGE の相手の行を入れる表 {source.Table} の形が分かりません。");}
        MySqlColumnType[] types=[..stage.Columns.Select(column=>Declared(column.Type,this.routine.DatabaseCollation))];
        this.scope=null;
        var rows=this.Failing(()=>this.Query(source.Query!,(index,value)=>{
            if(value.Kind==MySqlKind.Null){return new("CAST(NULL AS "+Shape(types[index]).TypeText+")",MySqlKind.Null,"");}
            var stored=this.Stored(value,types[index],true,"列 "+source.Columns[index],out var check);
            return check?throw Refuse($"MERGE の相手の列 {source.Columns[index]} の長さを超えうる文字を入れています。元の DB ではエラーになりますが、同じエラーを出せません。"):value with{Sql=stored,IsCondition=false,Shown=null,OnlyShown=false};
        }));
        if(rows.Columns.Count!=types.Length){throw Refuse("MERGE の相手の行の、列の数が違います。");}
        var (relation,_)=this.Written(null,staged.Table,"q");
        if(relation.Work is not null){throw Refuse("手続きの中だけの表への MERGE は、変換できません。");}
        var target=new Row("q",null);
        foreach(var (name,type) in relation.Columns){target.Columns.Add((name,Shape(type) with{Sql="[q]."+Quote(name)}));}
        var item=new Row("s",null);
        for(var index=0;index<types.Length;index++){item.Columns.Add((source.Columns[index],Shape(types[index]) with{Sql="[s]."+Quote(source.Columns[index])}));}
        var text=new global::System.Text.StringBuilder($"MERGE {relation.Text} AS [q] USING ({rows.Sql}) AS [s]({string.Join(",",source.Columns.Select(Quote))}) ON {See(MySqlMatch.Both,()=>this.Condition(staged.On!))}");
        foreach(var rule in staged.Rules){
            text.Append("\n WHEN ").Append(rule.Match switch{MySqlMatch.Both=>"MATCHED",MySqlMatch.OnlySource=>"NOT MATCHED",_=>"NOT MATCHED BY SOURCE"});
            if(rule.Test is{} test){text.Append(" AND ").Append(See(rule.Match,()=>this.Condition(test)));}
            text.Append(" THEN ");
            if(rule.Action=="Delete"){
                text.Append("DELETE");
                continue;
            }
            string[] values=[..rule.Values.Select(pair=>pair.Column.Equals(relation.Identity,StringComparison.OrdinalIgnoreCase)?throw Refuse($"番号を自動で付ける列 {pair.Column} へ、値を書く MERGE は、変換できません。")
                :See(rule.Match,()=>this.Stored(this.Translate(pair.Value),Column(relation,pair.Column),true,"列 "+pair.Column,out _)))];
            if(rule.Action=="Update"){
                RefuseTouched(relation,rule.Values.Select(static pair=>pair.Column));
                text.Append("UPDATE SET ").AppendJoin(',',rule.Values.Zip(values,static (pair,value)=>Quote(pair.Column)+"="+value));
            }else{
                RefuseUnfilled(relation,rule.Values.Select(static pair=>pair.Column));
                text.Append("INSERT(").AppendJoin(',',rule.Values.Select(static pair=>Quote(pair.Column))).Append(") VALUES(").AppendJoin(',',values).Append(')');
            }
        }
        this.scope=null;
        this.Line(this.Headed(text.ToString())+";");

        string See(MySqlMatch match,Func<string> translate){
            this.scope=new(null);
            if(match!=MySqlMatch.OnlySource){this.scope.Rows.Add(target);}
            if(match!=MySqlMatch.OnlyTarget){this.scope.Rows.Add(item);}
            return this.Failing(translate);
        }
    }
}
