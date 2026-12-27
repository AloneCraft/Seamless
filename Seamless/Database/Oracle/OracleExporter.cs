using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Database.Oracle;

/// <summary>Oracle への書き出しの計画。</summary>
/// <param name="Target">書き出し先に作る形の目録。</param>
/// <param name="Owners">スキーマの名前から、作る利用者の名前を引く表。</param>
/// <param name="Definitions">行と表の決まりがそろった後に流す文。補助の関数、ビュー、関数、手続きと、その許可、トリガー。</param>
internal sealed record OracleExportPlan(IReadOnlyList<ExportTable> Tables,IReadOnlyList<CompatibilityIssue> Issues,IReadOnlyList<CompatibilityIssue> Differences,
    DatabaseCatalog Target,IReadOnlyDictionary<string,string> Owners,OracleSchemaScript Schema,IReadOnlyList<OracleStatement> Definitions):DatabaseExportPlan(Tables,Issues,Differences,null);

/// <summary>
/// Oracle への書き出し。スキーマごとに新しい利用者を1つ作り、その中へ、表、行、索引と制約、関数、ビュー、手続きの順に入れる。
/// Oracle は物を作るたびに取引を確定するので、途中で止めたら、この処理が作った利用者だけを消す。
/// </summary>
/// <param name="connect">接続の文字から、開いた接続を作る。</param>
internal sealed partial class OracleExporter(Func<string,CancellationToken,Task<DbConnection>> connect):DatabaseExporter{
    /// <summary>書き出せる、いちばん古い版。真偽の型と、複数の行の VALUES が、23 から使える。</summary>
    internal const int MinimumVersion=23;
    // ほかの利用者の中に物を作るのに要る権限。
    private static readonly string[] privileges=["CREATE USER","DROP USER","GRANT ANY PRIVILEGE","GRANT ANY OBJECT PRIVILEGE","CREATE ANY TABLE","ALTER ANY TABLE","INSERT ANY TABLE","SELECT ANY TABLE","COMMENT ANY TABLE",
        "CREATE ANY INDEX","CREATE ANY VIEW","CREATE ANY PROCEDURE","CREATE ANY SEQUENCE","CREATE ANY TRIGGER"];
    // 並べ替える値には、比べ方の名前と、NULL の置き場所を必ず書く。BINARY は、C# と同じ順になる。
    [GeneratedRegex(@"COLLATE UCA1210_\w+( ASC| DESC)? NULLS ",RegexOptions.CultureInvariant)]private static partial Regex TextOrder();
    /// <summary>スキーマの中身を持たせる利用者の名前。</summary>
    internal static string Owner(string database,string schema)=>database+"_"+schema;
    internal override void ValidateName(string database){
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if(database.Any(static letter=>char.IsControl(letter)||letter=='"')||Encoding.UTF8.GetByteCount(database)>100){throw new ArgumentException("Oracle の利用者の名前に使えません。100バイトまで、二重引用符は使えません。 "+database,nameof(database));}
    }

    // ---- 計画 ----
    internal override DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token)=>
        Plan(catalog,options,database,failures,token);
    private static OracleExportPlan Plan(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token){
        var excluded=new HashSet<string>(options.ExcludedTables,StringComparer.OrdinalIgnoreCase);
        var excludedViews=new HashSet<string>(options.ExcludedViews,StringComparer.OrdinalIgnoreCase);
        var tables=catalog.Tables.Where(table=>!excluded.Contains(table.Schema+"."+table.Name)).ToArray();
        foreach(var issue in catalog.Issues.Where(issue=>!excluded.Contains(issue.Schema+"."+issue.Name)&&!excludedViews.Contains(issue.Schema+"."+issue.Name))){
            failures.Add(new(issue.Schema+"."+issue.Name,(issue.Column is null?"":"列 "+issue.Column+" — ")+issue.Difference));
        }
        var issues=new List<CompatibilityIssue>();
        var bound=PublishedSqlObjects.BindAuthoredTableRules(database.GetType(),SqlServerDatabaseExporter.WithoutSourceAccessRestrictions(catalog.Catalog),token);
        var target=bound with{Schemas=[..bound.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Where(table=>!excluded.Contains(schema.Name+"."+table.Name)).Select(table=>Kept(schema.Name,table))]})]};
        var views=catalog.Views.Select(static view=>(view.Schema,view.Name)).Where(item=>!excludedViews.Contains(item.Schema+"."+item.Name)).ToArray();
        var routines=catalog.Routines.Select(static routine=>(routine.Schema,routine.Name)).Where(item=>!excludedViews.Contains(item.Schema+"."+item.Name)).ToArray();
        var formulas=new OracleWriter(new NativeTypeSource(target,new(target.Name,"",[],[])));
        target=target with{Schemas=[..target.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>formulas.WithComputedTypes(schema.Name,table))]})]};
        // 表の無いスキーマにも、ビューや関数を作れるようにする。
        target=target with{Schemas=[..target.Schemas,..views.Concat(routines).Select(static item=>item.Schema).Concat((target.ImportedSqlSequences??[]).Select(static item=>item.Schema))
            .Except(target.Schemas.Select(static schema=>schema.Name),StringComparer.Ordinal).Select(static name=>new SchemaCatalog(name,[]))]};
        var owners=target.Schemas.ToDictionary(static schema=>schema.Name,schema=>Owner(options.DatabaseName,schema.Name),StringComparer.Ordinal);
        foreach(var owner in owners.Where(static owner=>owner.Value.Contains('"')||Encoding.UTF8.GetByteCount(owner.Value)>128)){failures.Add(new(null,"スキーマ "+owner.Key+" の利用者の名前が、Oracle で使えません。128バイトまで、二重引用符は使えません。 "+owner.Value));}

        // 空の文字列を持たない列は、行を読むまで分からない。形の問題を先に全部出すために、まず、どの列にも無いことにして書く。
        var candidates=options.SchemaOnly?[]:Texts(target,tables);
        IReadOnlySet<(string Schema,string Table,string Column)> filled=candidates;
        var written=new OracleExportObjects(database.GetType(),target,owners,excludedViews,views,routines,token);
        var objects=written.Write(candidates,out var problems);
        var script=new OracleSchemaScript(target,candidates,owners,problems);
        if(!options.SchemaOnly&&problems.Count==0&&failures.Count==0){
            var wide=new HashSet<(string Schema,string Table,string Column)>();
            using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
            using(var read=ExportRowReader.BeginRead(database,token)){
                foreach(var table in tables){
                    var rows=new OracleExportRows(target,table);
                    foreach(var problem in rows.Problems(read,token)){failures.Add(new(table.Schema+"."+table.Name,problem));}
                    candidates.RemoveWhere(item=>item.Schema==table.Schema&&item.Table==table.Name&&rows.Empties.Contains(item.Column));
                    wide.UnionWith(rows.Longest.Select(item=>(table.Schema,table.Name,item)));
                }
            }
            if(wide.Count>0){
                target=Widened(target,wide);
                written=new(database.GetType(),target,owners,excludedViews,views,routines,token);
            }
            // 空の文字列を入れられなくするのは、それで書けるようになる定義が読む表だけにする。
            var needed=written.Needed(candidates);
            objects=written.Write(needed,out problems);
            script=new(target,needed,owners,problems);
            filled=needed;
        }
        var triggers=new OracleExportTriggers(target,filled,owners,written.Source,objects.Where(static item=>item.Kind==CompatibilityObjectKind.ScalarFunction).Select(static item=>(item.Definition.Schema,item.Definition.Name)).ToHashSet(),problems);
        foreach(var problem in problems){failures.Add(problem);}
        IReadOnlyList<OracleStatement> definitions=[];
        try{definitions=Ordered(objects,triggers.Definitions,target,owners);}catch(Exception error)when(error is InvalidDataException or NotSupportedException){failures.Add(new(null,error.Message));}
        CompatibilityIssue[] notices=[
            ..Using("like_pattern","ORACLE_VARIABLE_LIKE","LIKE の形が変数か列です。Oracle の LIKE には [ ] の指定が無いため、形の中に [ があれば、実行したときにエラーで止めます。"),
            ..Using("known_error","ORACLE_ERROR_NUMBER","ERROR_NUMBER() か ERROR_STATE() の値を使います。桁あふれか変換の失敗のときは、SQL Server のどの番号になるかが Oracle では決まらないため、実行したときにエラーで止めます。"),
            ..Using("thrown_text","ORACLE_LONG_ERROR","長くなりうる文でエラーを起こします。Oracle では1,850バイトを超える文が途中で切れるため、超えたときは別のエラーで止めます。TRY の中でも受け止めません。"),
            ..Containing("DBMS_OUTPUT.PUT_LINE(","ORACLE_PRINT","PRINT の文を DBMS_OUTPUT に書きます。呼ぶ側が DBMS_OUTPUT.ENABLE を先に呼び、手続きが終わった後に読んだときだけ届きます。呼ぶ側の決めた上限を超えると、実行したときにエラーで止めます。"),
            ..Using("error_text","ORACLE_ERROR_MESSAGE","ERROR_MESSAGE() を使います。THROW などで付けた文は同じですが、DB が付ける文は、Oracle の文(ORA-番号: 文)になります。文を比べたり切り出したりする所を確かめてください。空の文は NULL と見分けられないため、そのまま読むとエラーで止めます。"),
            ..Matching(TextOrder().IsMatch,"ORACLE_TEXT_ORDER","大文字と小文字などを区別しない文字を並べ替えます。Oracle は並べる順の決まりが違うため、行の順が変わることがあります。先頭の何件かだけを取る所と、番号や順位を付ける所では、選ばれる行や付く番号も変わることがあります。")
        ];
        return new(tables,issues,[..script.Differences,..triggers.Differences,..notices],target,owners,script,definitions){Objects=ExportedObject.From(objects)};

        // 補助の関数を使う定義を、下見に出す。
        IEnumerable<CompatibilityIssue> Using(string function,string code,string notice)=>Containing("."+OracleSupport.Package+"."+function+"(",code,notice);
        IEnumerable<CompatibilityIssue> Containing(string text,string code,string notice)=>Matching(sql=>sql.Contains(text,StringComparison.Ordinal),code,notice);
        IEnumerable<CompatibilityIssue> Matching(Func<string,bool> found,string code,string notice)=>objects
            .Where(item=>item.Definition.Following.Prepend(item.Definition.Definition).Any(found))
            .Select(item=>new CompatibilityIssue(item.Kind,item.Definition.Schema,item.Definition.Name,null,code,notice,[]));
        // 参照先を外した外部キーは作れない。
        TableCatalog Kept(string schema,TableCatalog table){
            foreach(var key in table.ForeignKeys.Where(Lost)){
                issues.Add(new(CompatibilityObjectKind.Constraint,schema,table.Name,null,"EXCLUDED_FOREIGN_KEY",$"参照先 {key.ReferencedSchema}.{key.ReferencedTable} を外したため、外部キー {key.Name} を作れません。",[]));
            }
            return table with{ForeignKeys=[..table.ForeignKeys.Where(key=>!Lost(key))]};
        }
        bool Lost(ForeignKeyCatalog key)=>excluded.Contains(key.ReferencedSchema+"."+key.ReferencedTable);
    }
    // NULL を許さない、文字かバイト列の列。
    private static HashSet<(string Schema,string Table,string Column)> Texts(DatabaseCatalog catalog,IEnumerable<ExportTable> tables){
        var types=new NativeTypeSource(catalog,new(catalog.Name,"",[],[]));
        var written=tables.Select(static table=>(table.Schema,table.Name)).ToHashSet();
        return [..from schema in catalog.Schemas from table in schema.Tables where written.Contains((schema.Name,table.Name)) from column in table.Columns
            where !column.Type.IsNullable&&column.ComputedDefinition is null&&types.Column(schema.Name,table.Name,column.Name)?.Name is "nvarchar" or "varchar" or "varbinary" select (schema.Name,table.Name,column.Name)];
    }
    // 長さの決まっていない列のうち、短い文字の型に入らない値のある列を、長い値の入る型にする。
    private static DatabaseCatalog Widened(DatabaseCatalog catalog,HashSet<(string Schema,string Table,string Column)> wide)=>catalog with{Schemas=[..catalog.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>table with{
        Columns=[..table.Columns.Select(column=>wide.Contains((schema.Name,table.Name,column.Name))
            ?column with{Type=column.Type with{SqlTypeName=column.Type.SqlTypeName switch{"varchar"=>"text","varbinary"=>"image",_=>"ntext"},MaximumLength=null}}:column)]})]})]};
    /// <summary>使われる物が先になる順に並べ、補助の関数と、ほかの利用者の物を使う許可を足す。トリガーは、使う物が全部そろう最後に作る。</summary>
    private static OracleStatement[] Ordered(IReadOnlyList<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> objects,IReadOnlyList<ExportSourceDefinition> triggers,DatabaseCatalog catalog,IReadOnlyDictionary<string,string> owners){
        // 書いた文の中の名前は、利用者の名前になっている。
        var names=owners.ToDictionary(static owner=>owner.Value,static owner=>owner.Key,StringComparer.Ordinal);
        var kinds=objects.ToDictionary(item=>(Owner:owners[item.Definition.Schema],item.Definition.Name),static item=>item.Kind);
        var sorted=SqlObjectOrder.Sort([..objects.Select(item=>item.Definition with{Schema=owners[item.Definition.Schema]})]);
        var uses=sorted.ToDictionary(static item=>(Owner:item.Schema,item.Name),static item=>Statements(item).SelectMany(SqlObjectOrder.References).Distinct().ToArray());
        var last=triggers.Select(item=>item with{Schema=owners[item.Schema]}).ToArray();
        var support=OracleSupport.Statements(sorted.Concat(last).SelectMany(Statements));
        // ほかの利用者の物は、持ち主の許可が無ければ使えない。
        var needed=sorted.SelectMany(item=>uses[(item.Schema,item.Name)].Where(use=>use.Schema!=item.Schema&&names.ContainsKey(use.Schema)).Select(use=>(Owner:use.Schema,use.Name,User:item.Schema)))
            .Concat(last.SelectMany(item=>Statements(item).SelectMany(SqlObjectOrder.References).Where(use=>use.Schema!=item.Schema&&names.ContainsKey(use.Schema)).Select(use=>(Owner:use.Schema,use.Name,User:item.Schema)))).ToHashSet();
        var tables=catalog.Schemas.SelectMany(schema=>schema.Tables.Select(table=>(Owner:owners[schema.Name],table.Name))).ToHashSet();
        return [..support.Select(static sql=>new OracleStatement(OracleSupport.Package,sql)),
            ..needed.Where(item=>tables.Contains((item.Owner,item.Name))).Order().Select(item=>Grant("SELECT,INSERT,UPDATE,DELETE",item)),
            ..sorted.SelectMany(item=>Statements(item).Select(sql=>new OracleStatement(names[item.Schema]+"."+item.Name,sql))
                .Concat(needed.Where(need=>need.Owner==item.Schema&&need.Name==item.Name).Order().Select(need=>Grant(kinds[(item.Schema,item.Name)]==CompatibilityObjectKind.View?"SELECT":"EXECUTE",need)))),
            ..last.SelectMany(item=>Statements(item).Select(sql=>new OracleStatement(names[item.Schema]+"."+item.Name,sql)))];

        OracleStatement Grant(string rights,(string Owner,string Name,string User) item)=>new(names[item.Owner]+"."+item.Name,"GRANT "+rights+" ON "+Quoted(item.Owner)+"."+Quoted(item.Name)+" TO "+Quoted(item.User)+" WITH GRANT OPTION");
        static IEnumerable<string> Statements(ExportSourceDefinition item)=>item.Following.Prepend(item.Definition);
    }
    // 外部キーが指す表の持ち主から、外部キーを持つ利用者への許可。
    private static IEnumerable<OracleStatement> References(OracleExportPlan plan)=>(from schema in plan.Target.Schemas from table in schema.Tables from key in table.ForeignKeys where key.ReferencedSchema!=schema.Name
        select (key.ReferencedSchema,key.ReferencedTable,User:plan.Owners[schema.Name])).Distinct()
        .Select(item=>new OracleStatement(item.ReferencedSchema+"."+item.ReferencedTable,"GRANT REFERENCES ON "+Quoted(plan.Owners[item.ReferencedSchema])+"."+Quoted(item.ReferencedTable)+" TO "+Quoted(item.User)));
    private static IEnumerable<OracleStatement> AfterRows(OracleExportPlan plan)=>[..References(plan),..plan.Schema.AfterRows,..plan.Definitions];
    private OracleExportPlan Checked(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,CancellationToken token){
        this.ValidateName(options.DatabaseName);
        var failures=new List<ExportFailure>();
        var plan=Plan(catalog,options,database,failures,token);
        return failures.Count==0?plan:throw new InvalidDataException(string.Join("\n",failures.Select(static failure=>failure.Object is null?failure.Reason:failure.Object+" — "+failure.Reason)));
    }
    private static string Quoted(string name)=>"\""+name+"\"";
    private static string Text(string value)=>"'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
    // 利用者は、誰もつなげない形で作る。使う人が、後からパスワードなどを決める。
    private static string Create(string owner)=>"CREATE USER "+Quoted(owner)+" NO AUTHENTICATION";
    private static string Space(string owner)=>"GRANT UNLIMITED TABLESPACE TO "+Quoted(owner);
    // 名前が1つも無くても、文として正しくなるように NULL を入れておく。
    private static string Names(IEnumerable<string> owners)=>string.Join(",",owners.Select(Text).Prepend("NULL"));
    // 関数や手続きの中の間違いは、作る文のエラーにならない。作った後で確かめる。
    private static string Invalid(OracleExportPlan plan)=>"SELECT MIN(owner||'.'||name||' '||line||': '||text) KEEP(DENSE_RANK FIRST ORDER BY owner,name,sequence) FROM all_errors WHERE attribute='ERROR' AND owner IN ("+Names(plan.Owners.Values)+")";

    // ---- DB への書き出し ----
    /// <summary>書き出せない接続なら、理由を返す。</summary>
    internal static async Task<IReadOnlyList<string>> ProblemsAsync(DbConnection connection,IEnumerable<string> owners,CancellationToken token){
        var version=Convert.ToString(await ReadAsync(connection,"SELECT MIN(version_full) FROM product_component_version",token).ConfigureAwait(false),CultureInfo.InvariantCulture)!;
        if(!int.TryParse(version.Split('.')[0],NumberStyles.None,CultureInfo.InvariantCulture,out var major)||major<MinimumVersion){return [VersionProblem(version)];}
        var problems=new List<string>();
        var characters=await ReadAsync(connection,"SELECT value FROM nls_database_parameters WHERE parameter='NLS_CHARACTERSET'",token).ConfigureAwait(false);
        if(characters is not "AL32UTF8"){problems.Add("文字コードが AL32UTF8 の Oracle へ書き出せます。出力先は "+characters+" です。");}
        if(Convert.ToString(await ReadAsync(connection,"SELECT SYS_CONTEXT('USERENV','CON_NAME') FROM dual",token).ConfigureAwait(false),CultureInfo.InvariantCulture)=="CDB$ROOT"){problems.Add("出力先が、入れ物の全体(CDB$ROOT)です。中の DB(PDB)につないでください。");}
        var held=Convert.ToString(await ReadAsync(connection,"SELECT LISTAGG(privilege,',') FROM session_privs WHERE privilege IN ("+string.Join(",",privileges.Select(Text))+")",token).ConfigureAwait(false),CultureInfo.InvariantCulture)!.Split(',');
        if(privileges.Except(held).ToArray() is{Length:>0} missing){problems.Add("この利用者には、出力先に新しい利用者と物を作る権限がありません。足りない権限: "+string.Join(", ",missing));}
        var existing=Convert.ToString(await ReadAsync(connection,"SELECT LISTAGG(username,', ') FROM all_users WHERE username IN ("+Names(owners)+")",token).ConfigureAwait(false),CultureInfo.InvariantCulture);
        if(!string.IsNullOrEmpty(existing)){problems.Add("Oracle に同じ名前の利用者が既にあります。別の名前を指定してください。 "+existing);}
        return problems;
    }
    private static string VersionProblem(string version)=>FormattableString.Invariant($"Oracle {MinimumVersion} 以上へ書き出せます。出力先は {version} です。");
    internal override async Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        var plan=this.Checked(catalog,options,database,token);
        // 自分が作った利用者と、その番号。
        var created=new List<(string Owner,string Number)>();
        var connection=await connect(options.ConnectionString,token).ConfigureAwait(false);
        try{
            if(await ProblemsAsync(connection,plan.Owners.Values,token).ConfigureAwait(false) is{Count:>0} problems){throw new InvalidDataException(string.Join("\n",problems));}
            foreach(var owner in plan.Owners.Values){
                // 作る途中で止めると、作れたかどうかが分からない。最後まで待つ。前からいる利用者なら、ここでエラーになる。
                token.ThrowIfCancellationRequested();
                await RunAsync(connection,new(owner,Create(owner)),null,CancellationToken.None).ConfigureAwait(false);
                created.Add((owner,await NumberAsync(connection,owner).ConfigureAwait(false)));
                await RunAsync(connection,new(owner,Space(owner)),null,token).ConfigureAwait(false);
            }
            return await FillAsync(connection,plan,database,options,progress,finalizing,token).ConfigureAwait(false);
        }catch(Exception error)when(created.Count>0){
            await connection.DisposeAsync().ConfigureAwait(false);
            await this.RemoveAsync(options,created,error).ConfigureAwait(false);
            throw;
        }finally{await connection.DisposeAsync().ConfigureAwait(false);}
    }
    private static async Task<IReadOnlyDictionary<string,long>> FillAsync(DbConnection connection,OracleExportPlan plan,DatabaseContainer database,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        foreach(var statement in plan.Schema.BeforeRows){await RunAsync(connection,statement,null,token).ConfigureAwait(false);}
        var rows=new Dictionary<string,long>(StringComparer.Ordinal);
        var last=new Dictionary<ExportTable,decimal?>();
        if(!options.SchemaOnly){
            using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
            using(var read=ExportRowReader.BeginRead(database,token)){
                foreach(var table in plan.Tables){
                    var name=table.Schema+"."+table.Name;
                    var source=new OracleExportRows(plan.Target,table,plan.Owners);
                    await using var transaction=await connection.BeginTransactionAsync(token).ConfigureAwait(false);
                    rows.Add(name,await source.WriteAsync(read,sql=>RunAsync(connection,new(name,sql),transaction,token),progress,token).ConfigureAwait(false));
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                    last.Add(table,source.LastIdentity);
                }
            }
        }
        finalizing?.Invoke();
        foreach(var table in plan.Tables){
            if(rows.TryGetValue(table.Schema+"."+table.Name,out var expected)){
                var actual=Convert.ToInt64(await ReadAsync(connection,"SELECT COUNT(*) FROM "+Quoted(plan.Owners[table.Schema])+"."+Quoted(table.Name),token).ConfigureAwait(false),CultureInfo.InvariantCulture);
                if(actual!=expected){throw new InvalidDataException($"表 {table.Schema}.{table.Name} の件数が合いません。書いた {expected} 件、Oracle {actual} 件。");}
            }
            foreach(var statement in plan.Schema.Identity(table,last.GetValueOrDefault(table))){await RunAsync(connection,statement,null,token).ConfigureAwait(false);}
        }
        foreach(var statement in AfterRows(plan)){await RunAsync(connection,statement,null,token).ConfigureAwait(false);}
        if(Convert.ToString(await ReadAsync(connection,Invalid(plan),token).ConfigureAwait(false),CultureInfo.InvariantCulture) is{Length:>0} invalid){throw new InvalidDataException("Oracle が、作った定義を読めませんでした。 "+invalid);}
        token.ThrowIfCancellationRequested();
        return rows;
    }
    // この処理が作った利用者を消す。元の接続は切れていることがあるので、つなぎ直す。前からいる利用者を消さないように、番号が同じことを確かめる。
    private async Task RemoveAsync(DatabaseExportOptions options,List<(string Owner,string Number)> created,Exception reason){
        var left=created.Select(static item=>item.Owner).ToList();
        try{
            await using var connection=await connect(options.ConnectionString,CancellationToken.None).ConfigureAwait(false);
            foreach(var (owner,number) in Enumerable.Reverse(created)){
                if(await NumberAsync(connection,owner).ConfigureAwait(false)==number){await RunAsync(connection,new(owner,"DROP USER "+Quoted(owner)+" CASCADE"),null,CancellationToken.None).ConfigureAwait(false);}
                left.Remove(owner);
            }
        }catch(Exception error)when(error is DbException or InvalidDataException){
            throw new InvalidDataException($"書き出しに失敗し、作りかけの利用者 {string.Join(", ",left)} も消せませんでした。手で消してください。失敗の理由: {reason.Message} 消せない理由: {error.Message}",reason);
        }
    }
    private static async Task<string> NumberAsync(DbConnection connection,string owner)=>
        Convert.ToString(await ReadAsync(connection,"SELECT MIN(user_id) FROM all_users WHERE username="+Text(owner),CancellationToken.None).ConfigureAwait(false),CultureInfo.InvariantCulture)!;
    // 失敗の知らせに、どの表や定義かを足す。
    private static async Task RunAsync(DbConnection connection,OracleStatement statement,DbTransaction? transaction,CancellationToken token){
        await using var command=connection.CreateCommand();
        command.CommandText=statement.Sql;
        command.CommandTimeout=0;
        command.Transaction=transaction;
        try{await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);}
        catch(DbException error)when(!token.IsCancellationRequested){throw new InvalidDataException(statement.Name+" — Oracle が断りました: "+error.Message,error);}
    }
    private static async Task<object?> ReadAsync(DbConnection connection,string sql,CancellationToken token){
        await using var command=connection.CreateCommand();
        command.CommandText=sql;
        command.CommandTimeout=0;
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false);
    }

    // ---- SQL ファイルへの書き出し ----
    /// <summary>sqlplus で流せる、1つのファイルを書く。同じ名前の利用者がいれば、最初の文で止まる。</summary>
    internal override async Task WriteScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var plan=this.Checked(catalog,options,database,token);
        var staged=destination+"."+Guid.NewGuid().ToString("N")+".pending";
        var owned=false;
        try{
            await using(var stream=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous)){
                owned=true;
                await using var writer=new StreamWriter(stream,new UTF8Encoding(false,true),65536){NewLine="\n"};
                await writer.WriteLineAsync(FormattableString.Invariant($"""
                    -- Oracle {MinimumVersion} 以上の、文字コードが AL32UTF8 の DB(PDB)へ、利用者を作れる利用者で、sqlplus で流してください。
                    -- 例: 環境変数 NLS_LANG を AMERICAN_AMERICA.AL32UTF8 にして、sqlplus -L 利用者@接続先 @このファイル
                    -- 途中で止まったら、作りかけの利用者を消してからやり直してください。作る利用者: {string.Join(", ",plan.Owners.Values)}
                    WHENEVER SQLERROR EXIT FAILURE ROLLBACK
                    WHENEVER OSERROR EXIT FAILURE ROLLBACK
                    SET DEFINE OFF
                    SET SQLBLANKLINES ON
                    SET SQLTERMINATOR OFF
                    SET BLOCKTERMINATOR OFF
                    SET FEEDBACK OFF
                    SET AUTOCOMMIT OFF
                    """).AsMemory(),token).ConfigureAwait(false);
                await Statement(FormattableString.Invariant($"""
                    DECLARE
                        found VARCHAR2(100);
                    BEGIN
                        SELECT MIN(version_full) INTO found FROM product_component_version;
                        IF TO_NUMBER(REGEXP_SUBSTR(found,'^[0-9]+'))<{MinimumVersion} THEN RAISE_APPLICATION_ERROR(-20000,'Oracle {MinimumVersion} or later is required.'); END IF;
                        IF ASCIISTR(N'あ')<>'\3042' OR ASCIISTR('あ')<>'\3042' THEN RAISE_APPLICATION_ERROR(-20000,'Set NLS_LANG to AMERICAN_AMERICA.AL32UTF8. The database must use AL32UTF8.'); END IF;
                    END;
                    """)).ConfigureAwait(false);
                foreach(var owner in plan.Owners.Values){
                    await Statement(Create(owner)).ConfigureAwait(false);
                    await Statement(Space(owner)).ConfigureAwait(false);
                }
                foreach(var statement in plan.Schema.BeforeRows){await Statement(statement.Sql).ConfigureAwait(false);}
                var last=new Dictionary<ExportTable,decimal?>();
                if(!options.SchemaOnly){
                    using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
                    using(var read=ExportRowReader.BeginRead(database,token)){
                        foreach(var table in plan.Tables){
                            var source=new OracleExportRows(plan.Target,table,plan.Owners);
                            await source.WriteAsync(read,Statement,progress,token).ConfigureAwait(false);
                            last.Add(table,source.LastIdentity);
                        }
                    }
                    await Statement("COMMIT").ConfigureAwait(false);
                }
                finalizing?.Invoke();
                foreach(var statement in plan.Tables.SelectMany(table=>plan.Schema.Identity(table,last.GetValueOrDefault(table))).Concat(AfterRows(plan))){await Statement(statement.Sql).ConfigureAwait(false);}
                await Statement($"""
                    DECLARE
                        problem VARCHAR2(4000);
                    BEGIN
                        {Invalid(plan).Replace(" KEEP(DENSE_RANK FIRST ORDER BY owner,name,sequence) FROM"," KEEP(DENSE_RANK FIRST ORDER BY owner,name,sequence) INTO problem FROM",StringComparison.Ordinal)};
                        IF problem IS NOT NULL THEN RAISE_APPLICATION_ERROR(-20000,SUBSTR(problem,1,1000)); END IF;
                    END;
                    """).ConfigureAwait(false);
                await writer.WriteLineAsync("EXIT SUCCESS".AsMemory(),token).ConfigureAwait(false);
                await writer.FlushAsync(token).ConfigureAwait(false);

                async Task Statement(string sql)=>await writer.WriteLineAsync((ToolText(sql)+"\n/").AsMemory(),token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staged,destination);
            owned=false;
        }finally{
            if(owned){File.Delete(staged);}
        }
    }
    /// <summary>
    /// sqlplus が、そのまま受け取れる文。sqlplus は、文字の定数の中の改行と、長い行と、行の終わりの「-」を、文のとおりに読まない。
    /// そういう所のある文は、短い定数をつないだ文字にして、実行させる。
    /// </summary>
    internal static string ToolText(string sql){
        if(!Misread(sql)){return sql;}
        return "DECLARE\n    text CLOB;\nBEGIN\n"+string.Concat(OracleWriter.Pieces(sql,national:false).Select(static piece=>"    text:=text||"+piece+";\n"))+"    EXECUTE IMMEDIATE text;\nEND;";
    }
    private static bool Misread(string sql){
        var quoted=false;
        var start=0;
        for(var index=0;index<=sql.Length;index++){
            if(index==sql.Length||sql[index]=='\n'){
                var line=sql.AsSpan(start,index-start);
                if(quoted||line.Length>1500||line.EndsWith("-")||line.StartsWith("#")||line.Trim() is "/" or "."){return true;}
                start=index+1;
            }else if(sql[index]=='\''){quoted=!quoted;}
            else if(quoted&&char.IsControl(sql[index])){return true;}
        }
        return false;
    }
}
