using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Oracle;

/// <summary>
/// Oracle の目録を読む。表の入れ物は利用者なので、1人の利用者が持つ物を、1つの DB として読む。
/// 同じ値や同じ動きにできない物は、黙って落とさず、理由を <see cref="DatabaseCatalog.ImportIssues"/> に入れる。
/// </summary>
internal static partial class OracleCatalogReader{
    /// <summary>利用者の名前は DB の名前になるので、表は既定のスキーマに置く。</summary>
    internal const string Schema="dbo";
    /// <summary>空の文字列を NULL で持つ列の印。書き出しが列の注釈に書き、取り込みが読む。</summary>
    internal const string EmptyMark="SEAMLESS: NULL IS EMPTY";

    // ---- 読む行 ----
    private sealed record TableRow(string Name,bool Temporary,bool Partitioned,bool External,bool Nested,bool Object,bool Materialized,bool Filtered);
    private sealed record ColumnRow(string Table,string Name,OracleColumnType Type,bool OwnType,bool Nullable,bool Virtual,bool Hidden,bool Identity,bool Marked,string? Default);
    private sealed record IdentityRow(string Table,string Column,string Options,decimal? Next,decimal Increment,bool Cycles);
    private sealed record IndexRow(string Table,string Name,string Kind,bool Unique,string Column,bool Descending,string? Expression);
    private sealed record ConstraintRow(string Table,string Name,string Kind,bool Generated,bool Enabled,bool Validated,bool Deferrable,string? Index,string? Column,
        string? ReferencedOwner,string? ReferencedTable,string? ReferencedColumn,string? DeleteRule,string? Condition);
    private sealed record OtherRow(string Kind,string Name);
    private sealed record ArgumentRow(string Routine,int Position,string? Name,OracleColumnType Type);
    private sealed record CatalogRows(TableRow[] Tables,ILookup<string,ColumnRow> Columns,IdentityRow[] Identities,ILookup<string,IndexRow> Indexes,ILookup<string,ConstraintRow> Constraints,OracleViewRow[] Views,OracleRoutineRow[] Routines,OtherRow[] Others,bool SeesAll);

    private const string TablesQuery="""
        SELECT t.table_name,t.temporary,t.partitioned,t.external,t.nested,(SELECT COUNT(*) FROM all_object_tables o WHERE o.owner=t.owner AND o.table_name=t.table_name),
            (SELECT COUNT(*) FROM all_mviews m WHERE m.owner=t.owner AND m.container_name=t.table_name),(SELECT COUNT(*) FROM dual WHERE t.table_name IN(SELECT p.object_name FROM all_policies p WHERE p.object_owner=:owner AND p.enable='YES'))
        FROM all_all_tables t WHERE t.owner=:owner AND t.dropped='NO' AND t.secondary='N' AND (t.iot_type IS NULL OR t.iot_type='IOT') ORDER BY t.table_name
        """;
    // 注釈を列ごとに探す形は、1列に 0.1 秒かかる。
    private const string ColumnsQuery="""
        SELECT c.table_name,c.column_name,c.data_type,c.data_length,c.data_precision,c.data_scale,c.char_length,c.char_used,c.collation,c.data_type_owner,c.nullable,c.virtual_column,c.hidden_column,c.identity_column,m.comments,c.data_default
        FROM all_tab_cols c LEFT JOIN all_col_comments m ON m.owner=c.owner AND m.table_name=c.table_name AND m.column_name=c.column_name AND m.comments IS NOT NULL
        WHERE c.owner=:owner AND c.user_generated='YES' ORDER BY c.table_name,c.column_id,c.internal_column_id
        """;
    private const string IdentitiesQuery="""
        SELECT i.table_name,i.column_name,i.identity_options,s.last_number,s.increment_by,s.cycle_flag
        FROM all_tab_identity_cols i LEFT JOIN all_sequences s ON s.sequence_owner=i.owner AND s.sequence_name=i.sequence_name WHERE i.owner=:owner
        """;
    private const string IndexesQuery="""
        SELECT i.table_name,i.index_name,i.index_type,i.uniqueness,c.column_name,c.descend,e.column_expression
        FROM all_indexes i JOIN all_ind_columns c ON c.index_owner=i.owner AND c.index_name=i.index_name
            LEFT JOIN all_ind_expressions e ON e.index_owner=c.index_owner AND e.index_name=c.index_name AND e.column_position=c.column_position
        WHERE i.owner=:owner AND i.table_owner=i.owner ORDER BY i.table_name,i.index_name,c.column_position
        """;
    private const string ConstraintsQuery="""
        SELECT c.table_name,c.constraint_name,c.constraint_type,c.generated,c.status,c.validated,c.deferrable,c.index_name,k.column_name,c.r_owner,p.table_name,q.column_name,c.delete_rule,c.search_condition
        FROM all_constraints c LEFT JOIN all_cons_columns k ON k.owner=c.owner AND k.constraint_name=c.constraint_name AND k.table_name=c.table_name
            LEFT JOIN all_constraints p ON c.constraint_type='R' AND p.owner=c.r_owner AND p.constraint_name=c.r_constraint_name
            LEFT JOIN all_cons_columns q ON q.owner=p.owner AND q.constraint_name=p.constraint_name AND q.position=k.position
        WHERE c.owner=:owner ORDER BY c.table_name,c.constraint_name,k.position
        """;
    private const string ViewsQuery="""
        SELECT v.view_name,v.view_type_owner,CASE WHEN v.view_name IN(SELECT p.object_name FROM all_policies p WHERE p.object_owner=:owner AND p.enable='YES') THEN 1 ELSE 0 END,v.text FROM all_views v WHERE v.owner=:owner ORDER BY v.view_name
        """;
    private const string RoutinesQuery="""
        SELECT s.name,s.type,(SELECT MAX(p.nls_length_semantics) FROM all_plsql_object_settings p WHERE p.owner=s.owner AND p.name=s.name AND p.type=s.type),s.text
        FROM all_source s WHERE s.owner=:owner AND s.type IN('FUNCTION','PROCEDURE') ORDER BY s.name,s.type,s.line
        """;
    // 位置 0 が、戻り値である。
    private const string ArgumentsQuery="""
        SELECT a.object_name,a.position,a.argument_name,a.data_type,a.pls_type,a.data_length,a.data_precision,a.data_scale,a.char_length,a.char_used
        FROM all_arguments a WHERE a.owner=:owner AND a.package_name IS NULL AND a.data_level=0 AND a.data_type IS NOT NULL ORDER BY a.object_name,a.position
        """;
    private const string OthersQuery="""
        SELECT o.object_type,o.object_name FROM all_objects o WHERE o.owner=:owner AND o.generated='N' AND o.secondary='N'
            AND o.object_type IN('MATERIALIZED VIEW','PACKAGE','TRIGGER','SEQUENCE','SYNONYM','TYPE') ORDER BY o.object_type,o.object_name
        """;
    // ほかの利用者の物は、権限のある物だけが目録に見える。
    private const string SeesAllQuery="SELECT CASE WHEN USER=:owner THEN 1 ELSE (SELECT COUNT(*) FROM session_privs WHERE privilege IN('SELECT ANY TABLE','READ ANY TABLE')) END FROM dual";

    /// <summary>1人の利用者が持つ物の目録を読む。</summary>
    /// <param name="connection">開いた接続。</param>
    /// <param name="create">接続から命令を作る。引数を名前で渡し、LONG と LOB を行と一緒に最後まで受け取る設定にした物を返す。</param>
    /// <param name="owner">表の持ち主の利用者。</param>
    /// <param name="token">中止の合図。</param>
    /// <remarks>この本体は、Oracle の接続の部品の型を使わない。使うと、利用者の DB の依存をたどる検査が、部品の任意の依存(Azure 用など)まで求めて止まる。</remarks>
    internal static async Task<DatabaseCatalog> ReadAsync(DbConnection connection,Func<DbConnection,DbCommand> create,string owner,CancellationToken token=default){
        // 使う目録の列は、19c にそろっている。
        if(!int.TryParse(connection.ServerVersion.Split('.')[0],NumberStyles.None,CultureInfo.InvariantCulture,out var version)||version<19){throw new NotSupportedException($"Oracle 19c より前の版からは取り込めません。接続先の版は {connection.ServerVersion} です。");}
        var letters=(await Rows("SELECT parameter,value FROM nls_database_parameters WHERE parameter IN('NLS_CHARACTERSET','NLS_NCHAR_CHARACTERSET') AND :owner IS NOT NULL",static row=>(Name:row.GetString(0),Value:row.GetString(1))).ConfigureAwait(false))
            .ToDictionary(static row=>row.Name,static row=>row.Value);
        // ほかの文字コードでは、文字の順と、Unicode に無い文字の扱いを、実物で確かめていない。
        if(letters["NLS_CHARACTERSET"]!="AL32UTF8"||letters["NLS_NCHAR_CHARACTERSET"]!="AL16UTF16"){
            throw new NotSupportedException($"文字コードが {letters["NLS_CHARACTERSET"]}(国際文字は {letters["NLS_NCHAR_CHARACTERSET"]})の Oracle からは、まだ取り込めません。取り込めるのは AL32UTF8(国際文字は AL16UTF16)だけです。");
        }
        if((await Rows("SELECT username FROM all_users WHERE username=:owner",static row=>row.GetString(0)).ConfigureAwait(false)).Length==0){throw new InvalidDataException($"利用者 {owner} が見つかりません。大文字と小文字も、作ったときのとおりに書いてください。");}
        var tables=await Rows(TablesQuery,static row=>new TableRow(row.GetString(0),Yes(row,1),Yes(row,2),Yes(row,3),Yes(row,4),row.GetDecimal(5)>0,row.GetDecimal(6)>0,row.GetDecimal(7)>0)).ConfigureAwait(false);
        var columns=await Rows(ColumnsQuery,static row=>new ColumnRow(row.GetString(0),row.GetString(1),
            new(Text(row,2)??"",Number(row,3)??0,Number(row,4),Number(row,5),Number(row,6)??0,Text(row,7)=="B",Text(row,8)),!row.IsDBNull(9),Yes(row,10),Yes(row,11),Yes(row,12),Yes(row,13),Text(row,14)==EmptyMark&&(Text(row,2) is "CHAR" or "NCHAR" or "VARCHAR2" or "NVARCHAR2" or "CLOB" or "NCLOB" or "RAW" or "BLOB"),Text(row,15))).ConfigureAwait(false);
        // 番号を自動で付ける列は、桁が書いてなくても整数だけが入る。手で入れた小数は、行を読む前に見つけて止める。
        columns=[..columns.Select(static column=>column is{Identity:true,Type:{Name:"NUMBER",Precision:null}}?column with{Type=column.Type with{Scale=0}}:column)];
        var identities=await Rows(IdentitiesQuery,static row=>new IdentityRow(row.GetString(0),row.GetString(1),Text(row,2)??"",row.IsDBNull(3)?null:row.GetDecimal(3),row.IsDBNull(4)?1:row.GetDecimal(4),Yes(row,5))).ConfigureAwait(false);
        var indexes=await Rows(IndexesQuery,static row=>new IndexRow(row.GetString(0),row.GetString(1),row.GetString(2),row.GetString(3)=="UNIQUE",row.GetString(4),row.GetString(5)=="DESC",Text(row,6))).ConfigureAwait(false);
        var constraints=await Rows(ConstraintsQuery,static row=>new ConstraintRow(row.GetString(0),row.GetString(1),row.GetString(2),row.GetString(3)=="GENERATED NAME",row.GetString(4)=="ENABLED",Text(row,5)=="VALIDATED",Text(row,6)=="DEFERRABLE",
            Text(row,7),Text(row,8),Text(row,9),Text(row,10),Text(row,11),Text(row,12),Text(row,13))).ConfigureAwait(false);
        var views=await Rows(ViewsQuery,static row=>new OracleViewRow(row.GetString(0),Text(row,3),!row.IsDBNull(1),row.GetDecimal(2)>0)).ConfigureAwait(false);
        var arguments=(await Rows(ArgumentsQuery,static row=>new ArgumentRow(row.GetString(0),(int)row.GetDecimal(1),Text(row,2),ArgumentType(row))).ConfigureAwait(false)).ToLookup(static argument=>argument.Routine);
        var routines=(await Rows(RoutinesQuery,static row=>(Name:row.GetString(0),IsProcedure:row.GetString(1)=="PROCEDURE",Bytes:Text(row,2)!="CHAR",Text:Text(row,3))).ConfigureAwait(false)).GroupBy(static line=>line.Name)
            .Select(group=>new OracleRoutineRow(group.Key,group.First().IsProcedure,string.Concat(group.Select(static line=>line.Text)),group.First().Bytes,[..arguments[group.Key].Where(static argument=>argument.Position>0).Select(static argument=>new OracleArgument(argument.Name!,argument.Type))],
                arguments[group.Key].Where(static argument=>argument.Position==0).Select(static argument=>(OracleColumnType?)argument.Type).FirstOrDefault())).ToArray();
        var others=await Rows(OthersQuery,static row=>new OtherRow(row.GetString(0),row.GetString(1))).ConfigureAwait(false);
        var seesAll=(await Rows(SeesAllQuery,static row=>row.GetDecimal(0)>0).ConfigureAwait(false))[0];
        return new Builder(owner,new(tables,columns.ToLookup(static column=>column.Table),identities,indexes.ToLookup(static index=>index.Table),constraints.ToLookup(static constraint=>constraint.Table),views,routines,others,seesAll)).Build();

        async Task<T[]> Rows<T>(string sql,Func<DbDataReader,T> read){
            await using var command=create(connection);
            command.CommandText=sql;
            command.CommandTimeout=0;
            Bind(command,owner);
            await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var rows=new List<T>();
            while(await reader.ReadAsync(token).ConfigureAwait(false)){rows.Add(read(reader));}
            return [..rows];
        }
        // PL/SQL だけの型と、桁を書かない整数の型は、宣言に書いた名前から決める。
        static OracleColumnType ArgumentType(DbDataReader row)=>(Text(row,3),Text(row,4)) switch{
            ("BINARY_INTEGER",var name)=>new(name is "PLS_INTEGER" or "BINARY_INTEGER"?"PLS_INTEGER":name??"BINARY_INTEGER"),
            ("NUMBER",not(null or "NUMBER")) when row.IsDBNull(7)=>new("NUMBER",22,Scale:0),
            ("PL/SQL BOOLEAN",_)=>new("BOOLEAN"),
            ("TIMESTAMP",_)=>new($"TIMESTAMP({(Number(row,7)??6).ToString(CultureInfo.InvariantCulture)})"),
            (var type,_)=>new(type!,Number(row,5)??0,Number(row,6),Number(row,7),Number(row,8)??0,Text(row,9)=="B")
        };
        static string? Text(DbDataReader row,int index)=>row.IsDBNull(index)?null:row.GetString(index);
        static int? Number(DbDataReader row,int index)=>row.IsDBNull(index)?null:(int)row.GetDecimal(index);
        static bool Yes(DbDataReader row,int index)=>Text(row,index)?.Trim() is "Y" or "YES";
    }

    internal static void Bind(DbCommand command,string owner){
        var parameter=command.CreateParameter();
        parameter.ParameterName="owner";
        parameter.Value=owner;
        command.Parameters.Add(parameter);
    }

    [GeneratedRegex("\\A\"[^\"]+\"\\z",RegexOptions.CultureInvariant)]private static partial Regex Name();
    [GeneratedRegex("\\A\\s*\"?(?<name>[^\"]+?)\"?\\s+IS\\s+NOT\\s+NULL\\s*\\z",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase)]private static partial Regex Required();
    [GeneratedRegex("START WITH: (?<number>-?[0-9]+)",RegexOptions.CultureInvariant)]private static partial Regex Start();

    private sealed class Builder(string owner,CatalogRows rows){
        private readonly List<CompatibilityIssue> issues=[];
        private readonly Dictionary<string,TableCatalog> built=new(StringComparer.Ordinal);

        internal DatabaseCatalog Build(){
            if(!rows.SeesAll){this.Issue(CompatibilityObjectKind.Table,owner,null,"VISIBLE","つないだ利用者に見える物だけを取り込みます。権限の無い表は、ここにも出ません。全部を取り込むには、持ち主としてつなぐか、SELECT ANY TABLE の権限のある利用者でつないでください。");}
            var names=rows.Tables.ToLookup(static table=>table.Name,StringComparer.OrdinalIgnoreCase);
            foreach(var table in rows.Tables){
                // 中に入った表は、持ち主の表の列として見える。
                if(table.Nested){continue;}
                var reason=names[table.Name].Count()>1?"大文字と小文字だけが違う名前の表が、ほかにあります。"
                    :table.Temporary?"接続ごとに中身が違う、一時表です。"
                    :table.External?"行が、DB の外のファイルにあります。"
                    :table.Object?"利用者が作った型の行を持つ表です。"
                    :table.Materialized?"問い合わせの結果をためておく表(マテリアライズドビュー)です。"
                    :table.Filtered?"利用者によって見える行が変わる決まりが付いています。行が黙って減るのを防ぐためです。":null;
                if(reason is not null){this.Refuse(table.Name,reason);}
                else if(this.Columns(table.Name) is{} columns){this.built.Add(table.Name,this.Table(table,columns));}
            }
            // 外部キーは、参照先に残った一意の決まりを見てから決める。
            var tables=this.built.Values.Select(table=>table with{ForeignKeys=this.ForeignKeys(table)}).ToArray();
            var definitions=new OracleDefinitionReader(owner,this.Relation,this.ViewColumns,rows.Views,rows.Routines,rows.Tables.Where(static table=>!table.Nested).Select(static table=>table.Name).Concat(rows.Views.Select(static view=>view.Name)),
                (kind,name,code,text)=>this.Issue(kind,name,null,code,text));
            var (views,routines)=(definitions.Views(),definitions.Routines());
            this.OtherIssues();
            return new(owner,tables.Length+views.Length+routines.Length==0?[]:[new SchemaCatalog(Schema,tables,views,routines)],"Ordinal"){SqlOrigin=new(owner,SqlDialect.Oracle),ImportIssues=this.issues};
        }
        // ビューが読む表。
        private OracleRelation? Relation(string name)=>this.built.GetValueOrDefault(name) is{} table?new(name,this.Source(name),false){
            Keys=[..table.AdditionalIndexes?.Where(static index=>index.Definition is{IsUnique:true}).Select(static index=>index.Definition!.Keys.Select(static key=>key.Name).ToArray())??[],..table.PrimaryKey is{} primary?(string[][])[[..primary.Columns.Select(static key=>key.Name)]]:[]]
        }:null;
        private OracleColumn[] Source(string table)=>[..rows.Columns[table].Select((column,index)=>{
            var source=new OracleColumn(column.Name,column.Type,column.Nullable,column.Marked){Hidden=column.Hidden};
            // 検査の制約は、表を作っている途中で読む。
            if(!this.built.TryGetValue(table,out var catalog)){return source;}
            var made=catalog.Columns[index];
            var filled=made.DefaultExpression is not null;
            return source with{Automatic=made.IsIdentity,Filled=filled,Unfilled=!made.IsIdentity&&(column.Identity||!filled&&OracleTypes.HasDefault(column.Default))};
        })];
        private (string Name,OracleColumnType Type)[]? ViewColumns(string name)=>rows.Columns[name].Any(static column=>column.OwnType)?null:[..rows.Columns[name].Select(static column=>(column.Name,column.Type))];
        private void Issue(CompatibilityObjectKind kind,string name,string? column,string code,string text)=>this.issues.Add(new(kind,Schema,name,column,"ORACLE_"+code,text,[]));
        private void Refuse(string table,string reason)=>this.Issue(CompatibilityObjectKind.Table,table,null,"TABLE","この表は取り込みません。"+reason);
        // 当てはまる列があれば、表ごとに1回だけ知らせる。
        private void Explain(string table,IEnumerable<ColumnRow> columns,string code,string text){
            var names=string.Join(", ",columns.Select(static column=>$"{column.Name} ({column.Type})"));
            if(names.Length!=0){this.Issue(CompatibilityObjectKind.Table,table,null,code,$"列 {names} は、{text}");}
        }

        // ---- 列 ----
        private ColumnCatalog[]? Columns(string table){
            var source=rows.Columns[table].ToArray();
            var reasons=new List<string>();
            var wide=new List<ColumnRow>();
            var types=new DatabaseType[source.Length];
            foreach(var group in source.GroupBy(static column=>column.Name,StringComparer.OrdinalIgnoreCase).Where(static group=>group.Count()>1)){reasons.Add("大文字と小文字だけが違う名前の列があります。 "+string.Join(", ",group.Select(static column=>column.Name)));}
            for(var index=0;index<source.Length;index++){
                var column=source[index];
                string? reason="利用者が作った型です。";
                if(!column.OwnType&&OracleTypes.Map(column.Type,column.Nullable&&!column.Marked,out reason,out var wider) is{} type){
                    // 文字の長さは、C# の列に [MaxLength] で残す。
                    types[index]=type is{Kind:DatabaseTypeKind.String,MaximumLength:>0}?type with{DeclaresLength=true}:type;
                    if(wider){wide.Add(column);}
                }else{reasons.Add($"列 {column.Name} ({column.Type}): {reason}");}
                if(column.Virtual){reasons.Add($"列 {column.Name}: 計算列です。元の DB と同じ型で計算する決まりを、まだ作れません。");}
            }
            // 1つでも読めない列があれば、列だけを落とさず、表ごと外す。
            if(reasons.Count>0){
                this.Refuse(table,string.Join(" ",reasons));
                return null;
            }
            this.Explain(table,wide,"WIDER","取り込んだ後は、元の DB が断る値も入ります(桁の多い数、長い文字など)。今ある値は変わりません。");
            this.Explain(table,source.Where(static column=>OracleTypes.IsOverwide(column.Type)),"NUMBER_DIGITS","C# の decimal(28桁)で持ちます。桁を書かない NUMBER は、整数19桁、小数19桁までです。入りきらない値が1つでもあれば、取り込みを止めます。取り込んだ後は、その範囲を超える値は入りません。");
            this.Explain(table,source.Where(static column=>column.Marked),"EMPTY","NULL を空の文字列として取り込みます。書き出しが付けた印があるためです。");
            this.Explain(table,source.Where(static column=>column.Hidden),"INVISIBLE","元の DB では SELECT * に出ません。取り込んだ後は出ます。");
            return [..source.Select((column,index)=>{
                var result=new ColumnCatalog(index,column.Name,types[index],false);
                if(column.Identity){return this.Identity(table,result);}
                if(!OracleTypes.HasDefault(column.Default)){return result;}
                if(OracleTypes.Default(column.Default!,types[index]) is{} value){return result with{DefaultDefinition=value.ToSql(),DefaultExpression=value};}
                this.Issue(CompatibilityObjectKind.Column,table,column.Name,"DEFAULT","既定値を取り込みません。値を省いて行を足すと、結果が元の DB と変わります。元の値: "+column.Default!.Trim());
                return result;
            })];
        }
        private ColumnCatalog Identity(string table,ColumnCatalog column){
            var identity=rows.Identities.Single(item=>item.Table==table&&item.Column==column.Name);
            var reason=column.Type is not({Kind:DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64} or{Kind:DatabaseTypeKind.Decimal,Scale:0})?"整数でない列には付けられません。"
                :identity.Next is null||!Start().IsMatch(identity.Options)?"今の番号を読めません。":identity.Cycles?"最後まで使うと始めに戻る番号は、対応する物がありません。":null;
            if(reason is not null){
                this.Issue(CompatibilityObjectKind.Column,table,column.Name,"IDENTITY","番号を自動で付ける決まりを取り込みません。"+reason);
                return column;
            }
            var seed=decimal.Parse(Start().Match(identity.Options).Groups["number"].Value,CultureInfo.InvariantCulture);
            // 目録にあるのは、まだメモリーにも用意していない次の番号。用意しただけの番号は飛ばすので、同じ番号をもう1度使うことは無い。
            return column with{IsIdentity=true,IdentitySeed=seed,IdentityIncrement=identity.Increment,InitialIdentityValue=identity.Next==seed?null:identity.Next-identity.Increment};
        }

        // ---- 制約と索引 ----
        private TableCatalog Table(TableRow table,ColumnCatalog[] columns){
            PrimaryKeyCatalog? primary=null;
            var secondary=new List<SecondaryIndexCatalog>();
            var additional=new List<SqlAdditionalIndex>();
            if(table.Partitioned){this.Issue(CompatibilityObjectKind.Table,table.Name,null,"PARTITIONS","分割した表は、1つの表として取り込みます。行は全部入ります。");}
            var checks=new List<CheckConstraintCatalog>();
            var used=new HashSet<string>(StringComparer.Ordinal);
            foreach(var group in rows.Constraints[table.Name].Where(static constraint=>constraint.Kind is "P" or "U").GroupBy(static constraint=>constraint.Name)){
                var parts=group.ToArray();
                var first=parts[0];
                if(first.Index is{} index){used.Add(index);}
                var kind=first.Kind=="P"?"主キー":"一意の決まり";
                var reason=!first.Enabled?"元の DB で止めてあるためです。":!first.Validated?"今ある行を確かめていないためです。重なった行があると、取り込めなくなります。":first.Kind=="U"?Loose(parts.Select(static part=>part.Column!)):null;
                if(reason is not null){
                    this.Issue(CompatibilityObjectKind.Constraint,group.Key,null,"CONSTRAINT",$"{table.Name} の{kind}を取り込みません。{reason}");
                    continue;
                }
                this.Deferred(table.Name,first);
                var keys=parts.Select(static part=>new KeyColumnCatalog(part.Column!,false)).ToArray();
                if(first.Kind=="P"){primary=new(group.Key,keys){IsSystemNamed=first.Generated};}
                else{additional.Add(Unique(group.Key,true,keys));}
            }
            foreach(var group in rows.Indexes[table.Name].GroupBy(static index=>index.Name)){
                // 主キーと一意の決まりのための索引。
                if(used.Contains(group.Key)){continue;}
                var parts=group.ToArray();
                var unique=parts[0].Unique;
                // 降順の列は、式の索引として見える。式は、囲んだ列の名前だけになる。
                var keys=parts.Select(part=>part.Expression is null?new KeyColumnCatalog(part.Column,part.Descending)
                    :part.Descending&&Name().IsMatch(part.Expression)&&columns.Any(column=>column.Name==part.Expression[1..^1])?new KeyColumnCatalog(part.Expression[1..^1],true):null).ToArray();
                var reason=parts[0].Kind is not("NORMAL" or "NORMAL/REV" or "FUNCTION-BASED NORMAL")?$"索引の種類 {parts[0].Kind} は、対応する物がありません。"
                    :keys.Any(static key=>key is null)?"式の索引は、対応する物がありません。":unique?Loose(keys.Select(static key=>key!.Name)):null;
                if(reason is not null){
                    this.Issue(CompatibilityObjectKind.Constraint,group.Key,null,"INDEX",$"{table.Name} の{(unique?"一意の索引":"索引")}を取り込みません。{reason}");
                    continue;
                }
                if(!unique&&keys is [{IsDescending:false} single]){secondary.Add(new(group.Key,single.Name));}
                else{additional.Add(Unique(group.Key,unique,keys!));}
            }
            foreach(var constraint in rows.Constraints[table.Name].Where(static constraint=>constraint.Kind is not("P" or "U" or "R")).DistinctBy(static constraint=>constraint.Name)){
                // NULL を許さない決まりも、検査の制約として見える。列の型に、もう入っている。
                if(constraint.Kind=="C"&&Required().Match(constraint.Condition??"") is{Success:true} required&&columns.FirstOrDefault(column=>column.Name.Equals(required.Groups["name"].Value,StringComparison.OrdinalIgnoreCase)) is{} column){
                    if(column.Type.IsNullable){this.Issue(CompatibilityObjectKind.Constraint,constraint.Name,null,"CONSTRAINT",$"{table.Name} の、列 {column.Name} に NULL を許さない決まりを取り込みません。元の DB で止めてあるか、今ある行を確かめていないためです。");}
                    continue;
                }
                try{
                    if(constraint is not{Kind:"C",Condition:{} condition}){throw new NotSupportedException("条件の分からない決まりです。");}
                    if(new OracleRules(columns,this.Source(table.Name)).Check(condition) is not{} rule){continue;}
                    this.Deferred(table.Name,constraint);
                    checks.Add(new(constraint.Name,rule.ToSql(),!constraint.Enabled){IsSystemNamed=constraint.Generated,IsNotTrusted=!constraint.Validated,Expression=rule});
                }catch(NotSupportedException error){
                    this.Issue(CompatibilityObjectKind.Constraint,constraint.Name,null,"CONSTRAINT",$"{table.Name} の検査の制約を取り込みません。{error.Message} 取り込んだ後は、この決まりに合わない行も入ります。元の条件: {constraint.Condition}");
                }
            }
            return new(table.Name,columns,primary,checkConstraints:checks){SecondaryIndexes=secondary,AdditionalIndexes=additional.Count==0?null:[..additional]};

            static SqlAdditionalIndex Unique(string name,bool unique,KeyColumnCatalog[] keys)=>new(name,null,new(SqlAdditionalIndexKind.Nonclustered,unique,keys,[],new(0,false,false,true,true)));
            // 全部の列が NULL の行は、Oracle では何行でも入る。1つでも NULL でない列があれば、NULL も同じ値として重なりを調べる。
            string? Loose(IEnumerable<string> keys)=>keys.All(key=>columns.Single(column=>column.Name==key).Type.IsNullable)?"全部の列が NULL の行を、何行でも許すためです。取り込んだ後は1行しか入らず、行が入らなくなります。":null;
        }
        private void Deferred(string table,ConstraintRow constraint){
            if(constraint.Deferrable){this.Issue(CompatibilityObjectKind.Constraint,constraint.Name,null,"DEFERRABLE",$"{table} の、確かめるのを取引の終わりまで延ばせる決まりです。取り込んだ後は、1文ごとに確かめます。");}
        }
        private ForeignKeyCatalog[] ForeignKeys(TableCatalog table){
            var foreign=new List<ForeignKeyCatalog>();
            foreach(var group in rows.Constraints[table.Name].Where(static constraint=>constraint.Kind=="R").GroupBy(static constraint=>constraint.Name)){
                var parts=group.ToArray();
                var first=parts[0];
                var reason=first.ReferencedOwner!=owner?$"参照先が、別の利用者 {first.ReferencedOwner} の表です。"
                    :first.ReferencedTable is null||!this.built.TryGetValue(first.ReferencedTable,out var parent)?"参照先の表を取り込まないためです。"
                    :!IsKey(parent,parts.Select(static part=>part.ReferencedColumn!))?"参照先の列に、取り込む一意の決まりが無いためです。":null;
                if(reason is not null){
                    this.Issue(CompatibilityObjectKind.Constraint,group.Key,null,"CONSTRAINT",$"{table.Name} から {first.ReferencedTable??"見えない表"} への外部キーを取り込みません。{reason}");
                    continue;
                }
                this.Deferred(table.Name,first);
                foreign.Add(new(group.Key,Schema,first.ReferencedTable!,[..parts.Select(static part=>(part.Column!,part.ReferencedColumn!))],first.DeleteRule switch{"CASCADE"=>"CASCADE","SET NULL"=>"SET_NULL",_=>"NO_ACTION"},"NO_ACTION"){
                    IsSystemNamed=first.Generated,IsDisabled=!first.Enabled,IsNotTrusted=!first.Validated
                });
            }
            return [..foreign];

            static bool IsKey(TableCatalog parent,IEnumerable<string> columns)=>
                (parent.PrimaryKey is{} primary?new[]{primary.Columns}:[]).Concat((parent.AdditionalIndexes??[]).Where(static index=>index.Definition!.IsUnique).Select(static index=>(IReadOnlyList<KeyColumnCatalog>)index.Definition!.Keys))
                    .Any(key=>key.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal).SetEquals(columns));
        }
        private void OtherIssues(){
            foreach(var item in rows.Others){
                var (kind,text)=item.Kind switch{
                    "MATERIALIZED VIEW"=>(CompatibilityObjectKind.View,"問い合わせの結果をためておく表(マテリアライズドビュー)は、取り込みません。"),
                    "TRIGGER"=>(CompatibilityObjectKind.Trigger,"トリガーは、まだ取り込みません。"),
                    "SEQUENCE"=>(CompatibilityObjectKind.StoredProcedure,"表とは別に作った番号(SEQUENCE)は、まだ取り込みません。"),
                    "SYNONYM"=>(CompatibilityObjectKind.StoredProcedure,"別の名前(SYNONYM)は、取り込みません。"),
                    "TYPE"=>(CompatibilityObjectKind.StoredProcedure,"利用者が作った型は、取り込みません。"),
                    _=>(CompatibilityObjectKind.StoredProcedure,"パッケージは、まだ取り込みません。")
                };
                this.Issue(kind,item.Name,null,"OBJECT",text);
            }
        }
    }
}
