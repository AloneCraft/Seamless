using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

/// <summary>トリガーと一緒に作る物の名前。</summary>
/// <param name="Inserted">入った行を集める、一時の表。</param>
/// <param name="Deleted">消えた行を集める、一時の表。</param>
/// <param name="State">動いている途中かを覚えるパッケージ。自分の表を書き換えないトリガーでは null。</param>
internal sealed record OracleTriggerNames(string Inserted,string Deleted,string? State);

// トリガーを書く。行ごとの所で、変わった行を変数に集め、文が終わった所で、一時の表に移して、まとめて処理する。
// 変数は文ごとに別になる。先のトリガーがこの表をもう一度書き換えても、外の文の行と混ざらない。
// SQL Server のトリガーは、文ごとに1回だけ動き、変わった行の全部を inserted と deleted で読む。
internal sealed partial class OracleWriter{
    /// <summary>一時の表、パッケージ、トリガーの順に、作る文を返す。</summary>
    /// <param name="table">トリガーのある表。入った行と消えた行の表も、source の目録に、同じ列で入れておく。</param>
    /// <param name="follows">先に動く、同じ表のトリガー。</param>
    internal IReadOnlyList<string> Trigger(string schema,TableCatalog table,TriggerCatalog trigger,OracleTriggerNames names,string? follows){
        var program=trigger.Program??throw new NotSupportedException("トリガーを表す C# の型付き定義がありません。 "+trigger.Name);
        this.Begin(schema,[]);
        this.declarations.Clear();
        this.body.Clear();
        this.outputs=[];
        var target=this.Relation(schema,trigger.Name);
        var watched=this.Relation(schema,table.Name);
        if(trigger.IsInsteadOf){
            // 削除をいつも止めるトリガー。消す前の行で止めれば、行が無い削除では動かない。
            if(SqlServerImportedDeleteTriggers.Bind(trigger) is not{} rejection){throw new NotSupportedException("INSTEAD OF のトリガーは、削除をいつも止める形だけ、Oracle の形で書けます。 "+trigger.Name);}
            this.indent=1;
            this.Statement(new NativeProcedureThrow(new NativeConstantExpression(50000),new NativeConstantExpression(rejection.Message),new NativeConstantExpression((int)rejection.State)),out _);
            return ["CREATE TRIGGER "+target+" BEFORE DELETE ON "+watched+" FOR EACH ROW\n"+(this.declarations.Count==0?"":"DECLARE\n"+string.Concat(this.declarations.Select(static line=>"    "+line+"\n")))
                +"BEGIN\n"+string.Concat(this.body.Select(static line=>line+"\n"))+"END;"];
        }
        var (inserted,deleted)=(this.Table(schema,names.Inserted),this.Table(schema,names.Deleted));
        // 1回目で、読む列を調べる。一時の表には、読む列だけを入れる。
        var row=Row(schema,table);
        var first=new OracleTriggerProgram(source,row,inserted,deleted);
        _=first.Read(program);
        (inserted,deleted)=(Kept(inserted,first.InsertedColumns),Kept(deleted,first.DeletedColumns));
        var reader=new OracleTriggerProgram(source,row,inserted,deleted);
        var statements=reader.Read(program);
        foreach(var (name,type) in reader.Updated.Select(static (_,index)=>(OracleTriggerProgram.UpdatedName(index),SqlTypeRules.Int)).Append((OracleTriggerProgram.Rows,SqlTypeRules.Int))){
            this.types.Variables[name]=type;
            this.states.Parameters[name]=default;
            this.parameters[name]=this.Quote(name);
        }
        this.states.Variables(statements);
        this.indent=2;
        this.Statements(statements);
        this.indent=0;
        var (inserts,updates,deletes)=(program.Events.Contains(TriggerActionType.Insert),program.Events.Contains(TriggerActionType.Update),program.Events.Contains(TriggerActionType.Delete));
        var running=names.State is{} state?this.Relation(schema,state)+"."+this.Quote("Running"):null;
        var result=new List<string>();
        var (kept,collects,moves,clears)=(new List<string>(),new List<string>(),new List<string>(),new List<string>());
        Collect(reader.ReadsInserted,inserted,"#inserted",":NEW.",inserts||updates,deletes?"NOT DELETING":null);
        Collect(reader.ReadsDeleted,deleted,"#deleted",":OLD.",updates||deletes,inserts?"NOT INSERTING":null);
        if(names.State is not null&&running is not null){result.Add("CREATE PACKAGE "+this.Relation(schema,names.State)+" IS\n    "+this.Quote("Running")+" BOOLEAN:=FALSE;\nEND;");}

        var rows=this.Quote(OracleTriggerProgram.Rows);
        var text=new StringBuilder("CREATE TRIGGER "+target+" FOR "+string.Join(" OR ",new[]{inserts?"INSERT":null,updates?"UPDATE":null,deletes?"DELETE":null}.OfType<string>())+" ON "+watched
            +(follows is null?"":" FOLLOWS "+this.Relation(schema,follows))+" COMPOUND TRIGGER\n");
        text.Append("    "+rows+" NUMBER(10):=0;\n").AppendJoin("",kept.Select(static line=>"    "+line+"\n")).Append("    AFTER EACH ROW IS\n    BEGIN\n");
        // 自分の書き込みで、もう一度動かされたときは、何もしない。SQL Server の決まりと同じ。
        if(running is not null){text.Append("        IF NOT "+running+" THEN\n");}
        text.Append("        "+rows+":="+rows+"+1;\n").AppendJoin("",collects.Select(static line=>"        "+line+"\n"));
        if(running is not null){text.Append("        END IF;\n");}
        text.Append("    END AFTER EACH ROW;\n    AFTER STATEMENT IS\n").AppendJoin("",this.declarations.Select(static line=>"        "+line+"\n"));
        for(var index=0;index<reader.Updated.Count;index++){
            // 行を入れたときは、どの列も書いたことになる。
            var set=string.Join(" OR ",new[]{inserts?"INSERTING":null,updates?"UPDATING("+TextLiteral(reader.Updated[index],national:false)+")":null}.OfType<string>());
            text.Append("        "+this.Quote(OracleTriggerProgram.UpdatedName(index))+" NUMBER(1):="+(set.Length==0?"0":"CASE WHEN "+set+" THEN 1 ELSE 0 END")+";\n");
        }
        text.Append("    BEGIN\n");
        if(running is not null){text.Append("        IF NOT "+running+" THEN\n        "+running+":=TRUE;\n");}
        text.AppendJoin("",moves.Select(static line=>"        "+line+"\n")).AppendJoin("",this.body.Select(static line=>line+"\n")).AppendJoin("",clears.Select(static line=>"        "+line+"\n"));
        if(running is not null){text.Append("        "+running+":=FALSE;\n        END IF;\n    EXCEPTION WHEN OTHERS THEN\n        "+running+":=FALSE;\n        RAISE;\n");}
        result.Add(text.Append("    END AFTER STATEMENT;\nEND;").ToString());
        return result;

        // 行の数だけを数えるときも、表には列が1つ要る。
        NativeTable Kept(NativeTable rows,HashSet<string> columns)=>rows with{Columns=columns.Count>0?[..rows.Columns.Where(column=>columns.Contains(column.Name))]
            :[rows.Columns.FirstOrDefault(column=>rows.PrimaryKey.Contains(column.Name))??rows.Columns[0]]};
        void Collect(bool reads,NativeTable rows,string mark,string prefix,bool possible,string? condition){
            if(!reads){return;}
            var name=this.Relation(schema,rows.Name);
            result.Add("CREATE GLOBAL TEMPORARY TABLE "+name+"("+string.Join(",",rows.Columns.Select(column=>{
                var type=this.ColumnType(schema,rows.Name,column.Name);
                return IsLarge(type)?throw new NotSupportedException("長い文字(CLOB)かバイト列(BLOB)の、変わった行の列を読むトリガーは、まだ Oracle の形で書けません。 "+table.Name+"."+column.Name):this.Quote(column.Name)+" "+Type(type);
            }))+") ON COMMIT DELETE ROWS");
            if(!possible){return;}
            var (type,values)=(this.Quote(mark+" type"),this.Quote(mark));
            kept.Add("TYPE "+type+" IS TABLE OF "+name+"%ROWTYPE INDEX BY PLS_INTEGER;");
            kept.Add(values+" "+type+";");
            collects.Add((condition is null?"":"IF "+condition+" THEN ")+string.Concat(rows.Columns.Select(column=>values+"("+this.Quote(OracleTriggerProgram.Rows)+")."+this.Quote(column.Name)+":="+prefix+this.Quote(column.Name)+";"))
                +(condition is null?"":" END IF;"));
            moves.Add("FORALL i IN 1.."+values+".COUNT INSERT INTO "+name+" VALUES "+values+"(i);");
            clears.Add("DELETE FROM "+name+";");
        }
    }
}
