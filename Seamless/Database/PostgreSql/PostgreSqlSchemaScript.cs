using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Database.PostgreSql;

/// <summary>書き出し先で流す文1つ。</summary>
/// <param name="Name">文が作る物の「スキーマ.名前」。失敗したときの知らせに使う。</param>
internal sealed record PostgreSqlStatement(string Name,string Sql);

/// <summary>
/// 目録から、PostgreSQL の表と、表に付く決まりを作る文を書く。
/// 行を入れる前に流す物(BeforeRows)と、入れた後に流す物(AfterRows)に分ける。同じ動きにできない表は、理由を付けて断る。
/// </summary>
internal sealed class PostgreSqlSchemaScript{
    // 表の列に使えない、PostgreSQL が初めから持つ列の名前。
    private static readonly HashSet<string> systemColumns=new(StringComparer.Ordinal){"tableoid","xmin","cmin","xmax","cmax","ctid"};
    private readonly DatabaseCatalog catalog;
    private readonly PostgreSqlWriter writer;
    private readonly IReadOnlySet<(string Schema,string Table)> fullRowTables;
    private readonly NativeTypeSource source;
    private readonly ICollection<ExportFailure> failures;
    // スキーマごとに、もう使った名前。PostgreSQL では、表、ビュー、索引、番号が、1つのスキーマの中で同じ名前を持てない。
    private readonly Dictionary<string,HashSet<string>> names=new(StringComparer.Ordinal);
    private readonly HashSet<(string Schema,string Table,string Column)> referenced;
    private readonly List<PostgreSqlStatement> schemas=[],sequences=[],tables=[],indexes=[],checks=[],foreignKeys=[],identities=[],positions=[],triggers=[];
    private readonly List<CompatibilityIssue> differences=[];
    // 今の時刻を既定値にする列のある表。
    private readonly List<string> timed=[];

    internal IReadOnlyList<PostgreSqlStatement> BeforeRows=>[..this.schemas,..this.sequences,..this.writer.RuleFunctions.Select(static item=>new PostgreSqlStatement(item.Function.Schema+"."+item.Function.Name,item.Sql)),..this.tables];
    /// <summary>行を入れた後の文。identity は、行を入れたときだけ流す。</summary>
    internal IReadOnlyList<PostgreSqlStatement> AfterRows(bool withRows)=>[..this.indexes,..this.checks,..this.foreignKeys,..withRows?this.identities:[],..this.positions,..this.triggers];
    /// <summary>表の決まりから呼ぶ関数。表より先に作るので、BeforeRows に入っている。</summary>
    internal IEnumerable<(string Schema,string Name)> Functions=>this.writer.RuleFunctions.Select(static item=>(item.Function.Schema,item.Function.Name));
    internal IReadOnlyList<CompatibilityIssue> Differences=>this.differences;

    /// <param name="objects">表のほかに作る、ビューや関数の名前。</param>
    /// <param name="functions">表の決まりから呼べる、値を返す関数。</param>
    /// <param name="fullRowTables">主キーが無く、行の全部の値で行を見分ける表。</param>
    internal PostgreSqlSchemaScript(DatabaseCatalog catalog,IEnumerable<(string Schema,string Name)> objects,ICollection<ExportFailure> failures,IEnumerable<NativeScalarFunction>? functions=null,IReadOnlySet<(string Schema,string Table)>? fullRowTables=null){
        this.fullRowTables=fullRowTables??new HashSet<(string Schema,string Table)>();
        this.catalog=catalog;
        this.failures=failures;
        this.source=new(catalog,new(catalog.Name,"",[],[]){ScalarFunctions=[..functions??[]]});
        this.writer=new(this.source);
        this.referenced=(from schema in catalog.Schemas from table in schema.Tables from key in table.ForeignKeys from pair in key.Columns
            select (key.ReferencedSchema,key.ReferencedTable,pair.ReferencedColumn)).ToHashSet();
        var numbers=catalog.ImportedSqlSequences??[];
        foreach(var (schema,name) in catalog.Schemas.SelectMany(static schema=>schema.Tables.Select(table=>(schema.Name,table.Name))).Concat(objects).Concat(numbers.Select(static item=>(item.Schema,item.Name)))){
            this.Names(schema).Add(name);
        }
        foreach(var schema in catalog.Schemas.Select(static schema=>schema.Name).Concat(numbers.Select(static item=>item.Schema)).Distinct(StringComparer.Ordinal)){this.Schema(schema);}
        foreach(var sequence in numbers){this.Try(null,()=>this.Sequence(sequence));}
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){this.Try(schema.Name+"."+table.Name,()=>this.Table(schema.Name,table));}
        }
        if(numbers.Length>0){
            this.Differs(CompatibilityObjectKind.Column,"",catalog.Name,null,"SEQUENCE_POSITION","独立した番号(シーケンス)は、取り込んだときの位置から続けます。公開した後に使った番号とは重なります。対象: "+string.Join("、",numbers.Take(5).Select(static item=>item.Schema+"."+item.Name))+(numbers.Length>5?$" など {numbers.Length} 個":""));
        }
        if(this.timed.Count>0){
            this.Differs(CompatibilityObjectKind.Column,"",catalog.Name,null,"DEFAULT_TIME","既定値の今の時刻は、1つの INSERT で入れた行どうしでも、少しずつ違う時刻になります。SQL Server では同じ時刻です。対象の表: "+string.Join("、",this.timed.Take(5))+(this.timed.Count>5?$" など {this.timed.Count} 個":""));
        }
        foreach(var index in catalog.ImportedSqlFullText?.Indexes??[]){
            this.Differs(CompatibilityObjectKind.Table,index.Schema,index.Table,null,"FULLTEXT_INDEX","全文検索の索引は作りません。行はすべて書き出します。");
        }
        foreach(var trigger in catalog.ImportedSqlDatabaseTriggers??[]){
            this.Differs(CompatibilityObjectKind.Trigger,"",trigger.Name,null,"DATABASE_TRIGGER","DB の定義が変わったときに動くトリガーは、作りません。");
        }
    }
    private void Try(string? name,Action write){
        try{write();}catch(NotSupportedException error){this.failures.Add(new(name,error.Message));}
    }
    private void Differs(CompatibilityObjectKind kind,string schema,string name,string? column,string code,string text)=>this.differences.Add(new(kind,schema,name,column,"POSTGRESQL_"+code,text,[]));

    // ---- 名前 ----
    private HashSet<string> Names(string schema){
        if(!this.names.TryGetValue(schema,out var used)){this.names.Add(schema,used=new(StringComparer.Ordinal));}
        return used;
    }
    // 索引と制約の名前。長すぎるか、もう使われていれば、短くして印を足す。
    private string FreeName(string schema,TableCatalog table,string name,HashSet<string> used,string kind="索引か制約"){
        var free=name;
        for(var attempt=0;Encoding.UTF8.GetByteCount(free)>63||used.Contains(free);attempt++){
            var mark="_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{schema}.{table.Name}.{name}.{attempt}"))))[..8].ToLowerInvariant();
            var kept=name;
            while(Encoding.UTF8.GetByteCount(kept)>63-mark.Length){kept=kept[..^(char.IsLowSurrogate(kept[^1])?2:1)];}
            free=kept+mark;
        }
        used.Add(free);
        if(free!=name){this.Differs(CompatibilityObjectKind.Constraint,schema,table.Name,null,"NAME",$"{kind}の名前 {name} は、長すぎるか、同じスキーマの別の物と重なるため、{free} にします。");}
        return free;
    }
    private void Schema(string name){
        if(name.StartsWith("pg_",StringComparison.Ordinal)||name is "information_schema" or PostgreSqlSupport.Schema){
            this.failures.Add(new(null,"スキーマの名前 "+name+" は、PostgreSQL か SeamlessDB が使うため、書き出せません。"));
            return;
        }
        this.Try(null,()=>this.schemas.AddRange(this.writer.Schemas([name]).Select(sql=>new PostgreSqlStatement(name,sql))));
    }

    // ---- 番号 ----
    private void Sequence(SqlSequenceDefinition item){
        var name=item.Schema+"."+item.Name;
        if(item.Options is not{} options||item.Position is not{} position){throw new NotSupportedException(name+" — 番号の決まりを表す C# の定義がありません。");}
        var (minimum,maximum)=(Whole(options.Minimum),Whole(options.Maximum));
        var type=options.TypeName switch{
            "tinyint" or "smallint" when options.TypeSchema is null=>"smallint",
            "int" when options.TypeSchema is null=>"integer",
            _ when minimum>=long.MinValue&&maximum<=long.MaxValue=>"bigint",
            _=>throw new NotSupportedException(name+" — 番号の範囲が、PostgreSQL の bigint に入りません。")
        };
        var relation=this.writer.Relation(item.Schema,item.Name);
        this.sequences.Add(new(name,FormattableString.Invariant($"CREATE SEQUENCE {relation} AS {type} INCREMENT BY {Whole(options.Increment)} MINVALUE {minimum} MAXVALUE {maximum} START WITH {Whole(options.Start)} {(options.Cycle?"CYCLE":"NO CYCLE")};")));
        // 1度も使っていなければ、始まりの番号のまま。
        if(position.Last is not null||position.Exhausted||Whole(position.Current)!=Whole(options.Start)){
            this.positions.Add(new(name,FormattableString.Invariant($"SELECT pg_catalog.setval({this.writer.Literal(relation)}::regclass,{Whole(position.Current)},true);")));
        }

        BigInteger Whole(string value)=>BigInteger.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var number)?number:throw new NotSupportedException(name+" — 番号の決まりを読めません。");
    }

    // ---- 表 ----
    private void Table(string schema,TableCatalog table){
        var reasons=new List<string>();
        // 1つの表の理由は、まとめて全部出す。
        T? Read<T>(string prefix,Func<T> write){
            try{return write();}catch(NotSupportedException error){
                reasons.Add(prefix+error.Message);
                return default;
            }
        }
        var relation=Read("",()=>this.writer.Relation(schema,table.Name))??"";
        var types=new Dictionary<string,SqlTypeDescriptor>(StringComparer.Ordinal);
        foreach(var column in table.Columns){
            if(NativeTypeSource.Describe(column.Type,this.source.DefaultCollation) is{} type){types.Add(column.Name,type);}
            else{reasons.Add($"列 {column.Name}: 型が決まりません。");}
        }
        var stored=table.Columns.Where(static column=>column.ComputedDefinition is null).Select(static column=>column.Name).ToArray();
        var lines=new List<string>();
        var times=false;
        foreach(var column in table.Columns.OrderBy(static column=>column.Ordinal).Where(column=>types.ContainsKey(column.Name))){
            if(Read($"列 {column.Name}: ",()=>this.Column(schema,table,column,types[column.Name],stored)) is{} line){lines.Add(line);}
            times|=column.DefaultExpression?.Operation is SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate or SqlConstraintOperation.SysDateTime or SqlConstraintOperation.SysUtcDateTime;
        }
        if(table.TemporalPeriod is not null){reasons.Add("変更の履歴を自動で残す表(時制の表)は、PostgreSQL にありません。");}
        if(this.catalog.ImportedSqlColumnEncryption?.Columns.Any(column=>column.Schema==schema&&column.Table==table.Name)==true){reasons.Add("暗号化した列は、PostgreSQL へそのまま移せません。");}
        if(table.MemoryOptimized is{Durability:not "SCHEMA_AND_DATA"}){reasons.Add("止めると行が消えるメモリ上の表は、同じ動きにできません。");}
        // 補助の物が作れるか(照合順序など)も、ここで確かめる。
        if(reasons.Count==0){_=Read("",()=>PostgreSqlSupport.Statements(lines));}
        if(reasons.Count==0){
            this.Rules(schema,table,relation,types,stored,Read);
            this.Triggers(schema,table,relation,Read);
        }
        if(reasons.Count>0){throw new NotSupportedException(string.Join(" ",reasons.Distinct()));}
        this.tables.Add(new(schema+"."+table.Name,"CREATE TABLE "+relation+" (\n    "+string.Join(",\n    ",lines)+"\n);"));
        if(times){this.timed.Add(schema+"."+table.Name);}
    }
    private string Column(string schema,TableCatalog table,ColumnCatalog column,SqlTypeDescriptor type,string[] stored){
        var name=this.writer.Quote(column.Name);
        if(systemColumns.Contains(column.Name)){throw new NotSupportedException("PostgreSQL が初めから持つ列と同じ名前です。");}
        var required=column.Type.IsNullable?"":" NOT NULL";
        if(column.IsIdentity){return name+" "+this.Identity(schema,table,column,type)+required;}
        var text=name+" "+this.writer.ColumnType(type);
        if(type is{Name:"binary" or "varbinary",Length:>0}){
            this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"BINARY_LENGTH",FormattableString.Invariant($"PostgreSQL のバイト列には長さの上限を付けられないため、{type.Length} バイトを超える値も入れられます。"));
        }
        if(type.Name=="xml"&&column.Type.RuntimeType is{} runtime&&SchemaXml.Binding(runtime) is{} binding){
            // 根が1つの xml だけを入れる決まりは同じにできる。中身の形の決まりは、確かめる物が PostgreSQL に無い。
            if(binding.IsDocument){required+=" CHECK ("+name+" IS DOCUMENT)";}
            this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"XML_SCHEMA",$"xml の中身の形の決まり({SchemaXml.SchemaName(binding.Schema)})は、PostgreSQL では確かめません。形に合わない xml も入れられます。");
        }
        if(column.ComputedDefinition is not null){
            if(Reduced(column,table,type) is{} digits){
                // 値が変わる行があるかは、行を読むときに PostgreSqlExportRows が確かめる。
                if(!PostgreSqlExportRows.CanCalculate(column.ComputedExpression!)){throw new NotSupportedException($"計算列の答えの小数は {digits} 桁になりえますが、書き出す列の型 {type} には入りません。");}
                this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"COMPUTED_SCALE",$"計算列の答えの小数は {digits} 桁になりえますが、列の型は {type} です。後から書き込む行の答えは、PostgreSQL が小数 {type.Scale} 桁に丸めます。C# は丸めません。");
            }
            var value=this.writer.Computed(schema,table.Name,stored,column.ComputedExpression??throw new NotSupportedException("計算式を表す C# の定義がありません。"),type);
            if(value.Contains(PostgreSqlSupport.Schema+".json_property(",StringComparison.Ordinal)){
                this.Differs(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"JSON_COLUMN","PostgreSQL は、計算列の値を行の書き込みのときに計算します。JSON の形が正しくない値と、JSON の中の日時の7桁目が 0 でない値は、書き込みがエラーになります。");
            }
            return text+" GENERATED ALWAYS AS ("+value+") STORED"+required;
        }
        if(column.DefaultDefinition is not null){
            text+=" DEFAULT "+this.writer.Default(schema,table.Name,column.DefaultExpression??throw new NotSupportedException("既定値を表す C# の定義がありません。"),type);
        }
        return text+required;
    }
    /// <summary>列の型に入りきらない小数の桁を持ちうる計算列なら、その桁の数。SQL Server の決まりは、38 桁を超える答えの小数の桁を削るが、C# の decimal はその桁も返す。</summary>
    internal static int? Reduced(ColumnCatalog column,TableCatalog table,SqlTypeDescriptor type)=>
        column.Type is{Kind:DatabaseTypeKind.Decimal,RuntimeType:null}&&type is{Name:"decimal",Precision:38}&&column.ComputedExpression is{} formula&&Digits(formula,table) is var digits&&digits>type.Scale?digits:null;
    // 式の答えが持ちうる、小数の桁の数。
    private static int Digits(SqlServerConstraintExpression value,TableCatalog table)=>value.Operation switch{
        SqlConstraintOperation.Column=>table.Columns.Single(column=>column.Name==value.Column).Type.Scale??0,
        SqlConstraintOperation.Multiply=>Digits(value.Left!,table)+Digits(value.Right!,table),
        SqlConstraintOperation.Add or SqlConstraintOperation.Subtract=>Math.Max(Digits(value.Left!,table),Digits(value.Right!,table)),
        SqlConstraintOperation.ReplaceNull=>Math.Max(Digits(value.Left!,table),Digits(value.Right!,table)),
        _=>value.TryExactDecimal(out var number)?number.Scale:0
    };
    private string Identity(string schema,TableCatalog table,ColumnCatalog column,SqlTypeDescriptor type){
        // PostgreSQL の番号の列は、整数の型だけ。0から255の型は、範囲を付けた smallint にする。
        var (number,minimum,maximum)=type.Name switch{
            "tinyint"=>("smallint",(long)byte.MinValue,(long)byte.MaxValue),
            "smallint"=>("smallint",short.MinValue,short.MaxValue),
            "int"=>("integer",int.MinValue,int.MaxValue),
            "bigint"=>("bigint",long.MinValue,long.MaxValue),
            _=>throw new NotSupportedException("整数の型でない列には、PostgreSQL の番号を付けられません。 "+type)
        };
        if(decimal.Truncate(column.IdentitySeed)!=column.IdentitySeed||decimal.Truncate(column.IdentityIncrement)!=column.IdentityIncrement||column.IdentityIncrement==0||column.IdentitySeed<minimum||column.IdentitySeed>maximum){
            throw new NotSupportedException("番号の始まりか増え方が、列の型に合いません。");
        }
        var rising=column.IdentityIncrement>0;
        var known=column.InitialIdentityValue;
        // PostgreSQL の範囲は、書かなければ、増える番号は1から、減る番号は-1から。足りるときは、そのままにする。
        var plain=type.Name!="tinyint"&&(rising?column.IdentitySeed>=1&&known is null or>=1:column.IdentitySeed<=-1&&known is null or<=-1);
        if(plain){(minimum,maximum)=rising?(1L,maximum):(minimum,-1L);}
        var (relation,name)=(this.writer.Relation(schema,table.Name),this.writer.Quote(column.Name));
        // 次の番号は、いちばん先まで進んだ番号の次。始まりの番号より前なら、始まりの番号のままにする。範囲の手前の番号だけは、次の番号のほうを伝える。
        var last=(rising?"max(":"min(")+name+")";
        if(known is{} used){last=FormattableString.Invariant($"{(rising?"greatest":"least")}({last},{used:0})");}
        var sequence=$"pg_catalog.pg_get_serial_sequence({this.writer.Literal(relation)},{this.writer.Literal(column.Name)})";
        this.identities.Add(new(schema+"."+table.Name,FormattableString.Invariant($"SELECT CASE WHEN used BETWEEN {minimum} AND {maximum} THEN pg_catalog.setval({sequence},used,true) ELSE pg_catalog.setval({sequence},used+({column.IdentityIncrement:0}),false) END")
            +FormattableString.Invariant($" FROM (SELECT ({last})::bigint AS used FROM {relation}) AS numbers WHERE {(known is null?FormattableString.Invariant($"used::numeric+({column.IdentityIncrement:0}){(rising?">":"<")}({column.IdentitySeed:0})"):"true")};")));
        return FormattableString.Invariant($"{number} GENERATED ALWAYS AS IDENTITY (START WITH {column.IdentitySeed:0} INCREMENT BY {column.IdentityIncrement:0}{(plain?"":FormattableString.Invariant($" MINVALUE {minimum} MAXVALUE {maximum}"))})")
            +(type.Name=="tinyint"?FormattableString.Invariant($" CHECK ({name} BETWEEN {minimum} AND {maximum})"):"");
    }

    // ---- 表に付く決まり ----
    private delegate string? Reader(string prefix,Func<string> write);
    private void Rules(string schema,TableCatalog table,string relation,Dictionary<string,SqlTypeDescriptor> types,string[] stored,Reader read){
        var name=schema+"."+table.Name;
        var used=this.Names(schema);
        var local=new HashSet<string>(StringComparer.Ordinal);
        var memory=table.MemoryOptimized?.Indexes??[];
        var primaryKey=table.PrimaryKey??(memory.FirstOrDefault(static index=>index.IsPrimaryKey) is{} own?new(own.Name,own.Columns):null);
        if(primaryKey is not null){
            read($"主キー {primaryKey.Name}: ",()=>{
                this.Comparable(primaryKey.Columns,types);
                var key=this.writer.Quote(this.FreeName(schema,table,primaryKey.Name,used));
                this.Measure(name,"主キー "+primaryKey.Name,primaryKey.Columns,types);
                this.indexes.Add(new(name,$"ALTER TABLE {relation} ADD CONSTRAINT {key} PRIMARY KEY ({this.Plain(primaryKey.Columns)});"));
                // 外部キーは、列そのものの主キーにしか付けられない。空白の違いだけのキーは、もう1つの索引で断る。
                if(primaryKey.Columns.Any(column=>this.writer.IgnoresTrailingSpaces(types[column.Name]))){this.UniqueIndex(schema,table,relation,types,primaryKey.Name+"_trimmed",primaryKey.Columns,[]);}
                return "";
            });
        }
        foreach(var unique in table.UniqueKeys.Concat(memory.Where(static index=>index.IsUniqueConstraint).Select(static index=>new UniqueKeyCatalog(index.Name,index.Columns))).DistinctBy(static unique=>unique.Name)){
            read($"一意の制約 {unique.Name}: ",()=>{
                this.Unique(schema,table,relation,types,unique.Name,unique.Columns,[],constraint:true);
                return "";
            });
        }
        var additional=table.AdditionalIndexes??[];
        foreach(var index in additional){
            read($"索引 {index.Name}: ",()=>{
                if(index.UnsupportedReason is{} reason){throw new NotSupportedException(reason);}
                if(index.Definition is not{} definition){throw new NotSupportedException("索引を表す C# の定義がありません。");}
                if(definition.Options.IgnoreDuplicateKeys){throw new NotSupportedException("重なる行を黙って捨てる索引は、PostgreSQL にありません。");}
                switch(definition.Kind){
                    case SqlAdditionalIndexKind.ClusteredColumnstore:
                        this.Differs(CompatibilityObjectKind.Table,schema,table.Name,null,"COLUMNSTORE",$"列ごとにまとめる索引 {index.Name} は、作りません。答えは変わりませんが、大きな集計は遅くなることがあります。");
                        break;
                    case SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.Nonclustered:
                        if(definition.IsUnique){this.Unique(schema,table,relation,types,index.Name,definition.Keys,definition.IncludedColumns,constraint:false);}
                        else{this.Index(schema,table,relation,types,index.Name,definition.Keys,definition.IncludedColumns);}
                        break;
                    default:
                        this.Differs(CompatibilityObjectKind.Table,schema,table.Name,null,"XML_INDEX",$"xml の中身の索引 {index.Name} は、作りません。答えは変わりませんが、xml の中を探すと遅くなることがあります。");
                        break;
                }
                return "";
            });
        }
        foreach(var index in table.SecondaryIndexes.Select(static index=>(index.Name,Columns:(IReadOnlyList<KeyColumnCatalog>)[new(index.Column,false)]))
            .Concat(memory.Where(static index=>!index.IsPrimaryKey&&!index.IsUniqueConstraint).Select(static index=>(index.Name,Columns:(IReadOnlyList<KeyColumnCatalog>)index.Columns)))
            .Where(index=>additional.All(item=>item.Name!=index.Name)).DistinctBy(static index=>index.Name)){
            read($"索引 {index.Name}: ",()=>{
                this.Index(schema,table,relation,types,index.Name,index.Columns,[]);
                return "";
            });
        }
        foreach(var check in table.CheckConstraints){
            read($"CHECK {check.Name}: ",()=>{
                var condition=this.writer.Check(schema,table.Name,stored,check.Expression??throw new NotSupportedException("条件を表す C# の定義がありません。"));
                this.checks.Add(new(name,$"ALTER TABLE {relation} ADD CONSTRAINT {this.writer.Quote(this.FreeName(schema,table,check.Name,local))} CHECK ({condition}){State(check.IsDisabled,check.IsNotTrusted)};"));
                return "";
            });
        }
        foreach(var key in table.ForeignKeys){
            read($"外部キー {key.Name}: ",()=>{
                var (child,parent)=(string.Join(",",key.Columns.Select(pair=>this.writer.Quote(pair.Column))),string.Join(",",key.Columns.Select(pair=>this.writer.Quote(pair.ReferencedColumn))));
                this.foreignKeys.Add(new(name,$"ALTER TABLE {relation} ADD CONSTRAINT {this.writer.Quote(this.FreeName(schema,table,key.Name,local))} FOREIGN KEY ({child}) REFERENCES {this.writer.Relation(key.ReferencedSchema,key.ReferencedTable)} ({parent})"
                    +$" ON DELETE {Action(key.DeleteAction)} ON UPDATE {Action(key.UpdateAction)}{State(key.IsDisabled,key.IsNotTrusted)};"));
                if(!key.IsDisabled&&key.Columns.Any(pair=>this.writer.IgnoresTrailingSpaces(types[pair.Column]))){
                    this.Differs(CompatibilityObjectKind.Constraint,schema,table.Name,null,"FOREIGN_KEY_SPACES",$"外部キー {key.Name} は、後ろの空白の違いも区別します。SQL Server では、空白だけが違う値も同じと見なします。");
                }
                return "";
            });
        }

        // 止めてある決まりは確かめず、信頼していない決まりは、前からある行を確かめない。
        static string State(bool disabled,bool untrusted)=>disabled?" NOT ENFORCED":untrusted?" NOT VALID":"";
        static string Action(string action)=>action.Replace('_',' ') is ("NO ACTION" or "CASCADE" or "SET NULL" or "SET DEFAULT") and var known?known:throw new NotSupportedException("消したときか直したときの動きが分かりません。 "+action);
    }
    // ---- トリガー ----
    /// <summary>書き込むとトリガーが動く表。外部キーの連鎖で、子の表のトリガーが動く表も入る。</summary>
    internal static IReadOnlySet<(string Schema,string Table)> Triggered(DatabaseCatalog catalog){
        var tables=(from schema in catalog.Schemas from table in schema.Tables select (Name:(schema.Name,table.Name),Table:table)).ToArray();
        var result=tables.Where(static item=>item.Table.Triggers.Any(static trigger=>!trigger.IsDisabled)).Select(static item=>item.Name).ToHashSet();
        while(tables.Where(item=>result.Contains(item.Name)).SelectMany(static item=>item.Table.ForeignKeys).Where(static key=>!key.IsDisabled&&(key.DeleteAction!="NO_ACTION"||key.UpdateAction!="NO_ACTION")).Count(key=>result.Add((key.ReferencedSchema,key.ReferencedTable)))>0){}
        return result;
    }
    private void Triggers(string schema,TableCatalog table,string relation,Reader read){
        var name=schema+"."+table.Name;
        var written=new List<(TriggerCatalog Trigger,string Function,PostgreSqlWriter.TriggerFunction Text)>();
        foreach(var trigger in table.Triggers){
            if(trigger.IsDisabled){
                this.Differs(CompatibilityObjectKind.Trigger,schema,table.Name,null,"DISABLED_TRIGGER",$"止めてあるトリガー {trigger.Name} は、作りません。");
                continue;
            }
            read($"トリガー {trigger.Name}: ",()=>{
                if(SqlServerImportedDeleteTriggers.Bind(trigger) is{} rejection){
                    var free=this.FreeName(schema,table,trigger.Name,this.Names(schema),"トリガーの関数");
                    var function=this.writer.Relation(schema,free);
                    this.triggers.Add(new(name,this.writer.RejectingTrigger(function,rejection)));
                    this.triggers.Add(new(name,$"CREATE TRIGGER {this.writer.Quote(free)} BEFORE DELETE ON {relation} FOR EACH ROW EXECUTE FUNCTION {function}();"));
                    return "";
                }
                if(trigger.Program is not{} program){throw new NotSupportedException("トリガーを表す C# の定義がありません。");}
                if(trigger.IsInsteadOf){throw new NotSupportedException("書き込みの代わりに動くトリガー(INSTEAD OF)は、必ず取り消す形だけを書けます。");}
                if(!SqlServerImportedAfterTriggers.CanBind(this.catalog,trigger,this.fullRowTables)){throw new NotSupportedException("SeamlessDB の中で動かせない形のトリガーです。");}
                foreach(var action in program.Events){
                    var function=this.FreeName(schema,table,trigger.Name+(program.Events.Length==1?"":"_"+PostgreSqlWriter.EventName(action).ToLowerInvariant()),this.Names(schema),"トリガーの関数");
                    written.Add((trigger,function,this.writer.Trigger(schema,table.Name,program,action,this.writer.Relation(schema,function),name+"."+trigger.Name)));
                }
                var handlers=program.CalledProcedures().Select(static item=>item.Schema+"."+item.Name).Distinct().ToArray();
                if(handlers.Length>0){
                    this.Differs(CompatibilityObjectKind.Trigger,schema,table.Name,null,"TRIGGER_ERROR_LOG",$"トリガー {trigger.Name} が失敗したとき、書き込みはどちらの製品でも全部取り消されます。ただし、SQL Server で失敗を記録する手続き {string.Join("、",handlers)} は、PostgreSQL では動きません。取り消した後に記録だけを残せないためです。");
                }
                return "";
            });
        }
        // PostgreSQL は、名前の順にトリガーを動かす。元の順と、列の印をすぐ前に置く形が崩れるときは、番号を付ける。
        var steps=written.SelectMany(item=>item.Text.Columns.Select((_,index)=>(Item:item,Name:FormattableString.Invariant($"{item.Function}_1_{index+1:00}"),Column:index))
            .Append((Item:item,Name:item.Text.Columns.Count==0?item.Function:item.Function+"_2",Column:-1))).ToArray();
        if(!steps.Zip(steps.Skip(1)).All(static pair=>Encoding.UTF8.GetBytes(pair.First.Name).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(pair.Second.Name))<0)||steps.Any(static step=>Encoding.UTF8.GetByteCount(step.Name)>63)){
            steps=[..steps.Select(static (step,index)=>step with{Name=FormattableString.Invariant($"trigger_{index+1:0000}")})];
        }
        foreach(var (_,function,text) in written){this.triggers.Add(new(name,text.Sql));}
        foreach(var ((trigger,function,text),step,column) in steps){
            var condition=PostgreSqlWriter.NotNested(name+"."+trigger.Name);
            this.triggers.Add(new(name,column>=0
                ?FormattableString.Invariant($"CREATE TRIGGER {this.writer.Quote(step)} AFTER UPDATE OF {this.writer.Quote(text.Columns[column])} ON {relation} FOR EACH STATEMENT {condition} EXECUTE FUNCTION {PostgreSqlSupport.Schema}.mark_updated('{column+1}');")
                :$"CREATE TRIGGER {this.writer.Quote(step)} AFTER {PostgreSqlWriter.EventName(text.Event)} ON {relation} REFERENCING"
                    +(text.Event==TriggerActionType.Insert?"":" OLD TABLE AS deleted")+(text.Event==TriggerActionType.Delete?"":" NEW TABLE AS inserted")
                    +$" FOR EACH STATEMENT {condition} EXECUTE FUNCTION {this.writer.Relation(schema,function)}();"));
        }
    }
    private string Plain(IEnumerable<KeyColumnCatalog> columns)=>string.Join(",",columns.Select(column=>this.writer.Quote(column.Name)));
    // 長さの変わるバイト列は、SQL Server では後ろの0の違いを無視して比べる。
    private void Comparable(IEnumerable<KeyColumnCatalog> columns,Dictionary<string,SqlTypeDescriptor> types){
        foreach(var column in columns){
            if(!types.TryGetValue(column.Name,out var type)){throw new NotSupportedException("列が見つかりません。 "+column.Name);}
            if(SqlTypeRules.IsBinary(type)&&type.Name!="binary"){throw new NotSupportedException("バイト列は、比べ方が製品で違うため、一意の決まりに使えません。 "+column.Name);}
        }
    }
    private void Unique(string schema,TableCatalog table,string relation,Dictionary<string,SqlTypeDescriptor> types,string name,IReadOnlyList<KeyColumnCatalog> columns,string[] included,bool constraint){
        this.Comparable(columns,types);
        var trims=columns.Any(column=>this.writer.IgnoresTrailingSpaces(types[column.Name]));
        var target=columns.All(column=>this.referenced.Contains((schema,table.Name,column.Name)));
        if(constraint&&(!trims||target)){
            var key=this.writer.Quote(this.FreeName(schema,table,name,this.Names(schema)));
            this.Measure(schema+"."+table.Name,"一意の制約 "+name,columns,types);
            this.indexes.Add(new(schema+"."+table.Name,$"ALTER TABLE {relation} ADD CONSTRAINT {key} UNIQUE NULLS NOT DISTINCT ({this.Plain(columns)});"));
            if(trims){this.UniqueIndex(schema,table,relation,types,name+"_trimmed",columns,[]);}
            return;
        }
        this.UniqueIndex(schema,table,relation,types,name,columns,included);
        // 外部キーの参照先には、列そのものの一意の決まりが要る。
        if(trims&&target){
            var key=this.writer.Quote(this.FreeName(schema,table,name+"_plain",this.Names(schema)));
            this.indexes.Add(new(schema+"."+table.Name,$"CREATE UNIQUE INDEX {key} ON {relation} ({this.Plain(columns)}) NULLS NOT DISTINCT;"));
        }
    }
    /// <summary>索引の1件の大きさの上限。1ページの約3分の1で、見出しも含む。</summary>
    internal const int EntryLimit=2704;
    /// <summary>索引の1件の見出し。NULL の印がある分も含む。</summary>
    internal const int EntryHeader=16;
    /// <summary>型の上で入りきらないことがあり、行を調べる必要のあるキー。</summary>
    internal IReadOnlyList<(string Table,string Name,string[] Columns)> WideKeys=>this.wideKeys;
    private readonly List<(string Table,string Name,string[] Columns)> wideKeys=[];
    private void Measure(string table,string name,IReadOnlyList<KeyColumnCatalog> columns,Dictionary<string,SqlTypeDescriptor> types){
        if(columns.Any(column=>LargestEntry(types[column.Name]) is null)||EntryHeader+columns.Sum(column=>(long)LargestEntry(types[column.Name])!.Value)>EntryLimit){
            this.wideKeys.Add((table,name,[..columns.Select(static column=>column.Name)]));
        }
    }
    // 索引の中で、この型の値がいちばん長いときの大きさ。長さの決まらない型は null。
    private static int? LargestEntry(SqlTypeDescriptor type){
        if(SqlTypeRules.IsString(type)){return type.Length is>0 and var length?EntrySize(length*4L):null;}
        if(SqlTypeRules.IsBinary(type)){return type.Length is>0 and var bytes?EntrySize(bytes):null;}
        return type.Name is "bit" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "money" or "smallmoney" or "real" or "float" or "uniqueidentifier" or "date" or "time" or "smalldatetime" or "datetime" or "datetime2" or "datetimeoffset"?32:null;
    }
    /// <summary>長さの変わる値の、索引の中での大きさ。長さの印と、8バイトごとの切り上げを含む。</summary>
    internal static int EntrySize(long bytes)=>(int)Math.Min(int.MaxValue,(bytes+4+7)/8*8);
    private void UniqueIndex(string schema,TableCatalog table,string relation,Dictionary<string,SqlTypeDescriptor> types,string name,IReadOnlyList<KeyColumnCatalog> columns,string[] included)=>
        this.Index(schema,table,relation,types,name,columns,included,"UNIQUE "," NULLS NOT DISTINCT");
    private void Index(string schema,TableCatalog table,string relation,Dictionary<string,SqlTypeDescriptor> types,string name,IReadOnlyList<KeyColumnCatalog> columns,string[] included,string kind="",string nulls=""){
        if(columns.Count==0||columns.Any(column=>!types.ContainsKey(column.Name))||included.Any(column=>!types.ContainsKey(column))){throw new NotSupportedException("索引の列が見つかりません。");}
        // SQL Server は、NULL をいちばん小さい値として並べる。
        var keys=string.Join(",",columns.Select(column=>this.writer.IndexKey(column.Name,types[column.Name])+(column.IsDescending?" DESC NULLS LAST":" NULLS FIRST")));
        var index=this.writer.Quote(this.FreeName(schema,table,name,this.Names(schema)));
        this.Measure(schema+"."+table.Name,"索引 "+name,columns,types);
        // 入りきらない長さになりうる INCLUDE の列は、入れない。今ある行が入っても、後で長い行を足すと、PostgreSQL だけが失敗する。
        var size=EntryHeader+columns.Sum(column=>(long)(LargestEntry(types[column.Name])??EntryLimit));
        var kept=new List<string>();
        foreach(var column in included){
            if(LargestEntry(types[column]) is{} largest&&size+largest<=EntryLimit){
                size+=largest;
                kept.Add(column);
            }
        }
        if(kept.Count<included.Length){
            this.Differs(CompatibilityObjectKind.Table,schema,table.Name,null,"INDEX_INCLUDE",$"索引 {name} の INCLUDE から、列 {string.Join("、",included.Except(kept,StringComparer.Ordinal))} を外します。PostgreSQL の索引の1件は {EntryLimit} バイトまでで、長い値が入ると行を書けなくなるためです。答えは変わりませんが、この列を読む問い合わせは遅くなることがあります。");
            included=[..kept];
        }
        this.indexes.Add(new(schema+"."+table.Name,$"CREATE {kind}INDEX {index} ON {relation} ({keys}){(included.Length==0?"":" INCLUDE ("+string.Join(",",included.Select(this.writer.Quote))+")")}{nulls};"));
    }
}
