using System.Collections.Concurrent;
using System.Globalization;

namespace Seamless.Database.MySql;

/// <summary>続けて書いた文。並びの中へ、そのまま広げる。</summary>
internal sealed record MySqlGroup(MySqlStatement[] Statements):MySqlStatement;
/// <summary>手続きの中だけの表を作る。</summary>
/// <param name="Source">AS SELECT で行の形だけを写すときの、写す表。</param>
internal sealed record MySqlTemporaryTable(string Name,(string Name,MySqlDeclaredType Type,bool Required)[] Columns,string[] PrimaryKey,string[][] UniqueKeys,MySqlExpression[] Checks,string? Source):MySqlStatement{
    /// <summary>Source から選ぶ列。* なら null。</summary>
    internal string[]? Selected{get;init;}
}
internal sealed record MySqlDropTemporary(string[] Names):MySqlStatement;
/// <summary>同じ文で2度読むためと、書き換える前の行を読むための、写しを作り直す。</summary>
internal sealed record MySqlRefresh(string Copy,string Source):MySqlStatement;
/// <summary>番号の列のある、手続きの中だけの表へ、行を足す。</summary>
/// <param name="Table">変数の名前に付ける、表の名前。</param>
/// <param name="Column">番号の列。</param>
/// <param name="Insert">足す文。番号の列は、番号を自分で書くときだけある。</param>
/// <param name="Given">番号を自分で書くか。</param>
/// <param name="Descends">番号が減っていく形で書いてあるか。どちらでも同じ形なら null。</param>
internal sealed record MySqlNumbered(string Table,string Column,MySqlInsert Insert,bool Given,bool? Descends):MySqlStatement{
    /// <summary>自分で書く番号を、先に求めて入れた変数。</summary>
    internal string[] Variables{get;init;}=[];
}
/// <summary>番号を自分で書くかを切り替える。</summary>
internal sealed record MySqlNumbersGiven(string Table,bool Allow):MySqlStatement;
internal sealed record MySqlCursor(string Name,MySqlQuery Query):MySqlStatement;
internal sealed record MySqlOpen(string Name):MySqlStatement;
internal sealed record MySqlFetch(string Name,string[] Into):MySqlStatement;
internal sealed record MySqlClose(string Name):MySqlStatement;
/// <summary>元の THROW。</summary>
internal sealed record MySqlThrow(MySqlExpression Number,MySqlExpression Message,MySqlExpression State):MySqlStatement;
/// <summary>先頭の行の数を入れる変数への代入。負の数と NULL を断る文も含む。</summary>
internal sealed record MySqlRowLimit(string Name,MySqlExpression Value):MySqlStatement;
internal enum MySqlMatch{Alone,Both,OnlySource,OnlyTarget}
/// <param name="Match">書き込む表の行と、相手の行の、どちらがあるときの決まりか。</param>
internal sealed record MySqlStagedRule(string Action,MySqlMatch Match,MySqlExpression? Test,(string Column,MySqlExpression Value)[] Values);
/// <summary>全部の値を先に求めてから書く文。元の1つの MERGE か UPDATE か DELETE。書き換える表の別名は q、相手の行の別名は s。</summary>
internal sealed record MySqlStaged(string Table,MySqlInsert? Source,MySqlExpression? On,MySqlStagedRule[] Rules,MySqlRefresh[] Copies):MySqlStatement{
    /// <summary>値を求めておく表。</summary>
    internal required string Stage{get;init;}
    /// <summary>元からあった行のキーを入れる表。決まりが2つ以上ある MERGE だけにある。</summary>
    internal string? Found{get;init;}
    /// <summary>書き直した行を入れる表。元の行を消して入れ直すときだけある。</summary>
    internal string? Rows{get;init;}
    /// <summary>Rows へ入れて、書く表へ戻す列。</summary>
    internal string[] Remade{get;init;}=[];
    /// <summary>行を選ぶキー。</summary>
    internal required string[] Keys{get;init;}
    /// <summary>値を入れる列。番号の順。</summary>
    internal required string[] Columns{get;init;}
    /// <summary>消すときに、外部キーの検査を止めるか。</summary>
    internal bool DeletesUnchecked{get;init;}
    /// <summary>書いた後に、参照されている値が残っているかを調べる表と、参照される列。</summary>
    internal (string Table,string[] Columns)[] Checked{get;init;}=[];
}

// Seamless が書き出した手続きの、決まった並びを読む。1つの字句でも違えば、同じ意味とは言えないので断る。
internal sealed partial class MySqlSyntax{
    private static readonly ConcurrentDictionary<string,Token[]> patterns=new(StringComparer.Ordinal);
    /// <summary>
    /// 決まった並びと同じ字句なら、その後ろまで進む。`?名前` は、どの名前にも合う。同じ `?名前` は、2度目からは同じ名前だけに合う。
    /// </summary>
    private bool TakeWritten(string pattern,Dictionary<string,string>? names=null){
        var expected=patterns.GetOrAdd(pattern,static text=>[..new MySqlSyntax(text,default).tokens.SkipLast(1)]);
        var found=new Dictionary<string,string>(StringComparer.Ordinal);
        for(var index=0;index<expected.Length;index++){
            var (want,token)=(expected[index],this.Ahead(index));
            if(want.Kind!=token.Kind){return false;}
            if(want.Kind==TokenKind.Quoted&&want.Text.StartsWith('?')){
                if(names!.TryGetValue(want.Text,out var known)||found.TryGetValue(want.Text,out known)?known!=token.Text:!found.TryAdd(want.Text,token.Text)){return false;}
            }else if(!want.Text.Equals(token.Text,want.Kind==TokenKind.Word?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)){return false;}
        }
        foreach(var (name,text) in found){names![name]=text;}
        this.position+=expected.Length;
        return true;
    }
    private void NeedWritten(string pattern,Dictionary<string,string>? names=null){
        if(!this.TakeWritten(pattern,names)){throw new NotSupportedException("Seamless の書き出した手続きに似ていますが、決まった形と違うため、意味が分かりません: "+this.Shown());}
    }
    // 読んだ字句を、比べられる1つの文字にする。
    private (T Value,string Text) Sliced<T>(Func<T> read){
        var start=this.position;
        var value=read();
        return (value,string.Join(' ',this.tokens[start..this.position].Select(static token=>token.Kind==TokenKind.Word?token.Text.ToUpperInvariant():token.Kind+token.Text)));
    }

    // 決まった並びの初めなら、終わりまで読む。最後の ; は、読まずに残す。
    private MySqlStatement? Written(){
        if(this.Current is{Kind:TokenKind.Word} first){
            switch(first.Text.ToUpperInvariant()){
                case "BEGIN" when this.TakeWritten("BEGIN DECLARE EXIT HANDLER FOR 1305 BEGIN END; SAVEPOINT seamless__probe; RELEASE SAVEPOINT seamless__probe; "+MySqlWriter.RefusesOpenTransaction+" END"):
                    return new MySqlTransaction("PROBE");
                case "COMMIT" when this.TakeWritten("COMMIT; SET `@@trancount`=0"):return new MySqlTransaction("COMMIT");
                case "ROLLBACK" when this.TakeWritten("ROLLBACK; SET `@@trancount`=0"):return new MySqlTransaction("ROLLBACK");
                case "INSERT" when this.Numbers():return this.NumberedInsert();
                case "INSERT" when this.Remembers:return this.RememberedInsert();
                case "IF" or "SIGNAL" when this.GivenInsert() is{} given:return given;
                case "IF" when this.Ahead() is{Kind:TokenKind.Quoted,Text:var switched}&&switched.StartsWith("@@given",StringComparison.Ordinal):
                    this.NeedWritten("IF `"+switched+"`=1 THEN "+MySqlWriter.RequiresGivenNumbers+" END IF;");
                    return this.NumberedInsert(switched["@@given".Length..]);
                case "DELETE" or "IF":
                    if(this.TakeWritten("IF `@@leave`=1 THEN LEAVE `@@main`; END IF")){return new MySqlGroup([]);}
                    return this.Refresh();
                case "CREATE" when this.Take("CREATE","TEMPORARY","TABLE"):return this.TemporaryTable();
                case "DROP" when this.Take("DROP","TEMPORARY","TABLE"):
                    this.Take("IF","EXISTS");
                    return new MySqlDropTemporary(this.List(this.Name));
                case "OPEN":
                    this.position++;
                    return new MySqlOpen(this.Name());
                case "FETCH":
                    this.position++;
                    if(this.Take("NEXT")){this.Need("FROM");}else{this.Take("FROM");}
                    return new MySqlFetch(this.Name(),this.Into());
                case "CLOSE":
                    this.position++;
                    return new MySqlClose(this.Name());
                case "SET":
                    if(this.TakeWritten("SET TRANSACTION ISOLATION LEVEL READ COMMITTED; START TRANSACTION; SET `@@trancount`=1")){return new MySqlTransaction("BEGIN");}
                    if(this.TakeWritten("SET @seamless__rows=0;")){return this.Counted();}
                    if(this.TakeWritten("SET `@@number`=")){return this.Thrown();}
                    if(this.Ahead() is{Kind:TokenKind.Quoted,Text:"@@checks" or "@@alone"}){return this.Staged();}
                    if(this.Ahead() is{Kind:TokenKind.Quoted,Text:var setting}&&setting.StartsWith("@@given",StringComparison.Ordinal)){
                        var allows=this.TakeWritten("SET `"+setting+"`=1");
                        if(!allows){this.NeedWritten("SET `"+setting+"`=0");}
                        return new MySqlNumbersGiven(setting["@@given".Length..],allows);
                    }
                    if(this.Ahead() is{Kind:TokenKind.Quoted,Text:var name}&&name.StartsWith("@@limit",StringComparison.Ordinal)){return this.RowLimit();}
                    return null;
            }
        }
        return null;
    }
    private MySqlRefresh? Refresh(){
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        return this.TakeWritten("DELETE FROM `?copy`; INSERT INTO `?copy` SELECT * FROM `?from`",names)?new(names["?copy"],names["?from"]):null;
    }
    private MySqlThrow Thrown(){
        var number=this.Value();
        this.NeedWritten(",`@@message`=");
        var message=this.Value();
        this.NeedWritten(",`@@state`=CONCAT('State ',");
        var state=this.Value();
        this.NeedWritten("); SIGNAL SQLSTATE '45000' SET MYSQL_ERRNO=`@@number`,MESSAGE_TEXT=`@@message`,SUBCLASS_ORIGIN=`@@state`");
        return new(number,message,state);
    }
    private MySqlRowLimit RowLimit(){
        this.Need("SET");
        var name=this.Name();
        this.NeedSymbol("=");
        var value=this.Value();
        var quoted="`"+name+"`";
        this.NeedWritten("; IF "+quoted+" IS NULL OR "+quoted+"<0 THEN SIGNAL SQLSTATE '2201W' SET MESSAGE_TEXT='先頭の行の数が、NULL か負の数です。'; END IF");
        // LIMIT に使わないと、断る働きが無くなる。
        for(var index=this.position;index<this.tokens.Count-1;index++){
            if(Is(this.tokens[index],"LIMIT")&&this.tokens[index+1].Kind==TokenKind.Quoted&&this.tokens[index+1].Text==name){return new(name,value);}
        }
        throw this.Unread();
    }
    // 書き換えた行ではなく、当てはまった行を数える UPDATE。
    private MySqlGroup Counted(){
        this.counting=true;
        this.Need("UPDATE");
        var update=this.Update();
        if(this.counting){throw this.Unread();}
        this.NeedWritten("; SET `@@rowcount`=@seamless__rows");
        return new([update with{CountsMatched=true},Count()]);
    }
    private bool counting;
    private static MySqlSet Count()=>new([("@@rowcount",new MySqlCall("ROW_COUNT",[]))]);
    // 数えながら代入する最初の値。
    private MySqlExpression? CountedValue(){
        if(!this.counting||!this.TakeWritten("(CASE WHEN (@seamless__rows:=@seamless__rows+1) IS NULL THEN NULL ELSE")){return null;}
        this.counting=false;
        var value=this.Value();
        this.NeedWritten("END)");
        return value;
    }

    // ---- 番号の列 ----
    // 最後に付けた番号を読む手続きか。足す文ごとに、番号を覚え直している。
    private bool Remembers=>this.tokens.Any(static token=>token is{Kind:TokenKind.Quoted,Text:"@@identity"});
    // 今の文が、番号を数える変数を使うか。
    private bool Numbers(){
        for(var index=this.position;index<this.tokens.Count&&!IsSymbol(this.tokens[index],";");index++){
            if(this.tokens[index] is{Kind:TokenKind.Quoted,Text:var name}&&name.StartsWith("@@last",StringComparison.Ordinal)){return true;}
        }
        return false;
    }
    private static string Next(string table)=>"COALESCE(`@@last"+table+"`+`@@step"+table+"`,`@@start"+table+"`)";
    // 番号を付ける順。番号を付ける SELECT を読んだときだけある。
    private (string Table,MySqlOrder[] Order)? numbering;
    /// <summary>行の順に番号を付ける、SELECT の最初の列なら読む。</summary>
    private void Numbering(){
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        if(!this.TakeWritten("COALESCE(`?last`+`?step`,`?start`)+`?step`*(ROW_NUMBER() OVER (",names)){return;}
        var table=names["?last"].StartsWith("@@last",StringComparison.Ordinal)?names["?last"]["@@last".Length..]:throw this.Unread();
        if(names["?step"]!="@@step"+table||names["?start"]!="@@start"+table||this.numbering is not null){throw this.Unread();}
        this.numbering=(table,this.At("ORDER","BY")?this.Tail(new MySqlSelect(false,[],null,null,[],null)).Order:[]);
        this.NeedWritten(")-1) AS `@@n`,");
    }
    /// <summary>番号を自動で付けて足す文と、最後の番号を覚える文。</summary>
    private MySqlGroup NumberedInsert(string? switched=null){
        this.Need("INSERT");
        this.numbering=null;
        var insert=this.Insert();
        if(insert is not{Schema:null,Columns:[var column,..var columns]}){throw this.Unread();}
        string table;
        bool? descends=null;
        var counted=false;
        if(insert.Query is{} query){
            if(this.numbering is not{} order||query is not{Order:[{Expression:MySqlName{Parts:["@@n"]},Descending:var down}]}){throw this.Unread();}
            this.numbering=null;
            (table,descends,counted)=(order.Table,down,true);
            insert=insert with{Columns=columns,Query=query with{Order=order.Order}};
            this.NeedWritten("; SET `@@rowcount`=ROW_COUNT(); IF `@@rowcount`>0 THEN SET `@@last"+table+"`="+Next(table)+"+`@@step"+table+"`*(`@@rowcount`-1);");
            if(this.Remembers){this.NeedWritten("SET `@@identity`=`@@last"+table+"`;");}
            this.Need("END");
            this.Need("IF");
        }else{
            table=insert.Rows is [[MySqlCall{Name:"COALESCE",Arguments:[MySqlBinary{Left:MySqlName{Parts:[var last]}},..]},..],..]&&last.StartsWith("@@last",StringComparison.Ordinal)?last["@@last".Length..]:throw this.Unread();
            for(var index=0;index<insert.Rows.Length;index++){if(!IsNext(insert.Rows[index][0],table,index)){throw this.Unread();}}
            insert=insert with{Columns=columns,Rows=[..insert.Rows.Select(static row=>row[1..])]};
            counted=this.TakeWritten("; SET `@@rowcount`=ROW_COUNT()");
            this.NeedWritten("; SET `@@last"+table+"`="+Next(table)+(insert.Rows.Length==1?"":FormattableString.Invariant($"+`@@step{table}`*{insert.Rows.Length-1}")));
            if(this.Remembers){this.NeedWritten("; SET `@@identity`=`@@last"+table+"`");}
        }
        var numbered=new MySqlNumbered(table,column,insert,false,descends);
        return switched is not null&&switched!=table?throw this.Unread():new(counted?[numbered,Count()]:[numbered]);

        static bool IsNext(MySqlExpression? value,string table,int index)=>index==0
            ?value is MySqlCall{Name:"COALESCE",Schema:null,Distinct:false,Arguments:[MySqlBinary{Operator:"+",Left:var last,Right:var step},var start]}&&Is(last,"@@last"+table)&&Is(step,"@@step"+table)&&Is(start,"@@start"+table)
            :value is MySqlBinary{Operator:"+",Left:var first,Right:MySqlBinary{Operator:"*",Left:var each,Right:MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:var times}}}&&times==index.ToString(CultureInfo.InvariantCulture)&&Is(each,"@@step"+table)&&IsNext(first,table,0);
        static bool Is(MySqlExpression expression,string name)=>expression is MySqlName{Parts:[var only]}&&only==name;
    }
    /// <summary>番号を自分で書いて足す文と、次の番号を合わせる文。</summary>
    private MySqlGroup? GivenInsert(){
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        if(!this.TakeWritten(MySqlWriter.RefusesGivenNumbers,names)&&!this.TakeWritten("IF `?given`=0 THEN "+MySqlWriter.RefusesGivenNumbers+" END IF;",names)){return null;}
        var given=new List<(string Name,MySqlExpression Value)>();
        while(this.At("SET")){
            this.position++;
            var name=this.Name();
            if(!name.StartsWith("@@number",StringComparison.Ordinal)){throw this.Unread();}
            this.NeedSymbol("=");
            given.Add((name,this.Value()));
            this.NeedSymbol(";");
        }
        this.Need("INSERT");
        var insert=this.Insert();
        if(given.Count==0||insert is not{Schema:null,Query:null}||insert.Rows.Length!=given.Count){throw this.Unread();}
        var place=Array.FindIndex(insert.Rows[0],value=>IsGiven(value,given[0].Name));
        if(place<0||place>=insert.Columns.Length||insert.Rows.Zip(given).Any(pair=>pair.First.Length!=insert.Columns.Length||!IsGiven(pair.First[place],pair.Second.Name))){throw this.Unread();}
        var counted=this.TakeWritten("; SET `@@rowcount`=ROW_COUNT()");
        string Ahead(string call)=>given is [var only]?"`"+only.Name+"`":call+"("+string.Join(",",given.Select(static item=>"`"+item.Name+"`"))+")";
        string Moves(bool up)=>"; IF "+Ahead(up?"GREATEST":"LEAST")+(up?">":"<")+"COALESCE(`?last`,`?start`"+(up?"-":"+")+"1) THEN SET `?last`="+Ahead(up?"GREATEST":"LEAST")+"; END IF";
        var rises=this.TakeWritten(Moves(true),names);
        if(!rises){this.NeedWritten(Moves(false),names);}
        if(this.Remembers){this.NeedWritten("; SET `@@identity`=`"+given[^1].Name+"`");}
        var table=names["?last"].StartsWith("@@last",StringComparison.Ordinal)?names["?last"]["@@last".Length..]:throw this.Unread();
        if(names["?start"]!="@@start"+table||names.TryGetValue("?given",out var allowed)&&allowed!="@@given"+table){throw this.Unread();}
        insert=insert with{Rows=[..insert.Rows.Zip(given,(row,item)=>row.Select((value,index)=>index==place?item.Value:value).ToArray())]};
        var numbered=new MySqlNumbered(table,insert.Columns[place],insert,true,!rises){Variables=[..given.Select(static item=>item.Name)]};
        return new(counted?[numbered,Count()]:[numbered]);

        static bool IsGiven(MySqlExpression? value,string name)=>value is MySqlName{Parts:[var only]}&&only==name;
    }
    /// <summary>最後に付けた番号を読む手続きの、番号の列の無い表か、本物の表へ足す文。</summary>
    private MySqlGroup RememberedInsert(){
        this.Need("INSERT");
        var insert=this.Insert();
        var counted=this.TakeWritten("; SET `@@rowcount`=ROW_COUNT()");
        var forgets=this.TakeWritten("; SET `@@identity`=NULL");
        if(!forgets){this.NeedWritten("; SET `@@identity`=LAST_INSERT_ID()"+(insert.Rows.Length>1?FormattableString.Invariant($"+@@auto_increment_increment*{insert.Rows.Length-1}"):""));}
        insert=insert with{Numbers=!forgets};
        return new(counted?[insert,Count()]:[insert]);
    }

    // ---- 手続きの中だけの表 ----
    private MySqlTemporaryTable TemporaryTable(){
        if(this.At("IF")){throw new NotSupportedException("もうあれば作らない一時表は、前の呼び出しの行が残るため、変換できません。");}
        var name=this.Name();
        var columns=new List<(string,MySqlDeclaredType,bool)>();
        string[] primary=[];
        var unique=new List<string[]>();
        var checks=new List<MySqlExpression>();
        if(this.TakeSymbol("(")){
            do{
                if(this.Take("PRIMARY","KEY")){primary=this.Names();}
                else if(this.Take("UNIQUE","KEY")){
                    if(!IsSymbol(this.Current,"(")){_=this.Name();}
                    unique.Add(this.Names());
                }
                else if(this.Take("CHECK")){
                    this.NeedSymbol("(");
                    checks.Add(this.Value());
                    this.NeedSymbol(")");
                }else{
                    var column=this.Name();
                    var type=this.Type();
                    var required=this.Take("NOT","NULL");
                    if(!required){this.Take("NULL");}
                    columns.Add((column,type,required));
                }
            }while(this.TakeSymbol(","));
            this.NeedSymbol(")");
        }
        if(this.TakeWritten("ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4")){return columns.Count!=0?new(name,[..columns],primary,[..unique],[..checks],null):throw this.Unread();}
        this.Need("AS");
        var query=this.QueryExpression();
        return columns.Count==0&&unique.Count==0&&checks.Count==0&&query is MySqlSelect{Items:var items,Distinct:false,Where:null,GroupBy:[],Having:null,Tables:[],Order:[],Offset:null,Into:[],From:MySqlTableSource{Schema:null,Name:var source},Count:MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:"0"}}
            &&(items is [{Expression:null,Qualifier:null}]||items.All(static item=>item is{Expression:MySqlName{Parts:[_]},Name:null}))
            ?new(name,[],[],[],[],source){Selected=items[0].Expression is null?null:[..items.Select(static item=>((MySqlName)item.Expression!).Parts[0])]}:throw new NotSupportedException("問い合わせの結果から作る一時表は、まだ変換できません。");
    }

    // ---- 全部の値を先に求めてから書く文 ----
    private MySqlStatement Staged(){
        const string undo=" IF `@@alone`=1 THEN ROLLBACK; ELSE BEGIN DECLARE CONTINUE HANDLER FOR 1305 BEGIN END; ROLLBACK TO SAVEPOINT `seamless__write`; END; END IF; RESIGNAL; END;";
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        var stops=this.TakeWritten("SET `@@checks`=@@foreign_key_checks;");
        this.NeedWritten("SET `@@alone`=0; BEGIN DECLARE EXIT HANDLER FOR 1305 SET `@@alone`=1; SAVEPOINT `seamless__write`; RELEASE SAVEPOINT `seamless__write`; END;"
            +" IF `@@alone`=1 THEN SET TRANSACTION ISOLATION LEVEL READ COMMITTED; START TRANSACTION; ELSE SAVEPOINT `seamless__write`; END IF;"
            +" BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN"+(stops?" SET foreign_key_checks=`@@checks`;":"")+undo);
        var copies=new List<MySqlRefresh>();
        this.NeedWritten("DELETE FROM `?stage`;",names);
        this.Refreshes(copies);
        MySqlInsert? source=null;
        if(!IsSymbol(this.Ahead(3),"(")||this.Ahead(4).Text!="@@rule"){
            this.Need("INSERT");
            source=this.Insert();
            if(source is not{Schema:null,Query:not null}||source.Table!=names["?stage"]){throw this.Unread();}
            this.NeedSymbol(";");
            names=new(StringComparer.Ordinal){["?source"]=source.Table};
            this.NeedWritten("DELETE FROM `?stage`;",names);
        }
        var chosen=source is not null&&IsSymbol(this.Ahead(3),"(")&&this.Ahead(4).Text=="@@k1";
        var whole=false;
        var (rules,on)=(new List<(MySqlMatch Match,int[] Numbers,MySqlExpression[] Values,MySqlExpression? Test,string? TestText)>(),((MySqlExpression Value,string Text)?)null);
        var keys=0;
        // 前の版の書き出しには、この文が無い。
        if(chosen){
            names["?found"]=names["?stage"];
            names.Remove("?stage");
            this.NeedWritten("INSERT INTO `?found`",names);
            keys=this.Names().Length;
            this.NeedWritten("SELECT "+Listed(static number=>FormattableString.Invariant($"q.`?k{number}`"),",")+" FROM `?target` AS q",names);
            whole=!this.TakeWritten("JOIN `?source` AS s ON",names);
            if(!whole){on=this.Sliced(this.Value);}
            this.NeedWritten("FOR UPDATE OF q; DELETE FROM `?stage`;",names);
        }
        string Listed(Func<int,string> text,string between)=>string.Join(between,Enumerable.Range(1,keys).Select(text));
        while(true){
            this.Refreshes(copies);
            if(!this.TakeWritten("INSERT INTO `?stage` (`@@rule`",names)){break;}
            rules.Add(this.StagedRule(names,rules,ref on,ref keys));
        }
        if(chosen&&(rules.Count<2||whole!=rules.Any(static rule=>rule.Match==MySqlMatch.OnlyTarget))){throw this.Unread();}
        if(rules.Count==0||keys==0&&rules.Any(static rule=>rule.Match!=MySqlMatch.OnlySource)){throw this.Unread();}
        string[] actions=[..rules.Select(static rule=>rule.Match==MySqlMatch.OnlySource?"Insert":rule.Numbers.Length==0?"Delete":"Update")];
        string Numbers(string action)=>string.Join(",",Enumerable.Range(1,rules.Count).Where(number=>actions[number-1]==action));
        static string Text(int number)=>number.ToString(CultureInfo.InvariantCulture);
        var (deletes,updates)=(Numbers("Delete"),Numbers("Update"));
        // 表の列の名前は `?cN`、キーの列の名前は `?kN` に入る。
        var same=" JOIN `?stage` AS m ON "+string.Join(" AND ",Enumerable.Range(1,keys).Select(static number=>FormattableString.Invariant($"q.`?k{number}`=m.`@@k{number}`")));
        if(updates.Length!=0&&rules.Any(static rule=>rule.Match==MySqlMatch.Both)){
            this.NeedWritten("IF EXISTS(SELECT 1 FROM `?stage` WHERE `@@k1` IS NOT NULL GROUP BY "+string.Join(",",Enumerable.Range(1,keys).Select(static number=>FormattableString.Invariant($"`@@k{number}`")))+" HAVING COUNT(*)>1 AND MAX(`@@rule` IN ("+updates+"))=1)"
                +" THEN SIGNAL SQLSTATE '21000' SET MYSQL_ERRNO=8672,MESSAGE_TEXT='MERGE が、同じ行を2回以上書き換えようとしました。'; END IF;",names);
        }
        var late=false;
        string[] remade=[];
        if(deletes.Length!=0){
            late=stops&&this.TakeWritten("SET foreign_key_checks=0;");
            this.NeedWritten("DELETE q FROM `?target` AS q"+same+" WHERE m.`@@rule` IN ("+deletes+");",names);
            if(late){this.NeedWritten("SET foreign_key_checks=`@@checks`;");}
        }
        if(updates.Length!=0&&IsSymbol(this.Ahead(3),";")&&this.TakeWritten("DELETE FROM `?rows`;",names)){remade=this.Rewritten(names,rules,actions,same,updates);}
        else{
            for(var index=0;index<rules.Count;index++){
                if(actions[index]!="Update"){continue;}
                this.NeedWritten("UPDATE `?target` AS q"+same+" SET "+string.Join(",",rules[index].Numbers.Select(static number=>FormattableString.Invariant($"q.`?c{number}`=m.`@@v{number}`")))+" WHERE m.`@@rule`="+Text(index+1)+";",names);
            }
        }
        for(var index=0;index<rules.Count;index++){
            if(actions[index]!="Insert"){continue;}
            this.NeedWritten("INSERT INTO `?target` ("+string.Join(",",rules[index].Numbers.Select(static number=>FormattableString.Invariant($"`?c{number}`")))+") SELECT "+string.Join(",",rules[index].Numbers.Select(static number=>FormattableString.Invariant($"m.`@@v{number}`")))
                +" FROM `?stage` AS m WHERE m.`@@rule`="+Text(index+1)+";",names);
        }
        var references=new List<(string,string[])>();
        while(stops&&this.At("IF")){references.Add(this.Referenced(names,keys));}
        this.NeedWritten("END; IF `@@alone`=1 THEN COMMIT; ELSE RELEASE SAVEPOINT `seamless__write`; END IF");
        var staged=new MySqlStaged(names["?target"],source,on?.Value,[..rules.Select((rule,index)=>new MySqlStagedRule(actions[index],rule.Match,rule.Test,[..rule.Numbers.Zip(rule.Values,(number,value)=>(names["?c"+Text(number)],value))]))],[..copies]){
            Stage=names["?stage"],Found=names.GetValueOrDefault("?found"),Rows=names.GetValueOrDefault("?rows"),Remade=remade,Keys=[..Enumerable.Range(1,keys).Select(number=>names["?k"+Text(number)])],DeletesUnchecked=late,Checked=[..references],
            Columns=[..Enumerable.Range(1,rules.SelectMany(static rule=>rule.Numbers).DefaultIfEmpty().Max()).Select(number=>names.GetValueOrDefault("?c"+Text(number))??throw this.Unread())]
        };
        var count=deletes.Length==0?"COUNT(*)":"COUNT(DISTINCT CASE WHEN `@@rule` IN ("+deletes+") THEN `@@k1` END"+string.Concat(Enumerable.Range(2,keys-1).Select(static number=>FormattableString.Invariant($",`@@k{number}`")))+")+COALESCE(SUM(`@@rule` NOT IN ("+deletes+")),0)";
        return this.TakeWritten("; SET `@@rowcount`=(SELECT "+count+" FROM `?stage`)",names)?new MySqlGroup([staged,Count()]):staged;
    }
    private void Refreshes(List<MySqlRefresh> copies){
        while(this.Refresh() is{} copy){
            this.NeedSymbol(";");
            copies.Add(copy);
        }
    }
    // 1つの決まりの、行と値を求める INSERT。
    private (MySqlMatch Match,int[] Numbers,MySqlExpression[] Values,MySqlExpression? Test,string? TestText) StagedRule(Dictionary<string,string> names,
        List<(MySqlMatch Match,int[] Numbers,MySqlExpression[] Values,MySqlExpression? Test,string? TestText)> earlier,ref (MySqlExpression Value,string Text)? on,ref int keys){
        var into=new List<string>();
        while(this.TakeSymbol(",")){into.Add(this.Name());}
        this.NeedWritten(FormattableString.Invariant($") SELECT {earlier.Count+1}"));
        var found=0;
        while(found<into.Count&&into[found]==FormattableString.Invariant($"@@k{found+1}")){
            found++;
            this.NeedWritten(FormattableString.Invariant($",q.`?k{found}`"),names);
        }
        var numbers=into.Skip(found).Select(name=>name.StartsWith("@@v",StringComparison.Ordinal)&&int.TryParse(name.AsSpan(3),NumberStyles.None,CultureInfo.InvariantCulture,out var number)?number:throw this.Unread()).ToArray();
        var values=numbers.Select(_=>{
            this.NeedSymbol(",");
            return this.Value();
        }).ToArray();
        // 元からあった行だけを見る条件。
        var chosen=names.ContainsKey("?found")?string.Join(" AND ",Enumerable.Range(1,keys).Select(static number=>FormattableString.Invariant($"k.`@@k{number}`=q.`?k{number}`"))):null;
        MySqlMatch match;
        MySqlExpression? test=null;
        string? text=null;
        if(this.TakeWritten("FROM `?target` AS q JOIN `?source` AS s ON",names)){match=MySqlMatch.Both;}
        else if(this.TakeWritten("FROM `?source` AS s WHERE NOT EXISTS(SELECT 1 FROM `?target` AS q"+(chosen is null?"":" JOIN `?found` AS k ON "+chosen)+" WHERE",names)){match=MySqlMatch.OnlySource;}
        else if(names.ContainsKey("?source")&&this.TakeWritten("FROM `?target` AS q WHERE NOT EXISTS(SELECT 1 FROM `?source` AS s WHERE",names)){match=MySqlMatch.OnlyTarget;}
        else{
            this.NeedWritten("FROM `?target` AS q",names);
            match=MySqlMatch.Alone;
            if(earlier.Count!=0||names.ContainsKey("?source")){throw this.Unread();}
            if(this.Take("WHERE")){test=this.Value();}
        }
        if(match!=MySqlMatch.Alone){
            var matches=this.Sliced(this.Value);
            on??=matches;
            if(on.Value.Text!=matches.Text){throw new NotSupportedException("Seamless の書き出した MERGE に似ていますが、行を突き合わせる条件が決まりごとに違うため、意味が分かりません。");}
            if(match!=MySqlMatch.Both){this.NeedSymbol(")");}
            var narrowed=chosen is not null&&match!=MySqlMatch.OnlySource;
            if(narrowed){this.NeedWritten((match==MySqlMatch.Both?"WHERE":"AND")+" EXISTS(SELECT 1 FROM `?found` AS k WHERE "+chosen+")",names);}
            // 同じ種類の決まりは、先に書いた物から1つだけが当たる。
            var tests=new List<(MySqlExpression Value,string Text)>();
            while(this.Take(match==MySqlMatch.Both&&tests.Count==0&&!narrowed?"WHERE":"AND")){tests.Add(this.Sliced(this.Negated));}
            string[] before=[..earlier.Where(rule=>rule.Match==match&&rule.Test is not null).Select(static rule=>rule.TestText+" IS NOT TRUE")];
            if(tests.Count-before.Length is not(0 or 1)||!before.SequenceEqual(tests.Take(before.Length).Select(static item=>item.Text),StringComparer.Ordinal)){
                throw new NotSupportedException("Seamless の書き出した MERGE に似ていますが、決まりの順番が読めないため、意味が分かりません。");
            }
            if(tests.Count>before.Length){(test,text)=tests[^1];}
        }
        if((match==MySqlMatch.OnlySource)!=(found==0)||found!=0&&keys!=0&&keys!=found){throw this.Unread();}
        if(found!=0){keys=found;}
        this.NeedWritten(match==MySqlMatch.OnlySource?";":"FOR UPDATE OF q;");
        return (match,numbers,values,test,text);
    }
    // 一意の値を入れ替えるために、元の行を消してから、直した行を入れる。
    private string[] Rewritten(Dictionary<string,string> names,List<(MySqlMatch Match,int[] Numbers,MySqlExpression[] Values,MySqlExpression? Test,string? TestText)> rules,string[] actions,string same,string updates){
        string[]? all=null;
        for(var index=0;index<rules.Count;index++){
            if(actions[index]!="Update"){continue;}
            this.NeedWritten("INSERT INTO `?rows`",names);
            var columns=this.Names();
            all??=columns;
            if(!all.SequenceEqual(columns,StringComparer.Ordinal)){throw this.Unread();}
            this.NeedWritten("SELECT");
            var written=0;
            for(var at=0;at<columns.Length;at++){
                if(at!=0){this.NeedSymbol(",");}
                var number=rules[index].Numbers.FirstOrDefault(number=>this.Ahead(2).Text==FormattableString.Invariant($"@@v{number}"));
                if(number!=0){
                    this.NeedWritten(FormattableString.Invariant($"m.`@@v{number}`"));
                    if(!names.TryAdd(FormattableString.Invariant($"?c{number}"),columns[at])&&names[FormattableString.Invariant($"?c{number}")]!=columns[at]){throw this.Unread();}
                    written++;
                }else if(!this.TakeWritten("q.`?column`",new(StringComparer.Ordinal){["?column"]=columns[at]})){throw this.Unread();}
            }
            if(written!=rules[index].Numbers.Length){throw this.Unread();}
            this.NeedWritten(FormattableString.Invariant($"FROM `?target` AS q{same} WHERE m.`@@rule`={index+1};"),names);
        }
        this.NeedWritten("SET foreign_key_checks=0; DELETE q FROM `?target` AS q"+same+" WHERE m.`@@rule` IN ("+updates+"); INSERT INTO `?target`",names);
        if(!this.Names().SequenceEqual(all!,StringComparer.Ordinal)){throw this.Unread();}
        this.NeedWritten("SELECT");
        if(!this.List(this.Name).SequenceEqual(all!,StringComparer.Ordinal)){throw this.Unread();}
        this.NeedWritten("FROM `?rows`; SET foreign_key_checks=`@@checks`;",names);
        return all!;
    }
    // 検査を止めている間に無くなった値を、ほかの表が参照していないかを調べる文。SQL Server は、文の終わりに自分で調べる。
    private (string Table,string[] Columns) Referenced(Dictionary<string,string> names,int keys){
        var found=new Dictionary<string,string>(names,StringComparer.Ordinal);
        string Pairs(Func<int,string> pair)=>string.Join(" AND ",Enumerable.Range(1,keys).Select(pair));
        this.NeedWritten("IF EXISTS(SELECT 1 FROM `?stage` AS m JOIN `?child` AS c ON "+Pairs(static number=>FormattableString.Invariant($"c.`?x{number}`=m.`?m{number}`"))+" WHERE NOT EXISTS(SELECT 1 FROM `?target` AS q WHERE "
            +Pairs(static number=>FormattableString.Invariant($"q.`?r{number}`=c.`?x{number}`"))+") FOR SHARE OF c) THEN SIGNAL SQLSTATE '23000' SET MYSQL_ERRNO=1451,MESSAGE_TEXT='ほかの表から参照されている値は、消したり変えたりできません。'; END IF;",found);
        for(var number=1;number<=keys;number++){
            var at=found[FormattableString.Invariant($"?m{number}")];
            if(!at.StartsWith("@@k",StringComparison.Ordinal)||names.GetValueOrDefault("?k"+at[3..])!=found[FormattableString.Invariant($"?r{number}")]){throw this.Unread();}
        }
        return (found["?child"],[..Enumerable.Range(1,keys).Select(number=>found[FormattableString.Invariant($"?r{number}")])]);
    }
}
