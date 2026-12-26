using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Database.Oracle;

/// <summary>書き出し先で流す文1つ。</summary>
/// <param name="Name">文が作る物の「スキーマ.名前」。失敗したときの知らせに使う。</param>
internal sealed record OracleStatement(string Name,string Sql);

/// <summary>
/// 目録から、Oracle の表と、表に付く決まりを作る文を書く。
/// 行を入れる前に流す物(BeforeRows)と、入れた後に流す物(AfterRows)に分ける。同じ動きにできない表は、理由を付けて断る。
/// </summary>
internal sealed class OracleSchemaScript{
    private const int maximumNameBytes=128;
    private readonly DatabaseCatalog catalog;
    private readonly NativeTypeSource source;
    private readonly OracleWriter writer;
    private readonly ICollection<ExportFailure> failures;
    // スキーマごとに、もう使った名前。Oracle では、索引と制約の名前は、表の中ではなく、スキーマの中で1つだけ。
    private readonly Dictionary<string,HashSet<string>> indexNames=new(StringComparer.Ordinal),constraintNames=new(StringComparer.Ordinal);
    private readonly List<OracleStatement> sequences=[],tables=[],indexes=[],checks=[],keys=[],foreignKeys=[];
    private readonly List<CompatibilityIssue> differences=[];

    internal IReadOnlyList<OracleStatement> BeforeRows=>[..this.sequences,..this.tables];
    internal IReadOnlyList<OracleStatement> AfterRows=>[..this.indexes,..this.checks,..this.keys,..this.foreignKeys];
    internal IReadOnlyList<CompatibilityIssue> Differences=>this.differences;

    /// <param name="filled">空の文字列を入れないと決めた列。</param>
    /// <param name="owners">スキーマの名前から、利用者の名前を引く表。</param>
    internal OracleSchemaScript(DatabaseCatalog catalog,IReadOnlySet<(string Schema,string Table,string Column)> filled,IReadOnlyDictionary<string,string> owners,ICollection<ExportFailure> failures){
        this.failures=failures;
        this.catalog=catalog with{Schemas=[..catalog.Schemas.Select(schema=>new SchemaCatalog(schema.Name,[..schema.Tables.Select(table=>this.Named(schema.Name,table))],schema.Views,schema.Routines))]};
        this.source=new(this.catalog,new(catalog.Name,"",[],[]));
        this.writer=new(this.source,filled,owners);
        foreach(var sequence in catalog.ImportedSqlSequences??[]){this.Try(sequence.Schema+"."+sequence.Name,()=>this.Sequence(sequence));}
        foreach(var schema in this.catalog.Schemas){
            foreach(var table in schema.Tables){
                var name=schema.Name+"."+table.Name;
                this.Try(name,()=>{
                    var statements=this.writer.Table(schema.Name,table);
                    this.tables.Add(new(name,statements[0]));
                    this.indexes.AddRange(statements.Skip(1).Select(sql=>new OracleStatement(name,sql)));
                    this.checks.AddRange(this.writer.UntrustedChecks(schema.Name,table).Select(sql=>new OracleStatement(name,sql)));
                    this.Notices(schema.Name,table);
                });
                this.Try(name,()=>this.ForeignKeys(schema.Name,table));
            }
        }
        foreach(var (schema,table,column) in filled.Order()){
            this.Differs(CompatibilityObjectKind.Column,schema,table,column,"FILLED_TEXT","ビューか関数の答えで、空の文字列と NULL を見分けるために、この列に空の文字列を入れられないようにします。今の行に、空の文字列はありません。");
        }
        foreach(var index in catalog.ImportedSqlFullText?.Indexes??[]){
            this.Differs(CompatibilityObjectKind.Table,index.Schema,index.Table,null,"FULLTEXT_INDEX","全文検索の索引は作りません。行はすべて書き出します。");
        }
        foreach(var trigger in catalog.ImportedSqlDatabaseTriggers??[]){
            this.Differs(CompatibilityObjectKind.Trigger,"",trigger.Name,null,"DATABASE_TRIGGER","DB の定義が変わったときに動くトリガーは、作りません。");
        }
    }
    private void Try(string name,Action write){
        try{write();}catch(NotSupportedException error){this.failures.Add(new(name,error.Message));}
    }
    private void Differs(CompatibilityObjectKind kind,string schema,string name,string? column,string code,string text)=>this.differences.Add(new(kind,schema,name,column,"ORACLE_"+code,text,[]));

    // ---- 名前 ----
    // 主キーは、同じ名前の索引も作る。
    private TableCatalog Named(string schema,TableCatalog table){
        var (indexes,constraints)=(Names(this.indexNames,schema),Names(this.constraintNames,schema));
        // 同じ索引が、簡単な形と詳しい形の両方に載っていることがある。
        var additional=(table.AdditionalIndexes??[]).DistinctBy(static index=>index.Name).ToArray();
        var known=additional.Select(static index=>index.Name).ToHashSet(StringComparer.Ordinal);
        return new(table.Name,table.Columns,table.PrimaryKey is{} primary?primary with{Name=this.FreeName(schema,table,primary.Name,indexes,constraints)}:null,
            [..table.UniqueKeys.DistinctBy(static key=>key.Name).Select(key=>key with{Name=this.FreeName(schema,table,key.Name,indexes)})],
            [..table.ForeignKeys.Select(key=>key with{Name=this.FreeName(schema,table,key.Name,constraints)})],
            [..table.CheckConstraints.Select(check=>check with{Name=this.FreeName(schema,table,check.Name,constraints)})],table.Triggers){
            SecondaryIndexes=[..table.SecondaryIndexes.Where(index=>!known.Contains(index.Name)).DistinctBy(static index=>index.Name).Select(index=>index with{Name=this.FreeName(schema,table,index.Name,indexes)})],
            AdditionalIndexes=[..additional.Select(index=>index with{Name=this.FreeName(schema,table,index.Name,indexes)})],
            TemporalPeriod=table.TemporalPeriod,MemoryOptimized=table.MemoryOptimized
        };
    }
    private static HashSet<string> Names(Dictionary<string,HashSet<string>> names,string schema){
        if(!names.TryGetValue(schema,out var used)){names.Add(schema,used=new(StringComparer.Ordinal));}
        return used;
    }
    // 重なれば、表の名前を前に付ける。それでも重なるか、長すぎれば、短くして印を足す。
    private string FreeName(string schema,TableCatalog table,string name,params HashSet<string>[] used){
        var free=name;
        for(var attempt=0;Encoding.UTF8.GetByteCount(free+OracleWriter.TextIndex)>maximumNameBytes||used.Any(names=>names.Contains(free)||names.Contains(free+OracleWriter.TextIndex));attempt++){
            var kept=table.Name+"_"+name;
            if(attempt>0||Encoding.UTF8.GetByteCount(kept+OracleWriter.TextIndex)>maximumNameBytes){
                var mark="_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{schema}.{table.Name}.{name}.{attempt}"))))[..8].ToLowerInvariant();
                while(Encoding.UTF8.GetByteCount(kept+mark+OracleWriter.TextIndex)>maximumNameBytes){kept=kept[..^(char.IsLowSurrogate(kept[^1])?2:1)];}
                kept+=mark;
            }
            free=kept;
        }
        foreach(var names in used){
            names.Add(free);
            // 文字の主キーに足す索引の名前も、取っておく。
            if(used.Length>1&&names==used[0]){names.Add(free+OracleWriter.TextIndex);}
        }
        if(free!=name){this.Differs(CompatibilityObjectKind.Constraint,schema,table.Name,null,"NAME",$"索引か制約の名前 {name} は、長すぎるか、同じスキーマの別の物と重なるため、{free} にします。");}
        return free;
    }

    // ---- 番号 ----
    private void Sequence(SqlSequenceDefinition item){
        if(item.Options is not{} options||item.Position is not{} position){throw new NotSupportedException("番号の決まりを表す C# の定義がありません。");}
        var (minimum,maximum,step,current)=(Whole(options.Minimum),Whole(options.Maximum),Whole(options.Increment),Whole(position.Current));
        // 1度も使っていなければ、始まりの番号のまま。使っていれば、次の番号から続ける。
        var next=position.Last is null&&!position.Exhausted&&current==Whole(options.Start)?current:current+step;
        if(next<minimum||next>maximum){next=options.Cycle?step>0?minimum:maximum:throw new NotSupportedException("最後の番号まで使い切った番号(シーケンス)は、Oracle では作れません。");}
        this.sequences.Add(new(item.Schema+"."+item.Name,FormattableString.Invariant($"CREATE SEQUENCE {this.writer.Relation(item.Schema,item.Name)} START WITH {next} INCREMENT BY {step} MINVALUE {minimum} MAXVALUE {maximum} {(options.Cycle?"CYCLE":"NOCYCLE")} NOCACHE")));

        BigInteger Whole(string value)=>BigInteger.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var number)?number:throw new NotSupportedException("番号の決まりが整数ではありません。 "+value);
    }
    /// <summary>行を入れた後に、番号の続きを決め、番号を自分で書き込めないようにする文。</summary>
    /// <param name="last">行の中で、いちばん先まで進んだ番号。行が無ければ null。</param>
    internal IEnumerable<OracleStatement> Identity(ExportTable table,decimal? last){
        var known=this.catalog.Schemas.Single(schema=>schema.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
        foreach(var column in known.Columns.Where(static column=>column.IsIdentity)){
            var rising=column.IdentityIncrement>0;
            var next=column.IdentitySeed;
            if(column.InitialIdentityValue is{} used){next=(last is{} row?rising?Math.Max(row,used):Math.Min(row,used):used)+column.IdentityIncrement;}
            else if(last is{} row){next=rising?Math.Max(next,row+column.IdentityIncrement):Math.Min(next,row+column.IdentityIncrement);}
            var (minimum,maximum)=OracleWriter.IdentityRange(this.source.Column(table.Schema,table.Name,column.Name)!);
            if(next<minimum||next>maximum){throw new InvalidDataException($"{table.Schema}.{table.Name} — 列 {column.Name} は、最後の番号まで使い切っています。Oracle では、この続きの番号を作れません。");}
            yield return new(table.Schema+"."+table.Name,FormattableString.Invariant($"ALTER TABLE {this.writer.Relation(table.Schema,table.Name)} MODIFY ({this.writer.Quote(column.Name)} GENERATED ALWAYS AS IDENTITY (START WITH {next:0}))"));
        }
    }

    // ---- 外部キー ----
    private readonly HashSet<string> referenced=new(StringComparer.Ordinal);
    private void ForeignKeys(string schema,TableCatalog table){
        // Oracle は、同じ列から同じ相手への外部キーを、1つしか持てない。働いている物を残す。
        var kept=new List<ForeignKeyCatalog>();
        foreach(var key in table.ForeignKeys.OrderBy(static key=>key.IsDisabled)){
            if(kept.FirstOrDefault(item=>item.ReferencedSchema==key.ReferencedSchema&&item.ReferencedTable==key.ReferencedTable&&item.Columns.ToHashSet().SetEquals(key.Columns)) is not{} same){
                kept.Add(key);
                continue;
            }
            if(!key.IsDisabled&&(key.DeleteAction!=same.DeleteAction||key.UpdateAction!=same.UpdateAction)){throw new NotSupportedException($"同じ列から同じ相手への外部キー {same.Name} と {key.Name} の動きが違います。Oracle では、1つしか作れません。");}
            this.Differs(CompatibilityObjectKind.Constraint,schema,table.Name,null,"DUPLICATE_FOREIGN_KEY",$"外部キー {key.Name} は、{same.Name} と同じ列から同じ相手を指すため、作りません。Oracle では、1つしか作れません。");
        }
        table=table with{ForeignKeys=kept};
        var statements=this.writer.ForeignKeys(schema,table);
        foreach(var key in table.ForeignKeys){
            // Oracle の外部キーは、主キーか、一意の制約しか指せない。一意の索引だけでは足りない。
            var parent=this.catalog.Schemas.FirstOrDefault(item=>item.Name==key.ReferencedSchema)?.Tables.FirstOrDefault(item=>item.Name==key.ReferencedTable)
                ??throw new NotSupportedException($"外部キー {key.Name} の相手の表 {key.ReferencedSchema}.{key.ReferencedTable} がありません。");
            var columns=key.Columns.Select(static column=>column.ReferencedColumn).ToArray();
            if(parent.PrimaryKey?.Columns.Select(static column=>column.Name).ToHashSet().SetEquals(columns)==true){continue;}
            var relation=this.writer.Relation(key.ReferencedSchema,key.ReferencedTable);
            var list="("+string.Join(",",columns.Order(StringComparer.Ordinal).Select(this.writer.Quote))+")";
            if(this.referenced.Add(relation+list)){
                var name=this.FreeName(key.ReferencedSchema,parent,key.ReferencedTable+"_REFERENCED",Names(this.constraintNames,key.ReferencedSchema),Names(this.indexNames,key.ReferencedSchema));
                this.keys.Add(new(key.ReferencedSchema+"."+key.ReferencedTable,"ALTER TABLE "+relation+" ADD CONSTRAINT "+this.writer.Quote(name)+" UNIQUE "+list));
            }
        }
        this.foreignKeys.AddRange(statements.Select(sql=>new OracleStatement(schema+"."+table.Name,sql)));
    }

    // ---- 違いの知らせ ----
    private void Notices(string schema,TableCatalog table){
        foreach(var trigger in table.Triggers.Where(static trigger=>trigger.IsDisabled)){
            this.Differs(CompatibilityObjectKind.Trigger,schema,table.Name,null,"DISABLED_TRIGGER",$"止めてあるトリガー {trigger.Name} は、作りません。");
        }
        foreach(var column in table.Columns){
            if(this.writer.DefaultProblem(schema,table,column) is{} problem){
                this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"DEFAULT","既定値を書き出しません。値を省いて行を足すと、NULL が入るか、エラーになります。元の値: "+column.DefaultDefinition+"。理由: "+problem);
            }
            if(this.source.Column(schema,table.Name,column.Name) is not{} type){continue;}
            if(type.Name=="binary"){this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"BINARY_LENGTH","後から短いバイト列を入れても、後ろを0で埋めません。今の行は、埋めた長さで書き出します。");}
            if(type.Length is not>0&&!OracleWriter.IsLarge(type)&&type.Name is "nvarchar" or "varchar" or "varbinary"){
                this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"LENGTH",FormattableString.Invariant($"長さの決まっていない列です。今の行に合わせて {OracleWriter.Type(type)} にします。後から、これより長い値を入れるとエラーになります。"));
            }
            if(OracleWriter.LimitsKey(type,this.source.DefaultCollation)){
                this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"TEXT_LIMIT","Oracle は、とても長い文字を途中までしか比べません。比べ方が変わらないように、比べられる長さを超える値を入れるとエラーになる制約を付けます。");
            }
        }
    }
}
