using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>本体から切り出した式か SQL。</summary>
/// <param name="Text">切り出した文字。INTO の部分は、同じ長さの空白に置き換えてある。</param>
/// <param name="Start">本体の中での位置。</param>
internal sealed record PlPiece(string Text,int Start);
/// <summary>PL/pgSQL の文。</summary>
internal abstract record PlStatement(int Start);
internal sealed record PlBlock(int Start,string? Label,PlDeclaration[] Declarations,PlStatement[] Body,PlHandler[] Handlers):PlStatement(Start);
/// <param name="Type">型を書いた部分。別名の宣言では、元の名前。</param>
internal sealed record PlDeclaration(int Start,string Name,PlPiece Type,bool IsConstant,bool IsNotNull,PlPiece? Value,bool IsAlias);
/// <param name="Conditions">条件の名前。SQLSTATE は、5文字の番号。</param>
internal sealed record PlHandler(int Start,string[] Conditions,PlStatement[] Body);
internal sealed record PlAssign(int Start,string[] Target,PlPiece Value):PlStatement(Start);
internal sealed record PlIf(int Start,(PlPiece Condition,PlStatement[] Body)[] Branches,PlStatement[]? Otherwise):PlStatement(Start);
internal sealed record PlCase(int Start,PlPiece? Tested,(PlPiece Values,PlStatement[] Body)[] Branches,PlStatement[]? Otherwise):PlStatement(Start);
/// <summary>LOOP と WHILE。条件が無ければ LOOP。</summary>
internal sealed record PlLoop(int Start,string? Label,PlPiece? Condition,PlStatement[] Body):PlStatement(Start);
internal sealed record PlForRange(int Start,string? Label,string Name,bool IsReverse,PlPiece From,PlPiece To,PlPiece? By,PlStatement[] Body):PlStatement(Start);
internal sealed record PlForRows(int Start,string? Label,string[][] Targets,PlPiece Query,PlStatement[] Body):PlStatement(Start);
internal sealed record PlExit(int Start,bool IsContinue,string? Label,PlPiece? Condition):PlStatement(Start);
internal sealed record PlReturn(int Start,PlPiece? Value):PlStatement(Start);
internal sealed record PlReturnNext(int Start,PlPiece? Value):PlStatement(Start);
internal sealed record PlReturnQuery(int Start,PlPiece Query):PlStatement(Start);
/// <param name="Format">文の形。何も書かない RAISE では null。</param>
internal sealed record PlRaise(int Start,string Level,string? Format,PlPiece[] Arguments):PlStatement(Start);
/// <summary>そのまま実行する SQL。</summary>
/// <param name="Kind">最初の語(小文字)。</param>
/// <param name="Targets">INTO の後に書いた変数。INTO が無ければ null。</param>
internal sealed record PlSql(int Start,string Kind,PlPiece Text,string[][]? Targets,bool IsStrict):PlStatement(Start);
internal sealed record PlPerform(int Start,PlPiece Query):PlStatement(Start);
internal sealed record PlDiagnostics(int Start,(string[] Target,string Item)[] Items):PlStatement(Start);
internal sealed record PlNull(int Start):PlStatement(Start);
/// <summary>COMMIT か ROLLBACK。</summary>
internal sealed record PlEndTransaction(int Start,bool IsCommit):PlStatement(Start);

/// <summary>
/// PL/pgSQL の本体を読む。文の区切り方は PostgreSQL と同じで、字句に分ける所は PostgreSQL 自身の部品を使う。
/// 知らない文は、読み飛ばさずに断る。
/// </summary>
internal sealed class PlpgsqlSyntax{
    private const int DepthLimit=100;
    private static readonly HashSet<string> reserved=["all","begin","by","case","declare","else","end","execute","for","foreach","from","if","in","into","loop","not","null","or","strict","then","to","using","when","while"];
    private readonly record struct Token(int Start,int End,string Text,bool IsWord){
        // 引用符の無い語を、小文字で。
        internal string Word=>this.IsWord&&this.Text[0]!='"'?this.Text.ToLowerInvariant():"";
    }
    private readonly string text;
    private readonly Token[] tokens;
    private int index,depth;
    /// <summary>名前が列と変数の両方に当たるときの決まり。</summary>
    internal PgConflict Conflict{get;private set;}=PgConflict.Error;

    internal PlpgsqlSyntax(string text){
        this.text=text;
        var scanned=Pg.Parser.Scan(text);
        if(!scanned.IsSuccess){throw new TranslationUnsupportedException("PGP001","本体を読めません。"+scanned.Error?.Message,1,1);}
        this.tokens=[..scanned.Value.Tokens.Where(static token=>token.Token is not(Pg.Token.SqlComment or Pg.Token.CComment)).Select(token=>{
            var part=text[token.Start..token.End];
            return new Token(token.Start,token.End,part,token.Token is Pg.Token.Ident||char.IsAsciiLetter(part[0])&&token.KeywordKind!=Pg.KeywordKind.NoKeyword);
        })];
    }
    /// <summary>本体の中に、その語があるか。引用符で囲んだ名前と、文字の定数の中は見ない。</summary>
    internal bool Uses(string word)=>this.tokens.Any(token=>token.Word==word);
    /// <summary>本体に出てくる全部の名前。</summary>
    internal IEnumerable<string> Words=>this.tokens.Where(static token=>token.IsWord).Select(static token=>Unquote(token.Text));

    /// <summary>手続き言語の本体。</summary>
    internal PlBlock Body(){
        while(this.Is("#")){
            this.index++;
            var option=this.Name();
            var value=this.Name();
            if(option!="variable_conflict"){throw this.Unsupported(this.Start,$"指定 #{option} は、変換できません。");}
            this.Conflict=value switch{"error"=>PgConflict.Error,"use_variable"=>PgConflict.Variable,"use_column"=>PgConflict.Column,_=>throw this.Unsupported(this.Start,"#variable_conflict の値を読めません。")};
        }
        var block=this.Statement() as PlBlock??throw this.Unsupported(0,"本体が BEGIN … END の形ではありません。");
        if(this.index<this.tokens.Length){throw this.Unsupported(this.Start,"END の後に、まだ文があります。");}
        return block;
    }
    /// <summary>LANGUAGE sql の手続きの本体。; で区切った SQL の文が並ぶ。</summary>
    internal PlBlock Statements(){
        this.Conflict=PgConflict.Column;
        // BEGIN ATOMIC … END の形なら、中の文だけを読む。
        var first=0;
        var last=this.tokens.Length;
        for(var position=0;position+1<last;position++){
            if(this.tokens[position].Word=="begin"&&this.tokens[position+1].Word=="atomic"){
                first=position+2;
                last=Array.FindLastIndex(this.tokens,static token=>token.Word=="end");
                break;
            }
        }
        var body=new List<PlStatement>();
        for(this.index=first;this.index<last;){
            var start=this.Start;
            var from=this.index;
            while(this.index<last&&!this.Is(";")){this.index++;}
            if(this.index>from){body.Add(new PlSql(start,this.tokens[from].Word,this.Piece(from,this.index),null,false));}
            this.index++;
        }
        return new(0,null,[],[..body],[]);
    }

    // ---- 字句 ----
    private int Start=>this.index<this.tokens.Length?this.tokens[this.index].Start:this.text.Length;
    private string Word=>this.index<this.tokens.Length?this.tokens[this.index].Word:"";
    private bool Is(string symbol)=>this.index<this.tokens.Length&&!this.tokens[this.index].IsWord&&this.tokens[this.index].Text==symbol;
    private bool Take(string text){
        if(this.Word!=text&&!this.Is(text)){return false;}
        this.index++;
        return true;
    }
    private void Expect(string text){
        if(!this.Take(text)){throw this.Unsupported(this.Start,$"ここには {text} が要ります。");}
    }
    private static string Unquote(string text)=>text[0]=='"'?text[1..^1].Replace("\"\"","\"",StringComparison.Ordinal):text.ToLowerInvariant();
    private string Name(){
        // 番号で書く引数への代入もある。
        if(this.index>=this.tokens.Length||!this.tokens[this.index].IsWord&&this.tokens[this.index].Text[0]!='$'){throw this.Unsupported(this.Start,"ここには名前が要ります。");}
        return Unquote(this.tokens[this.index++].Text);
    }
    private string[] Names(){
        var names=new List<string>{this.Name()};
        while(this.Take(".")){names.Add(this.Name());}
        return [..names];
    }
    private string[][] Targets(){
        var targets=new List<string[]>{this.Names()};
        while(this.Take(",")){targets.Add(this.Names());}
        return [..targets];
    }
    private PlPiece Piece(int from,int to)=>new(this.text[this.tokens[from].Start..this.tokens[to-1].End],this.tokens[from].Start);
    // 終わりの語か記号が、かっこの外に出てくるまで。終わりの物は読まない。
    private PlPiece Until(params ReadOnlySpan<string> ends){
        var from=this.index;
        var inside=0;
        for(;this.index<this.tokens.Length;this.index++){
            var token=this.tokens[this.index];
            var mark=token.IsWord?token.Word:token.Text;
            if(inside==0&&mark.Length>0&&ends.Contains(mark)){
                return this.index>from?this.Piece(from,this.index):throw this.Unsupported(this.Start,"ここには式が要ります。");
            }
            if(mark==";"){break;}
            if(mark is "(" or "["){inside++;}
            else if(mark is ")" or "]"){inside--;}
        }
        throw this.Unsupported(this.Start,$"{string.Join("か ",ends.ToArray())} が見つかりません。");
    }
    private TranslationUnsupportedException Unsupported(int start,string message){
        var before=this.text.AsSpan(0,start);
        return new("PGP002",message,before.Count('\n')+1,before.Length-before.LastIndexOf('\n'));
    }

    // ---- 文 ----
    private PlStatement[] Block(params ReadOnlySpan<string> ends){
        if(++this.depth>DepthLimit){throw this.Unsupported(this.Start,"文の入れ子が深すぎます。");}
        var statements=new List<PlStatement>();
        while(!ends.Contains(this.Word)){
            if(this.index>=this.tokens.Length){throw this.Unsupported(this.Start,"END が足りません。");}
            statements.Add(this.Statement());
        }
        this.depth--;
        return [..statements];
    }
    private PlStatement Statement(){
        var start=this.Start;
        string? label=null;
        if(this.Take("<<")){
            label=this.Name();
            this.Expect(">>");
        }
        var word=this.Word;
        if(label is not null&&word is not("declare" or "begin" or "loop" or "while" or "for" or "foreach")){throw this.Unsupported(start,"名前を付けられるのは、BEGIN と繰り返しだけです。");}
        if(this.IsAssignment()){
            var target=this.Names();
            this.index++;
            var value=this.Until(";");
            this.index++;
            return new PlAssign(start,target,value);
        }
        this.index++;
        switch(word){
            case "declare" or "begin":this.index--;return this.Nested(start,label);
            case "if":return this.If(start);
            case "case":return this.Case(start);
            case "loop":return new PlLoop(start,label,null,this.LoopBody(label));
            case "while":{
                var condition=this.Until("loop");
                this.index++;
                return new PlLoop(start,label,condition,this.LoopBody(label));
            }
            case "for":return this.For(start,label);
            case "exit" or "continue":{
                var target=this.Is(";")||this.Word=="when"?null:this.Name();
                var condition=this.Take("when")?this.Until(";"):null;
                this.Expect(";");
                return new PlExit(start,word=="continue",target,condition);
            }
            case "return":return this.Return(start);
            case "raise":return this.Raise(start);
            case "perform":{
                var query=this.Until(";");
                this.index++;
                return new PlPerform(start,query);
            }
            case "get":return this.Diagnostics(start);
            case "null":this.Expect(";");return new PlNull(start);
            case "commit" or "rollback":
                if(!this.Take(";")){throw this.Unsupported(start,$"{word.ToUpperInvariant()} のこの書き方は、変換できません。");}
                return new PlEndTransaction(start,word=="commit");
            case "select" or "with" or "insert" or "update" or "delete" or "merge" or "call":this.index--;return this.Sql(start,word);
            case "execute":throw this.Unsupported(start,"文字列で組み立てた SQL を実行する EXECUTE は、変換できません。");
            case "open" or "fetch" or "move" or "close":throw this.Unsupported(start,"カーソルは、変換できません。");
            case "foreach":throw this.Unsupported(start,"配列を順に読む FOREACH は、変換できません。");
            case "assert":throw this.Unsupported(start,"ASSERT は、元の DB の設定で動きが変わるため、変換できません。");
            default:throw this.Unsupported(start,$"{(word.Length>0?word.ToUpperInvariant():this.tokens[this.index-1].Text)} で始まる文は、変換できません。");
        }
    }
    // 予約語でない語は、変数の名前にも使える。後ろに代入の記号があれば、代入の文になる。
    private bool IsAssignment(){
        if(this.index>=this.tokens.Length||reserved.Contains(this.Word)||!this.tokens[this.index].IsWord&&this.tokens[this.index].Text[0]!='$'){return false;}
        var next=this.index+1;
        while(next+1<this.tokens.Length&&this.tokens[next].Text=="."&&this.tokens[next+1].IsWord){next+=2;}
        if(next>=this.tokens.Length){return false;}
        if(this.tokens[next].Text=="["){throw this.Unsupported(this.Start,"配列の要素への代入は、変換できません。");}
        return this.tokens[next].Text is ":=" or "=";
    }
    private PlBlock Nested(int start,string? label){
        var declarations=new List<PlDeclaration>();
        if(this.Take("declare")){
            while(this.Word!="begin"){
                if(!this.Take("declare")){declarations.Add(this.Declaration());}
            }
        }
        this.Expect("begin");
        var body=this.Block("end","exception");
        var handlers=new List<PlHandler>();
        if(this.Take("exception")){
            while(this.Word=="when"){
                var at=this.Start;
                this.index++;
                var conditions=new List<string>();
                do{
                    if(this.Take("sqlstate")){conditions.Add(this.Text());}
                    else{conditions.Add(this.Name());}
                }while(this.Take("or"));
                this.Expect("then");
                handlers.Add(new(at,[..conditions],this.Block("when","end")));
            }
        }
        this.Expect("end");
        this.End(label);
        return new(start,label,[..declarations],body,[..handlers]);
    }
    private void End(string? label){
        if(!this.Is(";")&&this.index<this.tokens.Length&&this.Name()!=label){throw this.Unsupported(this.Start,"END の後の名前が、始めに付けた名前と違います。");}
        // 一番外側の END の後の ; は、省ける。
        if(this.index<this.tokens.Length){this.Expect(";");}
    }
    private PlDeclaration Declaration(){
        var start=this.Start;
        var name=this.Name();
        if(this.Take("alias")){
            this.Expect("for");
            var original=this.index;
            this.Name();
            this.Expect(";");
            return new(start,name,this.Piece(original,original+1),false,false,null,true);
        }
        var isConstant=this.Take("constant");
        if(this.Word is "cursor" or "no" or "scroll" or "refcursor"){throw this.Unsupported(start,$"カーソル {name} は、変換できません。");}
        var type=this.Until(";",":=","=","default","not","collate");
        if(this.Word=="collate"){throw this.Unsupported(this.Start,"変数の照合順序の指定は、変換できません。");}
        var isNotNull=this.Take("not");
        if(isNotNull){this.Expect("null");}
        PlPiece? value=null;
        if(this.Take(":=")||this.Take("=")||this.Take("default")){value=this.Until(";");}
        this.Expect(";");
        return new(start,name,type,isConstant,isNotNull,value,false);
    }
    private PlIf If(int start){
        var branches=new List<(PlPiece,PlStatement[])>();
        PlStatement[]? otherwise=null;
        do{
            var condition=this.Until("then");
            this.index++;
            branches.Add((condition,this.Block("elsif","elseif","else","end")));
        }while(this.Take("elsif")||this.Take("elseif"));
        if(this.Take("else")){otherwise=this.Block("end");}
        this.Expect("end");
        this.Expect("if");
        this.Expect(";");
        return new(start,[..branches],otherwise);
    }
    private PlCase Case(int start){
        var tested=this.Word=="when"?null:this.Until("when");
        var branches=new List<(PlPiece,PlStatement[])>();
        PlStatement[]? otherwise=null;
        while(this.Take("when")){
            var values=this.Until("then");
            this.index++;
            branches.Add((values,this.Block("when","else","end")));
        }
        if(this.Take("else")){otherwise=this.Block("end");}
        this.Expect("end");
        this.Expect("case");
        this.Expect(";");
        return new(start,tested,[..branches],otherwise);
    }
    private PlStatement[] LoopBody(string? label){
        var body=this.Block("end");
        this.Expect("end");
        this.Expect("loop");
        this.End(label);
        return body;
    }
    private PlStatement For(int start,string? label){
        var targets=this.Targets();
        this.Expect("in");
        if(this.Word=="execute"){throw this.Unsupported(start,"文字列で組み立てた SQL を実行する EXECUTE は、変換できません。");}
        var isReverse=this.Take("reverse");
        var from=this.Until("loop","..");
        if(!this.Take("..")){
            if(isReverse){throw this.Unsupported(start,"REVERSE は、整数の繰り返しだけに書けます。");}
            this.index++;
            return new PlForRows(start,label,targets,from,this.LoopBody(label));
        }
        if(targets is not [[var name]]){throw this.Unsupported(start,"整数の繰り返しの変数は、1つだけです。");}
        var to=this.Until("loop","by");
        var by=this.Take("by")?this.Until("loop"):null;
        this.index++;
        return new PlForRange(start,label,name,isReverse,from,to,by,this.LoopBody(label));
    }
    private PlStatement Return(int start){
        if(this.Take("next")){
            var row=this.Is(";")?null:this.Until(";");
            this.index++;
            return new PlReturnNext(start,row);
        }
        if(this.Take("query")){
            if(this.Word=="execute"){throw this.Unsupported(start,"文字列で組み立てた SQL を実行する EXECUTE は、変換できません。");}
            var query=this.Until(";");
            this.index++;
            return new PlReturnQuery(start,query);
        }
        var value=this.Is(";")?null:this.Until(";");
        this.index++;
        return new PlReturn(start,value);
    }
    private PlRaise Raise(int start){
        if(this.Take(";")){return new(start,"exception",null,[]);}
        var level="exception";
        if(this.Word is "debug" or "log" or "info" or "notice" or "warning" or "exception"){
            level=this.Word;
            this.index++;
        }
        if(this.index>=this.tokens.Length||this.tokens[this.index].IsWord){throw this.Unsupported(start,"条件の名前や番号だけの RAISE と、USING だけの RAISE は、変換できません。");}
        var format=this.Text();
        var arguments=new List<PlPiece>();
        while(this.Take(",")){arguments.Add(this.Until(",",";","using"));}
        if(this.Word=="using"){throw this.Unsupported(this.Start,"RAISE の USING は、変換できません。");}
        this.Expect(";");
        return new(start,level,format,[..arguments]);
    }
    // 文字の定数。
    private string Text(){
        if(this.index>=this.tokens.Length){throw this.Unsupported(this.Start,"ここには文字の定数が要ります。");}
        var token=this.tokens[this.index++];
        if(token.Text[0] is '\'' or '$' or 'E' or 'e'&&Pg.Parser.ParseExpression(token.Text) is{IsSuccess:true,Value.AConst:{ValCase:Pg.A_Const.ValOneofCase.Sval} constant}){return constant.Sval.Sval;}
        throw this.Unsupported(token.Start,"ここには文字の定数が要ります。");
    }
    private PlDiagnostics Diagnostics(int start){
        this.Take("current");
        if(this.Word=="stacked"){throw this.Unsupported(start,"GET STACKED DIAGNOSTICS は、エラーの文が製品ごとに違うため、変換できません。");}
        this.Expect("diagnostics");
        var items=new List<(string[],string)>();
        do{
            var target=this.Names();
            if(!this.Take(":=")){this.Expect("=");}
            items.Add((target,this.Name()));
        }while(this.Take(","));
        this.Expect(";");
        return new(start,[..items]);
    }
    // SQL の文。INTO の部分は、位置が変わらないように空白へ置き換える。
    private PlSql Sql(int start,string word){
        var from=this.index;
        var into=(From:0,To:0);
        string[][]? targets=null;
        var isStrict=false;
        while(!this.Is(";")){
            if(this.index>=this.tokens.Length){throw this.Unsupported(start,"文の終わりの ; がありません。");}
            if(this.Word!="into"||this.index>from&&this.tokens[this.index-1].Word is "insert" or "merge"){
                this.index++;
                continue;
            }
            if(targets is not null){throw this.Unsupported(this.Start,"INTO が2つあります。");}
            var begin=this.Start;
            this.index++;
            isStrict=this.Take("strict");
            targets=this.Targets();
            into=(begin,this.tokens[this.index-1].End);
        }
        var piece=this.Piece(from,this.index);
        this.index++;
        if(targets is not null){
            // 文の最後の INTO は、切り出した中に入っている。
            var (left,right)=(into.From-piece.Start,into.To-piece.Start);
            piece=piece with{Text=piece.Text[..left]+string.Concat(piece.Text[left..right].Select(static letter=>letter=='\n'?'\n':' '))+piece.Text[right..]};
        }
        return new(start,word,piece,targets,isStrict);
    }
}
