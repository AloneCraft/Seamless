using System.Collections.Immutable;
using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.MySql;

/// <summary>
/// 書き出す表のトリガーを、作る順番に並べて書く。書けないトリガーのある表は、理由を付けて断る。
/// 1つずつなら書けても、同じ文で動くほかのトリガーと影響し合うと、1行ずつ動かした結果が変わるので、組み合わせも調べる。
/// </summary>
internal sealed class MySqlExportTriggers{
    private const int maximumName=64;
    private sealed record Item(string Schema,TableCatalog Table,TriggerCatalog Trigger){
        internal (string Schema,string Table) Key=>(this.Schema,this.Table.Name);
        internal string Name=>this.Schema+"."+this.Table.Name;
    }
    // Parent は、この文を起こした文。Own は、行を書く前に自分の行を直す分。
    private sealed record Written(Item Item,MySqlTriggerStep Step,Written? Parent,bool Own);
    private readonly DatabaseCatalog catalog;
    private readonly List<string> statements=[];
    private readonly List<CompatibilityIssue> differences=[];
    private readonly List<(Item Item,TriggerActionType Action,MySqlTriggerText Text)> texts=[];
    private readonly HashSet<(string Schema,string Table)> refused=[];

    /// <summary>行と外部キーがそろってから流す文。</summary>
    internal IReadOnlyList<string> Statements=>this.statements;
    internal IReadOnlyList<CompatibilityIssue> Differences=>this.differences;

    /// <param name="functions">書き出す関数の名前。</param>
    internal MySqlExportTriggers(DatabaseCatalog catalog,NativeTypeSource types,IReadOnlySet<(string Schema,string Table)> fullRowTables,IReadOnlySet<(string Schema,string Name)> functions,ICollection<ExportFailure> failures){
        this.catalog=catalog;
        var items=(from schema in catalog.Schemas from table in schema.Tables from trigger in table.Triggers select new Item(schema.Name,table,trigger)).ToArray();
        var fired=Fired(catalog);
        var rejections=new Dictionary<Item,string>();
        foreach(var item in items){
            if(item.Trigger.IsDisabled){
                this.Differs(item,"MYSQL_DISABLED_TRIGGER",$"止めてあるトリガー {item.Trigger.Name} は、作りません。MySQL には、トリガーを止めておく機能がありません。");
                continue;
            }
            this.Try(item,failures,()=>{
                if(SqlServerImportedDeleteTriggers.Bind(item.Trigger) is{} rejection){
                    RefuseCascade(item,[TriggerActionType.Delete]);
                    rejections.Add(item,new MySqlWriter(types).RejectingTrigger(rejection));
                    return;
                }
                if(item.Trigger.Program is not{} program){throw new NotSupportedException("トリガーを表す C# の定義がありません。");}
                if(item.Trigger.IsInsteadOf){throw new NotSupportedException("書き込みの代わりに動くトリガー(INSTEAD OF)は、削除をいつも取り消す形だけを書けます。");}
                if(!SqlServerImportedAfterTriggers.CanBind(catalog,item.Trigger,fullRowTables)){throw new NotSupportedException("SeamlessDB の中で動かせない形のトリガーです。");}
                RefuseCascade(item,program.Events);
                if(program.CalledFunctions().Where(function=>!functions.Contains(function)).Select(static function=>function.Schema+"."+function.Name).FirstOrDefault() is{} missing){throw new NotSupportedException("呼び出す関数 "+missing+" を、書き出しません。");}
                foreach(var action in program.Events){
                    var body=new MySqlWriter(types);
                    this.texts.Add((item,action,body.Trigger(item.Schema,item.Table,program,action)));
                    this.differences.AddRange(body.Notes(CompatibilityObjectKind.Trigger,item.Schema,item.Table.Name).Where(note=>!this.differences.Contains(note)));
                }
            });
        }
        foreach(var group in this.texts.GroupBy(static text=>(text.Item.Key,text.Action)).ToArray()){this.Try(group.First().Item,failures,()=>this.RefuseMixed([..group]));}

        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var writer=new MySqlWriter(types);
        foreach(var item in items.Where(item=>!item.Trigger.IsDisabled&&!this.refused.Contains(item.Key))){
            this.Try(item,failures,()=>{
                var watched=writer.Relation(item.Schema,item.Table.Name);
                var name=item.Schema=="dbo"?item.Trigger.Name:item.Schema+"__"+item.Trigger.Name;
                void Add(string mark,string timing,string body)=>this.statements.Add("CREATE TRIGGER "+writer.Quote(Free(names,name,mark))+" "+timing+" ON "+watched+" FOR EACH ROW "+body);
                if(rejections.TryGetValue(item,out var rejecting)){Add("","BEFORE DELETE",rejecting);}
                var written=this.texts.Where(text=>text.Item==item).ToArray();
                foreach(var (_,action,text) in written){
                    var mark=written.Length==1?"":"_"+EventName(action).ToLowerInvariant();
                    if(text.Before is{} before){Add(mark+(text.After is null?"":"_before"),"BEFORE "+EventName(action),before);}
                    if(text.After is{} after){Add(mark,"AFTER "+EventName(action),after);}
                }
                this.Explain(item,written.Select(static text=>text.Text).ToArray(),fired[item.Key]);
            });
        }
    }
    private void Try(Item item,ICollection<ExportFailure> failures,Action action){
        try{action();}
        catch(NotSupportedException error){
            this.refused.Add(item.Key);
            failures.Add(new(item.Name,"トリガー "+item.Trigger.Name+" は、MySQL の形で書けません。"+error.Message));
        }
    }
    private static string EventName(TriggerActionType action)=>action switch{TriggerActionType.Insert=>"INSERT",TriggerActionType.Update=>"UPDATE",_=>"DELETE"};
    private void Differs(Item item,string code,string text)=>this.differences.Add(new(CompatibilityObjectKind.Trigger,item.Schema,item.Table.Name,null,code,text,[]));
    // 作れるが、SQL Server と動きが変わる所。
    private void Explain(Item item,MySqlTriggerText[] written,IReadOnlySet<(string Schema,string Table)> targets){
        var name=item.Trigger.Name;
        var handlers=item.Trigger.Program?.CalledProcedures().Select(static call=>call.Schema+"."+call.Name).Distinct().ToArray()??[];
        this.Differs(item,"MYSQL_TRIGGER_ROLLBACK",$"トリガー {name} が失敗したとき、SQL Server は取引の全体を取り消しますが、MySQL は失敗した1文だけを取り消します。同じ取引で前に書いた分は残るので、エラーを受けた側で取り消してください。"
            +(handlers.Length==0?"":$"失敗を記録する手続き {string.Join(" と ",handlers)} は、呼びません。エラーの記録は残りません。"));
        if(targets.Count!=0){
            var tables=string.Join("、",targets.Select(static table=>table.Schema+"."+table.Table).Order(StringComparer.Ordinal));
            this.Differs(item,"MYSQL_TRIGGER_USED_TABLE",$"トリガー {name} の動く文の中で、{tables} を読むと、MySQL ではエラー 1442 になります。先に別の文で読んでください。");
        }
        if(written.SelectMany(static text=>text.Kept).Distinct().ToArray() is{Length:>0} kept){
            this.Differs(item,"MYSQL_TRIGGER_KEPT_COLUMN",$"列 {string.Join("、",kept)} の値を変える UPDATE は、エラーにします。MySQL のトリガーは1行ずつ動くので、これらの列が変わると、{name} が SQL Server と違う結果を書くことがあるためです。");
        }
        if(written.Any(static text=>text.ChecksEveryRow)){
            this.Differs(item,"MYSQL_TRIGGER_EVERY_ROW",$"トリガー {name} は、1つの文で何行も書いたとき、SQL Server ではどれか1行だけを確かめ、MySQL では全部の行を確かめます。SQL Server で通った文が、エラーになることがあります。");
        }
    }
    // MySQL では、外部キーで一緒に変わる行と、一緒に消える行では、トリガーが動かない。
    private static void RefuseCascade(Item item,IEnumerable<TriggerActionType> events){
        foreach(var key in item.Table.ForeignKeys.Where(static key=>!key.IsDisabled)){
            var moves=new[]{key.DeleteAction.Replace('_',' ') switch{"NO ACTION"=>(TriggerActionType?)null,"CASCADE"=>TriggerActionType.Delete,_=>TriggerActionType.Update},key.UpdateAction.Replace('_',' ')=="NO ACTION"?null:TriggerActionType.Update};
            if(events.Any(action=>moves.Contains(action))){throw new NotSupportedException($"外部キー {key.Name} で、親の行と一緒に変わるか消える行があります。MySQL では、その行でトリガーが動きません。");}
        }
    }

    // ---- 組み合わせ ----
    // 同じ文で動くトリガーの全部を、1行ずつ動かしても同じか。SQL Server は、1つの文を全部の行に動かしてから、次の文へ進む。
    private void RefuseMixed((Item Item,TriggerActionType Action,MySqlTriggerText Text)[] group){
        var (item,action)=(group[0].Item,group[0].Action);
        string[] assigned=[..group.SelectMany(static text=>text.Text.Assigned)];
        if(assigned.Length!=0){
            var writers=group.Where(static text=>text.Text.Assigned.Count!=0).ToArray();
            if(writers.Length>1){throw new NotSupportedException("同じ表の行を、いくつものトリガーで書き換えています。");}
            // 自分の表を書き換えると、SQL Server では、ほかの UPDATE のトリガーがもう一度動く。
            if(item.Table.Triggers.FirstOrDefault(other=>!other.IsDisabled&&!other.IsInsteadOf&&other!=writers[0].Item.Trigger&&other.Program?.Events.Contains(TriggerActionType.Update)!=false) is{} again){
                throw new NotSupportedException($"トリガーのある表の行を書き換えています。SQL Server では、それでトリガー {again.Name} がもう一度動きますが、MySQL では1回しか動きません。");
            }
            if(group.SelectMany(static text=>text.Text.Read).FirstOrDefault(assigned.Contains) is{} column){
                throw new NotSupportedException($"トリガーが書き換える列 {column} を、トリガーの中のほかの所で読んでいます。MySQL では行を書く前に直すので、直した後の値を読んでしまいます。");
            }
        }
        Written[] steps=[..this.Steps(item.Key,action,[],null)];
        foreach(var step in steps){
            foreach(var other in steps.Where(other=>other!=step&&other.Step.Target is not null)){
                var (schema,table)=other.Step.Target!.Value;
                if(step.Step.Reads.FirstOrDefault(read=>read.Schema==schema&&read.Table==table&&(other.Step.Action==TriggerActionType.Insert||other.Step.Columns.Contains(read.Column))) is{Column:not null} seen){
                    throw new NotSupportedException($"表 {schema}.{table}{(seen.Column.Length==0?"":" の列 "+seen.Column)} を、同じ文で動くトリガーが、読んだ後か前に書き換えます。SQL Server は1つの処理を全部の行で終えてから次へ進みますが、MySQL は1行ごとに全部の処理をするので、読む値が変わります。");
                }
                if(step.Step.Target!=other.Step.Target||step.Own&&step.Parent==other||other.Own&&other.Parent==step){continue;}
                var (first,second)=(step.Step.Action,other.Step.Action);
                if(first==TriggerActionType.Insert&&second==TriggerActionType.Insert){
                    if(this.Find(schema,table).Columns.Any(static column=>column.IsIdentity)){throw new NotSupportedException($"番号の列のある表 {schema}.{table} へ、2つの所から足しています。何行かをまとめて書くと、SQL Server は初めの所の行を全部足してから次へ進みますが、MySQL は1行ごとに両方を足すので、付く番号が変わります。");}
                }else if(first!=second||step.Step.Columns.Any(column=>other.Step.Columns.Contains(column))){throw new NotSupportedException($"表 {schema}.{table} の同じ行を、2つの所で書いています。MySQL のトリガーは1行ずつ動くので、書く順番が変わります。");}
            }
        }
    }
    // この操作で動く文の全部。書き込みで動く、ほかの表のトリガーの文も入る。
    private IEnumerable<Written> Steps((string Schema,string Table) own,TriggerActionType action,ImmutableArray<(string Schema,string Table)> outer,Written? parent){
        foreach(var (item,_,text) in this.texts.Where(text=>text.Item.Key==own&&text.Action==action).ToArray()){
            if(parent is not null&&text.Assigned.Count!=0){yield return new(item,new(own,TriggerActionType.Update,[..text.Assigned],new HashSet<(string,string,string)>(),false),parent,true);}
            foreach(var step in text.Steps){
                var written=new Written(item,step,parent,false);
                yield return written;
                if(step.Reads.Where(read=>outer.Contains((read.Schema,read.Table))).Select(static read=>read.Schema+"."+read.Table).FirstOrDefault() is{} partial){
                    throw new NotSupportedException($"このトリガーの書き込みで動くトリガー {item.Trigger.Name} が、元の文が書いている途中の表 {partial} を読みます。");
                }
                if(step.Target is not{} target){continue;}
                if(target==own||outer.Contains(target)){throw new NotSupportedException($"トリガーの書き込みで動く別のトリガーが、元の文が書いている表 {target.Schema}.{target.Table} を書き換えます。MySQL ではエラー 1442 になります。");}
                var active=this.Find(target.Schema,target.Table).Triggers.Where(trigger=>!trigger.IsDisabled&&!trigger.IsInsteadOf&&trigger.Program?.Events.Contains(step.Action)!=false).ToArray();
                if(step.Repeats&&active.Length!=0){throw new NotSupportedException($"表 {target.Schema}.{target.Table} の同じ行を2回以上書き換えることがあり、そのたびにトリガー {active[0].Name} が動きます。SQL Server では1回だけ動きます。");}
                foreach(var nested in this.Steps(target,step.Action,outer.Add(own),written)){yield return nested;}
            }
        }
    }
    private TableCatalog Find(string schema,string table)=>this.catalog.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==table);

    /// <summary>書き込むとトリガーが動く表と、そのトリガーが書き込む表。トリガーの書き込みで動く、ほかのトリガーの分も入る。</summary>
    internal static IReadOnlyDictionary<(string Schema,string Table),IReadOnlySet<(string Schema,string Table)>> Fired(DatabaseCatalog catalog){
        var tables=(from schema in catalog.Schemas from table in schema.Tables select (Key:(Schema:schema.Name,Table:table.Name),Table:table)).ToArray();
        var direct=tables.Where(static item=>item.Table.Triggers.Any(static trigger=>!trigger.IsDisabled)).ToDictionary(static item=>item.Key,item=>item.Table.Triggers.Where(static trigger=>!trigger.IsDisabled)
            .SelectMany(static trigger=>trigger.Program?.Body??[]).SelectMany(Nested).Where(static statement=>statement.Kind is StatementKind.InsertFromInserted or StatementKind.Update&&statement.Relations is [{Schema:not null}])
            .SelectMany(statement=>tables.Where(other=>other.Key.Schema.Equals(statement.Relations![0].Schema,StringComparison.OrdinalIgnoreCase)&&other.Key.Table.Equals(statement.Relations[0].Name,StringComparison.OrdinalIgnoreCase)).Select(static other=>other.Key))
            .Where(target=>target!=item.Key).ToHashSet());
        while(direct.Values.Count(targets=>targets.ToArray().Count(target=>direct.TryGetValue(target,out var next)&&next.Count(targets.Add)!=0)!=0)!=0){}
        return direct.ToDictionary(static item=>item.Key,static item=>(IReadOnlySet<(string Schema,string Table)>)item.Value);
    }
    private static IEnumerable<Statement> Nested(Statement statement)=>(statement.Steps??[]).Concat(new[]{statement.Then,statement.Else}.OfType<Statement>()).SelectMany(Nested).Prepend(statement);
    // MySQL のトリガーの名前は、DB の中で1つだけ。
    private static string Free(HashSet<string> names,string name,string mark){
        for(var number=1;;number++){
            var end=mark+(number==1?"":FormattableString.Invariant($"_{number}"));
            var kept=name.Length+end.Length>maximumName?name[..(maximumName-end.Length)]:name;
            if(char.IsHighSurrogate(kept[^1])){kept=kept[..^1];}
            if(names.Add(kept+end)){return kept+end;}
        }
    }
}
