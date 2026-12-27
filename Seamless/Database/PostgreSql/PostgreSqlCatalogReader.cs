using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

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
        // 既定値などの日時の定数を、年月日の順の書き方で返させる。
        "SET DateStyle='ISO, YMD'",
        "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY"
    ];
    private const string Readable="p.prokind IN('f','p') AND p.prolang IN(SELECT oid FROM pg_language WHERE lanname IN('sql','plpgsql'))";
    // スキーマの付いていない名前を、元の DB がどの順に探すか。設定を戻してから、いまあるスキーマの順を聞く。
    private const string PathQuery="SELECT CASE WHEN set_config('search_path',(SELECT reset_val FROM pg_settings WHERE name='search_path'),true) IS NOT NULL THEN array_to_json(current_schemas(false))::text END";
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
            FROM {Relations} AND c.relkind IN('r','p','v') AND NOT c.relispartition JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                LEFT JOIN pg_attrdef d ON d.adrelid=c.oid AND d.adnum=a.attnum LEFT JOIN pg_collation o ON o.oid=a.attcollation ORDER BY c.oid,a.attnum
            """)
        +",'Types',"+List("""
            SELECT t.oid::bigint AS "Id",n.nspname AS "Schema",t.typname AS "Name",t.typtype AS "Kind",t.typbasetype::bigint AS "Base",t.typtypmod AS "Modifier",t.typnotnull AS "NotNull",
                pg_get_expr(t.typdefaultbin,0) AS "Default",(SELECT COALESCE(json_agg(json_build_object('Name',k.conname,'Expression',pg_get_expr(k.conbin,0),'Definition',pg_get_constraintdef(k.oid),'Validated',k.convalidated) ORDER BY k.conname COLLATE "C"),'[]') FROM pg_constraint k WHERE k.contypid=t.oid AND k.contype='c') AS "Checks"
            FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace WHERE t.typtype='d' OR t.oid IN(SELECT a.atttypid FROM pg_attribute a) OR t.oid IN(SELECT b.typbasetype FROM pg_type b)
            """)
        +",'Constraints',"+List($"""
            SELECT c.oid::bigint AS "Table",k.conname AS "Name",k.contype AS "Kind",k.condeferrable AS "Deferrable",k.convalidated AS "Validated",COALESCE(to_jsonb(k)->>'conenforced','true')='true' AS "Enforced",
                COALESCE(to_jsonb(k)->>'conperiod','false')='true' AS "Period",COALESCE(x.indnullsnotdistinct,false) AS "NullsNotDistinct",
                k.confrelid::bigint AS "Referenced",k.confmatchtype AS "Match",k.confdeltype AS "Delete",k.confupdtype AS "Update",COALESCE(cardinality(k.confdelsetcols),0)>0 AS "PartialDelete",
                COALESCE(k.conkey::integer[],ARRAY[]::integer[]) AS "Columns",COALESCE(k.confkey::integer[],ARRAY[]::integer[]) AS "ReferencedColumns",pg_get_constraintdef(k.oid) AS "Definition",COALESCE(pg_get_expr(k.conbin,k.conrelid),'') AS "Expression",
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
        +",'Views',"+List($"""
            SELECT c.oid::bigint AS "Id",n.nspname AS "Schema",c.relname AS "Name",pg_get_viewdef(c.oid,false) AS "Definition",
                ARRAY(SELECT DISTINCT m.nspname||'.'||r.relname FROM pg_rewrite w JOIN pg_depend d ON d.classid='pg_rewrite'::regclass AND d.objid=w.oid AND d.refclassid='pg_class'::regclass
                    JOIN pg_class r ON r.oid=d.refobjid AND r.oid<>c.oid JOIN pg_namespace m ON m.oid=r.relnamespace WHERE w.ev_class=c.oid ORDER BY 1) AS "Dependencies"
            FROM {Relations} AND c.relkind='v' ORDER BY n.nspname COLLATE "C",c.relname COLLATE "C"
            """)
        +",'Functions',"+List($"""
            SELECT n.nspname AS "Schema",p.proname AS "Name",p.proretset AS "Rows",p.prokind='p' AS "Procedure",pg_get_functiondef(p.oid) AS "Definition",p.prosqlbody IS NULL AS "Unresolved",COALESCE(p.prosrc,'') AS "Body",
                p.prorettype::bigint AS "Type",format_type(p.prorettype,NULL) AS "Display",COALESCE(t.typrelid,0)::bigint AS "Relation",p.provariadic<>0 AS "Variadic",p.pronargdefaults AS "Defaults",
                COALESCE(p.proallargtypes,p.proargtypes::oid[])::bigint[] AS "Types",ARRAY(SELECT format_type(i,NULL) FROM unnest(COALESCE(p.proallargtypes,p.proargtypes::oid[])) WITH ORDINALITY AS a(i,o) ORDER BY o) AS "Displays",
                COALESCE(p.proargmodes::text[],ARRAY[]::text[]) AS "Modes",COALESCE(p.proargnames,ARRAY[]::text[]) AS "Names"
            FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace AND {Mine} AND {NotFromExtension("pg_proc","p.oid")} LEFT JOIN pg_type t ON t.oid=p.prorettype
            WHERE {Readable} ORDER BY n.nspname COLLATE "C",p.proname COLLATE "C",p.oid
            """)
        +",'Others',"+List($"""
            SELECT c.relkind::text AS "Kind",n.nspname AS "Schema",c.relname AS "Name",NULL::name AS "Table" FROM {Relations} AND c.relkind IN('m','f')
            UNION ALL SELECT CASE WHEN p.prokind='p' THEN 'procedure' WHEN p.proretset THEN 'rows' ELSE 'function' END,n.nspname,p.proname,NULL
                FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace AND {Mine} AND {NotFromExtension("pg_proc","p.oid")} AND NOT({Readable})
            UNION ALL SELECT 'trigger',n.nspname,t.tgname,c.relname FROM {Tables} JOIN pg_trigger t ON t.tgrelid=c.oid AND NOT t.tgisinternal
            UNION ALL SELECT 'rule',n.nspname,r.rulename,c.relname FROM {Tables} JOIN pg_rewrite r ON r.ev_class=c.oid ORDER BY 1,2,3,4
            """)
        +")::text";
    // 次の番号は、番号を作る物そのものを読まないと分からない。開始し直した後にまだ使っていない番号も、これで分かる。
    private static string PositionQuery(IEnumerable<SequenceRow> sequences)=>"SELECT json_agg(row_to_json(item))::text FROM ("
        +string.Join(" UNION ALL ",sequences.Select(static sequence=>FormattableString.Invariant($"SELECT {sequence.Id}::bigint AS \"Id\",last_value::text AS \"Value\",is_called AS \"Called\" FROM {Quote(sequence.Schema)}.{Quote(sequence.Name)}")))+") AS item";
    private static string Quote(string name)=>"\""+name.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";

    // ---- 読んだ行 ----
    private sealed record CatalogRows(DatabaseRow[] Database,TableRow[] Tables,ColumnRow[] Columns,TypeRow[] Types,ConstraintRow[] Constraints,IndexRow[] Indexes,SequenceRow[] Sequences,ViewRow[] Views,FunctionRow[] Functions,OtherRow[] Others);
    private sealed record DatabaseRow(string Name,int Version,string Encoding,string Provider,string? Locale);
    private sealed record TableRow(long Id,string Schema,string Name,bool Partitioned,bool RowSecurity,bool Inherited);
    private sealed record ColumnRow(long Table,int Number,string Name,long Type,int Modifier,string Display,bool NotNull,string Identity,string Generated,string? Default,long? Sequence,string? Provider,bool? Deterministic,string? Locale);
    private sealed record TypeRow(long Id,string Schema,string Name,string Kind,long Base,int Modifier,bool NotNull,string? Default,TypeCheckRow[] Checks);
    private sealed record TypeCheckRow(string Name,string Expression,string Definition,bool Validated);
    private sealed record ConstraintRow(long Table,string Name,string Kind,bool Deferrable,bool Validated,bool Enforced,bool Period,bool NullsNotDistinct,long Referenced,string Match,string Delete,string Update,
        bool PartialDelete,int[] Columns,int[] ReferencedColumns,string Definition,string Expression,bool Fuzzy);
    private sealed record IndexRow(long Table,string Name,string Method,bool Unique,bool NullsNotDistinct,bool Valid,bool Filtered,int Keys,int[] Columns,int[] Options,bool Fuzzy);
    private sealed record SequenceRow(long Id,string Schema,string Name,string Type,string Start,string Increment,string Minimum,string Maximum,long Cache,bool Cycle,long? Table,int? Column,string? Owner);
    private sealed record ViewRow(long Id,string Schema,string Name,string Definition,string[] Dependencies);
    private sealed record FunctionRow(string Schema,string Name,bool Rows,bool Procedure,string Definition,bool Unresolved,string Body,long Type,string Display,long Relation,bool Variadic,int Defaults,
        long[] Types,string[] Displays,string[] Modes,string[] Names);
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
        string[] path=[];
        if(rows.Functions.Any(static function=>function.Unresolved)){
            path=JsonSerializer.Deserialize<string[]>(await query(PathQuery,cancellationToken).ConfigureAwait(false))!;
            await query("SELECT set_config('search_path','pg_catalog',true)",cancellationToken).ConfigureAwait(false);
        }
        return new Builder(rows,positions,path).Build(database);
    }

    private sealed class Builder(CatalogRows rows,PositionRow[] positions,string[] path){
        private readonly List<CompatibilityIssue> issues=[];
        private readonly global::System.Collections.Generic.HashSet<(string Schema,string Name)> typeChecks=[];
        private readonly Dictionary<long,TypeRow> types=rows.Types.ToDictionary(static type=>type.Id);
        private readonly ILookup<long,ColumnRow> columns=rows.Columns.ToLookup(static column=>column.Table);
        // 列の番号に使った物。残りは、独立した番号として取り込む。
        private readonly HashSet<long> identities=[];

        internal DatabaseCatalog Build(DatabaseRow database){
            // 大文字と小文字だけが違う名前は、取り込んだ後に区別できない。
            var relations=rows.Tables.Select(static table=>(table.Schema,table.Name)).Concat(rows.Views.Select(static view=>(view.Schema,view.Name))).ToArray();
            var schemas=relations.Select(static relation=>relation.Schema).Distinct().ToLookup(static name=>name,StringComparer.OrdinalIgnoreCase);
            var names=relations.ToLookup(static relation=>relation.Schema+"\0"+relation.Name,StringComparer.OrdinalIgnoreCase);
            var built=new Dictionary<long,(TableRow Row,ColumnCatalog[] Columns)>();
            bool Ambiguous(string schema,string name)=>schemas[schema].Count()>1||names[schema+"\0"+name].Count()>1;
            foreach(var table in rows.Tables){
                if(Ambiguous(table.Schema,table.Name)){this.Refuse(table,"大文字と小文字だけが違う名前のスキーマ、表、ビューが、ほかにあります。");}
                else if(table.Inherited){this.Refuse(table,"ほかの表に継承されています。この表を読むと継承した表の行も返る動きを、同じにできません。");}
                else if(this.Columns(table,database) is{} read){built.Add(table.Id,(table,read));}
            }
            // 外部キーは、参照先に残った一意の決まりを見てから決める。
            var keyed=built.ToDictionary(static item=>item.Key,item=>(item.Value.Row,Table:this.Table(item.Value.Row,item.Value.Columns)));
            var tables=keyed.Values.Select(item=>(item.Row,Table:item.Table with{ForeignKeys=this.ForeignKeys(item.Row,item.Table,keyed)})).ToArray();
            var views=rows.Views.Select(view=>(view.Schema,View:this.View(view,Ambiguous(view.Schema,view.Name)))).Where(static item=>item.View is not null).ToArray();
            var kept=tables.Select(static item=>(item.Row.Schema,item.Table.Name)).Concat(views.Select(static item=>(item.Schema,item.View!.Name))).ToHashSet();
            var functions=this.Functions(kept).ToLookup(static function=>function.SchemaName);
            this.OtherIssues();
            return new(database.Name,[..tables.Select(static item=>item.Row.Schema).Concat(views.Select(static item=>item.Schema)).Concat(functions.Select(static group=>group.Key)).Distinct().Select(schema=>
                    new SchemaCatalog(schema,[..tables.Where(item=>item.Row.Schema==schema).Select(static item=>item.Table)],[..views.Where(item=>item.Schema==schema).Select(static item=>item.View!)],[..functions[schema]]))],PostgreSqlTypes.TextCollation){
                SqlOrigin=new(database.Name,SqlDialect.PostgreSql),
                ImportedSqlSequences=rows.Sequences.Where(sequence=>!this.identities.Contains(sequence.Id)).Select(this.Sequence).ToArray() is{Length:>0} sequences?sequences:null,
                ImportIssues=this.issues
            };
        }
        private void Issue(CompatibilityObjectKind kind,string schema,string name,string? column,string code,string text)=>this.issues.Add(new(kind,schema,name,column,"POSTGRESQL_"+code,text,[]));
        private void Refuse(TableRow table,string reason)=>this.Issue(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"TABLE","この表は取り込みません。"+reason);

        // ---- ビュー ----
        private ViewCatalog? View(ViewRow view,bool ambiguous){
            var reasons=ambiguous?["大文字と小文字だけが違う名前のスキーマ、表、ビューが、ほかにあります。"]:new List<string>();
            var source=this.columns[view.Id].ToArray();
            if(source.Length==0){reasons.Add("列がありません。");}
            if(source.Select(static column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=source.Length){reasons.Add("大文字と小文字だけが違う名前の列があります。");}
            var columns=new List<ColumnCatalog>();
            foreach(var column in source){
                string? none=null;
                if(this.Type(column,ref none,out var reason,view:true) is{} type){columns.Add(new(column.Number-1,column.Name,type,false));}
                else{reasons.Add($"列 {column.Name} ({column.Display}): {reason}");}
                if(column.Deterministic==false){reasons.Add($"列 {column.Name}: 照合順序が、違う文字を等しいと見なします。同じ比べ方にできません。");}
            }
            if(reasons.Count==0){return new(view.Name,columns,null,view.Definition,view.Dependencies);}
            this.Issue(CompatibilityObjectKind.View,view.Schema,view.Name,null,"VIEW","このビューは取り込みません。"+string.Join(" ",reasons));
            return null;
        }

        // ---- 関数 ----
        private List<RoutineCatalog> Functions(global::System.Collections.Generic.HashSet<(string Schema,string Name)> relations){
            var kept=new List<RoutineCatalog>();
            var names=rows.Functions.Select(static function=>(function.Schema,function.Name)).Concat(rows.Others.Where(static item=>item.Kind is "function" or "rows" or "procedure").Select(static item=>(item.Schema,item.Name)))
                .ToLookup(static item=>item.Schema+"\0"+item.Name,StringComparer.OrdinalIgnoreCase);
            foreach(var function in rows.Functions){
                var reasons=new List<string>();
                if(names[function.Schema+"\0"+function.Name].Count()>1){reasons.Add("同じ名前で引数だけが違う関数があるか、大文字と小文字だけが違う名前の関数があります。");}
                if(function.Variadic){reasons.Add("引数の数が決まっていません。");}
                var parameters=new List<ParameterCatalog>();
                var columns=new List<ColumnCatalog>();
                var used=function.Names.Where(static name=>name.Length>0).ToHashSet();
                for(var index=0;index<function.Types.Length;index++){
                    var mode=function.Modes.Length==0?"i":function.Modes[index];
                    var name=function.Names.Length==0?"":function.Names[index];
                    if(mode is not("i" or "t")&&!(function.Procedure&&mode is "o" or "b")){
                        reasons.Add($"引数 {name} で値を返す形です。");
                        continue;
                    }
                    // 名前の無い引数は、番号で呼ばれる。
                    for(var number=index+1;name.Length==0;number++){if(used.Add($"p{number}")){name=$"p{number}";}}
                    if(this.Plain(name,function.Types[index],function.Displays[index],reasons) is not{} type){continue;}
                    if(mode!="t"){parameters.Add(new(parameters.Count,"@"+name,type,mode!="i"));}
                    else{columns.Add(new(columns.Count,name,type,false));}
                }
                DatabaseType? result=null;
                if(function.Procedure){}
                else if(!function.Rows){result=this.Plain("戻り値",function.Type,function.Display,reasons);}
                else if(columns.Count==0){
                    if(function.Relation!=0&&this.columns[function.Relation].Any()){
                        foreach(var column in this.columns[function.Relation]){
                            string? none=null;
                            if(this.Type(column with{NotNull=false},ref none,out var reason,view:true) is{} type){columns.Add(new(columns.Count,column.Name,type,false));}
                            else{reasons.Add($"列 {column.Name} ({column.Display}): {reason}");}
                        }
                    }else if(this.Plain(function.Name,function.Type,function.Display,reasons) is{} type){columns.Add(new(0,function.Name,type,false));}
                }
                if(columns.Select(static column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=columns.Count){reasons.Add("大文字と小文字だけが違う名前の列があります。");}
                if(parameters.Select(static parameter=>parameter.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=parameters.Count){reasons.Add("大文字と小文字だけが違う名前の引数があります。");}
                if(function.Unresolved&&this.Hidden(function,relations) is{} hidden){reasons.Add($"中身に、スキーマの付いていない名前があります。取り込まない {hidden} と、ほかのスキーマの同じ名前の物を、取り違えるおそれがあります。");}
                var kind=function.Procedure?CompatibilityObjectKind.StoredProcedure:function.Rows?CompatibilityObjectKind.TableFunction:CompatibilityObjectKind.ScalarFunction;
                if(reasons.Count>0){
                    this.Issue(kind,function.Schema,function.Name,null,"FUNCTION",(function.Procedure?"この手続きは取り込みません。":"この関数は取り込みません。")+string.Join(" ",reasons));
                    continue;
                }
                if(function.Defaults>0){this.Issue(kind,function.Schema,function.Name,null,"FUNCTION_DEFAULT","省ける引数の既定値は、取り込みません。C# から呼ぶときは、全部の引数を書いてください。");}
                var definition=function.Definition.TrimEnd();
                // どのスキーマから名前を探すかは、元の DB の設定で決まる。いまの設定を、関数の定義に書き足す。
                if(function.Unresolved&&!definition.Contains("\n SET search_path TO ",StringComparison.Ordinal)&&path.Length>0){definition+="\n SET search_path TO "+string.Join(", ",path.Select(Quote));}
                kept.Add(new(function.Schema,function.Name,function.Procedure?RoutineKind.StoredProcedure:function.Rows?RoutineKind.TableFunction:RoutineKind.ScalarFunction,result,parameters,columns,definition,function.Procedure,function.Rows?1:0,1));
            }
            return kept;
        }
        private DatabaseType? Plain(string name,long type,string display,List<string> reasons){
            string? none=null;
            var result=this.types.ContainsKey(type)?this.Type(new(0,0,name,type,-1,display,false,"","",null,null,null,null,null),ref none,out var reason,view:true):Missing(out reason);
            if(result is null){reasons.Add($"{name} ({display}): {reason}");}
            return result;

            static DatabaseType? Missing(out string? reason){
                reason="対応する型がありません。";
                return null;
            }
        }
        // 取り込まない物と同じ名前の物が、ほかのスキーマにもあるか。スキーマの付いていない名前が、その名前を使っていれば返す。
        private string? Hidden(FunctionRow function,global::System.Collections.Generic.HashSet<(string Schema,string Name)> relations)=>
            rows.Tables.Select(static table=>(table.Schema,table.Name)).Concat(rows.Views.Select(static view=>(view.Schema,view.Name))).Where(item=>!relations.Contains(item))
                .Concat(rows.Others.Where(static item=>item.Kind is "m" or "f" or "function" or "rows").Select(static item=>(item.Schema,item.Name)))
                .Where(item=>function.Body.Contains(item.Name,StringComparison.OrdinalIgnoreCase)&&(relations.Any(other=>other.Name==item.Name&&other.Schema!=item.Schema)||rows.Functions.Any(other=>other.Name==item.Name&&other.Schema!=item.Schema)))
                .Select(static item=>item.Schema+"."+item.Name).FirstOrDefault();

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
                // キーや索引に使わない列にも、長さの上限を C# の列に残す。元の DB が断る長さの値を、同じように断るため。
                if(this.Type(column,ref defaults[index],out var reason) is{} type){
                    types[index]=column.Generated.Length==0&&type is{Kind:DatabaseTypeKind.String,MaximumLength:>0}?type with{DeclaresLength=true}:type;
                }
                else{reasons.Add($"列 {column.Name} ({column.Display}): {reason}");}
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
            // 計算列の式が読めないときも、表ごと外す。値だけを普通の列へ入れると、後の変更で式と合わなくなる。
            ColumnCatalog[] plain=[..source.Select((column,index)=>new ColumnCatalog(column.Number-1,column.Name,types[index],false,ComputedDefinition:column.Generated.Length==0?null:""))];
            var computed=new Dictionary<string,ColumnCatalog>(StringComparer.Ordinal);
            foreach(var (column,result) in source.Zip(plain).Where(static pair=>pair.First.Generated.Length!=0)){
                try{
                    if(rows.Constraints.Any(constraint=>constraint.Table==table.Id&&constraint.Kind=="p"&&constraint.Columns.Contains(column.Number))){
                        throw new TranslationUnsupportedException("PGR001","主キーの列です。",1,1);
                    }
                    var value=new PgRules(column.Default!,plain).Computed(result.Type,out var mayOverflow);
                    computed.Add(column.Name,result with{ComputedDefinition=value.ToSql(),ComputedExpression=value,IsComputedPersisted=column.Generated=="s"});
                    if(mayOverflow){this.Issue(CompatibilityObjectKind.Column,table.Schema,table.Name,column.Name,"COMPUTED_RANGE",
                        $"計算列の答えが {column.Display} に入らない大きさになる行を、元の DB は断ります。取り込んだ後は、断らずに答えを返します。取り込んだ行の答えは同じです。元の式: {column.Default}");}
                }catch(TranslationUnsupportedException error){reasons.Add($"列 {column.Name}: 計算列の式を変換できません。{error.Message} 元の式: {column.Default}");}
            }
            if(reasons.Count>0){
                this.Refuse(table,string.Join(" ",reasons));
                return null;
            }
            var hasIdentity=false;
            return [..source.Select((column,index)=>{
                if(computed.TryGetValue(column.Name,out var formula)){return formula;}
                var result=plain[index];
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
                if(PostgreSqlTypes.Clock(sql,types[index]) is{} clock){
                    this.Issue(CompatibilityObjectKind.Column,table.Schema,table.Name,column.Name,"DEFAULT_TIME","既定値の今の日時は、元の DB では取引の始まりの時刻です。取り込んだ後は、文の始まりの時刻になります。C# で行を足すときは、値を書いてください。元の式: "+sql);
                    return result with{DefaultDefinition=clock.ToSql(),DefaultExpression=clock};
                }
                this.Issue(CompatibilityObjectKind.Column,table.Schema,table.Name,column.Name,"DEFAULT","既定値を取り込みません。値を省いて行を足すと、結果が元の DB と変わります。元の式: "+sql);
                return result;
            })];

            static bool IsNext(string? sql)=>sql is not null&&sql.StartsWith("nextval('",StringComparison.Ordinal)&&sql.EndsWith("'::regclass)",StringComparison.Ordinal);
            static ColumnCatalog Next(ColumnCatalog column,SequenceRow sequence){
                var value=new SqlServerConstraintExpression(SqlConstraintOperation.NextSequence,SequenceSchema:sequence.Schema,SequenceName:sequence.Name);
                return column with{DefaultDefinition=value.ToSql(),DefaultExpression=value};
            }
        }
        private DatabaseType? Type(ColumnRow column,ref string? defaultValue,out string? reason,bool view=false){
            var type=this.types[column.Type];
            var modifier=column.Modifier;
            var notNull=column.NotNull;
            // 名前を付けた型は、元の型へ直す。
            while(type.Kind=="d"){
                // 書き出した側が付けた、0から255だけを入れる型。
                if(IsTinyInt(type)){
                    reason=null;
                    return SqlServerTypeMapper.Map("tinyint",!notNull,1,3,0);
                }
                // 表の列なら、条件は TypeChecks が列ごとの CHECK にする。関数の引数と答えには、確かめる所が無い。
                if(type.Checks.Length>0&&column.Table==0){
                    reason="CHECK の付いた型です。関数の引数と答えでは、条件を確かめられません。";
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
            // 計算の結果の numeric には、桁の決まりが付かない。ビューは値を保存しないので、そのまま読める。
            if(view&&type.Name=="numeric"&&modifier<0){
                reason=null;
                return SqlServerTypeMapper.Map("decimal",true,17,PgType.OpenPrecision,PgType.OpenScale);
            }
            return PostgreSqlTypes.Map(type.Name,modifier,!notNull,out reason);
        }
        private static bool IsTinyInt(TypeRow type)=>type is{Schema:"seamless",Name:"tinyint",Checks.Length:>0};
        // 列の型に付いた CHECK。型を重ねていれば、全部の段の条件を確かめる。
        private IEnumerable<TypeCheckRow> TypeChecks(ColumnRow column){
            for(var type=this.types[column.Type];type.Kind=="d"&&!IsTinyInt(type);type=this.types[type.Base]){
                foreach(var check in type.Checks){yield return check;}
            }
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
        private void Refuse(TableRow table,ConstraintRow constraint,string reason)=>this.Refuse(table,constraint.Name,constraint.Definition,reason);
        private void Refuse(TableRow table,string name,string definition,string reason)=>
            this.Issue(CompatibilityObjectKind.Constraint,table.Schema,name,null,"CONSTRAINT",$"{table.Name} の制約を取り込みません。{reason} 元の定義: {definition}");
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
        // 1つの型を何か所でも使えるので、表と列の名前を付けて、重ならない名前にする。名前の長さは、元の製品の上限までにする。
        private string CheckName(TableRow table,ColumnRow column,TypeCheckRow check){
            for(var number=1;;number++){
                var end=number==1?"":"_"+number.ToString(CultureInfo.InvariantCulture);
                var name=table.Name+"_"+column.Name+"_"+check.Name;
                while(Encoding.UTF8.GetByteCount(name)+end.Length>63){name=name[..^(char.IsLowSurrogate(name[^1])?2:1)];}
                if(!rows.Constraints.Any(item=>item.Name==name+end)&&this.typeChecks.Add((table.Schema,name+end))){return name+end;}
            }
        }
        private TableCatalog Table(TableRow table,ColumnCatalog[] columns){
            PrimaryKeyCatalog? primary=null;
            var unique=new List<UniqueKeyCatalog>();
            var secondary=new List<SecondaryIndexCatalog>();
            var additional=new List<SqlAdditionalIndex>();
            var checks=new List<CheckConstraintCatalog>();
            if(table.Partitioned){this.Issue(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"PARTITIONS","分割した表は、1つの表として取り込みます。行は全部入ります。分割した先の名前では読めなくなります。");}
            if(table.RowSecurity){this.Issue(CompatibilityObjectKind.Table,table.Schema,table.Name,null,"ROW_SECURITY","行ごとの権限は取り込みません。取り込んだ後は、すべての行が見えます。");}
            foreach(var constraint in rows.Constraints.Where(constraint=>constraint.Table==table.Id&&constraint.Kind!="f")){
                var reason=constraint.Kind switch{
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
                if(constraint.Kind=="c"){
                    try{
                        var rule=new PgRules(constraint.Expression,columns).Check();
                        checks.Add(new(constraint.Name,rule.ToSql(),!constraint.Enforced){IsNotTrusted=!constraint.Validated,Expression=rule});
                    }catch(TranslationUnsupportedException error){this.Refuse(table,constraint,"条件を変換できません。"+error.Message);}
                    continue;
                }
                this.ExplainDeferrable(table,constraint);
                var keys=constraint.Columns.Select(number=>new KeyColumnCatalog(Column(number).Name,false)).ToArray();
                if(constraint.Kind=="p"){primary=new(constraint.Name,keys);}
                else{unique.Add(new(constraint.Name,keys));}
            }
            foreach(var column in this.columns[table.Id]){
                foreach(var check in this.TypeChecks(column)){
                    var name=this.CheckName(table,column,check);
                    try{
                        var rule=new PgRules(check.Expression,columns,column.Name).Check();
                        checks.Add(new(name,rule.ToSql(),false){IsNotTrusted=!check.Validated,Expression=rule});
                    }catch(TranslationUnsupportedException error){this.Refuse(table,name,$"列 {column.Name} の型 {column.Display} の {check.Definition}","条件を変換できません。"+error.Message);}
                }
            }
            foreach(var index in rows.Indexes.Where(index=>index.Table==table.Id)){
                var reason=!index.Valid?"作りかけの索引です。":index.Method!="btree"?$"索引の種類 {index.Method} は、対応する物がありません。":index.Filtered?"一部の行だけの索引は、対応する物がありません。"
                    :index.Columns.Contains(0)?"式の索引は、対応する物がありません。"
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
            return new(table.Name,columns,primary,unique,checkConstraints:checks){SecondaryIndexes=secondary,AdditionalIndexes=additional.Count==0?null:[..additional]};

            ColumnCatalog Column(int number)=>columns.Single(column=>column.Ordinal==number-1);
        }
        private void OtherIssues(){
            foreach(var item in rows.Others){
                var (kind,text)=item.Kind switch{
                    "m"=>(CompatibilityObjectKind.View,"結果を保存するビューは、対応する物がありません。"),
                    "f"=>(CompatibilityObjectKind.Table,"ほかの DB を読む外部表は、取り込みません。"),
                    "procedure"=>(CompatibilityObjectKind.StoredProcedure,"SQL と PL/pgSQL のほかの言語で書いた手続きは、訳せません。"),
                    "rows"=>(CompatibilityObjectKind.TableFunction,"SQL と PL/pgSQL のほかの言語で書いた関数と、集約と窓の関数は、訳せません。"),
                    "function"=>(CompatibilityObjectKind.ScalarFunction,"SQL と PL/pgSQL のほかの言語で書いた関数と、集約と窓の関数は、訳せません。"),
                    "trigger"=>(CompatibilityObjectKind.Trigger,$"{item.Table} のトリガーは、取り込みません。"),
                    _=>(CompatibilityObjectKind.Trigger,$"{item.Table} の規則(RULE)は、対応する物がありません。")
                };
                this.Issue(kind,item.Schema,item.Name,null,"OBJECT",text);
            }
        }
    }
}
