using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.PostgreSql;

/// <summary>
/// PostgreSQL の目録を読む。目録は1つの JSON の文字として受け取るので、接続の部品を選ばない。
/// 同じ値や同じ動きにできない物は、黙って落とさず、理由を <see cref="DatabaseCatalog.ImportIssues"/> に入れる。
/// </summary>
internal static class PostgreSqlCatalogReader{
    /// <summary>読み取りの取引を始める文。同じ取引の中で、目録と行を読む。</summary>
    internal static readonly string[] Begin=[
        // 取引が終わった後も続くように、取引の外で決める。先に写した行は、取引の後で読む。
        // 式と定義の中の名前を、必ずスキーマ付きで返させる。
        "SET search_path=pg_catalog",
        // 行単位の権限で行が隠れるとき、黙って減らさずにエラーにさせる。
        "SET row_security=off",
        "SET TimeZone='UTC'",
        "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY"
    ];
    // 利用者が作ったスキーマの物。拡張が作った物と、一時的な物は除く。
    private const string Mine="n.nspname<>'information_schema' AND n.nspname !~ '^pg_'";
    private static string NotFromExtension(string catalog,string id)=>"NOT EXISTS(SELECT 1 FROM pg_depend x WHERE x.classid='"+catalog+"'::regclass AND x.objid="+id+" AND x.deptype='e')";
    // 分割表は、親だけを1つの表として読む。行は親から全部読める。
    private static readonly string Relations="pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace AND "+Mine+" AND "+NotFromExtension("pg_class","c.oid");
    private static readonly string Tables=Relations+" AND c.relkind IN('r','p') AND NOT c.relispartition";
    private static string List(string select)=>"(SELECT COALESCE(json_agg(row_to_json(item)),'[]'::json) FROM ("+select+") AS item)";
    /// <summary>目録の全部を、1行1列の JSON で返す問い合わせ。版で名前の違う列は、to_jsonb を通して読む。</summary>
    internal static readonly string Query="SELECT json_build_object("
        +"'Database',"+List("""
            SELECT d.datname AS "Name",current_setting('server_version_num')::integer AS "Version",pg_encoding_to_char(d.encoding) AS "Encoding",
                d.datlocprovider AS "Provider",CASE d.datlocprovider WHEN 'c' THEN d.datcollate ELSE COALESCE(to_jsonb(d)->>'datlocale',to_jsonb(d)->>'daticulocale') END AS "Locale"
            FROM pg_database d WHERE d.datname=current_database()
            """)
        +",'Tables',"+List($"""
            SELECT c.oid::bigint AS "Id",n.nspname AS "Schema",c.relname AS "Name",c.relkind='p' AS "Partitioned",c.relrowsecurity AS "RowSecurity",
                EXISTS(SELECT 1 FROM pg_inherits i JOIN pg_class k ON k.oid=i.inhrelid WHERE i.inhparent=c.oid AND NOT k.relispartition) AS "Inherited"
            FROM {Tables} ORDER BY n.nspname COLLATE "C",c.relname COLLATE "C"
            """)
        +",'Columns',"+List($"""
            SELECT c.oid::bigint AS "Table",a.attnum AS "Number",a.attname AS "Name",a.atttypid::bigint AS "Type",a.atttypmod AS "Modifier",format_type(a.atttypid,a.atttypmod) AS "Display",
                a.attnotnull AS "NotNull",a.attidentity AS "Identity",a.attgenerated AS "Generated",pg_get_expr(d.adbin,d.adrelid) AS "Default",
                (SELECT s.refobjid::bigint FROM pg_depend s JOIN pg_class k ON k.oid=s.refobjid AND k.relkind='S'
                    WHERE s.classid='pg_attrdef'::regclass AND s.objid=d.oid AND s.refclassid='pg_class'::regclass LIMIT 1) AS "Sequence",
                o.collprovider AS "Provider",o.collisdeterministic AS "Deterministic",COALESCE(o.collcollate,to_jsonb(o)->>'colllocale',to_jsonb(o)->>'colliculocale') AS "Locale"
            FROM {Tables} JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                LEFT JOIN pg_attrdef d ON d.adrelid=c.oid AND d.adnum=a.attnum LEFT JOIN pg_collation o ON o.oid=a.attcollation ORDER BY c.oid,a.attnum
            """)
        +",'Types',"+List("""
            SELECT t.oid::bigint AS "Id",n.nspname AS "Schema",t.typname AS "Name",t.typtype AS "Kind",t.typbasetype::bigint AS "Base",t.typtypmod AS "Modifier",t.typnotnull AS "NotNull",
                pg_get_expr(t.typdefaultbin,0) AS "Default",(SELECT count(*) FROM pg_constraint k WHERE k.contypid=t.oid AND k.contype='c')::integer AS "Checks"
            FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace WHERE t.typtype='d' OR t.oid IN(SELECT a.atttypid FROM pg_attribute a) OR t.oid IN(SELECT b.typbasetype FROM pg_type b)
            """)
        +",'Constraints',"+List($"""
            SELECT c.oid::bigint AS "Table",k.conname AS "Name",k.contype AS "Kind",k.condeferrable AS "Deferrable",k.convalidated AS "Validated",COALESCE(to_jsonb(k)->>'conenforced','true')='true' AS "Enforced",
                COALESCE(to_jsonb(k)->>'conperiod','false')='true' AS "Period",COALESCE(x.indnullsnotdistinct,false) AS "NullsNotDistinct",
                k.confrelid::bigint AS "Referenced",k.confmatchtype AS "Match",k.confdeltype AS "Delete",k.confupdtype AS "Update",COALESCE(cardinality(k.confdelsetcols),0)>0 AS "PartialDelete",
                COALESCE(k.conkey::integer[],ARRAY[]::integer[]) AS "Columns",COALESCE(k.confkey::integer[],ARRAY[]::integer[]) AS "ReferencedColumns",pg_get_constraintdef(k.oid) AS "Definition",
                EXISTS(SELECT 1 FROM unnest(x.indcollation::oid[]) i JOIN pg_collation o ON o.oid=i AND NOT o.collisdeterministic) AS "Fuzzy"
            FROM {Tables} JOIN pg_constraint k ON k.conrelid=c.oid AND k.contype IN('p','u','f','c','x') AND k.conparentid=0
                LEFT JOIN pg_index x ON x.indexrelid=k.conindid AND k.contype IN('p','u') ORDER BY c.oid,k.conname COLLATE "C"
            """)
        +",'Indexes',"+List($"""
            SELECT c.oid::bigint AS "Table",r.relname AS "Name",m.amname AS "Method",i.indisunique AS "Unique",i.indnullsnotdistinct AS "NullsNotDistinct",i.indisvalid AS "Valid",
                i.indpred IS NOT NULL AS "Filtered",i.indnkeyatts AS "Keys",i.indkey::integer[] AS "Columns",i.indoption::integer[] AS "Options",
                EXISTS(SELECT 1 FROM unnest(i.indcollation::oid[]) k JOIN pg_collation o ON o.oid=k AND NOT o.collisdeterministic) AS "Fuzzy"
            FROM {Tables} JOIN pg_index i ON i.indrelid=c.oid JOIN pg_class r ON r.oid=i.indexrelid JOIN pg_am m ON m.oid=r.relam
            WHERE NOT EXISTS(SELECT 1 FROM pg_constraint k WHERE k.conindid=i.indexrelid AND k.contype IN('p','u','x')) ORDER BY c.oid,r.relname COLLATE "C"
            """)
        +",'Sequences',"+List($"""
            SELECT c.oid::bigint AS "Id",n.nspname AS "Schema",c.relname AS "Name",format_type(q.seqtypid,NULL) AS "Type",q.seqstart::text AS "Start",q.seqincrement::text AS "Increment",
                q.seqmin::text AS "Minimum",q.seqmax::text AS "Maximum",q.seqcache AS "Cache",q.seqcycle AS "Cycle",d.refobjid::bigint AS "Table",d.refobjsubid AS "Column",d.deptype AS "Owner"
            FROM {Relations} JOIN pg_sequence q ON q.seqrelid=c.oid
                LEFT JOIN pg_depend d ON d.classid='pg_class'::regclass AND d.objid=c.oid AND d.refclassid='pg_class'::regclass AND d.deptype IN('a','i') ORDER BY n.nspname COLLATE "C",c.relname COLLATE "C"
            """)
        +",'Others',"+List($"""
            SELECT c.relkind::text AS "Kind",n.nspname AS "Schema",c.relname AS "Name",NULL::name AS "Table" FROM {Relations} AND c.relkind IN('v','m','f')
            UNION ALL SELECT CASE WHEN p.prokind='p' THEN 'procedure' WHEN p.proretset THEN 'rows' ELSE 'function' END,n.nspname,p.proname,NULL
                FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace AND {Mine} AND {NotFromExtension("pg_proc","p.oid")}
            UNION ALL SELECT 'trigger',n.nspname,t.tgname,c.relname FROM {Tables} JOIN pg_trigger t ON t.tgrelid=c.oid AND NOT t.tgisinternal
            UNION ALL SELECT 'rule',n.nspname,r.rulename,c.relname FROM {Tables} JOIN pg_rewrite r ON r.ev_class=c.oid ORDER BY 1,2,3,4
            """)
        +")::text";
    // 次の番号は、番号を作る物そのものを読まないと分からない。開始し直した後にまだ使っていない番号も、これで分かる。
    private static string PositionQuery(IEnumerable<SequenceRow> sequences)=>"SELECT json_agg(row_to_json(item))::text FROM ("
        +string.Join(" UNION ALL ",sequences.Select(static sequence=>FormattableString.Invariant($"SELECT {sequence.Id}::bigint AS \"Id\",last_value::text AS \"Value\",is_called AS \"Called\" FROM {Quote(sequence.Schema)}.{Quote(sequence.Name)}")))+") AS item";
    private static string Quote(string name)=>"\""+name.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";

    // ---- 読んだ行 ----
    private sealed record CatalogRows(DatabaseRow[] Database,TableRow[] Tables,ColumnRow[] Columns,TypeRow[] Types,ConstraintRow[] Constraints,IndexRow[] Indexes,SequenceRow[] Sequences,OtherRow[] Others);
    private sealed record DatabaseRow(string Name,int Version,string Encoding,string Provider,string? Locale);
    private sealed record TableRow(long Id,string Schema,string Name,bool Partitioned,bool RowSecurity,bool Inherited);
    private sealed record ColumnRow(long Table,int Number,string Name,long Type,int Modifier,string Display,bool NotNull,string Identity,string Generated,string? Default,long? Sequence,string? Provider,bool? Deterministic,string? Locale);
    private sealed record TypeRow(long Id,string Schema,string Name,string Kind,long Base,int Modifier,bool NotNull,string? Default,int Checks);
    private sealed record ConstraintRow(long Table,string Name,string Kind,bool Deferrable,bool Validated,bool Enforced,bool Period,bool NullsNotDistinct,long Referenced,string Match,string Delete,string Update,
        bool PartialDelete,int[] Columns,int[] ReferencedColumns,string Definition,bool Fuzzy);
    private sealed record IndexRow(long Table,string Name,string Method,bool Unique,bool NullsNotDistinct,bool Valid,bool Filtered,int Keys,int[] Columns,int[] Options,bool Fuzzy);
    private sealed record SequenceRow(long Id,string Schema,string Name,string Type,string Start,string Increment,string Minimum,string Maximum,long Cache,bool Cycle,long? Table,int? Column,string? Owner);
    private sealed record OtherRow(string Kind,string Schema,string Name,string? Table);
    private sealed record PositionRow(long Id,string Value,bool Called);

    /// <summary>目録を読む。query は、<see cref="Begin"/> で始めた取引の中で SQL を実行し、1行1列の文字を返す。</summary>
    internal static async Task<DatabaseCatalog> ReadAsync(Func<string,CancellationToken,Task<string>> query,CancellationToken cancellationToken=default){
        var rows=JsonSerializer.Deserialize<CatalogRows>(await query(Query,cancellationToken).ConfigureAwait(false))!;
        var database=rows.Database.Single();
        if(database.Version<150000){throw new NotSupportedException($"PostgreSQL 15 より前の版からは取り込めません。接続先の版は {database.Version/10000} です。");}
        // 文字コードの決まっていない DB では、保存されたバイト列が何の文字か分からない。
        if(database.Encoding=="SQL_ASCII"){throw new NotSupportedException("文字コードが SQL_ASCII の DB からは、文字を正しく読めないため取り込めません。");}
        var positions=rows.Sequences.Length==0?[]:JsonSerializer.Deserialize<PositionRow[]>(await query(PositionQuery(rows.Sequences),cancellationToken).ConfigureAwait(false))!;
        return new Builder(rows,positions).Build(database);
    }

    private sealed class Builder(CatalogRows rows,PositionRow[] positions){
        private readonly List<CompatibilityIssue> issues=[];
        private readonly Dictionary<long,TypeRow> types=rows.Types.ToDictionary(static type=>type.Id);
        private readonly ILookup<long,ColumnRow> columns=rows.Columns.ToLookup(static column=>column.Table);
        // 列の番号に使った物。残りは、独立した番号として取り込む。
        private readonly HashSet<long> identities=[];

        internal DatabaseCatalog Build(DatabaseRow database){
            var schemas=rows.Tables.Select(static table=>table.Schema).Distinct().ToLookup(static name=>name,StringComparer.OrdinalIgnoreCase);
            var names=rows.Tables.ToLookup(static table=>table.Schema+"\0"+table.Name,StringComparer.OrdinalIgnoreCase);
            var built=new Dictionary<long,(TableRow Row,ColumnCatalog[] Columns)>();
            foreach(var table in rows.Tables){
                if(schemas[table.Schema].Count()>1||names[table.Schema+"\0"+table.Name].Count()>1){this.Refuse(table,"大文字と小文字だけが違う名前のスキーマか表が、ほかにあります。");}
                else if(table.Inherited){this.Refuse(table,"ほかの表に継承されています。この表を読むと継承した表の行も返る動きを、同じにできません。");}
                else if(this.Columns(table,database) is{} read){built.Add(table.Id,(table,read));}
            }
            // 外部キーは、参照先に残った一意の決まりを見てから決める。
            var keyed=built.ToDictionary(static item=>item.Key,item=>(item.Value.Row,Table:this.Table(item.Value.Row,item.Value.Columns)));
            var tables=keyed.Values.Select(item=>(item.Row,Table:item.Table with{ForeignKeys=this.ForeignKeys(item.Row,item.Table,keyed)})).ToArray();
            this.OtherIssues();
            return new(database.Name,[..tables.GroupBy(static item=>item.Row.Schema).Select(static group=>new SchemaCatalog(group.Key,[..group.Select(static item=>item.Table)]))],PostgreSqlTypes.TextCollation){
                SqlOrigin=new(database.Name,SqlDialect.PostgreSql),
                ImportedSqlSequences=rows.Sequences.Where(sequence=>!this.identities.Contains(sequence.Id)).Select(this.Sequence).ToArray() is{Length:>0} sequences?sequences:null,
                ImportIssues=this.issues
            };
        }
        private void Issue(CompatibilityObjectKind kind,string schema,string name,string? column,string code,string text)=>this.issues.Add(new(kind,schema,name,column,"POSTGRESQL_"+code,text,[]));
        private void Refuse(TableRow table,string reason)=>this.Issue(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"TABLE","この表は取り込みません。"+reason);

        // ---- 列 ----
        private ColumnCatalog[]? Columns(TableRow table,DatabaseRow database){
            var source=this.columns[table.Id].ToArray();
            var reasons=new List<string>();
            if(source.Length==0){reasons.Add("列がありません。");}
            if(source.Select(static column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=source.Length){reasons.Add("大文字と小文字だけが違う名前の列があります。");}
            var types=new DatabaseType[source.Length];
            var defaults=new string?[source.Length];
            for(var index=0;index<source.Length;index++){
                var column=source[index];
                defaults[index]=column.Default;
                if(this.Type(column,ref defaults[index],out var reason) is{} type){types[index]=type;}
                else{reasons.Add($"列 {column.Name} ({column.Display}): {reason}");}
                if(column.Generated.Length!=0){reasons.Add($"列 {column.Name}: 計算列です。式の読み取りがまだできません。");}
                if(column.Deterministic==false){reasons.Add($"列 {column.Name}: 照合順序が、違う文字を等しいと見なします。同じ比べ方にできません。");}
            }
            // 1つでも読めない列があれば、列だけを落とさず、表ごと外す。
            if(reasons.Count>0){
                this.Refuse(table,string.Join(" ",reasons));
                return null;
            }
            var ordered=source.Where(column=>column.Deterministic is not null&&!IsCodePointOrder(column,database)).Select(static column=>column.Name).ToArray();
            if(ordered.Length>0){
                this.Issue(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"TEXT_ORDER",
                    $"列 {string.Join(", ",ordered)} は、元の DB では言語ごとの順に並びます。取り込んだ後は、文字の番号の順に並びます。等しいかどうかの判定は同じです。");
            }
            var hasIdentity=false;
            return [..source.Select((column,index)=>{
                var result=new ColumnCatalog(column.Number-1,column.Name,types[index],false);
                var sequence=rows.Sequences.FirstOrDefault(item=>item.Table==table.Id&&item.Column==column.Number&&(item.Owner=="i"||item.Id==column.Sequence));
                if(sequence is not null&&(sequence.Owner=="i"||IsNext(defaults[index]))){
                    if(!hasIdentity&&!types[index].IsNullable&&IsPlain(sequence,types[index])){
                        hasIdentity=true;
                        this.identities.Add(sequence.Id);
                        var position=this.Position(sequence);
                        // 開始し直した番号をまだ使っていなければ、そこが次の番号になる。
                        return result with{IsIdentity=true,IdentitySeed=Number(position.Called?sequence.Start:position.Value),IdentityIncrement=Number(sequence.Increment),
                            InitialIdentityValue=position.Called?Number(position.Value):null};
                    }
                    return Next(result,sequence);
                }
                if(defaults[index] is not{} sql){return result;}
                if(IsNext(sql)&&rows.Sequences.FirstOrDefault(item=>item.Id==column.Sequence) is{} shared){return Next(result,shared);}
                if(PostgreSqlTypes.Default(sql,types[index]) is{} value){return result with{DefaultDefinition=value.ToSql(),DefaultExpression=value};}
                this.Issue(CompatibilityObjectKind.Column,table.Schema,table.Name,column.Name,"DEFAULT","既定値を取り込みません。値を省いて行を足すと、結果が元の DB と変わります。元の式: "+sql);
                return result;
            })];

            static bool IsNext(string? sql)=>sql is not null&&sql.StartsWith("nextval('",StringComparison.Ordinal)&&sql.EndsWith("'::regclass)",StringComparison.Ordinal);
            static ColumnCatalog Next(ColumnCatalog column,SequenceRow sequence){
                var value=new SqlServerConstraintExpression(SqlConstraintOperation.NextSequence,SequenceSchema:sequence.Schema,SequenceName:sequence.Name);
                return column with{DefaultDefinition=value.ToSql(),DefaultExpression=value};
            }
        }
        private DatabaseType? Type(ColumnRow column,ref string? defaultValue,out string? reason){
            var type=this.types[column.Type];
            var modifier=column.Modifier;
            var notNull=column.NotNull;
            // 名前を付けた型は、元の型へ直す。
            while(type.Kind=="d"){
                if(type.Checks>0){
                    // 書き出した側が付けた、0から255だけを入れる型。
                    if(type is{Schema:"seamless",Name:"tinyint"}){
                        reason=null;
                        return SqlServerTypeMapper.Map("tinyint",!notNull,1,3,0);
                    }
                    reason="CHECK の付いた型です。条件の読み取りがまだできません。";
                    return null;
                }
                notNull|=type.NotNull;
                defaultValue??=type.Default;
                modifier=type.Modifier;
                type=this.types[type.Base];
            }
            if(type.Schema!="pg_catalog"||type.Kind!="b"){
                reason="PostgreSQL に標準で入っている型ではありません。";
                return null;
            }
            return PostgreSqlTypes.Map(type.Name,modifier,!notNull,out reason);
        }
        // 文字の番号の順に並ぶ照合順序か。
        private static bool IsCodePointOrder(ColumnRow column,DatabaseRow database){
            var (provider,locale)=column.Provider=="d"?(database.Provider,database.Locale):(column.Provider,column.Locale);
            return provider=="b"||provider=="c"&&locale?.Replace("-","",StringComparison.Ordinal).ToUpperInvariant() is "C" or "POSIX" or "C.UTF8";
        }

        // ---- 番号 ----
        private PositionRow Position(SequenceRow sequence)=>positions.Single(position=>position.Id==sequence.Id);
        private static decimal Number(string value)=>decimal.Parse(value,CultureInfo.InvariantCulture);
        // 列の番号と同じ動きになる物。範囲を変えた物や、終わりから始めへ戻る物は、独立した番号のまま使う。
        private static bool IsPlain(SequenceRow sequence,DatabaseType type){
            var limit=type.Kind switch{DatabaseTypeKind.Int16=>(decimal)short.MaxValue,DatabaseTypeKind.Int32=>int.MaxValue,DatabaseTypeKind.Int64=>long.MaxValue,_=>0};
            return limit!=0&&!sequence.Cycle&&(Number(sequence.Increment)>0?Number(sequence.Minimum)==1&&Number(sequence.Maximum)>=limit:Number(sequence.Maximum)==-1&&Number(sequence.Minimum)<=-limit);
        }
        private SqlSequenceDefinition Sequence(SequenceRow sequence){
            var position=this.Position(sequence);
            var next=BigInteger.Parse(position.Value,CultureInfo.InvariantCulture)+BigInteger.Parse(sequence.Increment,CultureInfo.InvariantCulture);
            var exhausted=position.Called&&!sequence.Cycle&&(next>BigInteger.Parse(sequence.Maximum,CultureInfo.InvariantCulture)||next<BigInteger.Parse(sequence.Minimum,CultureInfo.InvariantCulture));
            var (type,precision)=sequence.Type switch{"smallint"=>("smallint",5),"integer"=>("int",10),_=>("bigint",19)};
            return new(sequence.Schema,sequence.Name,new(type,null,(byte)precision,position.Called?sequence.Start:position.Value,sequence.Increment,sequence.Minimum,sequence.Maximum,
                sequence.Cycle,sequence.Cache>1,sequence.Cache>1?(int)long.Min(sequence.Cache,int.MaxValue):null),new(position.Value,position.Called?position.Value:null,exhausted));
        }

        // ---- 制約と索引 ----
        private void Refuse(TableRow table,ConstraintRow constraint,string reason)=>
            this.Issue(CompatibilityObjectKind.Constraint,table.Schema,constraint.Name,null,"CONSTRAINT",$"{table.Name} の制約を取り込みません。{reason} 元の定義: {constraint.Definition}");
        private void ExplainDeferrable(TableRow table,ConstraintRow constraint){
            if(!constraint.Deferrable){return;}
            this.Issue(CompatibilityObjectKind.Constraint,table.Schema,constraint.Name,null,"DEFERRABLE",$"{table.Name} の制約は、確かめを取引の終わりまで遅らせることができます。取り込んだ後は、文ごとに確かめます。");
        }
        private static string Column(TableCatalog table,int number)=>table.Columns.Single(column=>column.Ordinal==number-1).Name;
        private ForeignKeyCatalog[] ForeignKeys(TableRow table,TableCatalog built,Dictionary<long,(TableRow Row,TableCatalog Table)> tables){
            var foreign=new List<ForeignKeyCatalog>();
            foreach(var constraint in rows.Constraints.Where(constraint=>constraint.Table==table.Id&&constraint.Kind=="f")){
                var found=tables.TryGetValue(constraint.Referenced,out var parent);
                var targets=found?constraint.ReferencedColumns.Select(number=>Column(parent.Table,number)).ToArray():[];
                var reason=constraint.Period?"期間の重なりを見る外部キーは、対応する物がありません。"
                    :constraint.Match=="f"&&constraint.Columns.Length>1?"一部だけが NULL の行を断る外部キー(MATCH FULL)は、対応する物がありません。"
                    :constraint.PartialDelete?"一部の列だけを NULL か既定値にする外部キーは、対応する物がありません。"
                    :!found?"参照先の表を取り込まないためです。"
                    :!IsKey(parent.Table,targets)?"参照先の列の、一意の制約か索引を取り込まないためです。":null;
                if(reason is not null){
                    this.Refuse(table,constraint,reason);
                    continue;
                }
                this.ExplainDeferrable(table,constraint);
                foreign.Add(new(constraint.Name,parent.Row.Schema,parent.Row.Name,[..constraint.Columns.Zip(targets,(number,target)=>(Column(built,number),target))],Action(constraint.Delete),Action(constraint.Update)){
                    IsDisabled=!constraint.Enforced,IsNotTrusted=!constraint.Validated
                });
            }
            return [..foreign];

            static string Action(string code)=>code switch{"c"=>"CASCADE","n"=>"SET_NULL","d"=>"SET_DEFAULT",_=>"NO_ACTION"};
            // 参照先の列の組が、主キーか一意の決まりとして残っているか。
            static bool IsKey(TableCatalog parent,string[] columns)=>
                (parent.PrimaryKey is{} primary?new[]{primary.Columns}:[]).Concat(parent.UniqueKeys.Select(static key=>key.Columns))
                    .Concat((parent.AdditionalIndexes??[]).Where(static index=>index.Definition!.IsUnique).Select(static index=>(IReadOnlyList<KeyColumnCatalog>)index.Definition!.Keys))
                    .Any(key=>key.Select(static column=>column.Name).ToHashSet().SetEquals(columns));
        }
        private TableCatalog Table(TableRow table,ColumnCatalog[] columns){
            PrimaryKeyCatalog? primary=null;
            var unique=new List<UniqueKeyCatalog>();
            var secondary=new List<SecondaryIndexCatalog>();
            var additional=new List<SqlAdditionalIndex>();
            if(table.Partitioned){this.Issue(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"PARTITIONS","分割した表は、1つの表として取り込みます。行は全部入ります。分割した先の名前では読めなくなります。");}
            if(table.RowSecurity){this.Issue(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"ROW_SECURITY","行ごとの権限は取り込みません。取り込んだ後は、すべての行が見えます。");}
            foreach(var constraint in rows.Constraints.Where(constraint=>constraint.Table==table.Id&&constraint.Kind!="f")){
                var reason=constraint.Kind switch{
                    "c"=>"条件の読み取りがまだできません。",
                    "x"=>"行どうしの重なりを断る制約は、対応する物がありません。",
                    _ when constraint.Period=>"期間の重なりを見る制約は、対応する物がありません。",
                    "u" when constraint.Fuzzy=>"違う文字を等しいと見なす一意の制約は、同じ決まりにできません。",
                    "u" when !constraint.NullsNotDistinct&&constraint.Columns.Any(number=>Column(number).Type.IsNullable)=>"NULL を何個でも許す一意の制約です。取り込んだ後は NULL も1つしか入らず、行が入らなくなるためです。",
                    _=>null
                };
                if(reason is not null){
                    this.Refuse(table,constraint,reason);
                    continue;
                }
                this.ExplainDeferrable(table,constraint);
                var keys=constraint.Columns.Select(number=>new KeyColumnCatalog(Column(number).Name,false)).ToArray();
                if(constraint.Kind=="p"){primary=new(constraint.Name,keys);}
                else{unique.Add(new(constraint.Name,keys));}
            }
            foreach(var index in rows.Indexes.Where(index=>index.Table==table.Id)){
                var reason=!index.Valid?"作りかけの索引です。":index.Method!="btree"?$"索引の種類 {index.Method} は、対応する物がありません。":index.Filtered?"一部の行だけの索引は、条件の読み取りがまだできません。"
                    :index.Columns.Contains(0)?"式の索引は、式の読み取りがまだできません。"
                    :index.Unique&&index.Fuzzy?"違う文字を等しいと見なす一意の索引は、同じ決まりにできません。"
                    :index.Unique&&!index.NullsNotDistinct&&index.Columns.Take(index.Keys).Any(number=>Column(number).Type.IsNullable)?"NULL を何個でも許す一意の索引です。取り込んだ後は NULL も1つしか入らず、行が入らなくなるためです。":null;
                if(reason is not null){
                    this.Issue(CompatibilityObjectKind.Constraint,table.Schema,index.Name,null,"INDEX",$"{table.Name} の{(index.Unique?"一意の":"")}索引を取り込みません。{reason}");
                    continue;
                }
                // 1ビット目が、降順の印。
                var keys=index.Columns.Take(index.Keys).Select((number,position)=>new KeyColumnCatalog(Column(number).Name,(index.Options[position]&1)!=0)).ToArray();
                var included=index.Columns.Skip(index.Keys).Select(number=>Column(number).Name).ToArray();
                if(!index.Unique&&included.Length==0&&keys is [{IsDescending:false} single]){secondary.Add(new(index.Name,single.Name));}
                else{additional.Add(new(index.Name,null,new(SqlAdditionalIndexKind.Nonclustered,index.Unique,keys,included,new(0,false,false,true,true))));}
            }
            return new(table.Name,columns,primary,unique){SecondaryIndexes=secondary,AdditionalIndexes=additional.Count==0?null:[..additional]};

            ColumnCatalog Column(int number)=>columns.Single(column=>column.Ordinal==number-1);
        }
        private void OtherIssues(){
            foreach(var item in rows.Others){
                var (kind,text)=item.Kind switch{
                    "v"=>(CompatibilityObjectKind.View,"ビューの訳は、まだできません。"),
                    "m"=>(CompatibilityObjectKind.View,"結果を保存するビューは、対応する物がありません。"),
                    "f"=>(CompatibilityObjectKind.Table,"ほかの DB を読む外部表は、取り込みません。"),
                    "procedure"=>(CompatibilityObjectKind.StoredProcedure,"手続きの訳は、まだできません。"),
                    "rows"=>(CompatibilityObjectKind.TableFunction,"関数の訳は、まだできません。"),
                    "function"=>(CompatibilityObjectKind.ScalarFunction,"関数の訳は、まだできません。"),
                    "trigger"=>(CompatibilityObjectKind.Trigger,$"{item.Table} のトリガーは、取り込みません。"),
                    _=>(CompatibilityObjectKind.Trigger,$"{item.Table} の規則(RULE)は、対応する物がありません。")
                };
                this.Issue(kind,item.Schema,item.Name,null,"OBJECT",text);
            }
        }
    }
}
