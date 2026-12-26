using System.Text.Json;
using System.Text.RegularExpressions;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.MySql;

/// <summary>
/// MySQL の目録を読む。目録は JSON の文字として受け取るので、接続の部品を選ばない。
/// 同じ値や同じ動きにできない物は、黙って落とさず、理由を <see cref="DatabaseCatalog.ImportIssues"/> に入れる。
/// </summary>
internal static partial class MySqlCatalogReader{
    /// <summary>MySQL にスキーマは無いので、既定のスキーマに置く。書き手は、このスキーマの名前を付けずに書くので、書き戻すと元の名前になる。</summary>
    internal const string Schema="dbo";
    /// <summary>1つの値を読む。SHOW CREATE は、名前の後ろにある定義を返す。</summary>
    internal static async Task<string> ReadTextAsync(global::System.Data.Common.DbCommand command,CancellationToken cancellationToken=default){
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var column=0;
        while(column<reader.FieldCount&&!reader.GetName(column).StartsWith("Create ",StringComparison.Ordinal)){column++;}
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)?reader.GetString(column<reader.FieldCount?column:0):throw new InvalidDataException("目録の行がありません。");
    }
    /// <summary>接続したら、最初に流す設定。取引の中だけでなく、接続を閉じるまで効く。</summary>
    internal static readonly string[] Settings=[
        "SET NAMES utf8mb4",
        "SET SESSION sql_mode='',time_zone='+00:00',transaction_isolation='REPEATABLE-READ',autocommit=1,completion_type=0,"
            // 行の数や時間の上限があると、行が黙って減ったり、途中で切れたりする。
            +"sql_select_limit=18446744073709551615,sql_big_selects=1,max_execution_time=0,net_write_timeout=86400,"
            // 前に数えた値ではなく、今の行の数と次の番号を返させる。
            +"information_schema_stats_expiry=0"
    ];
    private static string List(string columns,string from){
        var fields=columns.Split(',',StringSplitOptions.TrimEntries).Select(static column=>column.Split(' ') is [var source,var alias]?"'"+alias+"',"+source:throw new FormatException(column));
        // JSON が長すぎると、エラーではなく NULL になる。行が無いのと区別できるように、行の数も返す。
        return "SELECT COALESCE(CAST(JSON_OBJECT('Count',COUNT(*),'Rows',JSON_ARRAYAGG(JSON_OBJECT("+string.Join(",",fields)+"))) AS CHAR),'{\"Count\":-1}') FROM "+from;
    }
    private const string DatabaseQuery="SELECT CAST(JSON_OBJECT('Name',DATABASE(),'Version',VERSION(),'Collation',@@collation_database,"
        +"'Increment',@@GLOBAL.auto_increment_increment,'Offset',@@GLOBAL.auto_increment_offset,'DivisionDigits',@@GLOBAL.div_precision_increment,'Case',@@lower_case_table_names) AS CHAR)";
    private static readonly string TablesQuery=List("t.TABLE_NAME Name,t.ENGINE Engine,t.AUTO_INCREMENT Next,t.CREATE_OPTIONS Options",
        "information_schema.TABLES t WHERE t.TABLE_SCHEMA=DATABASE() AND t.TABLE_TYPE='BASE TABLE'");
    private static readonly string ColumnsQuery=List("c.TABLE_NAME Table,c.ORDINAL_POSITION Number,c.COLUMN_NAME Name,c.DATA_TYPE Type,c.COLUMN_TYPE Declared,c.IS_NULLABLE Nullable,c.COLUMN_DEFAULT Default,"
        +"c.CHARACTER_MAXIMUM_LENGTH Length,c.NUMERIC_PRECISION Precision,c.NUMERIC_SCALE Scale,c.DATETIME_PRECISION Digits,c.CHARACTER_SET_NAME CharacterSet,c.COLLATION_NAME Collation,c.EXTRA Extra,c.GENERATION_EXPRESSION Formula",
        "information_schema.COLUMNS c WHERE c.TABLE_SCHEMA=DATABASE()");
    private static readonly string IndexesQuery=List("s.TABLE_NAME Table,s.INDEX_NAME Name,s.NON_UNIQUE NonUnique,s.SEQ_IN_INDEX Position,s.COLUMN_NAME Column,s.COLLATION Direction,s.SUB_PART Prefix,s.INDEX_TYPE Method",
        "information_schema.STATISTICS s WHERE s.TABLE_SCHEMA=DATABASE()");
    private static readonly string ForeignKeysQuery=List("k.TABLE_NAME Table,k.CONSTRAINT_NAME Name,k.ORDINAL_POSITION Position,k.COLUMN_NAME Column,k.REFERENCED_TABLE_SCHEMA ReferencedSchema,"
        +"k.REFERENCED_TABLE_NAME ReferencedTable,k.REFERENCED_COLUMN_NAME ReferencedColumn,r.DELETE_RULE Delete,r.UPDATE_RULE Update",
        "information_schema.KEY_COLUMN_USAGE k JOIN information_schema.REFERENTIAL_CONSTRAINTS r ON r.CONSTRAINT_SCHEMA=k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME=k.CONSTRAINT_NAME AND r.TABLE_NAME=k.TABLE_NAME "
        +"WHERE k.TABLE_SCHEMA=DATABASE() AND k.REFERENCED_TABLE_NAME IS NOT NULL");
    private static readonly string ChecksQuery=List("t.TABLE_NAME Table,t.CONSTRAINT_NAME Name,c.CHECK_CLAUSE Definition,t.ENFORCED Enforced",
        "information_schema.TABLE_CONSTRAINTS t JOIN information_schema.CHECK_CONSTRAINTS c ON c.CONSTRAINT_SCHEMA=t.CONSTRAINT_SCHEMA AND c.CONSTRAINT_NAME=t.CONSTRAINT_NAME "
        +"WHERE t.TABLE_SCHEMA=DATABASE() AND t.CONSTRAINT_TYPE='CHECK'");
    private static readonly string ViewsQuery=List("v.TABLE_NAME Name,v.VIEW_DEFINITION Definition,v.COLLATION_CONNECTION Connection","information_schema.VIEWS v WHERE v.TABLE_SCHEMA=DATABASE()");
    private static readonly string RoutinesQuery=List("r.ROUTINE_NAME Name,r.ROUTINE_TYPE Kind,r.ROUTINE_DEFINITION Definition,r.SQL_MODE Mode,r.COLLATION_CONNECTION Connection,r.DATABASE_COLLATION Database,r.EXTERNAL_LANGUAGE Language",
        "information_schema.ROUTINES r WHERE r.ROUTINE_SCHEMA=DATABASE()");
    private static readonly string ParametersQuery=List("p.SPECIFIC_NAME Routine,p.ROUTINE_TYPE Kind,p.ORDINAL_POSITION Position,p.PARAMETER_MODE Mode,p.PARAMETER_NAME Name,p.DATA_TYPE Type,p.DTD_IDENTIFIER Declared,"
        +"p.CHARACTER_MAXIMUM_LENGTH Length,p.NUMERIC_PRECISION Precision,p.NUMERIC_SCALE Scale,p.DATETIME_PRECISION Digits,p.COLLATION_NAME Collation",
        "information_schema.PARAMETERS p WHERE p.SPECIFIC_SCHEMA=DATABASE()");
    private static readonly string OthersQuery=List("o.k Kind,o.n Name,o.t Table","""
        (SELECT 'TRIGGER' AS k,TRIGGER_NAME AS n,EVENT_OBJECT_TABLE AS t FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE()
        UNION ALL SELECT 'EVENT',EVENT_NAME,NULL FROM information_schema.EVENTS WHERE EVENT_SCHEMA=DATABASE()) o
        """);

    // ---- 読んだ行 ----
    private sealed record DatabaseRow(string? Name,string Version,string Collation,decimal Increment,decimal Offset,int DivisionDigits,int Case){
        internal bool IgnoresCase=>this.Case!=0;
    }
    private sealed record Listed<T>(int Count,T[]? Rows);
    private sealed record TableRow(string Name,string? Engine,decimal? Next,string? Options);
    private sealed record ColumnRow(string Table,int Number,string Name,string Type,string Declared,string Nullable,string? Default,long? Length,int? Precision,int? Scale,int? Digits,string? CharacterSet,string? Collation,string Extra,string? Formula){
        internal MySqlColumnType ColumnType=>new(this.Type,this.Declared,this.Length,this.Precision,this.Scale,this.Digits,this.Collation);
        internal bool IsComputed=>this.Has("VIRTUAL GENERATED")||this.Has("STORED GENERATED");
        internal bool Has(string word)=>this.Extra.Contains(word,StringComparison.OrdinalIgnoreCase);
    }
    private sealed record IndexRow(string Table,string Name,int NonUnique,int Position,string? Column,string? Direction,long? Prefix,string Method);
    private sealed record ForeignKeyRow(string Table,string Name,int Position,string Column,string ReferencedSchema,string ReferencedTable,string ReferencedColumn,string Delete,string Update);
    private sealed record CheckRow(string Table,string Name,string Definition,string Enforced);
    private sealed record OtherRow(string Kind,string Name,string? Table);
    private sealed record CatalogRows(TableRow[] Tables,ILookup<string,ColumnRow> Columns,ILookup<string,IndexRow> Indexes,ILookup<string,ForeignKeyRow> ForeignKeys,ILookup<string,CheckRow> Checks,
        MySqlViewRow[] Views,MySqlRoutineRow[] Routines,ILookup<(string,string),MySqlParameterRow> Parameters,OtherRow[] Others);

    // サーバーが作り直す前書き(作った人、名前、引数、返す型、性質)。この後ろが、書かれたままの本文になる。
    [GeneratedRegex("""
        \ACREATE\ (?:DEFINER=`(?:[^`]|``)*`@`(?:[^`]|``)*`\ )?(?:PROCEDURE|FUNCTION)\ `(?:[^`]|``)*`
        \((?:[^()'"`#/-]|'(?:[^'\\]|\\.|'')*'|"(?:[^"\\]|\\.|"")*"|`(?:[^`]|``)*`|\#[^\n]*|--\s[^\n]*|/\*.*?\*/|[/-]|\((?:[^()'"]|'(?:[^'\\]|\\.|'')*'|"(?:[^"\\]|\\.|"")*")*\))*\)
        (?:\ RETURNS\ [^\n]*)?\n
        (?:[ ]{4}(?:NO\ SQL|CONTAINS\ SQL|READS\ SQL\ DATA|MODIFIES\ SQL\ DATA|DETERMINISTIC|SQL\ SECURITY\ INVOKER|COMMENT\ '(?:[^'\\]|\\.|'')*')\n)*
        """,RegexOptions.IgnorePatternWhitespace|RegexOptions.Singleline|RegexOptions.CultureInvariant)]private static partial Regex Head();

    /// <summary>接続先の DB の目録を読む。query は、<see cref="Settings"/> を流した接続で SQL を実行し、1行1列の文字を返す。</summary>
    internal static async Task<DatabaseCatalog> ReadAsync(Func<string,CancellationToken,Task<string>> query,CancellationToken cancellationToken=default){
        var database=JsonSerializer.Deserialize<DatabaseRow>(await query(DatabaseQuery,cancellationToken).ConfigureAwait(false))!;
        if(database.Name is null){throw new InvalidOperationException("取り込む DB を選んでから接続してください。");}
        if(database.Version.Contains("MariaDB",StringComparison.OrdinalIgnoreCase)){throw new NotSupportedException("MariaDB からは取り込めません。MySQL とは、目録と照合順序が違います。");}
        // 使う目録の表と式は、8.0.17 でそろった。
        if(!Version.TryParse(database.Version.Split('-')[0],out var version)||version<new Version(8,0,17)){throw new NotSupportedException($"MySQL 8.0.17 より前の版からは取り込めません。接続先の版は {database.Version} です。");}
        var tables=await Rows<TableRow>(TablesQuery).ConfigureAwait(false);
        var columns=await Rows<ColumnRow>(ColumnsQuery).ConfigureAwait(false);
        var indexes=await Rows<IndexRow>(IndexesQuery).ConfigureAwait(false);
        var foreignKeys=await Rows<ForeignKeyRow>(ForeignKeysQuery).ConfigureAwait(false);
        var checks=await Rows<CheckRow>(ChecksQuery).ConfigureAwait(false);
        var views=await Rows<MySqlViewRow>(ViewsQuery).ConfigureAwait(false);
        var routines=await Rows<MySqlRoutineRow>(RoutinesQuery).ConfigureAwait(false);
        var parameters=await Rows<MySqlParameterRow>(ParametersQuery).ConfigureAwait(false);
        var others=await Rows<OtherRow>(OthersQuery).ConfigureAwait(false);
        // 目録の表は、絵文字などの4バイトの文字を ? に変えて返す。元の文字は SHOW CREATE から読む。
        for(var index=0;index<views.Length;index++){
            if(views[index].Definition is{} text&&text.Contains('?',StringComparison.Ordinal)){views[index]=views[index] with{Definition=await Restored(text,"VIEW",views[index].Name).ConfigureAwait(false)};}
        }
        for(var index=0;index<routines.Length;index++){
            // 手続きと関数の目録は、文字の中の '' や \\ をほどいて返すので、別の文字に読めてしまう。書かれたままの本文は SHOW CREATE だけにある。
            if(routines[index].Definition is not null){
                var created=await Show(routines[index].Kind,routines[index].Name).ConfigureAwait(false);
                routines[index]=routines[index] with{Definition=Head().Match(created) is{Success:true} head?created[head.Length..]:created};
            }
        }
        for(var index=0;index<columns.Length;index++){
            if(columns[index].Default is{} text&&text.Contains('?',StringComparison.Ordinal)&&tables.Any(table=>table.Name==columns[index].Table)){columns[index]=columns[index] with{Default=await Given(columns[index]).ConfigureAwait(false)};}
        }
        return new Builder(database,new([..tables.OrderBy(static table=>table.Name,StringComparer.Ordinal)],columns.OrderBy(static column=>column.Number).ToLookup(static column=>column.Table),
            indexes.OrderBy(static index=>index.Name,StringComparer.Ordinal).ThenBy(static index=>index.Position).ToLookup(static index=>index.Table),
            foreignKeys.OrderBy(static key=>key.Name,StringComparer.Ordinal).ThenBy(static key=>key.Position).ToLookup(static key=>key.Table),checks.OrderBy(static check=>check.Name,StringComparer.Ordinal).ToLookup(static check=>check.Table),
            [..views.OrderBy(static view=>view.Name,StringComparer.Ordinal)],[..routines.OrderBy(static routine=>routine.Name,StringComparer.Ordinal)],parameters.ToLookup(static parameter=>(parameter.Routine,parameter.Kind)),
            [..others.OrderBy(static item=>item.Kind,StringComparer.Ordinal).ThenBy(static item=>item.Name,StringComparer.Ordinal)])).Build();

        Task<string> Show(string kind,string name)=>query($"SHOW CREATE {kind} `{name.Replace("`","``",StringComparison.Ordinal)}`",cancellationToken);
        // 定義は SHOW CREATE の後ろにあり、? か4バイトの文字が、同じ順に同じ数だけ並ぶ。
        async Task<string> Restored(string text,string kind,string name){
            var source=(await Show(kind,name).ConfigureAwait(false)).EnumerateRunes().Where(static rune=>rune.Value is '?' or >0xFFFF).ToArray();
            var next=source.Length-text.Count(static character=>character=='?');
            return string.Concat(text.Select(character=>character=='?'?source[next++].ToString():character.ToString()));
        }
        // 4バイトの文字を含む既定値は、SHOW CREATE では16進で書かれる。
        async Task<string> Given(ColumnRow column){
            var start="  `"+column.Name.Replace("`","``",StringComparison.Ordinal)+"` ";
            var line=(await Show("TABLE",column.Table).ConfigureAwait(false)).Split('\n').FirstOrDefault(line=>line.StartsWith(start,StringComparison.Ordinal))??"";
            const string mark=" DEFAULT 0x";
            var at=line.IndexOf(mark,StringComparison.Ordinal);
            return at<0?column.Default!:global::System.Text.Encoding.UTF8.GetString(Convert.FromHexString(line[(at+mark.Length)..].Split(' ',',')[0]));
        }
        async Task<T[]> Rows<T>(string sql){
            var list=JsonSerializer.Deserialize<Listed<T>>(await query(sql,cancellationToken).ConfigureAwait(false))!;
            return (list.Rows?.Length??0)==list.Count?list.Rows??[]:throw new InvalidDataException("目録の全部を読めませんでした。サーバーの max_allowed_packet を大きくしてください。");
        }
    }

    private sealed class Builder(DatabaseRow database,CatalogRows rows){
        private readonly List<CompatibilityIssue> issues=[];
        private readonly Dictionary<string,TableCatalog> built=new(StringComparer.Ordinal);

        internal DatabaseCatalog Build(){
            var names=rows.Tables.ToLookup(static table=>table.Name,StringComparer.OrdinalIgnoreCase);
            var definitions=new MySqlDefinitionReader(database.Name!,database.Collation,database.DivisionDigits,this.Relation,name=>[..rows.Columns[name].Select(static column=>(column.Name,column.ColumnType))],
                rows.Views,rows.Routines,rows.Parameters,rows.Tables.Select(static table=>table.Name),(kind,name,code,text)=>this.Issue(kind,name,null,code,text));
            foreach(var table in rows.Tables){
                if(names[table.Name].Count()>1){this.Refuse(table,"大文字と小文字だけが違う名前の表が、ほかにあります。");}
                else if(table.Engine!="InnoDB"){this.Refuse(table,$"保存の種類 {table.Engine??"(不明)"} は、ほかの表と同じ時点の行を読めません。");}
                else if(this.Columns(table) is{} columns){this.built.Add(table.Name,this.Table(table,columns,definitions));}
            }
            // 外部キーは、参照先に残った一意の決まりを見てから決める。
            var tables=this.built.Values.Select(table=>table with{ForeignKeys=this.ForeignKeys(table,this.built)}).ToArray();
            var views=definitions.Views();
            var routines=definitions.Routines();
            this.OtherIssues();
            return new(database.Name!,tables.Length+views.Length+routines.Length==0?[]:[new SchemaCatalog(Schema,tables,views,routines)],MySqlTypes.Collation(database.Collation)??"Ordinal"){
                SqlOrigin=new(database.Name!,SqlDialect.MySql),
                ImportIssues=this.issues
            };
        }
        // 表の名前の大文字と小文字は、サーバーの設定によって区別される。定義の中の名前は、保存された形のまま書かれている。
        private MySqlRelation? Relation(string name){
            if(!this.built.TryGetValue(name,out var table)){
                if(!database.IgnoresCase||this.built.Values.FirstOrDefault(item=>item.Name.Equals(name,StringComparison.OrdinalIgnoreCase)) is not{} found){return null;}
                table=found;
            }
            var source=rows.Columns[table.Name].ToArray();
            return new(table.Name,[..source.Select(static column=>(column.Name,column.ColumnType))],[..(table.PrimaryKey?.Columns??[]).Select(static column=>column.Name)],new HashSet<string>()){
                Identity=table.Columns.FirstOrDefault(static column=>column.IsIdentity)?.Name,
                Unfilled=table.Columns.Zip(source).Where(static pair=>pair.Second.Has("DEFAULT_GENERATED")||pair.Second.Default is not null&&pair.First.DefaultDefinition is null).Select(static pair=>pair.First.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
                Touched=source.Where(static column=>column.Has("on update")).Select(static column=>column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
                Computed=table.Columns.Where(static column=>column.ComputedDefinition is not null).Select(static column=>column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
                Incoming=[..rows.Tables.SelectMany(child=>rows.ForeignKeys[child.Name].Where(key=>key.ReferencedTable==table.Name).GroupBy(static key=>key.Name).Select(group=>(child.Name,group.Select(static key=>key.ReferencedColumn).ToArray())))]
            };
        }
        private void Issue(CompatibilityObjectKind kind,string name,string? column,string code,string text,CompatibilityWorkaround? workaround=null)=>
            this.issues.Add(new(kind,Schema,name,column,"MYSQL_"+code,text,workaround is null?[]:[workaround]));
        private void Refuse(TableRow table,string reason,CompatibilityWorkaround? workaround=null)=>this.Issue(CompatibilityObjectKind.Table,table.Name,null,"TABLE","この表は取り込みません。"+reason,workaround);
        // 当てはまる列があれば、表ごとに1回だけ知らせる。
        private void Explain(TableRow table,IEnumerable<ColumnRow> columns,string code,string text){
            var names=string.Join(", ",columns.Select(static column=>$"{column.Name} ({column.Declared})"));
            if(names.Length!=0){this.Issue(CompatibilityObjectKind.Table,table.Name,null,code,$"列 {names} は、{text}");}
        }

        // ---- 列 ----
        // 元の DB の照合順序を変えてから取り込む方法。
        private static CompatibilityWorkaround Convertible(TableRow table,ColumnRow[] source,List<ColumnRow> unmatched){
            string[] nearest=[..unmatched.Select(static column=>MySqlTypes.Nearest(column.Collation!)).Distinct()];
            // 表の全部の文字の列を1度に変える文なので、変えなくてよい列があるときは書かない。
            var whole=nearest.Length==1&&source.Count(static column=>column.Collation is not null)==unmatched.Count;
            var draft=whole?$"ALTER TABLE `{table.Name.Replace("`","``",StringComparison.Ordinal)}` CONVERT TO CHARACTER SET utf8mb4 COLLATE {nearest[0]};":null;
            return new("ConvertCollation",$"取り込むには、元の DB の写しを作り、列 {string.Join("、",unmatched.Select(static column=>column.Name))} の照合順序を {string.Join(" か ",nearest)} に変えてから、もう一度取り込んでください。"
                +"変えると、同じとみなす文字が変わります。検索の結果と、値の重なりを断る決まり(主キーなど)を確かめてください。"
                +(draft is null?"":" 変える SQL: "+draft),draft);
        }
        private ColumnCatalog[]? Columns(TableRow table){
            const string rare="等しいかどうかの判定は、Unicode 9 より後に足された文字など、ごくまれな文字を除いて同じです。";
            var source=rows.Columns[table.Name].ToArray();
            var reasons=new List<string>();
            var wide=new List<ColumnRow>();
            var unmatched=new List<ColumnRow>();
            var types=new DatabaseType[source.Length];
            for(var index=0;index<source.Length;index++){
                var column=source[index];
                if(MySqlTypes.Map(column.ColumnType,column.Nullable=="YES",out var reason,out var wider) is{} type){types[index]=type;}
                else if(column.Collation is{} collation&&reason==MySqlTypes.Unmatched(collation)){unmatched.Add(column);}
                else{reasons.Add($"列 {column.Name} ({column.Declared}): {reason}");}
                if(wider){wide.Add(column);}
            }
            // 1つでも読めない列があれば、列だけを落とさず、表ごと外す。
            if(reasons.Count+unmatched.Count>0){
                // ほかの理由が無いときだけ、直せば取り込めると言える。
                var workaround=reasons.Count==0?Convertible(table,source,unmatched):null;
                foreach(var group in unmatched.GroupBy(static column=>column.Collation!)){reasons.Add($"列 {string.Join("、",group.Select(static column=>column.Name))} は、"+MySqlTypes.Unmatched(group.Key));}
                this.Refuse(table,string.Join(" ",reasons),workaround);
                return null;
            }
            // 計算列の式が読めないときも、表ごと外す。値だけを普通の列へ入れると、後の変更で式と合わなくなる。
            var computed=new Dictionary<string,ColumnCatalog>(StringComparer.Ordinal);
            var (overflowing,missing)=(new List<ColumnRow>(),new List<ColumnRow>());
            if(source.Any(static column=>column.IsComputed)){
                var rules=new MySqlRules([..source.Select((column,index)=>(new ColumnCatalog(column.Number-1,column.Name,types[index],false,ComputedDefinition:column.IsComputed?"":null),column.ColumnType))]);
                foreach(var (column,type) in source.Zip(types).Where(static pair=>pair.First.IsComputed)){
                    var formula=MySqlDefinitionReader.Shown(column.Formula!);
                    try{
                        if(rows.Indexes[table.Name].Any(index=>index.Name=="PRIMARY"&&index.Column==column.Name)){throw new NotSupportedException("主キーの列です。取り込んだ後は、計算列を主キーにできません。");}
                        computed.Add(column.Name,rules.Computed(new(column.Number-1,column.Name,type,false),column.ColumnType,MySqlDefinitionReader.Written(column.Formula!),column.Has("STORED GENERATED"),out var mayOverflow));
                        if(mayOverflow){overflowing.Add(column);}
                        if(computed[column.Name].Type.IsNullable&&!type.IsNullable){missing.Add(column);}
                    }catch(NotSupportedException error){reasons.Add($"計算列 {column.Name} の式を変換できません。{error.Message} 元の式: {formula}");}
                }
                if(reasons.Count>0){
                    this.Refuse(table,string.Join(" ",reasons));
                    return null;
                }
            }
            this.Explain(table,overflowing,"COMPUTED_RANGE","計算列です。答えが列の型に入らない大きさになる行を、元の DB は断ります。取り込んだ後は、断らずに書き込めることがあります。今ある行の答えは同じです。");
            this.Explain(table,missing,"COMPUTED_NULL","NOT NULL と書いた計算列です。答えが NULL になる行を、元の DB は断ります。取り込んだ後は、断らずに書き込めます。今ある行の答えは同じです。");
            this.Explain(table,wide,"WIDER","取り込んだ後は、元の DB が断る値も入ります(負の数、範囲の外の数、長い文字など)。今ある値は変わりません。");
            this.Explain(table,source.Where(static column=>column.Type=="char"),"CHAR_SPACES","書き込んだ文字の後ろの空白を、元の DB では消します。取り込んだ後は、そのまま残します。今ある値は変わりません。");
            this.Explain(table,source.Where(static column=>column.Collation is "utf8mb4_0900_ai_ci" or "utf8mb4_0900_as_ci" or "utf8mb4_0900_as_cs"),"TEXT_ORDER",
                "並べ替えると、一部の漢字の順が変わります。元の DB は文字の番号の順、取り込んだ後は部首と画数の順です。かなと英数字の順は同じです。"+rare);
            this.Explain(table,source.Where(static column=>column.Collation=="utf8mb4_ja_0900_as_cs"),"TEXT_ORDER","並べ替えると、Shift_JIS に無い一部の漢字の順が変わります。"+rare);
            this.Explain(table,source.Where(static column=>column.Type!="binary"&&column.Collation?.EndsWith("_bin",StringComparison.Ordinal)==true&&!Unicode(column.CharacterSet!)),"TEXT_ORDER",
                "元の DB では、文字コードの順に並びます。取り込んだ後は、Unicode の順に並びます。等しいかどうかの判定は同じです。");
            this.Explain(table,source.Where(static column=>column.Has("on update")),"ON_UPDATE","行を書き換えると、元の DB では今の時刻に変わります。取り込んだ後は、変わりません。");
            this.Explain(table,source.Where(static column=>column.Has("INVISIBLE")),"INVISIBLE","元の DB では SELECT * に出ません。取り込んだ後は出ます。");
            // 文字をつなぐ計算列が読む列は、長さを C# に残す。残さないと、つないだ長さが決まらず、MySQL へ書き戻せない。
            var measured=computed.Values.SelectMany(static column=>column.ComputedExpression?.Arguments??[]).Select(static argument=>argument.Column).ToHashSet(StringComparer.Ordinal);
            return [..source.Select((column,index)=>{
                if(computed.TryGetValue(column.Name,out var formula)){return formula;}
                var type=types[index];
                if(type.MaximumLength<=4000&&measured.Contains(column.Name)){type=type with{DeclaresLength=true};}
                var result=new ColumnCatalog(column.Number-1,column.Name,type,false);
                if(column.Has("auto_increment")){return this.Identity(table,result);}
                if(column.Default is not{} text){return result;}
                if(!column.Has("DEFAULT_GENERATED")&&MySqlTypes.Default(text,types[index]) is{} value){return result with{DefaultDefinition=value.ToSql(),DefaultExpression=value};}
                this.Issue(CompatibilityObjectKind.Column,table.Name,column.Name,"DEFAULT","既定値を取り込みません。値を省いて行を足すと、結果が元の DB と変わります。元の値: "+text);
                return result;
            })];

            static bool Unicode(string name)=>name.StartsWith("utf",StringComparison.Ordinal)||name is "ascii" or "ucs2";
        }
        private ColumnCatalog Identity(TableRow table,ColumnCatalog column){
            if(column.Type.Kind is not(DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal)){
                this.Issue(CompatibilityObjectKind.Column,table.Name,column.Name,"IDENTITY","番号を自動で付ける決まりを取り込みません。整数でない列には付けられません。");
                return column;
            }
            // 番号は、サーバー全体の設定の、始めの数と増える数で決まる。始めの数の方が大きいときは、始めの数は使われない。
            var seed=database.Offset>database.Increment?1:database.Offset;
            var steps=Math.Max(0,Math.Ceiling(((table.Next??1)-seed)/database.Increment));
            return column with{IsIdentity=true,IdentitySeed=seed,IdentityIncrement=database.Increment,InitialIdentityValue=steps==0?null:seed+(steps-1)*database.Increment};
        }

        // ---- 制約と索引 ----
        private TableCatalog Table(TableRow table,ColumnCatalog[] columns,MySqlDefinitionReader definitions){
            PrimaryKeyCatalog? primary=null;
            var secondary=new List<SecondaryIndexCatalog>();
            var additional=new List<SqlAdditionalIndex>();
            if(table.Options?.Contains("partitioned",StringComparison.Ordinal)==true){this.Issue(CompatibilityObjectKind.Table,table.Name,null,"PARTITIONS","分割した表は、1つの表として取り込みます。行は全部入ります。");}
            foreach(var group in rows.Indexes[table.Name].GroupBy(static index=>index.Name)){
                var parts=group.ToArray();
                var unique=parts[0].NonUnique==0;
                var reason=parts[0].Method!="BTREE"?$"索引の種類 {parts[0].Method} は、対応する物がありません。"
                    :parts.Any(static part=>part.Column is null)?"式の索引は、対応する物がありません。"
                    :parts.Any(static part=>part.Prefix is not null)?"文字やバイト列の先頭だけの索引は、対応する物がありません。"
                    :unique&&parts.Any(part=>columns.Single(column=>column.Name==part.Column).Type.IsNullable)?"NULL を何個でも許す一意の索引です。取り込んだ後は NULL も1つしか入らず、行が入らなくなるためです。":null;
                if(reason is not null){
                    this.Issue(CompatibilityObjectKind.Constraint,group.Key,null,"INDEX",$"{table.Name} の{(group.Key=="PRIMARY"?"主キー":unique?"一意の索引":"索引")}を取り込みません。{reason}");
                    continue;
                }
                var keys=parts.Select(static part=>new KeyColumnCatalog(part.Column!,part.Direction=="D")).ToArray();
                // 主キーの名前は、どの表でも PRIMARY である。ほかの製品では、名前が重なる。
                if(group.Key=="PRIMARY"){primary=new("PK_"+table.Name,keys){IsSystemNamed=true};}
                else if(!unique&&keys is [{IsDescending:false} single]){secondary.Add(new(group.Key,single.Name));}
                else{additional.Add(new(group.Key,null,new(SqlAdditionalIndexKind.Nonclustered,unique,keys,[],new(0,false,false,true,true))));}
            }
            var checks=new List<CheckConstraintCatalog>();
            foreach(var check in rows.Checks[table.Name]){
                if(definitions.Check(table.Name,check.Name,check.Definition,check.Enforced=="YES",out var reason) is{} constraint){
                    checks.Add(constraint);
                    if(reason is not null){this.Issue(CompatibilityObjectKind.Constraint,check.Name,null,"CHECK_TEXT",$"{table.Name} の制約は、{reason}");}
                }
                else{this.Issue(CompatibilityObjectKind.Constraint,check.Name,null,"CONSTRAINT",$"{table.Name} の制約を取り込みません。{reason} 元の条件: {MySqlDefinitionReader.Shown(check.Definition)}");}
            }
            return new(table.Name,columns,primary,checkConstraints:checks){SecondaryIndexes=secondary,AdditionalIndexes=additional.Count==0?null:[..additional]};
        }
        private ForeignKeyCatalog[] ForeignKeys(TableCatalog table,Dictionary<string,TableCatalog> tables){
            var foreign=new List<ForeignKeyCatalog>();
            foreach(var group in rows.ForeignKeys[table.Name].GroupBy(static key=>key.Name)){
                var parts=group.ToArray();
                var first=parts[0];
                var reason=first.ReferencedSchema!=database.Name?$"参照先が、別の DB の {first.ReferencedSchema}.{first.ReferencedTable} です。"
                    :!tables.TryGetValue(first.ReferencedTable,out var parent)?"参照先の表を取り込まないためです。"
                    :!IsKey(parent,parts.Select(static part=>part.ReferencedColumn))?"参照先の列に、取り込む一意の決まりが無いためです。":null;
                if(reason is not null){
                    this.Issue(CompatibilityObjectKind.Constraint,group.Key,null,"CONSTRAINT",$"{table.Name} から {first.ReferencedTable} への外部キーを取り込みません。{reason}");
                    continue;
                }
                foreign.Add(new(group.Key,Schema,first.ReferencedTable,[..parts.Select(static part=>(part.Column,part.ReferencedColumn))],Action(first.Delete),Action(first.Update)));
            }
            return [..foreign];

            static string Action(string rule)=>rule switch{"CASCADE"=>"CASCADE","SET NULL"=>"SET_NULL","SET DEFAULT"=>"SET_DEFAULT",_=>"NO_ACTION"};
            static bool IsKey(TableCatalog parent,IEnumerable<string> columns)=>
                (parent.PrimaryKey is{} primary?new[]{primary.Columns}:[]).Concat((parent.AdditionalIndexes??[]).Where(static index=>index.Definition!.IsUnique).Select(static index=>(IReadOnlyList<KeyColumnCatalog>)index.Definition!.Keys))
                    .Any(key=>key.Select(static column=>column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(columns));
        }
        private void OtherIssues(){
            foreach(var item in rows.Others){
                var (kind,text)=item.Kind switch{
                    "TRIGGER"=>(CompatibilityObjectKind.Trigger,$"{item.Table} のトリガーは、取り込みません。"),
                    _=>(CompatibilityObjectKind.Trigger,"決まった時刻に動く処理(EVENT)は、取り込みません。")
                };
                this.Issue(kind,item.Name,null,"OBJECT",text);
            }
        }
    }
}
