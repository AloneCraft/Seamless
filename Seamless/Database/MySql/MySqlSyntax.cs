using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Seamless.Database.MySql;

// ---- 式 ----
internal enum MySqlLiteralKind{Null,True,False,Integer,Decimal,Double,Text,Hex,Bits,Date,Time,Timestamp}
internal abstract record MySqlExpression;
internal sealed record MySqlLiteral(MySqlLiteralKind Kind,string Text):MySqlExpression;
/// <summary>列か変数。DB の名前や表の名前が前に付くこともある。</summary>
internal sealed record MySqlName(string[] Parts):MySqlExpression;
internal sealed record MySqlUnary(string Operator,MySqlExpression Operand):MySqlExpression;
internal sealed record MySqlBinary(string Operator,MySqlExpression Left,MySqlExpression Right):MySqlExpression;
/// <param name="What">NULL、TRUE、FALSE、UNKNOWN のどれか。</param>
internal sealed record MySqlIs(MySqlExpression Operand,string What,bool Not):MySqlExpression;
internal sealed record MySqlBetween(MySqlExpression Operand,MySqlExpression Low,MySqlExpression High,bool Not):MySqlExpression;
internal sealed record MySqlInList(MySqlExpression Operand,MySqlExpression[] Items,bool Not):MySqlExpression;
internal sealed record MySqlInQuery(MySqlExpression Operand,MySqlQuery Query,bool Not):MySqlExpression;
internal sealed record MySqlLike(MySqlExpression Operand,MySqlExpression Pattern,MySqlExpression? Escape,bool Not):MySqlExpression;
internal sealed record MySqlExists(MySqlQuery Query):MySqlExpression;
internal sealed record MySqlScalarQuery(MySqlQuery Query):MySqlExpression;
internal sealed record MySqlCase(MySqlExpression? Input,(MySqlExpression When,MySqlExpression Then)[] Branches,MySqlExpression? Else):MySqlExpression;
internal sealed record MySqlCast(MySqlExpression Operand,MySqlDeclaredType Type):MySqlExpression;
internal sealed record MySqlCollate(MySqlExpression Operand,string Collation):MySqlExpression;
/// <summary>日付に、数と単位で書いた間隔を足す。</summary>
internal sealed record MySqlDateMove(MySqlExpression Operand,MySqlExpression Amount,string Unit,bool Subtract):MySqlExpression;
/// <param name="Unit">EXTRACT や TIMESTAMPDIFF の、日付の単位。</param>
internal sealed record MySqlCall(string Name,MySqlExpression[] Arguments,bool Distinct=false,string? Unit=null,string? Schema=null):MySqlExpression;
/// <summary>OVER の付いた関数。</summary>
internal sealed record MySqlOver(MySqlCall Call,MySqlWindow Window):MySqlExpression;
/// <param name="Name">元にする、WINDOW 句の名前。</param>
/// <param name="Frame">null なら、範囲を書いていない。</param>
internal sealed record MySqlWindow(string? Name,MySqlExpression[] Partition,MySqlOrder[] Order,MySqlFrame? Frame);
/// <param name="Rows">行の数で数えるか。false なら RANGE。</param>
internal sealed record MySqlFrame(bool Rows,MySqlEdge First,MySqlEdge Last);
/// <param name="Place">UNBOUNDED PRECEDING、PRECEDING、CURRENT ROW、FOLLOWING、UNBOUNDED FOLLOWING のどれか。</param>
internal sealed record MySqlEdge(string Place,MySqlExpression? Count=null);

/// <summary>書かれた型。符号や照合順序も持つ。</summary>
internal sealed record MySqlDeclaredType(string Name,long? Length=null,int? Scale=null,bool Unsigned=false,string? CharacterSet=null,string? Collation=null);

// ---- 問い合わせ ----
internal abstract record MySqlQuery{
    internal MySqlCommonTable[] Tables{get;init;}=[];
    internal MySqlOrder[] Order{get;init;}=[];
    internal MySqlExpression? Offset{get;init;}
    internal MySqlExpression? Count{get;init;}
    internal string[] Into{get;init;}=[];
}
internal sealed record MySqlSelect(bool Distinct,MySqlItem[] Items,MySqlSource? From,MySqlExpression? Where,MySqlExpression[] GroupBy,MySqlExpression? Having):MySqlQuery{
    /// <summary>WINDOW 句の、名前の付いた窓。</summary>
    internal (string Name,MySqlWindow Window)[] Windows{get;init;}=[];
}
/// <param name="Operator">UNION、INTERSECT、EXCEPT のどれか。</param>
internal sealed record MySqlSetQuery(string Operator,bool All,MySqlQuery Left,MySqlQuery Right):MySqlQuery;
/// <param name="IsRecursive">RECURSIVE と書いてあるか。</param>
/// <param name="Depth">書いてある、再帰の回数の上限。</param>
internal sealed record MySqlCommonTable(string Name,string[] Columns,MySqlQuery Query,bool IsRecursive=false,long? Depth=null);
/// <param name="Expression">null なら * である。</param>
/// <param name="Name">別名。無ければ、MySQL と同じく、書いた文字のまま。</param>
internal sealed record MySqlItem(MySqlExpression? Expression,string? Qualifier,string? Name,string Text);
internal sealed record MySqlOrder(MySqlExpression Expression,bool Descending);
internal abstract record MySqlSource;
internal sealed record MySqlTableSource(string? Schema,string Name,string Alias):MySqlSource;
internal sealed record MySqlDerivedSource(MySqlQuery Query,string Alias,string[] Columns):MySqlSource;
/// <param name="Kind">INNER、LEFT、RIGHT のどれか。</param>
internal sealed record MySqlJoin(string Kind,MySqlSource Left,MySqlSource Right,MySqlExpression? On,string[] Using):MySqlSource;

// ---- 文 ----
internal abstract record MySqlStatement;
internal sealed record MySqlBlock(string? Label,MySqlStatement[] Statements):MySqlStatement;
internal sealed record MySqlDeclare(string[] Names,MySqlDeclaredType Type,MySqlExpression? Default):MySqlStatement;
internal sealed record MySqlHandler(string Action,string[] Conditions,MySqlStatement Body):MySqlStatement;
internal sealed record MySqlSet((string Name,MySqlExpression Value)[] Assignments):MySqlStatement;
internal sealed record MySqlIf((MySqlExpression Condition,MySqlStatement[] Statements)[] Branches,MySqlStatement[]? Else):MySqlStatement;
internal sealed record MySqlCaseStatement(MySqlExpression? Input,(MySqlExpression When,MySqlStatement[] Statements)[] Branches,MySqlStatement[]? Else):MySqlStatement;
/// <param name="Kind">WHILE、REPEAT、LOOP のどれか。</param>
internal sealed record MySqlLoop(string Kind,string? Label,MySqlExpression? Condition,MySqlStatement[] Statements):MySqlStatement;
internal sealed record MySqlJump(bool Again,string Label):MySqlStatement;
internal sealed record MySqlReturn(MySqlExpression Value):MySqlStatement;
internal sealed record MySqlQueryStatement(MySqlQuery Query):MySqlStatement;
internal sealed record MySqlInsert(string? Schema,string Table,string[] Columns,MySqlExpression?[][] Rows,MySqlQuery? Query):MySqlStatement{
    /// <summary>足した後に、最後の番号を覚えているか。番号の列が無いので無くしているなら false、どちらも書いていなければ null。</summary>
    internal bool? Numbers{get;init;}
}
internal sealed record MySqlUpdate(string? Schema,string Table,string Alias,(string Column,MySqlExpression Value)[] Assignments,MySqlExpression? Where):MySqlStatement{
    /// <summary>次の ROW_COUNT() が、値の変わらない行も数えるか。</summary>
    internal bool CountsMatched{get;init;}
}
internal sealed record MySqlDelete(string? Schema,string Table,string Alias,MySqlExpression? Where):MySqlStatement;
/// <param name="Kind">START、COMMIT、ROLLBACK、SAVEPOINT、ROLLBACK TO のどれか。Seamless が書いた、開いている取引の中かの調べは PROBE、調べた後の始まりは BEGIN。</param>
internal sealed record MySqlTransaction(string Kind,string? Name=null):MySqlStatement;
internal sealed record MySqlSignal(string? State,MySqlExpression? Message,MySqlExpression? Number):MySqlStatement;
internal sealed record MySqlCallStatement(string? Schema,string Name,MySqlExpression[] Arguments):MySqlStatement;

/// <summary>定義を読むときの、sql_mode の指定。字句の切り方と、演算子の強さが変わる物だけを見る。</summary>
internal readonly record struct MySqlMode(bool AnsiQuotes,bool PipesAreConcat,bool NoBackslash,bool HighNot,bool Strict,bool DivisionFails){
    internal static MySqlMode Of(string text){
        var modes=text.Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase);
        var strict=modes.Contains("STRICT_TRANS_TABLES")||modes.Contains("STRICT_ALL_TABLES");
        return new(modes.Contains("ANSI_QUOTES"),modes.Contains("PIPES_AS_CONCAT"),modes.Contains("NO_BACKSLASH_ESCAPES"),modes.Contains("HIGH_NOT_PRECEDENCE"),strict,strict&&modes.Contains("ERROR_FOR_DIVISION_BY_ZERO"));
    }
}

/// <summary>
/// MySQL の問い合わせと、手続きや関数の本体を読む。読めない形は、理由を付けて <see cref="NotSupportedException"/> にする。
/// 公開の文法は使用条件が合わないため、MySQL の説明書の決まりから手で書き、実物が付ける括弧と比べて確かめた。
/// </summary>
internal sealed partial class MySqlSyntax{
    private enum TokenKind{Word,Quoted,Text,Integer,Decimal,Double,Hex,Bits,Symbol,End}
    private readonly record struct Token(TokenKind Kind,string Text,int Start,int End);
    // AS の無い別名と見なさない語。
    private static readonly FrozenSet<string> reserved=new[]{"FROM","WHERE","GROUP","HAVING","ORDER","LIMIT","UNION","INTERSECT","EXCEPT","ON","USING","JOIN","INNER","LEFT","RIGHT","CROSS","NATURAL",
        "STRAIGHT_JOIN","INTO","FOR","SET","AS","WINDOW","WHEN","THEN","ELSE","END","AND","OR","XOR","NOT","IS","IN","LIKE","BETWEEN","REGEXP","RLIKE","DIV","MOD","COLLATE","ASC","DESC","SEPARATOR",
        "USE","FORCE","IGNORE","PARTITION","LOCK","VALUES","SELECT","DO","UNTIL","ESCAPE","INTERVAL","SOUNDS","MEMBER","WITH","PROCEDURE"}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> units=new[]{"MICROSECOND","SECOND","MINUTE","HOUR","DAY","WEEK","MONTH","QUARTER","YEAR","YEAR_MONTH"}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private readonly string source;
    private readonly MySqlMode mode;
    private readonly List<Token> tokens=[];
    private int position;
    // 再帰の回数の上限の指定。すぐ後ろの字句の番号ごとに持つ。
    private readonly Dictionary<int,long> depths=[];
    private long? depth;
    private MySqlSyntax(string source,MySqlMode mode){
        (this.source,this.mode)=(source,mode);
        this.Scan();
    }
    internal static MySqlQuery Query(string source,MySqlMode mode)=>new MySqlSyntax(source,mode).Whole(static syntax=>syntax.QueryExpression());
    internal static MySqlExpression Expression(string source,MySqlMode mode)=>new MySqlSyntax(source,mode).Whole(static syntax=>syntax.Value());
    internal static MySqlStatement Statement(string source,MySqlMode mode)=>new MySqlSyntax(source,mode).Whole(static syntax=>syntax.Statement());
    /// <summary>名前か語が、いくつ書いてあるか。</summary>
    internal static int Count(string source,MySqlMode mode,string name)=>new MySqlSyntax(source,mode).tokens.Count(token=>token.Kind is TokenKind.Word or TokenKind.Quoted&&token.Text.Equals(name,StringComparison.OrdinalIgnoreCase));
    private T Whole<T>(Func<MySqlSyntax,T> read){
        var result=read(this);
        this.TakeSymbol(";");
        return this.Current.Kind==TokenKind.End?result:throw this.Unread();
    }

    // ---- 字句 ----
    private void Scan(){
        var at=0;
        while(true){
            while(at<this.source.Length&&char.IsWhiteSpace(this.source[at])){at++;}
            if(at==this.source.Length){break;}
            var start=at;
            var character=this.source[at];
            if(character=='#'||character=='-'&&this.Next(at)=='-'&&(at+2==this.source.Length||char.IsWhiteSpace(this.source[at+2])||char.IsControl(this.source[at+2]))){
                while(at<this.source.Length&&this.source[at]!='\n'){at++;}
            }else if(character=='/'&&this.Next(at)=='*'){
                if(at+2<this.source.Length&&this.source[at+2]=='!'){throw new NotSupportedException("版によって働きの変わる注釈(/*! … */)は読めません。");}
                var end=this.source.IndexOf("*/",at+2,StringComparison.Ordinal);
                at=end<0?throw new NotSupportedException("閉じていない注釈があります。"):end+2;
                const string depth="/*+ SET_VAR(cte_max_recursion_depth=";
                if(this.source.AsSpan(start,at-start) is var hint&&hint.StartsWith("/*+",StringComparison.Ordinal)&&hint.Contains("SET_VAR",StringComparison.OrdinalIgnoreCase)){
                    if(!hint.StartsWith(depth,StringComparison.Ordinal)||!hint.EndsWith(") */",StringComparison.Ordinal)||!long.TryParse(hint[depth.Length..^") */".Length],NumberStyles.None,CultureInfo.InvariantCulture,out var limit)){throw new NotSupportedException("文の間だけ設定を変える指定(SET_VAR)は、読めません。");}
                    this.depths[this.tokens.Count]=limit;
                }
            }else if(character is '\'' or '"' or '`'){
                var text=this.Quoted(ref at);
                var kind=character=='`'||character=='"'&&this.mode.AnsiQuotes?TokenKind.Quoted:TokenKind.Text;
                // 続けて書いた文字は、1つにつながる。
                if(kind==TokenKind.Text&&this.tokens is [..,{Kind:TokenKind.Text} before]){this.tokens[^1]=new(TokenKind.Text,before.Text+text,before.Start,at);}
                else{this.tokens.Add(new(kind,text,start,at));}
            }else if(char.IsAsciiDigit(character)||character=='.'&&char.IsAsciiDigit(this.Next(at))&&this.tokens is not [..,{Kind:TokenKind.Word or TokenKind.Quoted}]){this.tokens.Add(this.Number(ref at));}
            else if(character is 'x' or 'X' or 'b' or 'B'&&this.Next(at)=='\''){
                at++;
                var digits=this.Quoted(ref at);
                this.tokens.Add(new(character is 'x' or 'X'?TokenKind.Hex:TokenKind.Bits,digits,start,at));
            }else if(IsWord(character)){
                while(at<this.source.Length&&IsWord(this.source[at])){at++;}
                this.tokens.Add(new(TokenKind.Word,this.source[start..at],start,at));
            }else{
                var symbol=new[]{"<=>","->>","<<",">>","<=",">=","<>","!=","||","&&",":=","->"}.FirstOrDefault(symbol=>string.CompareOrdinal(this.source,start,symbol,0,symbol.Length)==0)??character.ToString();
                at+=symbol.Length;
                this.tokens.Add(new(TokenKind.Symbol,symbol,start,at));
            }
        }
        this.tokens.Add(new(TokenKind.End,"",this.source.Length,this.source.Length));

        static bool IsWord(char character)=>char.IsAsciiLetterOrDigit(character)||character is '_' or '$'||character>='\u0080';
    }
    private char Next(int at)=>at+1<this.source.Length?this.source[at+1]:'\0';
    private string Quoted(ref int at){
        var quote=this.source[at++];
        var text=new StringBuilder();
        while(true){
            if(at==this.source.Length){throw new NotSupportedException("閉じていない引用符があります。");}
            var character=this.source[at++];
            if(character==quote){
                if(at==this.source.Length||this.source[at]!=quote){return text.ToString();}
                at++;
            }else if(character=='\\'&&quote!='`'&&!this.mode.NoBackslash&&at<this.source.Length){
                character=this.source[at++];
                // \% と \_ は、LIKE のために逆斜線も残す。
                if(character is '%' or '_'){text.Append('\\');}
                character=character switch{'0'=>'\0','b'=>'\b','n'=>'\n','r'=>'\r','t'=>'\t','Z'=>'\u001a',_=>character};
            }
            text.Append(character);
        }
    }
    private Token Number(ref int at){
        var start=at;
        if(this.source[at]=='0'&&this.Next(at) is 'x' or 'b'){
            var kind=this.Next(at)=='x'?TokenKind.Hex:TokenKind.Bits;
            at+=2;
            while(at<this.source.Length&&char.IsAsciiHexDigit(this.source[at])){at++;}
            return new(kind,this.source[(start+2)..at],start,at);
        }
        var type=TokenKind.Integer;
        while(at<this.source.Length&&char.IsAsciiDigit(this.source[at])){at++;}
        if(at<this.source.Length&&this.source[at]=='.'){
            type=TokenKind.Decimal;
            at++;
            while(at<this.source.Length&&char.IsAsciiDigit(this.source[at])){at++;}
        }
        if(at<this.source.Length&&this.source[at] is 'e' or 'E'){
            var exponent=at+(this.Next(at) is '+' or '-'?2:1);
            if(exponent<this.source.Length&&char.IsAsciiDigit(this.source[exponent])){
                type=TokenKind.Double;
                at=exponent;
                while(at<this.source.Length&&char.IsAsciiDigit(this.source[at])){at++;}
            }
        }
        if(at<this.source.Length&&(char.IsAsciiLetter(this.source[at])||this.source[at]=='_')){throw new NotSupportedException("数字で始まる名前は、逆引用符で囲んでいないと読めません。");}
        return new(type,this.source[start..at],start,at);
    }

    // ---- 字句を進める ----
    private Token Current=>this.tokens[this.position];
    private Token Ahead(int count=1)=>this.tokens[Math.Min(this.position+count,this.tokens.Count-1)];
    private static bool Is(Token token,string word)=>token.Kind==TokenKind.Word&&token.Text.Equals(word,StringComparison.OrdinalIgnoreCase);
    private static bool IsSymbol(Token token,string symbol)=>token.Kind==TokenKind.Symbol&&token.Text==symbol;
    private bool At(params ReadOnlySpan<string> words){
        for(var index=0;index<words.Length;index++){
            if(!Is(this.Ahead(index),words[index])){return false;}
        }
        return true;
    }
    private bool Take(params ReadOnlySpan<string> words){
        if(!this.At(words)){return false;}
        this.position+=words.Length;
        return true;
    }
    private bool TakeSymbol(string symbol){
        if(!IsSymbol(this.Current,symbol)){return false;}
        this.position++;
        return true;
    }
    private void Need(params ReadOnlySpan<string> words){if(!this.Take(words)){throw this.Unread();}}
    private void NeedSymbol(string symbol){if(!this.TakeSymbol(symbol)){throw this.Unread();}}
    private NotSupportedException Unread()=>new("この書き方は読めません: "+this.Shown());
    private string Shown()=>(this.Current.Kind==TokenKind.End?"(定義の終わり)":this.source.Substring(this.Current.Start,Math.Min(40,this.source.Length-this.Current.Start)).ReplaceLineEndings(" "));
    private string Name(){
        var token=this.Current;
        if(token.Kind is not(TokenKind.Word or TokenKind.Quoted)){throw this.Unread();}
        this.position++;
        return token.Text;
    }
    private T[] List<T>(Func<T> read){
        var items=new List<T>{read()};
        while(this.TakeSymbol(",")){items.Add(read());}
        return [..items];
    }
    private string[] Names(){
        this.NeedSymbol("(");
        var names=this.List(this.Name);
        this.NeedSymbol(")");
        return names;
    }
    private (string? Schema,string Name) Qualified(){
        var name=this.Name();
        return this.TakeSymbol(".")?(name,this.Name()):(null,name);
    }

    // ---- 式。弱い演算子から順に読む ----
    private MySqlExpression Value(){
        var left=this.Exclusive();
        while(this.Take("OR")||!this.mode.PipesAreConcat&&this.TakeSymbol("||")){left=new MySqlBinary("OR",left,this.Exclusive());}
        return left;
    }
    private MySqlExpression Exclusive(){
        var left=this.Both();
        while(this.Take("XOR")){left=new MySqlBinary("XOR",left,this.Both());}
        return left;
    }
    private MySqlExpression Both(){
        var left=this.Negated();
        while(this.Take("AND")||this.TakeSymbol("&&")){left=new MySqlBinary("AND",left,this.Negated());}
        return left;
    }
    private MySqlExpression Negated(){
        if(!this.mode.HighNot&&this.Take("NOT")){return new MySqlUnary("NOT",this.Negated());}
        var operand=this.Comparison();
        foreach(var what in new[]{"TRUE","FALSE","UNKNOWN"}){
            if(this.Take("IS",what)){return new MySqlIs(operand,what,false);}
            if(this.Take("IS","NOT",what)){return new MySqlIs(operand,what,true);}
        }
        return operand;
    }
    private MySqlExpression Comparison(){
        var left=this.Predicate();
        while(true){
            if(this.Take("IS","NULL")){left=new MySqlIs(left,"NULL",false);}
            else if(this.Take("IS","NOT","NULL")){left=new MySqlIs(left,"NULL",true);}
            else if(this.Current is{Kind:TokenKind.Symbol,Text:"=" or "<=>" or "<>" or "!=" or "<" or "<=" or ">" or ">="} token){
                this.position++;
                var operation=token.Text=="!="?"<>":token.Text;
                var all=this.At("ALL");
                if(all||this.At("ANY")||this.At("SOME")){
                    this.position++;
                    this.NeedSymbol("(");
                    var query=this.QueryExpression();
                    this.NeedSymbol(")");
                    // = ANY は IN、<> ALL は NOT IN と同じ。
                    left=!all&&operation=="="?new MySqlInQuery(left,query,false):all&&operation=="<>"?new MySqlInQuery(left,query,true)
                        :throw new NotSupportedException($"{operation} {(all?"ALL":"ANY")} の比較は読めません。");
                }else{left=new MySqlBinary(operation,left,this.Predicate());}
            }else{return left;}
        }
    }
    private MySqlExpression Predicate(){
        var operand=this.Bits(0);
        var start=this.position;
        var not=this.Take("NOT");
        if(this.Take("IN")){
            this.NeedSymbol("(");
            if(this.StartsQuery()){
                var query=this.QueryExpression();
                this.NeedSymbol(")");
                return new MySqlInQuery(operand,query,not);
            }
            var items=this.List(this.Value);
            this.NeedSymbol(")");
            return new MySqlInList(operand,items,not);
        }
        if(this.Take("BETWEEN")){
            var low=this.Bits(0);
            this.Need("AND");
            return new MySqlBetween(operand,low,this.Predicate(),not);
        }
        if(this.Take("LIKE")){
            var pattern=this.Simple();
            return new MySqlLike(operand,pattern,this.Take("ESCAPE")?this.Simple():null,not);
        }
        if(this.At("REGEXP")||this.At("RLIKE")){throw new NotSupportedException("正規表現(REGEXP)の決まりが、C# の正規表現と違います。");}
        if(this.At("SOUNDS")||this.At("MEMBER")){throw this.Unread();}
        this.position=start;
        return operand;
    }
    private static readonly string[][] levels=[["|"],["&"],["<<",">>"],["+","-"],["*","/","DIV","%","MOD"],["^"]];
    private MySqlExpression Bits(int level){
        if(level==levels.Length){return this.Joined();}
        MySqlExpression left;
        if(level==3&&this.At("INTERVAL")&&!IsSymbol(this.Ahead(),"(")){
            // INTERVAL 1 DAY + 日付。
            var (amount,unit)=this.Interval();
            this.NeedSymbol("+");
            left=new MySqlDateMove(this.Simple(),amount,unit,false);
            // MySQL は、後ろに続く計算と比較を先に行ってから、間隔を足す。
            if(this.Current is{Kind:TokenKind.Symbol,Text:not(")" or "," or ";" or "&&" or "||")}||this.Current.Text=="||"&&this.mode.PipesAreConcat
                ||new[]{"DIV","MOD","IS","IN","NOT","LIKE","BETWEEN","REGEXP","RLIKE","SOUNDS","MEMBER"}.Any(word=>this.At(word))){
                throw new NotSupportedException("INTERVAL を先に書いた足し算の後に計算が続く形は、足す順が分かりにくいため読めません。括弧を付けてください。");
            }
        }else{left=this.Bits(level+1);}
        while(true){
            var token=this.Current;
            if(token.Kind is not(TokenKind.Symbol or TokenKind.Word)||!levels[level].Contains(token.Text,StringComparer.OrdinalIgnoreCase)){return left;}
            this.position++;
            if(level==3&&this.At("INTERVAL")){
                var (amount,unit)=this.Interval();
                left=new MySqlDateMove(left,amount,unit,token.Text=="-");
            }else{
                var operation=token.Text.ToUpperInvariant();
                left=new MySqlBinary(operation=="MOD"?"%":operation,left,this.Bits(level+1));
            }
        }
    }
    private MySqlExpression Joined(){
        var left=this.Simple();
        while(this.mode.PipesAreConcat&&this.TakeSymbol("||")){left=new MySqlCall("CONCAT",[left,this.Simple()]);}
        return left;
    }
    private (MySqlExpression Amount,string Unit) Interval(){
        this.Need("INTERVAL");
        var amount=this.Value();
        return (amount,this.Unit());
    }
    private string Unit(){
        var name=this.Name();
        if(name.StartsWith("SQL_TSI_",StringComparison.OrdinalIgnoreCase)){name=name[8..];}
        return units.Contains(name)?name.ToUpperInvariant():throw new NotSupportedException($"日付の単位 {name} は読めません。");
    }
    private MySqlExpression Simple(){
        if(this.TakeSymbol("+")){return this.Simple();}
        if(this.Current is{Kind:TokenKind.Symbol,Text:"-" or "~"} sign){
            this.position++;
            return new MySqlUnary(sign.Text,this.Simple());
        }
        if(this.TakeSymbol("!")||this.mode.HighNot&&this.Take("NOT")){
            if(IsSymbol(this.Current,"!")){throw this.Unread();}
            return new MySqlUnary("NOT",this.Simple());
        }
        if(this.At("BINARY")){throw new NotSupportedException("BINARY は、文字をバイト列に変えて比べるため、対応する書き方がありません。COLLATE で照合順序を書いてください。");}
        var value=this.Primary();
        while(this.Take("COLLATE")){value=new MySqlCollate(value,this.Current.Kind==TokenKind.Text?this.TextValue():this.Name());}
        return value;
    }
    private string TextValue(){
        var token=this.Current;
        if(token.Kind!=TokenKind.Text){throw this.Unread();}
        this.position++;
        return token.Text;
    }
    private MySqlExpression Primary(){
        var token=this.Current;
        switch(token.Kind){
            case TokenKind.Text or TokenKind.Integer or TokenKind.Decimal or TokenKind.Double or TokenKind.Hex or TokenKind.Bits:
                this.position++;
                return new MySqlLiteral(Enum.Parse<MySqlLiteralKind>(token.Kind.ToString()),token.Text);
            case TokenKind.Symbol:
                if(this.TakeSymbol("(")){
                    if(this.StartsQuery()){
                        var query=this.QueryExpression();
                        this.NeedSymbol(")");
                        return new MySqlScalarQuery(query);
                    }
                    var value=this.Value();
                    if(IsSymbol(this.Current,",")){throw new NotSupportedException("(a,b) のように、値を組にして比べる形は読めません。");}
                    this.NeedSymbol(")");
                    return value;
                }
                if(token.Text=="@"){throw new NotSupportedException("@ で始まる変数は、接続を閉じるまで残る値で、ほかの文と分け合うため、読めません。");}
                throw this.Unread();
            case TokenKind.Word:
                if(this.Word(token.Text.ToUpperInvariant()) is{} word){return word;}
                break;
            case TokenKind.End:
                throw this.Unread();
        }
        var name=this.Name();
        if(IsSymbol(this.Current,"(")&&token.Kind==TokenKind.Word){return this.Call(null,name);}
        var parts=new List<string>{name};
        while(this.TakeSymbol(".")){parts.Add(this.Name());}
        if(IsSymbol(this.Current,"(")){return parts.Count==2?this.Call(parts[0],parts[1]):parts.Count==1?this.Call(null,name):throw this.Unread();}
        if(this.Current is{Kind:TokenKind.Symbol,Text:"->" or "->>"}){throw new NotSupportedException("JSON を読む書き方(-> と ->>)は、対応する物がありません。");}
        return new MySqlName([..parts]);
    }
    // 決まった語で始まる式。普通の名前なら null。
    private MySqlExpression? Word(string word){
        var next=this.Ahead();
        switch(word){
            case "NULL" or "TRUE" or "FALSE":
                this.position++;
                return new MySqlLiteral(word=="NULL"?MySqlLiteralKind.Null:word=="TRUE"?MySqlLiteralKind.True:MySqlLiteralKind.False,"");
            case "DATE" or "TIME" or "TIMESTAMP" when next.Kind==TokenKind.Text:
                this.position+=2;
                return new MySqlLiteral(word=="DATE"?MySqlLiteralKind.Date:word=="TIME"?MySqlLiteralKind.Time:MySqlLiteralKind.Timestamp,next.Text);
            case "_UTF8MB4" or "_UTF8MB3" or "_UTF8" when next.Kind==TokenKind.Text:
                this.position+=2;
                return new MySqlLiteral(MySqlLiteralKind.Text,next.Text);
            case "CURRENT_DATE" or "CURRENT_TIME" or "CURRENT_TIMESTAMP" or "LOCALTIME" or "LOCALTIMESTAMP" when !IsSymbol(next,"("):
                this.position++;
                return new MySqlCall(word,[]);
            case "CASE":{
                this.position++;
                var input=this.At("WHEN")?null:this.Value();
                var branches=new List<(MySqlExpression,MySqlExpression)>();
                while(this.Take("WHEN")){
                    var when=this.Value();
                    this.Need("THEN");
                    branches.Add((when,this.Value()));
                }
                var other=this.Take("ELSE")?this.Value():null;
                this.Need("END");
                return branches.Count==0?throw this.Unread():new MySqlCase(input,[..branches],other);
            }
            case "EXISTS" when IsSymbol(next,"("):{
                this.position+=2;
                var query=this.QueryExpression();
                this.NeedSymbol(")");
                return new MySqlExists(query);
            }
            case "CAST" when IsSymbol(next,"("):{
                this.position+=2;
                var operand=this.Value();
                if(this.At("AT")){throw this.Unread();}
                this.Need("AS");
                var type=this.Type();
                this.NeedSymbol(")");
                return new MySqlCast(operand,type);
            }
            case "CONVERT" when IsSymbol(next,"("):{
                this.position+=2;
                var operand=this.Value();
                MySqlExpression result;
                if(this.Take("USING")){result=new MySqlCall("CONVERT_USING",[operand],Unit:this.Name().ToLowerInvariant());}
                else{
                    this.NeedSymbol(",");
                    result=new MySqlCast(operand,this.Type());
                }
                this.NeedSymbol(")");
                return result;
            }
            case "INTERVAL" or "ROW" or "MATCH" or "DEFAULT" or "VALUES":
                throw this.Unread();
        }
        if(word.StartsWith('_')&&next.Kind is TokenKind.Text or TokenKind.Hex){throw new NotSupportedException($"文字コードの指定 {word.ToLowerInvariant()} が付いた文字は読めません。");}
        return null;
    }
    private MySqlExpression Call(string? schema,string name){
        name=schema is null?name.ToUpperInvariant():name;
        this.NeedSymbol("(");
        if(this.TakeSymbol(")")){return this.Finished(new(name,[],Schema:schema));}
        if(schema is not null){return this.Closed(new(name,this.List(this.Value),Schema:schema));}
        switch(name){
            case "COUNT" when this.TakeSymbol("*"):
                return this.Closed(new(name,[new MySqlLiteral(MySqlLiteralKind.Integer,"0")]));
            case "GROUP_CONCAT":
                throw new NotSupportedException("GROUP_CONCAT は、接続の設定(group_concat_max_len)の長さで、文字が黙って切れます。");
            case "EXTRACT":{
                var unit=this.Unit();
                this.Need("FROM");
                return this.Closed(new(name,[this.Value()],Unit:unit));
            }
            case "TIMESTAMPDIFF" or "TIMESTAMPADD":{
                var unit=this.Unit();
                this.NeedSymbol(",");
                var values=this.List(this.Value);
                if(name=="TIMESTAMPDIFF"){return this.Closed(new(name,values,Unit:unit));}
                this.NeedSymbol(")");
                return values.Length==2?new MySqlDateMove(values[1],values[0],unit,false):throw this.Unread();
            }
            case "DATE_ADD" or "DATE_SUB" or "ADDDATE" or "SUBDATE":{
                var date=this.Value();
                this.NeedSymbol(",");
                var (amount,unit)=this.At("INTERVAL")?this.Interval():(this.Value(),"DAY");
                this.NeedSymbol(")");
                return new MySqlDateMove(date,amount,unit,name is "DATE_SUB" or "SUBDATE");
            }
            case "TRIM":{
                if(this.At("BOTH")||this.At("LEADING")||this.At("TRAILING")){throw new NotSupportedException("TRIM で、取り除く文字や側を書く形は読めません。");}
                var value=this.Value();
                return this.At("FROM")?throw new NotSupportedException("TRIM で、取り除く文字や側を書く形は読めません。"):this.Closed(new(name,[value]));
            }
            case "SUBSTRING" or "SUBSTR" or "MID":{
                var values=new List<MySqlExpression>{this.Value()};
                while(this.TakeSymbol(",")||this.Take("FROM")||this.Take("FOR")){values.Add(this.Value());}
                return this.Closed(new("SUBSTRING",[..values]));
            }
            case "POSITION":{
                var part=this.Bits(0);
                this.Need("IN");
                return this.Closed(new("LOCATE",[part,this.Value()]));
            }
            case "CHAR" or "WEIGHT_STRING" or "JSON_VALUE":
                throw new NotSupportedException($"関数 {name} は、対応する物がありません。");
        }
        var distinct=this.Take("DISTINCT");
        return this.Closed(new(name,this.List(this.Value),distinct));
    }
    private MySqlExpression Closed(MySqlCall call){
        this.NeedSymbol(")");
        return this.Finished(call);
    }
    private MySqlExpression Finished(MySqlCall call){
        // RESPECT NULLS は、書かないときと同じ。IGNORE NULLS は、MySQL が受け付けない。
        this.Take("RESPECT","NULLS");
        if(!this.Take("OVER")){return call;}
        return new MySqlOver(call,this.TakeSymbol("(")?this.Window():new(this.Name(),[],[],null));
    }
    // 始めの括弧の次から、終わりの括弧まで。
    private MySqlWindow Window(){
        var name=this.At("PARTITION","BY")||this.At("ORDER","BY")||this.At("ROWS")||this.At("RANGE")||this.Current is{Kind:TokenKind.Symbol}?null:this.Name();
        var partition=this.Take("PARTITION","BY")?this.List(this.Value):[];
        var order=this.Take("ORDER","BY")?this.List(this.Order):[];
        MySqlFrame? frame=null;
        if(this.At("ROWS")||this.At("RANGE")){
            var rows=this.Take("ROWS");
            if(!rows){this.Need("RANGE");}
            var between=this.Take("BETWEEN");
            var first=this.Edge();
            if(between){this.Need("AND");}
            frame=new(rows,first,between?this.Edge():new("CURRENT ROW"));
        }
        this.NeedSymbol(")");
        return new(name,partition,order,frame);
    }
    private MySqlEdge Edge(){
        if(this.Take("CURRENT","ROW")){return new("CURRENT ROW");}
        var count=this.Take("UNBOUNDED")?null:this.At("INTERVAL")?throw new NotSupportedException("OVER の範囲を、日付の間隔(INTERVAL)で書く形は、まだ変換できません。"):this.Simple();
        var place=this.Take("PRECEDING")?"PRECEDING":this.Take("FOLLOWING")?"FOLLOWING":throw this.Unread();
        return new(count is null?"UNBOUNDED "+place:place,count);
    }
    private MySqlDeclaredType Type(){
        var name=this.Name().ToLowerInvariant();
        if(name is "national"){throw this.Unread();}
        if(name=="double"){this.Take("PRECISION");}
        if(name is "signed" or "unsigned"){
            if(!this.Take("INTEGER")){this.Take("INT");}
            return new("bigint",Unsigned:name=="unsigned");
        }
        if(name is "enum" or "set"){throw new NotSupportedException($"型 {name} は、対応する型がありません。");}
        if(name=="character"){name="char";}
        if(name=="char"&&this.Take("VARYING")){name="varchar";}
        long? length=null;
        int? scale=null;
        if(this.TakeSymbol("(")){
            length=Integer();
            if(this.TakeSymbol(",")){scale=(int)Integer();}
            this.NeedSymbol(")");
        }
        var type=new MySqlDeclaredType(name switch{
            "integer" or "int4"=>"int","int1" or "bool" or "boolean"=>"tinyint","int2"=>"smallint","int3" or "middleint"=>"mediumint","int8"=>"bigint","dec" or "numeric" or "fixed"=>"decimal","real" or "float8"=>"double","float4"=>"float",_=>name
        },length,scale);
        while(true){
            if(this.Take("UNSIGNED")||this.Take("ZEROFILL")){type=type with{Unsigned=true};}
            else if(this.Take("SIGNED")){}
            else if(this.Take("CHARACTER","SET")||this.Take("CHARSET")){type=type with{CharacterSet=this.Name().ToLowerInvariant()};}
            else if(this.Take("COLLATE")){type=type with{Collation=this.Name().ToLowerInvariant()};}
            else{return type;}
        }

        long Integer(){
            var token=this.Current;
            if(token.Kind!=TokenKind.Integer||!long.TryParse(token.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)){throw this.Unread();}
            this.position++;
            return value;
        }
    }

    // ---- 問い合わせ ----
    // ここから問い合わせが続くか。((SELECT …)+1) や ((SELECT …) t JOIN …) は、問い合わせで始まっても、全体は問い合わせではない。
    private bool StartsQuery(){
        var first=this.position;
        while(first<this.tokens.Count&&IsSymbol(this.tokens[first],"(")){first++;}
        if(first>=this.tokens.Count||!Is(this.tokens[first],"SELECT")&&!Is(this.tokens[first],"WITH")){return false;}
        // 始めに並ぶかっこが閉じるたびに、後ろが問い合わせの続きかを見る。
        var opened=first-this.position;
        var depth=opened;
        for(var index=first;opened>0&&index<this.tokens.Count;index++){
            if(IsSymbol(this.tokens[index],"(")){depth++;}
            else if(IsSymbol(this.tokens[index],")")&&--depth<opened){
                opened=depth;
                if(index+1<this.tokens.Count&&this.tokens[index+1] is var next&&next.Kind!=TokenKind.End&&!IsSymbol(next,")")&&!IsSymbol(next,";")
                    &&!queryEnds.Any(word=>Is(next,word))){return false;}
            }
        }
        return true;
    }
    private static readonly string[] queryEnds=["UNION","EXCEPT","INTERSECT","ORDER","LIMIT","INTO","FOR","LOCK","ON"];
    private MySqlQuery QueryExpression(){
        var tables=new List<MySqlCommonTable>();
        if(this.Take("WITH")){
            var recursive=this.Take("RECURSIVE");
            tables.AddRange(this.List(()=>{
                var name=this.Name();
                var columns=IsSymbol(this.Current,"(")?this.Names():[];
                this.Need("AS");
                this.NeedSymbol("(");
                var query=this.QueryExpression();
                this.NeedSymbol(")");
                return new MySqlCommonTable(name,columns,query,recursive);
            }));
        }
        var result=this.Combined();
        if(result.Order.Length==0&&result.Count is null){result=this.Tail(result);}
        if(this.Take("FOR","UPDATE")||this.Take("FOR","SHARE")){
            if(!this.Take("NOWAIT")&&this.At("SKIP")){throw new NotSupportedException("SKIP LOCKED は、ほかの接続の動きで結果が変わります。");}
        }else{this.Take("LOCK","IN","SHARE","MODE");}
        if(this.At("INTO")){result=result with{Into=this.Into()};}
        return tables.Count==0?result:result with{Tables=[..tables.Select(table=>table with{Depth=this.depth})]};
    }
    private MySqlQuery Combined(){
        var left=this.Intersected();
        while(this.Current.Kind==TokenKind.Word&&this.Current.Text.ToUpperInvariant() is "UNION" or "EXCEPT"){
            var operation=this.Name().ToUpperInvariant();
            left=new MySqlSetQuery(operation,this.Every(operation),left,this.Intersected());
        }
        return left;
    }
    private MySqlQuery Intersected(){
        var left=this.Term();
        while(this.Take("INTERSECT")){left=new MySqlSetQuery("INTERSECT",this.Every("INTERSECT"),left,this.Term());}
        return left;
    }
    private bool Every(string operation){
        var all=this.Take("ALL");
        this.Take("DISTINCT");
        return all&&operation!="UNION"?throw new NotSupportedException($"{operation} ALL は、対応する物がありません。"):all;
    }
    private MySqlQuery Term(){
        if(this.TakeSymbol("(")){
            var query=this.QueryExpression();
            this.NeedSymbol(")");
            return query;
        }
        this.Need("SELECT");
        if(this.depths.TryGetValue(this.position,out var depth)){this.depth=depth;}
        var distinct=false;
        while(this.Current.Kind==TokenKind.Word&&this.Current.Text.ToUpperInvariant() is "ALL" or "DISTINCT" or "DISTINCTROW" or "STRAIGHT_JOIN" or "SQL_NO_CACHE" or "SQL_SMALL_RESULT" or "SQL_BIG_RESULT" or "SQL_BUFFER_RESULT" or "HIGH_PRIORITY"){
            distinct|=this.Name().StartsWith("DISTINCT",StringComparison.OrdinalIgnoreCase);
        }
        this.Numbering();
        var items=this.List(this.Item);
        var into=this.At("INTO")?this.Into():[];
        var from=this.Take("FROM")?this.Take("DUAL")?null:this.Sources():null;
        var where=this.Take("WHERE")?this.Value():null;
        MySqlExpression[] keys=[];
        if(this.Take("GROUP","BY")){
            keys=this.List(()=>{
                var key=this.Value();
                this.Take("ASC");
                return key;
            });
            if(this.At("WITH","ROLLUP")){throw new NotSupportedException("GROUP BY … WITH ROLLUP は、まだ変換できません。");}
        }
        var having=this.Take("HAVING")?this.Value():null;
        (string,MySqlWindow)[] windows=this.Take("WINDOW")?this.List(()=>{
            var name=this.Name();
            this.Need("AS");
            this.NeedSymbol("(");
            return (name,this.Window());
        }):[];
        MySqlQuery select=new MySqlSelect(distinct,items,from,where,keys,having){Into=into,Windows=windows};
        // UNION の途中の SELECT には、括弧が無ければ ORDER BY も LIMIT も付かない。付いていれば、全体の物である。
        return select;
    }
    private MySqlOrder Order(){
        var key=this.Value();
        var descending=this.Take("DESC");
        if(!descending){this.Take("ASC");}
        return new(key,descending);
    }
    private MySqlQuery Tail(MySqlQuery query){
        if(this.Take("ORDER","BY")){
            query=query with{Order=this.List(this.Order)};
        }
        if(this.Take("LIMIT")){
            var first=this.Simple();
            if(this.TakeSymbol(",")){query=query with{Offset=first,Count=this.Simple()};}
            else{query=query with{Count=first,Offset=this.Take("OFFSET")?this.Simple():null};}
        }
        return query;
    }
    private string[] Into(){
        this.Need("INTO");
        if(this.At("OUTFILE")||this.At("DUMPFILE")){throw new NotSupportedException("ファイルへの書き出しは、変換できません。");}
        return this.List(()=>IsSymbol(this.Current,"@")?throw new NotSupportedException("@ で始まる変数は、接続を閉じるまで残る値で、ほかの文と分け合うため、読めません。"):this.Name());
    }
    private MySqlItem Item(){
        if(this.TakeSymbol("*")){return new(null,null,null,"*");}
        if(this.Current.Kind is TokenKind.Word or TokenKind.Quoted&&IsSymbol(this.Ahead(),".")){
            var last=IsSymbol(this.Ahead(3),".")?4:2;
            if(IsSymbol(this.Ahead(last),"*")){
                var qualifier=this.Ahead(last-2).Text;
                this.position+=last+1;
                return new(null,qualifier,null,"*");
            }
        }
        var start=this.Current.Start;
        var value=this.Value();
        var text=value is MySqlName column?column.Parts[^1]:value is MySqlLiteral{Kind:MySqlLiteralKind.Text} literal?literal.Text:this.source[start..this.tokens[this.position-1].End];
        return new(value,null,this.Alias(),text);
    }
    private string? Alias(){
        if(this.Take("AS")){return this.Current.Kind==TokenKind.Text?this.TextValue():this.Name();}
        if(this.Current.Kind==TokenKind.Text){return this.TextValue();}
        return this.Current.Kind==TokenKind.Quoted||this.Current.Kind==TokenKind.Word&&!reserved.Contains(this.Current.Text)?this.Name():null;
    }
    private MySqlSource Sources(){
        var left=this.Joined(this.Factor());
        while(this.TakeSymbol(",")){left=new MySqlJoin("INNER",left,this.Joined(this.Factor()),null,[]);}
        return left;
    }
    private MySqlSource Joined(MySqlSource left){
        while(true){
            var kind=this.At("LEFT")?"LEFT":this.At("RIGHT")?"RIGHT":"INNER";
            if(kind!="INNER"){
                this.position++;
                this.Take("OUTER");
                this.Need("JOIN");
            }else if(this.Take("INNER")||this.Take("CROSS")){this.Need("JOIN");}
            else if(this.At("NATURAL")){throw new NotSupportedException("NATURAL JOIN は、列の名前で条件が決まるため変換しません。ON か USING で書いてください。");}
            else if(!this.Take("JOIN")&&!this.Take("STRAIGHT_JOIN")){return left;}
            // a JOIN b JOIN c ON … ON … は、内側の結合を先に読む。
            var right=this.Factor();
            if(!this.At("ON")&&!this.At("USING")&&(kind!="INNER"||this.Nested())){right=this.Joined(right);}
            left=this.Take("ON")?new MySqlJoin(kind,left,right,this.Value(),[]):this.Take("USING")?new MySqlJoin(kind,left,right,null,this.Names())
                :kind=="INNER"?new MySqlJoin(kind,left,right,null,[]):throw this.Unread();
        }
    }
    // 条件の無い結合の後ろに、条件が2つ続くか。
    private bool Nested(){
        var depth=0;
        var joins=0;
        var conditions=0;
        for(var index=this.position;index<this.tokens.Count;index++){
            var token=this.tokens[index];
            if(IsSymbol(token,"(")){depth++;}
            else if(IsSymbol(token,")")){if(--depth<0){break;}}
            else if(depth==0){
                if(Is(token,"JOIN")||Is(token,"STRAIGHT_JOIN")){joins++;}
                else if(Is(token,"ON")||Is(token,"USING")){if(++conditions>joins){return true;}}
                else if(IsSymbol(token,",")||IsSymbol(token,";")||Is(token,"WHERE")||Is(token,"GROUP")||Is(token,"ORDER")||Is(token,"LIMIT")||Is(token,"HAVING")||Is(token,"UNION")){break;}
            }
        }
        return false;
    }
    private MySqlSource Factor(){
        if(this.At("LATERAL")||this.At("JSON_TABLE")){throw new NotSupportedException($"FROM の {this.Current.Text.ToUpperInvariant()} は、対応する物がありません。");}
        if(this.TakeSymbol("(")){
            if(!this.StartsQuery()){
                var inner=this.Sources();
                this.NeedSymbol(")");
                return inner;
            }
            var query=this.QueryExpression();
            this.NeedSymbol(")");
            var name=this.Alias()??throw this.Unread();
            return new MySqlDerivedSource(query,name,IsSymbol(this.Current,"(")?this.Names():[]);
        }
        var (schema,table)=this.Qualified();
        if(this.At("PARTITION")){throw new NotSupportedException("表の一部(PARTITION)だけを読む形は、変換できません。");}
        var alias=this.Alias()??table;
        while(this.Take("USE")||this.Take("FORCE")||this.Take("IGNORE")){
            // 索引の指示は、結果を変えない。
            if(!this.Take("INDEX")){this.Need("KEY");}
            if(this.Take("FOR")&&!this.Take("JOIN")){
                this.position++;
                this.Need("BY");
            }
            this.NeedSymbol("(");
            while(!this.TakeSymbol(")")){this.position=this.Current.Kind==TokenKind.End?throw this.Unread():this.position+1;}
        }
        return new MySqlTableSource(schema,table,alias);
    }

    // ---- 文 ----
    private MySqlStatement[] Statements(params string[] ends){
        var statements=new List<MySqlStatement>();
        while(!ends.Any(end=>this.At(end))){
            if(this.Statement() is var statement&&statement is MySqlGroup group){statements.AddRange(group.Statements);}
            else{statements.Add(statement);}
            this.NeedSymbol(";");
        }
        return [..statements];
    }
    private MySqlStatement Statement(){
        this.depth=null;
        if(this.Written() is{} written){return written;}
        string? label=null;
        if(this.Current.Kind is TokenKind.Word or TokenKind.Quoted&&IsSymbol(this.Ahead(),":")){
            label=this.Name();
            this.position++;
        }
        if(this.At("BEGIN")){
            this.position++;
            if(this.At("NOT")){throw this.Unread();}
            return this.Labeled(label,new MySqlBlock(label,this.Statements("END")));
        }
        if(this.Take("WHILE")){
            var condition=this.Value();
            this.Need("DO");
            return this.Labeled(label,new MySqlLoop("WHILE",label,condition,this.Statements("END")),"WHILE");
        }
        if(this.Take("REPEAT")){
            var statements=this.Statements("UNTIL");
            this.Need("UNTIL");
            return this.Labeled(label,new MySqlLoop("REPEAT",label,this.Value(),statements),"REPEAT");
        }
        if(this.Take("LOOP")){return this.Labeled(label,new MySqlLoop("LOOP",label,null,this.Statements("END")),"LOOP");}
        if(label is not null){throw this.Unread();}
        if(this.StartsQuery()&&!this.At("WITH")||this.At("WITH")){return new MySqlQueryStatement(this.QueryExpression());}
        var word=this.Current.Kind==TokenKind.Word?this.Current.Text.ToUpperInvariant():"";
        switch(word){
            case "DECLARE":
                this.position++;
                return this.Declaration();
            case "SET":
                this.position++;
                return new MySqlSet(this.List(()=>{
                    if(IsSymbol(this.Current,"@")){throw new NotSupportedException("@ で始まる変数は、接続を閉じるまで残る値で、ほかの文と分け合うため、読めません。");}
                    if(this.At("SESSION")||this.At("GLOBAL")||this.At("PERSIST")||this.At("LOCAL")||this.At("NAMES")||this.At("TRANSACTION")){throw new NotSupportedException("接続やサーバーの設定を変える SET は、変換できません。");}
                    var name=this.Name();
                    if(IsSymbol(this.Current,".")){throw new NotSupportedException("トリガーの行への代入は、変換できません。");}
                    if(!this.TakeSymbol("=")){this.NeedSymbol(":=");}
                    return (name,this.Value());
                }));
            case "IF":{
                this.position++;
                var branches=new List<(MySqlExpression,MySqlStatement[])>();
                do{
                    var condition=this.Value();
                    this.Need("THEN");
                    branches.Add((condition,this.Statements("ELSEIF","ELSE","END")));
                }while(this.Take("ELSEIF"));
                var other=this.Take("ELSE")?this.Statements("END"):null;
                this.Need("END","IF");
                return new MySqlIf([..branches],other);
            }
            case "CASE":{
                this.position++;
                var input=this.At("WHEN")?null:this.Value();
                var branches=new List<(MySqlExpression,MySqlStatement[])>();
                while(this.Take("WHEN")){
                    var when=this.Value();
                    this.Need("THEN");
                    branches.Add((when,this.Statements("WHEN","ELSE","END")));
                }
                var other=this.Take("ELSE")?this.Statements("END"):null;
                this.Need("END","CASE");
                return new MySqlCaseStatement(input,[..branches],other);
            }
            case "LEAVE" or "ITERATE":
                this.position++;
                return new MySqlJump(word=="ITERATE",this.Name());
            case "RETURN":
                this.position++;
                return new MySqlReturn(this.Value());
            case "INSERT":
                this.position++;
                return this.Insert();
            case "UPDATE":
                this.position++;
                return this.Update();
            case "DELETE":
                this.position++;
                return this.Delete();
            case "START":
                this.Need("START","TRANSACTION");
                if(this.Take("READ","ONLY")||this.Take("READ","WRITE")){}
                return this.At("WITH")?throw this.Unread():new MySqlTransaction("START");
            case "COMMIT" or "ROLLBACK":
                this.position++;
                this.Take("WORK");
                if(word=="ROLLBACK"&&this.Take("TO")){
                    this.Take("SAVEPOINT");
                    return new MySqlTransaction("ROLLBACK TO",this.Name());
                }
                return new MySqlTransaction(word);
            case "SAVEPOINT":
                this.position++;
                return new MySqlTransaction(word,this.Name());
            case "SIGNAL" or "RESIGNAL":{
                this.position++;
                string? state=null;
                if(this.Take("SQLSTATE")){
                    this.Take("VALUE");
                    state=this.TextValue();
                }else if(word=="SIGNAL"){throw new NotSupportedException("名前を付けた条件(DECLARE … CONDITION)は、変換できません。");}
                MySqlExpression? message=null,number=null;
                if(this.Take("SET")){
                    this.List(()=>{
                        var name=this.Name().ToUpperInvariant();
                        this.NeedSymbol("=");
                        var value=this.Simple();
                        if(name=="MESSAGE_TEXT"){message=value;}
                        else if(name=="MYSQL_ERRNO"){number=value;}
                        return name;
                    });
                }
                if(word=="RESIGNAL"&&(state,message,number)!=(null,null,null)){throw new NotSupportedException("内容を書き換える RESIGNAL は、変換できません。");}
                return new MySqlSignal(state,message,number);
            }
            case "CALL":{
                this.position++;
                var (schema,name)=this.Qualified();
                MySqlExpression[] arguments=[];
                if(this.TakeSymbol("(")&&!this.TakeSymbol(")")){
                    arguments=this.List(this.Value);
                    this.NeedSymbol(")");
                }
                return new MySqlCallStatement(schema,name,arguments);
            }
            case "PREPARE" or "EXECUTE" or "DEALLOCATE":
                throw new NotSupportedException("文字列で組み立てた SQL の実行は、変換できません。");
            case "REPLACE":
                throw new NotSupportedException("REPLACE 文は、同じキーの行を消してから足します。対応する文がありません。");
            case "CREATE" or "DROP" or "ALTER" or "TRUNCATE" or "RENAME":
                throw new NotSupportedException($"手続きの中の {word} は、変換できません。");
        }
        throw this.Unread();
    }
    private MySqlStatement Labeled(string? label,MySqlStatement statement,string? kind=null){
        // REPEAT は END REPEAT、LOOP は END LOOP で終わる。
        this.Need("END");
        if(kind is not null){this.Need(kind);}
        if(label is not null&&this.Current.Kind is TokenKind.Word or TokenKind.Quoted&&this.Current.Text.Equals(label,StringComparison.OrdinalIgnoreCase)){this.position++;}
        return statement;
    }
    private MySqlStatement Declaration(){
        if(this.Current.Text.ToUpperInvariant() is "EXIT" or "CONTINUE" or "UNDO"&&Is(this.Ahead(),"HANDLER")){
            var action=this.Name().ToUpperInvariant();
            this.Need("HANDLER","FOR");
            var conditions=this.List(()=>{
                if(this.Take("SQLSTATE")){
                    this.Take("VALUE");
                    return "SQLSTATE "+this.TextValue();
                }
                if(this.Take("NOT","FOUND")){return "NOT FOUND";}
                var token=this.Current;
                this.position++;
                return token.Kind is TokenKind.Word or TokenKind.Integer?token.Text.ToUpperInvariant():throw this.Unread();
            });
            return new MySqlHandler(action,conditions,this.Statement());
        }
        if(Is(this.Ahead(),"CURSOR")){
            var cursor=this.Name();
            this.Need("CURSOR","FOR");
            return new MySqlCursor(cursor,this.QueryExpression());
        }
        if(Is(this.Ahead(),"CONDITION")){throw new NotSupportedException("名前を付けた条件(DECLARE … CONDITION)は、変換できません。");}
        var names=this.List(this.Name);
        var type=this.Type();
        return new MySqlDeclare(names,type,this.Take("DEFAULT")?this.Value():null);
    }
    private MySqlInsert Insert(){
        if(this.depths.TryGetValue(this.position,out var depth)){this.depth=depth;}
        if(this.At("IGNORE")){throw new NotSupportedException("INSERT IGNORE は、エラーになる行や値を黙って変えます。対応する文がありません。");}
        this.Take("INTO");
        var (schema,table)=this.Qualified();
        if(this.At("SET")){
            this.position++;
            var pairs=this.List(()=>{
                var column=this.Name();
                this.NeedSymbol("=");
                return (Column:column,Value:this.Stored());
            });
            return this.Inserted(new(schema,table,[..pairs.Select(static pair=>pair.Column)],[[..pairs.Select(static pair=>pair.Value)]],null));
        }
        string[] columns=[];
        if(IsSymbol(this.Current,"(")&&IsSymbol(this.Ahead(),")")){this.position+=2;}
        else if(IsSymbol(this.Current,"(")&&!this.StartsQuery()){columns=this.Names();}
        if(!this.Take("VALUES")&&!this.Take("VALUE")){return this.Inserted(new(schema,table,columns,[],this.QueryExpression()));}
        var rows=this.List(()=>{
            this.NeedSymbol("(");
            // 何も書かない () は、どの列も既定値にする。
            var values=IsSymbol(this.Current,")")?[]:this.List(this.Stored);
            this.NeedSymbol(")");
            return values;
        });
        return this.Inserted(new(schema,table,columns,rows,null));
    }
    private MySqlInsert Inserted(MySqlInsert insert)=>
        this.At("ON")||this.At("AS")?throw new NotSupportedException("INSERT … ON DUPLICATE KEY UPDATE は、対応する文がありません。"):insert;
    // 値か DEFAULT。DEFAULT は null にする。
    private MySqlExpression? Stored()=>this.At("DEFAULT")&&!IsSymbol(this.Ahead(),"(")&&this.Take("DEFAULT")?null:this.Value();
    private MySqlUpdate Update(){
        if(this.At("IGNORE")){throw new NotSupportedException("UPDATE IGNORE は、エラーになる行や値を黙って変えます。対応する文がありません。");}
        var (schema,table)=this.Qualified();
        var alias=this.Alias()??table;
        if(!this.Take("SET")){throw new NotSupportedException("複数の表を結合した UPDATE は、まだ変換できません。");}
        var assignments=this.List(()=>{
            var column=this.Name();
            while(this.TakeSymbol(".")){column=this.Name();}
            this.NeedSymbol("=");
            return (column,this.CountedValue()??this.Stored()??throw new NotSupportedException("DEFAULT を代入する UPDATE は、まだ変換できません。"));
        });
        var where=this.Take("WHERE")?this.Value():null;
        this.RefuseLimit("UPDATE");
        return new(schema,table,alias,assignments,where);
    }
    private MySqlDelete Delete(){
        if(this.At("IGNORE")){throw new NotSupportedException("DELETE IGNORE は、消せない行を黙って残します。対応する文がありません。");}
        if(!this.Take("FROM")){throw new NotSupportedException("複数の表を結合した DELETE は、まだ変換できません。");}
        var (schema,table)=this.Qualified();
        var alias=this.Alias()??table;
        if(this.At("USING")||IsSymbol(this.Current,",")){throw new NotSupportedException("複数の表を結合した DELETE は、まだ変換できません。");}
        var where=this.Take("WHERE")?this.Value():null;
        this.RefuseLimit("DELETE");
        return new(schema,table,alias,where);
    }
    private void RefuseLimit(string statement){
        if(this.At("ORDER")||this.At("LIMIT")){throw new NotSupportedException($"ORDER BY や LIMIT の付いた {statement} は、まだ変換できません。");}
    }
}
