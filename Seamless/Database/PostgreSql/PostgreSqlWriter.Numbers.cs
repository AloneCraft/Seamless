using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

// 番号を自動で付ける列と、最後に付けた番号(SCOPE_IDENTITY と @@IDENTITY)を書く。
internal sealed partial class PostgreSqlWriter{
    private const string identity="\"@@identity\"";
    // 最後に付けた番号を読む手続きだけに要る行の印。書き終えてから、残すか消すかを決める。
    private const char identityLine='\u0001';
    private readonly Dictionary<string,NativeProcedureNumberedWorkTable> numbered=new(StringComparer.Ordinal);
    // 番号を自分で書くかを切り替える表。
    private readonly HashSet<string> switched=new(StringComparer.Ordinal);
    private bool readsIdentity;
    // ここまでに、必ず番号が変わっているか。変わっていなければ、@@IDENTITY は手続きの前の番号になる。
    private bool knowsIdentity;
    // 最後に付けた番号が分からなくなる理由。
    private string? lostIdentity;
    // @@IDENTITY を変えることのある物。呼び出した先と、トリガー。
    private bool sharesIdentity;

    private void BeginNumbers(ImmutableArray<NativeScalarStatement> statements){
        this.numbered.Clear();
        this.switched.Clear();
        (this.readsIdentity,this.knowsIdentity,this.lostIdentity,this.sharesIdentity)=(false,false,null,false);
        foreach(var statement in All(statements)){
            switch(statement){
                case NativeProcedureNumberedWorkTable table:this.numbered.Add(table.Table.Name,table);break;
                case NativeProcedureExplicitNumbers{Schema:""} numbers:this.switched.Add(numbers.Table);break;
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
            return;
        }
        if(this.lostIdentity is{} reason){throw new NotSupportedException("最後に付けた番号(SCOPE_IDENTITY など)が、PostgreSQL では決まりません。 "+reason);}
        this.Declare(identity+" numeric(38,0);");
        for(var index=0;index<this.body.Count;index++){this.body[index]=this.body[index].TrimStart(identityLine);}
    }
    private string ReadIdentity(bool global){
        if(this.procedure.Length==0){throw new NotSupportedException("最後に付けた番号は、手続きの中だけで読めます。");}
        if(global&&(this.sharesIdentity||!this.knowsIdentity)){
            throw new NotSupportedException("@@IDENTITY が、この手続きの前か、呼び出した先か、トリガーで付けた番号になることがあるため、PostgreSQL の形で書けません。SCOPE_IDENTITY() を使ってください。");
        }
        this.readsIdentity=true;
        return identity;
    }
    private void IdentityLine(string text)=>this.body.Add(identityLine+this.Spaces()+text);

    // ---- 手続きの中だけの表の番号 ----
    // 一時表の名前と重ならないように、後ろに印を付ける。
    private string NumberRelation(string table)=>this.WorkRelation(table+"@@");
    private string Sequence(string table)=>this.Literal(this.NumberRelation(table))+"::regclass";
    private static string ExplicitNumbers(string table)=>Variable("@explicit"+table);
    // 整数でない型にも番号を付けるので、列の番号の機能は使わない。取り消しても番号が戻らないのは、SQL Server と同じ。
    private (string Column,string Sequence)? CreateNumbers(string table){
        if(!this.numbered.TryGetValue(table,out var numbers)){return null;}
        var type=this.ColumnType("",table,numbers.Column);
        var (least,most)=type.Name switch{
            "tinyint"=>(byte.MinValue,byte.MaxValue),
            "smallint"=>(short.MinValue,short.MaxValue),
            "int"=>(int.MinValue,int.MaxValue),
            "decimal" when (type.Precision??18)<=18=>(-Largest(type.Precision??18),Largest(type.Precision??18)),
            _=>((long)long.MinValue,(long)long.MaxValue)
        };
        if(numbers.Start<least||numbers.Start>most||numbers.Step==0||Math.Abs(numbers.Step)>long.MaxValue){throw new NotSupportedException("番号の始まりか増え方が、列の型に合いません。 "+table+"."+numbers.Column);}
        this.Line(FormattableString.Invariant($"CREATE TEMPORARY SEQUENCE {this.NumberRelation(table)} START WITH {numbers.Start:0} INCREMENT BY {numbers.Step:0} MINVALUE {least} MAXVALUE {most};"));
        if(this.switched.Contains(table)){this.Declare(ExplicitNumbers(table)+" boolean:=false;");}
        return (numbers.Column,this.Sequence(table));

        static long Largest(int digits){
            var limit=0L;
            for(var digit=0;digit<digits;digit++){limit=limit*10+9;}
            return limit;
        }
    }
    private void AllowNumbers(NativeProcedureExplicitNumbers numbers){
        if(numbers.Schema.Length!=0){throw new NotSupportedException("本物の表へ番号を自分で書く手続き(SET IDENTITY_INSERT)は、まだ PostgreSQL の形で書けません。 "+numbers.Table);}
        this.Line(ExplicitNumbers(numbers.Table)+":="+(numbers.Allow?"true":"false")+";");
    }
    private static string Failure(int number,string message)=>FormattableString.Invariant($"RAISE EXCEPTION USING MESSAGE={TextLiteral(message)},DETAIL='Number {number}, State 1';");
    /// <summary>行を足す文を書く。番号の列があれば、最後に付けた番号と、次の番号も合わせる。</summary>
    private Action InsertRows(NativeProcedureInsertRows insert,string text){
        this.RefuseLostDefaults(insert.Schema,insert.Table,insert.Columns);
        var numbers=insert.Schema.Length==0?this.numbered.GetValueOrDefault(insert.Table):null;
        var given=numbers is not null&&insert.Columns.Contains(numbers.Column);
        var allowed=numbers is not null&&this.switched.Contains(insert.Table)?ExplicitNumbers(insert.Table):null;
        if(given){
            var failure=Failure(544,"番号を自動で付ける列へは、SET IDENTITY_INSERT を ON にしたときだけ値を書けます。 "+insert.Table);
            this.Line(allowed is null?failure:"IF NOT "+allowed+" THEN "+failure+" END IF;");
        }
        else if(allowed is not null){this.Line("IF "+allowed+" THEN "+Failure(545,"SET IDENTITY_INSERT を ON にした表へは、番号の値を書いてください。 "+insert.Table)+" END IF;");}
        if(!given){
            this.Line(text+";");
            var counts=this.AfterWrite();
            this.Numbered(insert.Schema,insert.Table,insert.Rows is null);
            return counts;
        }
        this.knowsIdentity|=insert.Rows is null;
        this.Declare(currentRow+" record;");
        var start=this.body.Count;
        this.Line("FOR "+currentRow+" IN "+text+" RETURNING "+this.Quote(numbers!.Column)+" AS v1 LOOP");
        this.indent++;
        this.IdentityLine(identity+":="+currentRow+".v1;");
        // いちばん先の番号より先を書いたときだけ、次の番号がその続きになる。
        var ahead=numbers.Step>0?">":"<";
        this.Line("PERFORM setval("+this.Sequence(insert.Table)+","+currentRow+".v1::bigint) FROM "+this.NumberRelation(insert.Table)+" AS n WHERE "+currentRow+".v1"+ahead+"n.last_value OR NOT n.is_called AND "+currentRow+".v1=n.last_value;");
        this.indent--;
        var end=this.body.Count;
        this.Line("END LOOP;");
        return this.After((start,this.Spaces()+rowCount+":=0;"),(end,this.Spaces(1)+rowCount+":="+rowCount+"+1;"));
    }
    // 行を足した直後に、最後に付けた番号を覚える。always は、必ず1行以上足すか。
    private void Numbered(string schema,string table,bool always){
        string? sequence=null;
        if(schema.Length==0){sequence=this.numbered.ContainsKey(table)?this.Sequence(table):null;}
        else if(this.TableDefinition(schema,table) is not{} definition){this.lostIdentity="番号の列があるか分かりません。 "+schema+"."+table;}
        else if(definition.Columns.FirstOrDefault(static column=>column.IsIdentity) is{} column){
            if(this.Triggered.Contains((schema,table))){this.lostIdentity="トリガーも番号を付けることがあります。 "+schema+"."+table;}
            sequence="pg_catalog.pg_get_serial_sequence("+this.Literal(this.Relation(schema,table))+","+this.Literal(column.Name)+")";
        }
        if(sequence is null){
            // 番号の列が無い表へ入れると、0行でも、最後に付けた番号は無くなる。
            this.IdentityLine(identity+":=NULL;");
            this.knowsIdentity=true;
            return;
        }
        this.IdentityLine("IF FOUND THEN "+identity+":=currval("+sequence+"); END IF;");
        this.knowsIdentity|=always;
    }
    private TableCatalog? TableDefinition(string schema,string table)=>source.Catalog?.Schemas.FirstOrDefault(item=>item.Name==schema)?.Tables.FirstOrDefault(item=>item.Name==table);
}
