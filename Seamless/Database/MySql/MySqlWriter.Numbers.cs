using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

// 手続きの中だけの表の、番号を自動で付ける列と、最後に付けた番号(SCOPE_IDENTITY と @@IDENTITY)を書く。
internal sealed partial class MySqlWriter{
    // 最後に付けた番号と、足す行の番号を入れる変数。
    private const string identity="`@@identity`";
    private const string rowNumber="`@@n`";
    // 最後に付けた番号を読む手続きだけに要る行の印。書き終えてから、残すか消すかを決める。
    private const char identityLine='\u0001';
    private readonly Dictionary<string,NativeProcedureNumberedWorkTable> numbered=new(StringComparer.Ordinal);
    // 番号を自分で書くかを切り替える表。
    private readonly HashSet<string> switched=new(StringComparer.Ordinal);
    private int givenNumbers;
    private bool readsIdentity;
    // ここまでに、必ず番号が変わっているか。変わっていなければ、@@IDENTITY は手続きの前の番号になる。
    private bool knowsIdentity;
    // @@IDENTITY を変えることのある、呼び出した先かトリガーがあるか。
    private bool sharesIdentity;
    // 最後に付けた番号が分からなくなる理由。
    private string? lostIdentity;

    /// <summary>番号を自分で書けないときと、書かなければならないときのエラー。</summary>
    internal static readonly string RefusesGivenNumbers=Failure(544,"番号を自動で付ける列へは、番号を自分で書く設定(IDENTITY_INSERT)のときだけ値を書けます。");
    internal static readonly string RequiresGivenNumbers=Failure(545,"番号を自分で書く設定(IDENTITY_INSERT)の表へは、番号の値を書いてください。");
    // AUTO_INCREMENT は、小数の型と、1つおきでない番号と、減っていく番号を書けない。番号は変数で数える。
    // 変数は、取引を取り消しても戻らない。SQL Server の番号も戻らない。
    private void BeginNumbers(ImmutableArray<NativeScalarStatement> statements){
        this.numbered.Clear();
        this.switched.Clear();
        this.givenNumbers=0;
        (this.readsIdentity,this.knowsIdentity,this.sharesIdentity,this.lostIdentity)=(false,false,false,null);
        foreach(var statement in MySqlProcedureFlow.All(statements)){
            switch(statement){
                case NativeProcedureNumberedWorkTable table:this.numbered.Add(table.Table.Name,table);break;
                case NativeProcedureExplicitNumbers{Schema:""} numbers:this.switched.Add(numbers.Table);break;
                case NativeProcedureCall:this.sharesIdentity=true;break;
                case NativeProcedureInsertRows or NativeProcedureUpdate or NativeProcedureDelete when this.Fires(statement):this.sharesIdentity=true;break;
                case NativeProcedureMerge merge when merge.Rules.Any(static rule=>rule.Action=="Insert"):this.lostIdentity="MERGE で足した行の番号は読めません。 "+merge.Table;break;
            }
        }
        foreach(var (name,table) in this.numbered){
            if(table.Step==0){throw new NotSupportedException("番号の増え方が 0 です。 "+name+"."+table.Column);}
            this.Declare("DECLARE "+LastNumber(name)+" decimal(38,0);");
            this.Declare(FormattableString.Invariant($"DECLARE {StartNumber(name)} decimal(38,0) DEFAULT {table.Start:0};"));
            this.Declare(FormattableString.Invariant($"DECLARE {NumberStep(name)} decimal(38,0) DEFAULT {table.Step:0};"));
            if(this.switched.Contains(name)){this.Declare("DECLARE "+GivesNumbers(name)+" int DEFAULT 0;");}
        }
    }
    private void EndNumbers(){
        if(!this.readsIdentity){
            _=this.body.RemoveAll(static line=>line[0]==identityLine);
            return;
        }
        if(this.lostIdentity is{} reason){throw new NotSupportedException("最後に付けた番号(SCOPE_IDENTITY など)が、MySQL では決まりません。 "+reason);}
        this.Declare("DECLARE "+identity+" decimal(38,0);");
        for(var index=0;index<this.body.Count;index++){this.body[index]=this.body[index].TrimStart(identityLine);}
    }
    private string ReadIdentity(bool global){
        if(this.procedure.Length==0){throw new NotSupportedException("最後に付けた番号は、手続きの中だけで読めます。");}
        if(global&&(this.sharesIdentity||!this.knowsIdentity)){
            throw new NotSupportedException("@@IDENTITY が、この手続きの前か、呼び出した先かトリガーで付けた番号になることがあるため、MySQL の形で書けません。SCOPE_IDENTITY() を使ってください。");
        }
        this.readsIdentity=true;
        return identity;
    }
    private void IdentityLine(string text)=>this.body.Add(identityLine+new string(' ',this.indent*4)+text);
    // 分かれ道や繰り返しの中では、その文が必ず動くとは限らない。
    private bool AlwaysRuns=>this.indent==1&&this.handler is null;

    private static string LastNumber(string table)=>Raw("@@last"+table);
    private static string StartNumber(string table)=>Raw("@@start"+table);
    private static string NumberStep(string table)=>Raw("@@step"+table);
    private static string GivesNumbers(string table)=>Raw("@@given"+table);
    private static string NextNumber(string table)=>"COALESCE("+LastNumber(table)+"+"+NumberStep(table)+","+StartNumber(table)+")";
    /// <summary>作り直した表の番号は、初めから始まる。</summary>
    private void RestartNumbers(string table){if(this.numbered.ContainsKey(table)){this.Line("SET "+LastNumber(table)+"=NULL;");}}
    private void AllowNumbers(NativeProcedureExplicitNumbers numbers){
        if(numbers.Schema.Length!=0){throw new NotSupportedException("本物の表へ番号を自分で書く手続き(SET IDENTITY_INSERT)は、まだ MySQL の形で書けません。 "+numbers.Table);}
        this.Line("SET "+GivesNumbers(numbers.Table)+"="+(numbers.Allow?"1":"0")+";");
    }
    private static string Failure(int number,string message)=>FormattableString.Invariant($"SIGNAL SQLSTATE '45000' SET MYSQL_ERRNO={number},MESSAGE_TEXT='{message.Replace("'","''",StringComparison.Ordinal)}';");

    /// <summary>番号の列のある、手続きの中だけの表へ行を足す。</summary>
    private Action InsertNumbered(NativeProcedureInsertRows insert,NativeProcedureNumberedWorkTable table){
        var name=insert.Table;
        var (allowed,column)=(this.switched.Contains(name)?GivesNumbers(name):null,this.Quote(table.Column));
        if(insert.Columns.Contains(table.Column)){
            this.Line(allowed is null?RefusesGivenNumbers:"IF "+allowed+"=0 THEN "+RefusesGivenNumbers+" END IF;");
            return this.InsertGivenNumbers(insert,table);
        }
        if(allowed is not null){this.Line("IF "+allowed+"=1 THEN "+RequiresGivenNumbers+" END IF;");}
        var types=insert.Columns.Select(item=>this.ColumnType("",name,item)).ToArray();
        var target="INTO "+this.WorkRelation(name)+" ("+string.Join(",",insert.Columns.Select(this.Quote).Prepend(column))+") ";
        if(insert.Rows is not{} rows){
            var count=insert.Columns.IsEmpty?1:insert.Values.Length;
            this.Line("INSERT "+target+"VALUES "+string.Join(",",Enumerable.Range(0,count).Select(index=>"("+string.Join(",",(insert.Columns.IsEmpty?[]:this.RowValues(insert.Values[index],types)).Prepend(Ahead(index)))+")"))+";");
            var counts=this.AfterWrite();
            this.Line("SET "+LastNumber(name)+"="+Ahead(count-1)+";");
            this.IdentityLine("SET "+identity+"="+LastNumber(name)+";");
            this.knowsIdentity|=this.AlwaysRuns;
            return counts;
        }
        rows=this.Limited(rows);
        // 番号は、並べた順に付く。同じ順位の行も、番号の順に取り出せば、間が空かない。
        var select=this.RowsSql(rows,types,[..types.Select(static _=>"")],this.Stored,limits:false,number:position=>NextNumber(name)+"+"+NumberStep(name)+"*("+position+"-1)",descends:table.Step<0);
        this.Lines("INSERT "+(rows.Source.RecursiveCte is{} cte?RecursionLimit(cte):"")+target+select+";","SET "+rowCount+"=ROW_COUNT();","IF "+rowCount+">0 THEN");
        this.Declare("DECLARE "+rowCount+" int;");
        this.indent++;
        this.Line("SET "+LastNumber(name)+"="+NextNumber(name)+"+"+NumberStep(name)+"*("+rowCount+"-1);");
        this.IdentityLine("SET "+identity+"="+LastNumber(name)+";");
        this.indent--;
        this.Line("END IF;");
        return this.After(static ()=>{});

        string Ahead(int index)=>NextNumber(name)+(index==0?"":FormattableString.Invariant($"+{NumberStep(name)}*{index}"));
    }
    private Action InsertGivenNumbers(NativeProcedureInsertRows insert,NativeProcedureNumberedWorkTable table){
        if(insert.Rows is not null){throw new NotSupportedException("SELECT で読んだ値を番号の列へ入れる手続きは、最後に付けた番号が決まらないため、MySQL の形で書けません。 "+insert.Table);}
        var types=insert.Columns.Select(item=>this.ColumnType("",insert.Table,item)).ToArray();
        var place=insert.Columns.IndexOf(table.Column);
        var numbers=new List<string>();
        var rows=new List<string>();
        foreach(var row in insert.Values){
            var values=this.RowValues(row,types);
            var given=FormattableString.Invariant($"`@@number{++this.givenNumbers}`");
            this.Declare("DECLARE "+given+" "+Type(types[place])+";");
            this.Line("SET "+given+"="+values[place]+";");
            values[place]=given;
            numbers.Add(given);
            rows.Add("("+string.Join(",",values)+")");
        }
        this.Line("INSERT INTO "+this.WorkRelation(insert.Table)+" ("+this.ColumnList(insert.Columns)+") VALUES "+string.Join(",",rows)+";");
        var counts=this.AfterWrite();
        // いちばん先の番号より先を書いたときだけ、次の番号がその続きになる。
        var (last,start,up)=(LastNumber(insert.Table),StartNumber(insert.Table),table.Step>0);
        var ahead=numbers is [var only]?only:(up?"GREATEST(":"LEAST(")+string.Join(",",numbers)+")";
        this.Line("IF "+ahead+(up?">":"<")+"COALESCE("+last+","+start+(up?"-1":"+1")+") THEN SET "+last+"="+ahead+"; END IF;");
        this.IdentityLine("SET "+identity+"="+numbers[^1]+";");
        this.knowsIdentity|=this.AlwaysRuns;
        return counts;
    }
    private string[] RowValues(NativeProcedureValues row,SqlTypeDescriptor[] types)=>[..row.Values.Select((value,index)=>{
        _=this.types.Of(value);
        return this.Stored(value,this.Expression(value),types[index]);
    })];
    // 番号の列の無い、手続きの中だけの表か、本物の表へ行を足した直後に、最後に付けた番号を覚える。
    private void Numbered(NativeProcedureInsertRows insert){
        var definition=insert.Schema.Length==0?null:this.TableDefinition(insert.Schema,insert.Table);
        if(insert.Schema.Length!=0&&definition is null){this.lostIdentity="番号の列があるか分かりません。 "+insert.Schema+"."+insert.Table;}
        else if(definition?.Columns.Any(static column=>column.IsIdentity)==true){
            // 同時に足している行があると、SELECT で足した行の番号は、間が空く。
            if(insert.Rows is not null){this.lostIdentity="SELECT で足した行の、最後の番号は読めません。 "+insert.Schema+"."+insert.Table;}
            // LAST_INSERT_ID は、足した初めの行の番号。
            this.IdentityLine("SET "+identity+"=LAST_INSERT_ID()"+(insert.Values.Length>1?FormattableString.Invariant($"+@@auto_increment_increment*{insert.Values.Length-1}"):"")+";");
        }
        // 番号の列が無い表へ入れると、0行でも、最後に付けた番号は無くなる。
        else{this.IdentityLine("SET "+identity+"=NULL;");}
        this.knowsIdentity|=this.AlwaysRuns;
    }
}
