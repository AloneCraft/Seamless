using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

// 手続きの中だけの表と、その番号の列、行を1行ずつ読むカーソルを書く。
// 表は、中身が接続ごとに違う一時表(GLOBAL TEMPORARY TABLE)として、手続きと一緒に作る。手続きの中で作ると、その表を読み書きする文を、普通の文で書けない。
internal sealed partial class OracleWriter{
    private const string identity="\"@@identity\"";
    // 最後に付けた番号を読む手続きだけに要る行の印。書き終えてから、残すか消すかを決める。
    private const char identityLine='\u0001';
    // 番号を読む手続きだけに要る、文の終わりの一部を囲む印。後ろの印の次は、文の終わりの ; だけ。
    private const char identityPart='\u0002';
    // 書いている手続きの名前。一時表の名前の前に付けて、ほかの手続きの一時表とぶつからないようにする。
    private string procedure="";
    private readonly Dictionary<string,NativeProcedureRows> cursors=new(StringComparer.Ordinal);
    private readonly Dictionary<string,NativeProcedureNumberedWorkTable> numbered=new(StringComparer.Ordinal);
    // 番号を自分で書くかを切り替える表。
    private readonly HashSet<string> switched=new(StringComparer.Ordinal);
    private bool readsIdentity;
    // ここまでに、必ず番号が変わっているか。変わっていなければ、@@IDENTITY は手続きの前の番号になる。
    private bool knowsIdentity;
    // 最後に付けた番号が分からなくなる理由。
    private string? lostIdentity;
    // 失敗した追加の後で、最後に付けた番号が決まらないか。
    private bool unsettledIdentity;
    // トリガーも @@IDENTITY を変えることがあるか。
    private bool sharesIdentity;
    // 直前の繰り返しが、行を最後まで読んだときにだけ終わるか。
    private bool readsAll;

    /// <summary>手続きの中だけの表。</summary>
    internal static IEnumerable<NativeProcedureWorkTable> WorkTables(ImmutableArray<NativeScalarStatement> statements)=>OracleProcedureFlow.All(statements).SelectMany(static statement=>statement switch{
        NativeProcedureWorkTable table=>[table],
        NativeProcedureNumberedWorkTable numbers=>[numbers.Table],
        _=>Enumerable.Empty<NativeProcedureWorkTable>()
    });
    private string WorkName(string table)=>this.procedure+table;
    private static NativeTable WorkRow(NativeProcedureWorkTable table)=>new("",table.Name,table.Name,[..table.Columns.Select(static column=>new NativeColumn(column.Name,"",column.IsNullable))],[]);

    // ---- 表 ----
    /// <summary>手続きの前に作る一時表。返した行を、呼んだ側が確定した後でも読めるように、確定しても行を残す。</summary>
    private List<string> CreateWorkTables(){
        var result=new List<string>();
        this.constraint=true;
        this.unsettled.Clear();
        foreach(var table in source.WorkTables){
            var name=this.Relation("",table.Name);
            this.TableRow("",table.Name,[..table.Broken]);
            var states=this.states.Columns(WorkRow(table));
            var parts=new List<string>();
            var limits=new List<string>();
            foreach(var column in table.Columns){
                var type=this.ColumnType("",table.Name,column.Name);
                if(IsOpen(type)){throw new NotSupportedException("桁の決まっていない小数は、Oracle の表に作れません。 "+table.Name+"."+column.Name);}
                // 比べる値が途中で切られる長い文字は、表の列と同じく、入れるときに止める。
                if(LimitsKey(type,source.DefaultCollation)){
                    limits.Add("CHECK ("+OracleCollation.Fits(this.Trims(type)?"RTRIM("+this.Quote(column.Name)+")":this.Quote(column.Name),OracleCollation.Name(this.Collation(type)))+")");
                }
                // 空の文字列を持てる列は、NULL を許す形で作り、NULL は書く前に止める。
                parts.Add(this.Quote(column.Name)+" "+Type(type)+(column.IsNullable||states[column.Name].Empty?"":" NOT NULL"));
            }
            foreach(var (index,broken) in table.Broken.Index()){
                var text=this.Expression(new NativeUnaryExpression("!",broken));
                Allowed(text,table.Name);
                // 名前の無い決まりは、書く側が足した物。
                parts.Add("CONSTRAINT "+this.Quote(this.WorkName(table.Name)+FormattableString.Invariant($"_c{index+1}"))+" CHECK "+text);
            }
            limits.AddRange(this.unsettled.Distinct().Select(static condition=>"CHECK ("+condition+")"));
            this.unsettled.Clear();
            result.Add("CREATE GLOBAL TEMPORARY TABLE "+name+"("+string.Join(",",parts.Concat(limits))+") ON COMMIT PRESERVE ROWS");
            for(var index=0;index<table.Keys.Length;index++){
                var columns=table.Keys[index].Columns;
                var keys=columns.Select(column=>this.RowKey(this.ColumnType("",table.Name,column),states[column],this.Quote(column),null,"重複を防ぐ")).ToList();
                // SQL Server の一意は、NULL も1つしか許さない。Oracle は、全部が NULL の行を索引に入れない。空の文字列も NULL になる。
                if(columns.All(column=>states[column] is{Null:true} or{Empty:true})){keys.Add("CASE WHEN "+string.Join(" AND ",keys.Select(static key=>"("+key+") IS NULL"))+" THEN 1 END");}
                result.Add("CREATE UNIQUE INDEX "+this.Relation(this.schema,this.WorkName(table.Name)+FormattableString.Invariant($"_{index+1}"))+" ON "+name+"("+string.Join(",",keys)+")");
            }
        }
        this.constraint=false;
        return result;
    }
    // 同じ接続の、前の呼び出しの行が残っている。TRUNCATE は、呼んだ側の取引を確定してしまう。
    private void EmptyWorkTables(){
        foreach(var table in source.WorkTables){this.Line("DELETE FROM "+this.Relation("",table.Name)+";");}
    }

    // ---- 番号 ----
    private void BeginNumbers(ImmutableArray<NativeScalarStatement> statements){
        this.numbered.Clear();
        this.switched.Clear();
        this.cursors.Clear();
        (this.readsIdentity,this.knowsIdentity,this.unsettledIdentity,this.lostIdentity,this.sharesIdentity,this.readsAll)=(false,false,false,null,false,false);
        foreach(var statement in OracleProcedureFlow.All(statements)){
            switch(statement){
                case NativeProcedureNumberedWorkTable table:{
                    var type=this.ColumnType("",table.Table.Name,table.Column);
                    var (least,most)=IdentityRange(type);
                    if(table.Start<least||table.Start>most||table.Step==0){throw new NotSupportedException("番号の始まりか増え方が、列の型に合いません。 "+table.Table.Name+"."+table.Column);}
                    this.numbered.Add(table.Table.Name,table);
                    this.Declare(this.LastNumber(table)+" NUMBER;");
                    break;
                }
                case NativeProcedureExplicitNumbers{Schema:""} numbers:
                    this.switched.Add(numbers.Table);
                    this.Declare(this.ExplicitNumbers(numbers.Table)+" BOOLEAN:=FALSE;");
                    break;
                // 呼んだ先も @@IDENTITY を変える。
                case NativeProcedureCall:this.sharesIdentity=true;break;
                case NativeProcedureInsertRows insert:this.sharesIdentity|=this.Triggered.Contains((insert.Schema,insert.Table));break;
                case NativeProcedureUpdate update:this.sharesIdentity|=this.Triggered.Contains((update.Schema,update.Table));break;
                case NativeProcedureDelete delete:this.sharesIdentity|=this.Triggered.Contains((delete.Schema,delete.Table));break;
            }
        }
    }
    private void EndNumbers(){
        if(!this.readsIdentity){
            _=this.body.RemoveAll(static line=>line[0]==identityLine);
            this.EndParts(static _=>"");
            return;
        }
        if(this.lostIdentity is{} reason){throw new NotSupportedException("最後に付けた番号(SCOPE_IDENTITY など)が、Oracle では決まりません。 "+reason);}
        this.Declare(identity+" NUMBER;");
        for(var index=0;index<this.body.Count;index++){this.body[index]=this.body[index].TrimStart(identityLine);}
        this.EndParts(static part=>part);
    }
    // 定数の文字の中にも印と同じ文字があり得るので、文の終わりの印だけを見る。
    private void EndParts(Func<string,string> write){
        for(var index=0;index<this.body.Count;index++){
            var line=this.body[index];
            if(!line.EndsWith(identityPart+";",StringComparison.Ordinal)){continue;}
            var start=line.LastIndexOf(identityPart,line.Length-3);
            this.body[index]=line[..start]+write(line[(start+1)..^2])+";";
        }
    }
    private string ReadIdentity(bool global){
        if(this.procedure.Length==0){throw new NotSupportedException("最後に付けた番号は、手続きの中だけで読めます。");}
        if(global&&(this.sharesIdentity||!this.knowsIdentity)){
            throw new NotSupportedException("@@IDENTITY が、この手続きの前か、トリガーで付けた番号になることがあるため、Oracle の形で書けません。SCOPE_IDENTITY() を使ってください。");
        }
        if(this.unsettledIdentity){throw new NotSupportedException("失敗することのある追加を TRY で受け止めた後の、最後に付けた番号は、Oracle の形で書けません。");}
        this.readsIdentity=true;
        return identity;
    }
    private static bool Inserts(ImmutableArray<NativeScalarStatement> statements)=>OracleProcedureFlow.All(statements).Any(static statement=>statement is NativeProcedureInsertRows or NativeProcedureMerge);
    private static bool Leaves(ImmutableArray<NativeScalarStatement> statements)=>statements.LastOrDefault(static statement=>statement is not NativeProcedurePosition) is NativeProcedureExit or NativeProcedureThrow;
    // この手続きが行を足す表の、番号の列の型。作業表の名前は # か @ で始まるので、本物の表と混ざらない。
    private Dictionary<string,SqlTypeDescriptor> NumberTypes(ImmutableArray<NativeScalarStatement> statements){
        var result=this.numbered.Values.ToDictionary(static table=>table.Table.Name,table=>this.ColumnType("",table.Table.Name,table.Column),StringComparer.Ordinal);
        foreach(var insert in OracleProcedureFlow.All(statements).OfType<NativeProcedureInsertRows>().Where(static insert=>insert.Schema.Length!=0)){
            var column=source.Catalog?.Schemas.FirstOrDefault(item=>item.Name==insert.Schema)?.Tables.FirstOrDefault(item=>item.Name==insert.Table)?.Columns.FirstOrDefault(static column=>column.IsIdentity);
            if(column is not null){result[insert.Schema+"."+insert.Table]=this.ColumnType(insert.Schema,insert.Table,column.Name);}
        }
        return result;
    }
    // 必ず番号が決まる追加をした。
    private void SettleIdentity()=>(this.knowsIdentity,this.unsettledIdentity)=(true,false);
    private void IdentityLine(string text)=>this.body.Add(identityLine+this.Spaces()+text);
    // 最後に付けた番号と、番号を自分で書くかを持つ変数。取り消しても番号が戻らないのは、SQL Server と同じ。
    private string LastNumber(NativeProcedureNumberedWorkTable table)=>this.Quote("@@last"+table.Table.Name);
    private string ExplicitNumbers(string table)=>this.Quote("@@explicit"+table);
    private static string Number(decimal value)=>Signed(value.ToString("0",CultureInfo.InvariantCulture));
    private string NextNumber(NativeProcedureNumberedWorkTable table)=>"NVL("+this.LastNumber(table)+"+"+Number(table.Step)+","+Number(table.Start)+")";
    // 列の型に入らない番号は、書く前にエラーにする。
    private string NumberText(NativeProcedureNumberedWorkTable table,string text){
        var type=this.ColumnType("",table.Table.Name,table.Column);
        return type.Name=="decimal"?text:this.Checked(text,type);
    }
    private void AllowNumbers(NativeProcedureExplicitNumbers numbers){
        if(numbers.Schema.Length!=0){throw new NotSupportedException("本物の表へ番号を自分で書く手続き(SET IDENTITY_INSERT)は、まだ Oracle の形で書けません。 "+numbers.Table);}
        this.Line(this.ExplicitNumbers(numbers.Table)+":="+(numbers.Allow?"TRUE":"FALSE")+";");
    }
    private void Fail(int number,string message)=>this.Throw(new NativeConstantExpression(number),new NativeConstantExpression(message),new NativeConstantExpression(1));
    /// <summary>番号の列がある作業表へ、行を足す。</summary>
    /// <param name="values">列へ入れる値。行を読んで入れるときは null。</param>
    private Action InsertNumbered(NativeProcedureNumberedWorkTable table,NativeProcedureInsertRows insert,string[][]? values,string? select){
        var given=insert.Columns.IndexOf(table.Column);
        var allowed=this.switched.Contains(insert.Table)?this.ExplicitNumbers(insert.Table):null;
        if(given>=0||allowed is not null){
            this.Line("IF "+(given<0?"":"NOT ")+(allowed??"FALSE")+" THEN");
            this.indent++;
            if(given>=0){this.Fail(544,"番号を自動で付ける列へは、SET IDENTITY_INSERT を ON にしたときだけ値を書けます。 "+insert.Table);}
            else{this.Fail(545,"SET IDENTITY_INSERT を ON にした表へは、番号の値を書いてください。 "+insert.Table);}
            this.indent--;
            this.Line("END IF;");
        }
        var target="INSERT INTO "+this.Relation("",insert.Table)+" ("+this.ColumnList(given>=0?insert.Columns:insert.Columns.Insert(0,table.Column))+") ";
        var last=this.LastNumber(table);
        Action counts;
        if(given<0){
            if(values is not null){
                this.Line(target+"VALUES "+string.Join(",",values.Select((row,index)=>"("+string.Join(",",row.Prepend(this.NumberText(table,this.NextNumber(table)+"+"+Number(index*table.Step))))+")"))+";");
                counts=this.AfterWrite();
                this.Line(last+":="+this.NextNumber(table)+"+"+Number((values.Length-1)*table.Step)+";");
                this.IdentityLine(identity+":="+last+";");
                this.SettleIdentity();
                return counts;
            }
            // 並べた後の行に、上から番号を付ける。
            var row=this.RowAlias("n");
            this.Line(target+"SELECT "+this.NumberText(table,this.NextNumber(table)+"+(ROWNUM-1)*"+Number(table.Step))+","+string.Join(",",insert.Columns.Select(column=>row+"."+this.Quote(column)))+" FROM ("+select+")"+this.As(row)+";");
            counts=this.AfterWrite();
            this.Line("IF SQL%ROWCOUNT>0 THEN");
            this.Line("    "+last+":="+this.NextNumber(table)+"+(SQL%ROWCOUNT-1)*"+Number(table.Step)+";");
            this.IdentityLine("    "+identity+":="+last+";");
            this.Line("END IF;");
            return counts;
        }
        // 書いた番号が、いちばん先の番号より先なら、次の番号はその続きになる。
        var ahead=table.Step>0?">":"<";
        if(values is not null){
            var written=values.Select((_,index)=>this.Quote(FormattableString.Invariant($"@@number{index+1}"))).ToArray();
            for(var index=0;index<values.Length;index++){
                this.Declare(written[index]+" NUMBER;");
                this.Line("SELECT "+values[index][given]+" INTO "+written[index]+" FROM dual;");
                values[index][given]=written[index];
            }
            this.Line(target+"VALUES "+string.Join(",",values.Select(static row=>"("+string.Join(",",row)+")"))+";");
            counts=this.AfterWrite();
            foreach(var number in written){Follow(number);}
            this.IdentityLine(identity+":="+written[^1]+";");
            this.SettleIdentity();
            return counts;
        }
        this.lostIdentity="番号を自分で書く行を、問い合わせで足しています。 "+insert.Table;
        this.Line(target+select+";");
        counts=this.AfterWrite();
        // 表にある番号は、どれも、いちばん先の番号より先ではない。先の番号は、いま足した物だけ。
        var most=this.Quote("@@number1");
        this.Declare(most+" NUMBER;");
        this.Line("SELECT "+(table.Step>0?"MAX":"MIN")+"("+this.Quote(table.Column)+") INTO "+most+" FROM "+this.Relation("",insert.Table)+";");
        Follow(most);
        return counts;

        void Follow(string number)=>this.Line("IF "+number+ahead+"NVL("+last+","+Number(table.Start-Math.Sign(table.Step))+") THEN "+last+":="+number+"; END IF;");
    }
    /// <summary>作業表の番号を付けない追加。1行だけの追加なら、本物の表が付けた番号も受け取る。</summary>
    /// <param name="single">必ず1行だけを足すか。</param>
    private Action InsertPlain(string schema,string table,string text,bool single){
        // 関数とトリガーは、最後に付けた番号を読まない。
        if(this.procedure.Length==0){
            this.Line(text+";");
            return this.AfterWrite();
        }
        var known=source.Catalog?.Schemas.FirstOrDefault(item=>item.Name==schema)?.Tables.FirstOrDefault(item=>item.Name==table);
        var number=known?.Columns.FirstOrDefault(static column=>column.IsIdentity);
        this.Line(text+(number is null?"":identityPart+" RETURNING "+this.Quote(number.Name)+" INTO "+identity+identityPart)+";");
        var counts=this.AfterWrite();
        if(schema.Length!=0&&known is null){this.lostIdentity="番号の列があるか分かりません。 "+schema+"."+table;}
        if(number is not null){
            if(!single){this.lostIdentity="番号の列がある表へ、行をまとめて足しています。 "+schema+"."+table;}
        // 番号の列が無い表へ入れると、0行でも、最後に付けた番号は無くなる。
        }else{this.IdentityLine(identity+":=NULL;");}
        this.SettleIdentity();
        return counts;
    }

    // ---- カーソル ----
    private string Cursor(string name)=>this.Quote("@@"+name);
    private static string Fetched(string name,int index)=>FormattableString.Invariant($"@@{name}@{index+1}");
    private void OpenCursor(NativeProcedureCursorOpen open){
        this.types.Rows(open.Rows.Source,open.Rows.Items);
        SqlTypeDescriptor[] row=[..open.Rows.Items.Take(open.Columns).Select(this.types.Get)];
        string[] names=[..row.Select(static (_,index)=>FormattableString.Invariant($"V{index+1}"))];
        var select=this.Lines(open.Rows,row,names,static (_,text,_)=>text);
        this.cursors[open.Name]=open.Rows;
        this.Declare(this.Cursor(open.Name)+" SYS_REFCURSOR;");
        for(var index=0;index<row.Length;index++){
            var name=Fetched(open.Name,index);
            var state=this.states.Get(open.Rows.Items[index]);
            if(state.Large&&!SqlTypeRules.IsString(row[index])){throw new NotSupportedException("長いバイト列(BLOB)を1行ずつ読む繰り返しは、まだ Oracle の形で書けません。 "+open.Name);}
            // 読んだ値は、そのまま持つ。代入する変数の型には、1行ごとに直す。
            this.Declare(this.Quote(name)+" "+row[index].Name switch{
                "nvarchar" or "ntext" when state.Large=>"NCLOB",
                "varchar" or "text" when state.Large=>"CLOB",
                "null"=>VariableType(row[index]),
                "nchar" or "char"=>Type(row[index]),
                "nvarchar" or "ntext"=>FormattableString.Invariant($"NVARCHAR2({maximumNational})"),
                "varchar" or "text"=>FormattableString.Invariant($"VARCHAR2({maximumText} CHAR)"),
                "varbinary" or "binary" or "image" or "uniqueidentifier"=>FormattableString.Invariant($"RAW({maximumRaw})"),
                _=>Declared(row[index])
            }+";");
            this.parameters[name]=this.Quote(name);
            this.types.Variables[name]=row[index];
            this.states.Parameters[name]=state;
        }
        // 開いた時の行を読む。後の書き込みは見えない。
        this.Line("OPEN "+this.Cursor(open.Name)+" FOR "+select+";");
    }
    private void FetchCursor(NativeProcedureCursorFetch fetch){
        // 行が無ければ、変数は前の行の値のまま残る。
        this.Line("FETCH "+this.Cursor(fetch.Name)+" INTO "+string.Join(",",fetch.Targets.Select((_,index)=>this.Quote(Fetched(fetch.Name,index))))+";");
        this.Line("EXIT WHEN "+this.Cursor(fetch.Name)+"%NOTFOUND;");
        for(var index=0;index<fetch.Targets.Length;index++){
            var value=this.Value(new NativeParameterExpression(Fetched(fetch.Name,index)),this.types.Variables[fetch.Targets[index]]);
            var target=this.Parameter(fetch.Targets[index]);
            this.Line(value==this.Quote(Fetched(fetch.Name,index))?target+":="+value+";":"SELECT "+value+" INTO "+target+" FROM dual;");
        }
    }
    private Action? CloseCursor(string name){
        this.Line("CLOSE "+this.Cursor(name)+";");
        // 閉じても @@ROWCOUNT は変わらない。最後の、行の無い読み取りの 0 が残る。
        return this.readsAll?this.After((this.body.Count,this.Spaces()+rowCount+":=0;")):null;
    }
    /// <summary>行を1行ずつ読む繰り返しか。続けるかどうかは、行を読む文が決める。</summary>
    private static bool ReadsRows(NativeProcedureWhile loop)=>loop.Body.FirstOrDefault(static statement=>statement is not NativeProcedurePosition) is NativeProcedureCursorFetch
        &&loop.Condition is NativeBinaryExpression{Operator:"==",Left:NativeConstantExpression left,Right:NativeConstantExpression right}&&Equals(left.Value,right.Value);
    private static bool Breaks(ImmutableArray<NativeScalarStatement> statements)=>statements.Any(static statement=>statement switch{
        NativeProcedureLoopExit exit=>!exit.Continues,
        NativeScalarIf branch=>Breaks(branch.WhenTrue)||Breaks(branch.WhenFalse),
        NativeProcedureCatch guarded=>Breaks(guarded.Body)||Breaks(guarded.Handler),
        _=>false
    });
}
