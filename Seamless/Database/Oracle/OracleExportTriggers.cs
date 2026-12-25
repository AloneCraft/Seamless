using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.Oracle;

/// <summary>
/// 書き出す表のトリガーを、作る順番に並べて書く。書けないトリガーのある表は、理由を付けて断る。
/// </summary>
internal sealed class OracleExportTriggers{
    private const int maximumNameBytes=128;
    private sealed record Item(string Schema,TableCatalog Table,TriggerCatalog Trigger){
        internal string Name=>this.Schema+"."+this.Table.Name;
        internal bool Runs(TriggerActionType action)=>this.Trigger.Program?.Events.Contains(action)==true;
    }
    private readonly DatabaseCatalog catalog;
    private readonly List<ExportSourceDefinition> definitions=[];
    private readonly List<CompatibilityIssue> differences=[];
    // スキーマごとに、もう使った名前。一時の表とパッケージは、表やビューと同じ名前を使えない。
    private readonly Dictionary<string,HashSet<string>> names;

    internal IReadOnlyList<ExportSourceDefinition> Definitions=>this.definitions;
    internal IReadOnlyList<CompatibilityIssue> Differences=>this.differences;

    /// <param name="filled">空の文字列を入れないと決めた列。</param>
    /// <param name="functions">関数の宣言。</param>
    /// <param name="written">書き出す関数の名前。</param>
    internal OracleExportTriggers(DatabaseCatalog catalog,IReadOnlySet<(string Schema,string Table,string Column)> filled,IReadOnlyDictionary<string,string> owners,NativeTypeSource? functions,
        IReadOnlySet<(string Schema,string Name)> written,ICollection<ExportFailure> failures){
        this.catalog=catalog;
        this.names=catalog.Schemas.ToDictionary(static schema=>schema.Name,schema=>new HashSet<string>([OracleSupport.Package,..schema.Tables.Select(static table=>table.Name),..schema.Views.Select(static view=>view.Name),
            ..schema.Routines.Select(static routine=>routine.Name),..(catalog.ImportedSqlSequences??[]).Where(item=>item.Schema==schema.Name).Select(static item=>item.Name)],StringComparer.Ordinal),StringComparer.Ordinal);
        var items=(from schema in catalog.Schemas from table in schema.Tables from trigger in table.Triggers where !trigger.IsDisabled select new Item(schema.Name,table,trigger)).ToArray();
        // トリガーの書き込みで動く、別のトリガー。
        var fires=items.ToDictionary(static item=>item,item=>items.Where(other=>!other.Trigger.IsInsteadOf&&this.Writes(item).Any(write=>write.Schema==other.Schema&&write.Table==other.Table.Name&&other.Runs(write.Action))).ToArray());
        var last=new Dictionary<string,List<Item>>(StringComparer.Ordinal);
        foreach(var item in items){
            // もう断った表は、理由を重ねない。
            if(failures.Any(failure=>failure.Object==item.Name)){continue;}
            try{
                this.Write(item,fires,last,filled,owners,functions,written);
                this.differences.Add(new(CompatibilityObjectKind.Trigger,item.Schema,item.Table.Name,null,"ORACLE_TRIGGER_ROLLBACK",$"トリガー {item.Trigger.Name} が失敗したとき、SQL Server は取引の全体を取り消しますが、Oracle は失敗した1文だけを取り消します。同じ取引で前に書いた分は残るので、エラーを受けた側で取り消してください。"
                    +(item.Trigger.Program!.CalledProcedures().Select(static call=>call.Schema+"."+call.Name).Distinct().ToArray() is{Length:>0} calls?$"失敗したときに呼ぶ {string.Join(" と ",calls)} は、呼びません。エラーの記録は残りません。":""),[]));
            }catch(NotSupportedException error){failures.Add(new(item.Name,error.Message));}
        }
    }
    private void Write(Item item,Dictionary<Item,Item[]> fires,Dictionary<string,List<Item>> last,IReadOnlySet<(string Schema,string Table,string Column)> filled,IReadOnlyDictionary<string,string> owners,NativeTypeSource? functions,
        IReadOnlySet<(string Schema,string Name)> written){
        var (schema,table,trigger)=(item.Schema,item.Table,item.Trigger);
        if(trigger.Program is not{} program){throw new NotSupportedException("トリガーを表す C# の型付き定義がありません。 "+trigger.Name);}
        if(Circle(item,fires) is{} other){throw new NotSupportedException($"トリガー {trigger.Name} と {other.Trigger.Name} が、互いの書き込みで動きます。まだ Oracle の形で書けません。");}
        // 親と一緒に変わった子の行は、文の終わりの所で読めない。行ごとの所と、変数が別になる。
        foreach(var key in table.ForeignKeys.Where(static key=>!key.IsDisabled)){
            var action=key.DeleteAction switch{"CASCADE"=>TriggerActionType.Delete,"SET_NULL" or "SET NULL"=>TriggerActionType.Update,_=>(TriggerActionType?)null};
            if(action is{} moved&&item.Runs(moved)){throw new NotSupportedException($"外部キー {key.Name} が親と一緒に変える行を、Oracle ではトリガー {trigger.Name} がまとめて読めないため、書けません。");}
        }
        foreach(var function in program.CalledFunctions().Distinct()){
            if(!written.Contains(function)){throw new NotSupportedException($"トリガー {trigger.Name} が呼ぶ関数 {function.Schema}.{function.Name} を書き出しません。");}
        }
        var related=new OracleTriggerNames(this.Free(schema,trigger.Name,"_INSERTED"),this.Free(schema,trigger.Name,"_DELETED"),fires[item].Contains(item)?this.Free(schema,trigger.Name,"_STATE"):null);
        // 入った行と消えた行の表は、元の表と同じ列を持つ。計算列も、計算した値を持つ。
        TableCatalog[] copies=[..new[]{related.Inserted,related.Deleted}.Select(name=>new TableCatalog(name,[..table.Columns.Select(static column=>column with{ComputedDefinition=null})],table.PrimaryKey,table.UniqueKeys){AdditionalIndexes=table.AdditionalIndexes})];
        var extended=this.catalog with{Schemas=[..this.catalog.Schemas.Select(owner=>owner.Name==schema?owner with{Tables=[..owner.Tables,..copies]}:owner)]};
        var source=new NativeTypeSource(extended,new(extended.Name,"",[..extended.Schemas.SelectMany(static owner=>owner.Tables.Select(item=>OracleWriter.Row(owner.Name,item)))],[]){
            ScalarFunctions=[..program.CalledFunctions().Distinct().Select(call=>functions?.Function(call.Schema,call.Name)).OfType<NativeScalarFunction>()]
        });
        HashSet<(string Schema,string Table,string Column)> known=[..filled,..filled.Where(column=>column.Schema==schema&&column.Table==table.Name).SelectMany(column=>copies.Select(copy=>(column.Schema,copy.Name,column.Column)))];
        if(!last.TryGetValue(item.Name,out var before)){last.Add(item.Name,before=[]);}
        // 同じ表のトリガーは、目録の順に動かす。
        var follows=trigger.IsInsteadOf?null:before.LastOrDefault(earlier=>program.Events.Any(earlier.Runs));
        var statements=new OracleWriter(source,known,owners).Trigger(schema,table,trigger,related,follows?.Trigger.Name);
        if(!trigger.IsInsteadOf){before.Add(item);}
        this.definitions.Add(new(schema,trigger.Name,statements[0]){Following=[..statements.Skip(1)]});
    }
    // 自分だけをもう一度動かす形は、止められる。ほかのトリガーを通って戻る形は、中と外の行が混ざる。
    private static Item? Circle(Item item,Dictionary<Item,Item[]> fires){
        var seen=new HashSet<Item>();
        var waiting=new Stack<Item>(fires[item].Where(other=>other!=item));
        while(waiting.TryPop(out var next)){
            if(!seen.Add(next)){continue;}
            if(fires[next].Contains(item)){return next;}
            foreach(var other in fires[next]){waiting.Push(other);}
        }
        return null;
    }
    private IEnumerable<(string Schema,string Table,TriggerActionType Action)> Writes(Item item)=>(item.Trigger.Program?.Body??[]).SelectMany(Nested)
        .Where(static statement=>statement.Kind is StatementKind.InsertFromInserted or StatementKind.InsertValues or StatementKind.Update&&statement.Relations is{Length:>0}).SelectMany(statement=>{
            var target=statement.Relations![0];
            // 別名で指した表は、FROM の中から探す。
            var named=statement.From is{} from?Tables(from).FirstOrDefault(table=>target.Schema is null&&table.Alias is{} alias&&alias.Equals(target.Name,StringComparison.OrdinalIgnoreCase))??target:target;
            var found=(from schema in named.Schema is{} known?[known]:new[]{item.Schema,"dbo"} from owner in this.catalog.Schemas where owner.Name.Equals(schema,StringComparison.OrdinalIgnoreCase)
                from table in owner.Tables where table.Name.Equals(named.Name,StringComparison.OrdinalIgnoreCase) select (owner.Name,table.Name)).Take(1);
            return found.Select(table=>(table.Item1,table.Item2,statement.Kind==StatementKind.Update?TriggerActionType.Update:TriggerActionType.Insert));
        }).Distinct();
    private static IEnumerable<Statement> Nested(Statement statement)=>(statement.Steps??[]).Concat(new[]{statement.Then,statement.Else}.OfType<Statement>()).SelectMany(Nested).Prepend(statement);
    private static IEnumerable<Relation> Tables(FromItem from)=>from.Table is{} table?[table]:new[]{from.Left,from.Right}.OfType<FromItem>().SelectMany(Tables);
    private string Free(string schema,string trigger,string mark){
        for(var number=1;;number++){
            var end=mark+(number==1?"":FormattableString.Invariant($"{number}"));
            var kept=trigger;
            while(Encoding.UTF8.GetByteCount(kept+end)>maximumNameBytes){kept=kept[..^(kept.Length>1&&char.IsLowSurrogate(kept[^1])?2:1)];}
            if(this.names[schema].Add(kept+end)){return kept+end;}
        }
    }
}
