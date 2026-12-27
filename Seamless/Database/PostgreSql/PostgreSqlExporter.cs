using System.Globalization;
using System.Text;
using Npgsql;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;

namespace Seamless.Database.PostgreSql;

/// <summary>PostgreSQL への書き出しの計画。</summary>
/// <param name="Before">行を入れる前に流す文。</param>
/// <param name="After">行を入れた後に流す文。</param>
internal sealed record PostgreSqlExportPlan(IReadOnlyList<ExportTable> Tables,IReadOnlyList<CompatibilityIssue> Issues,IReadOnlyList<CompatibilityIssue> Differences,
    DatabaseCatalog Target,IReadOnlyList<PostgreSqlStatement> Before,IReadOnlyList<PostgreSqlStatement> After):DatabaseExportPlan(Tables,Issues,Differences,null);

/// <summary>
/// PostgreSQL への書き出し。新しい DB を作り、その中の作業は、全部を1つの取引で行う。失敗したら、作った DB だけを消す。
/// </summary>
internal sealed class PostgreSqlExporter:DatabaseExporter{
    /// <summary>書き出せる、いちばん古い版。大文字と小文字を区別しない LIKE と、止めてある制約が、18 から使える。</summary>
    internal const int MinimumVersion=18;
    internal override void ValidateName(string database){
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if(database.Contains('\0',StringComparison.Ordinal)||Encoding.UTF8.GetByteCount(database)>63){throw new ArgumentException("PostgreSQL の DB の名前は63バイトまでです。",nameof(database));}
        if(database is "postgres" or "template0" or "template1"){throw new ArgumentException("PostgreSQL が初めから持つ DB には書き出せません: "+database,nameof(database));}
    }
    internal override DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token)=>
        Plan(catalog,options,database,failures,token);

    private static PostgreSqlExportPlan Plan(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token){
        var excluded=new HashSet<string>(options.ExcludedTables,StringComparer.OrdinalIgnoreCase);
        var excludedViews=new HashSet<string>(options.ExcludedViews,StringComparer.OrdinalIgnoreCase);
        var tables=catalog.Tables.Where(table=>!excluded.Contains(table.Schema+"."+table.Name)).ToArray();
        foreach(var table in tables.Where(static table=>table.Blocked)){
            failures.Add(new(table.Schema+"."+table.Name,string.Join(" ",catalog.Issues.Where(issue=>issue.Schema==table.Schema&&issue.Name==table.Name).Select(static issue=>issue.Difference))));
        }
        var issues=new List<CompatibilityIssue>();
        var bound=PublishedSqlObjects.BindAuthoredTableRules(database.GetType(),SqlServerDatabaseExporter.WithoutSourceAccessRestrictions(catalog.Catalog),token);
        var target=bound with{Schemas=[..bound.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Where(table=>!excluded.Contains(schema.Name+"."+table.Name)).Select(table=>Kept(schema.Name,table))]})]};
        // character(n) の列だけ比べ方が違うので、DB の既定の比べ方が1つに決まらないことがある。
        if(target.DefaultCollation is null&&PostgreSqlTypes.UsesOwnText(target)==true){target=target with{DefaultCollation=PostgreSqlTypes.TextCollation};}
        var errors=new List<string>();
        NativeTypeSource? source=null;
        // トリガーが呼ぶ手続きと関数は、トリガーを書く所で確かめる。PostgreSQL では、失敗を記録する手続きを呼ばない。
        var withoutTriggers=target with{Schemas=[..target.Schemas.Select(static schema=>schema with{Tables=[..schema.Tables.Select(static table=>table with{Triggers=[]})]})]};
        var triggered=PostgreSqlSchemaScript.Triggered(target);
        var objects=PublishedSqlObjects.ReadObjects(database.GetType(),withoutTriggers,[],catalog.Routines.Select(static item=>(item.Schema,item.Name)),token,excludedViews,errors,SqlVendor.PostgreSql,types=>{
            source=types;
            return new PostgreSqlWriter(types){Triggered=triggered,Excluded=excludedViews};
        }).ToArray();
        foreach(var message in errors){
            var separator=message.IndexOf(" — ",StringComparison.Ordinal);
            failures.Add(separator>0?new(message[..separator],message[(separator+3)..]):new(null,message));
        }
        // 表の無いスキーマにも、ビューや関数を作れるようにする。
        target=target with{Schemas=[..target.Schemas,..objects.Select(static item=>item.Definition.Schema).Except(target.Schemas.Select(static schema=>schema.Name),StringComparer.Ordinal).Select(static name=>new SchemaCatalog(name,[]))]};
        var script=new PostgreSqlSchemaScript(target,objects.Select(static item=>(item.Definition.Schema,item.Definition.Name)),failures,
            objects.Where(static item=>item.Kind==CompatibilityObjectKind.ScalarFunction).Select(item=>source!.Function(item.Definition.Schema,item.Definition.Name)!),catalog.FullRowTables);
        var definitions=SqlObjectOrder.Sort([..objects.Select(static item=>item.Definition).Where(item=>!script.Functions.Contains((item.Schema,item.Name)))])
            .SelectMany(static item=>new[]{item.Definition}.Concat(item.Following).Select(sql=>new PostgreSqlStatement(item.Schema+"."+item.Name,sql))).ToArray();
        var differences=script.Differences.Concat(objects.Where(static item=>item.Kind==CompatibilityObjectKind.StoredProcedure&&item.Definition.Definition.StartsWith("CREATE FUNCTION",StringComparison.Ordinal))
            .Select(static item=>new CompatibilityIssue(item.Kind,item.Definition.Schema,item.Definition.Name,null,"POSTGRESQL_PROCEDURE_CALL",CallNotice(item.Definition.Definition),[])));
        PostgreSqlStatement[] main=[..script.BeforeRows,..script.AfterRows(!options.SchemaOnly),..definitions];
        IReadOnlyList<PostgreSqlStatement> support=[];
        try{support=[..PostgreSqlSupport.Statements(main.Select(static item=>item.Sql)).Select(static sql=>new PostgreSqlStatement(PostgreSqlSupport.Schema,sql))];}
        catch(NotSupportedException error){failures.Add(new(null,error.Message));}
        // 行を全部読むのは、形の問題が無くなってからにする。
        if(!options.SchemaOnly&&failures.Count==0){
            using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
            using(var read=ExportRowReader.BeginRead(database,token)){
                foreach(var table in tables){
                    foreach(var problem in new PostgreSqlExportRows(target,table).Problems(read,[..script.WideKeys.Where(key=>key.Table==table.Schema+"."+table.Name).Select(static key=>(key.Name,key.Columns))],token)){failures.Add(new(table.Schema+"."+table.Name,problem));}
                }
            }
        }
        return new(tables,issues,[..differences],target,[..support,..script.BeforeRows],[..script.AfterRows(!options.SchemaOnly),..definitions]){Objects=ExportedObject.From(objects)};

        // 参照先を外した外部キーは作れない。
        TableCatalog Kept(string schema,TableCatalog table){
            foreach(var key in table.ForeignKeys.Where(Lost)){
                issues.Add(new(CompatibilityObjectKind.Constraint,schema,table.Name,null,"EXCLUDED_FOREIGN_KEY",$"参照先 {key.ReferencedSchema}.{key.ReferencedTable} を外したため、外部キー {key.Name} を作れません。",[]));
            }
            return table with{ForeignKeys=[..table.ForeignKeys.Where(key=>!Lost(key))]};
        }
        bool Lost(ForeignKeyCatalog key)=>excluded.Contains(key.ReferencedSchema+"."+key.ReferencedTable);
    }
    // 手続きが関数になると、呼ぶ側の書き方が変わる。何を直すかを知らせる。
    private static string CallNotice(string definition){
        if(!definition.Contains(") RETURNS SETOF refcursor LANGUAGE plpgsql AS ",StringComparison.Ordinal)){return "行を返す手続きなので、PostgreSQL では関数になります。CALL ではなく SELECT * FROM で呼びます。";}
        return "結果の表を2つ以上返すか、行と戻り値の両方を返す手続きなので、PostgreSQL では、結果の表を指すカーソルの名前を順に返す関数になります。"
            +"呼ぶ側は、取引を始めて SELECT * FROM で呼び、返った名前の順に FETCH ALL FROM \"名前\" で全部の表を読んでから、取引を確定してください。"
            +(definition.Contains("RETURN NEXT \"@@status\";",StringComparison.Ordinal)?"最後の表は、戻り値を持つ1行です。":"")
            +"同じ取引の中でもう一度呼ぶ前には、前の呼び出しのカーソルを CLOSE してください。";
    }
    private static PostgreSqlExportPlan Checked(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,CancellationToken token){
        var failures=new List<ExportFailure>();
        var plan=Plan(catalog,options,database,failures,token);
        return failures.Count==0?plan:throw new InvalidDataException(string.Join("\n",failures.Select(static failure=>failure.Object is null?failure.Reason:failure.Object+" — "+failure.Reason)));
    }

    // ---- DB への書き出し ----
    internal override async Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        this.ValidateName(options.DatabaseName);
        var plan=Checked(catalog,options,database,token);
        // 作りかけの DB を消すときに、使い回しの接続が残らないようにする。
        var settings=new NpgsqlConnectionStringBuilder(options.ConnectionString){Pooling=false,CommandTimeout=0};
        settings.Database??="postgres";
        await using var server=new NpgsqlConnection(settings.ConnectionString);
        await server.OpenAsync(token).ConfigureAwait(false);
        if(server.PostgreSqlVersion.Major<MinimumVersion){throw new InvalidDataException(VersionProblem(server.PostgreSqlVersion.Major));}
        var name="\""+options.DatabaseName.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";
        // 作る途中で止めると、作れたかどうかが分からず、空の DB が残りうる。最後まで待ち、取り消しは、この後の作業で確かめる。
        token.ThrowIfCancellationRequested();
        // 列と式には、比べ方を必ず書く。サーバーの設定で答えが変わらないように、DB の既定も決めておく。
        try{await ExecuteAsync(server,"CREATE DATABASE "+name+" TEMPLATE template0 ENCODING 'UTF8' LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8' LOCALE 'C'",CancellationToken.None).ConfigureAwait(false);}
        catch(PostgresException error)when(error.SqlState==PostgresErrorCodes.DuplicateDatabase){throw new InvalidDataException($"PostgreSQL に DB '{options.DatabaseName}' が既にあります。別の名前を指定してください。",error);}
        var identity=await IdentityAsync().ConfigureAwait(false);
        try{return await FillAsync().ConfigureAwait(false);}
        catch(Exception error){
            // 前からある DB を消さないように、自分が作った DB のままであることを確かめてから消す。
            try{
                if(identity is not null&&Equals(await IdentityAsync().ConfigureAwait(false),identity)){await ExecuteAsync(server,"DROP DATABASE "+name+" WITH (FORCE)",CancellationToken.None).ConfigureAwait(false);}
            }catch(NpgsqlException left){
                throw new InvalidDataException($"書き出しに失敗し、作りかけの DB '{options.DatabaseName}' も消せませんでした。手で消してください。失敗の理由: {error.Message} 消せない理由: {left.Message}",error);
            }
            throw;
        }

        async Task<object?> IdentityAsync(){
            await using var command=new NpgsqlCommand("SELECT oid::bigint FROM pg_catalog.pg_database WHERE datname=$1",server){Parameters={new(){Value=options.DatabaseName}}};
            return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
        }
        async Task<IReadOnlyDictionary<string,long>> FillAsync(){
            await using var connection=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString){Database=options.DatabaseName}.ConnectionString);
            await connection.OpenAsync(token).ConfigureAwait(false);
            await using var transaction=await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            foreach(var setting in session){await ExecuteAsync(connection,setting,token).ConfigureAwait(false);}
            foreach(var statement in plan.Before){await RunAsync(connection,statement,token).ConfigureAwait(false);}
            var rows=new Dictionary<string,long>(StringComparer.Ordinal);
            if(!options.SchemaOnly){
                using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
                using(var read=ExportRowReader.BeginRead(database,token)){
                    foreach(var table in plan.Tables){
                        token.ThrowIfCancellationRequested();
                        var source=new PostgreSqlExportRows(plan.Target,table);
                        rows.Add(table.Schema+"."+table.Name,await Named(table.Schema+"."+table.Name,async ()=>{
                            await using var copy=await connection.BeginTextImportAsync(source.Copy,token).ConfigureAwait(false);
                            return await source.WriteAsync(read,block=>copy.WriteAsync(block,token),progress,token).ConfigureAwait(false);
                        }).ConfigureAwait(false));
                    }
                }
            }
            finalizing?.Invoke();
            foreach(var table in plan.Tables.Where(table=>rows.ContainsKey(table.Schema+"."+table.Name))){
                var key=table.Schema+"."+table.Name;
                await using var command=new NpgsqlCommand($"SELECT count(*) FROM {Quote(table.Schema)}.{Quote(table.Name)}",connection);
                var actual=(long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
                if(actual!=rows[key]){throw new InvalidDataException($"表 {key} の件数が合いません。書いた {rows[key]} 件、PostgreSQL {actual} 件。");}
            }
            foreach(var statement in plan.After){await RunAsync(connection,statement,token).ConfigureAwait(false);}
            token.ThrowIfCancellationRequested();
            // 確定の途中で止めると、書けたかどうかが分からなくなる。
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return rows;
        }
    }
    internal static string VersionProblem(int version)=>string.Create(CultureInfo.InvariantCulture,$"PostgreSQL {MinimumVersion} 以上へ書き出せます。出力先は {version} です。");
    private static string Text(string value)=>"'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
    private static string Quote(string name)=>"\""+name.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";
    // 名前や値の読み方を、サーバーの設定に左右されないようにする。
    private static readonly string[] session=["SET LOCAL search_path=pg_catalog;","SET LOCAL standard_conforming_strings=on;","SET LOCAL client_min_messages=warning;"];
    // Npgsql は、関数の本体の中の ; でも文を分けてしまう。文字の定数に入れて、サーバーに実行させる。
    private static Task RunAsync(NpgsqlConnection connection,PostgreSqlStatement statement,CancellationToken token)=>Named(statement.Name,async ()=>{
        await ExecuteAsync(connection,"DO "+Text("BEGIN EXECUTE "+Text(statement.Sql)+"; END"),token).ConfigureAwait(false);
        return 0;
    });
    // 失敗の知らせに、どの表や定義かを足す。
    private static async Task<T> Named<T>(string name,Func<Task<T>> run){
        try{return await run().ConfigureAwait(false);}
        catch(PostgresException error)when(error.SqlState!=PostgresErrorCodes.QueryCanceled){
            throw new InvalidDataException($"{name} — PostgreSQL が断りました(番号 {error.SqlState}): {error.MessageText}{(error.Detail is null?"":" "+error.Detail)}",error);
        }
    }
    private static async Task ExecuteAsync(NpgsqlConnection connection,string sql,CancellationToken token){
        await using var command=new NpgsqlCommand(sql,connection);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    // ---- SQL ファイルへの書き出し ----
    /// <summary>空の DB へ psql で流せる、1つのファイルを書く。</summary>
    internal override async Task WriteScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var plan=Checked(catalog,options,database,token);
        var staged=destination+"."+Guid.NewGuid().ToString("N")+".pending";
        var owned=false;
        try{
            await using(var stream=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous)){
                owned=true;
                await using var writer=new StreamWriter(stream,new UTF8Encoding(false,true),65536){NewLine="\n"};
                await Line(FormattableString.Invariant($"""
                    -- PostgreSQL {MinimumVersion} 以上の、文字コードが UTF8 の空の DB へ、psql で流してください。
                    -- 例: psql -X -d 空のDBの名前 -f このファイル
                    \set ON_ERROR_STOP on
                    SET client_encoding='UTF8';
                    BEGIN;
                    DO $$ BEGIN
                        IF current_setting('server_version_num')::integer<{MinimumVersion}0000 THEN RAISE EXCEPTION 'PostgreSQL {MinimumVersion} 以上が要ります。'; END IF;
                        IF current_setting('server_encoding')<>'UTF8' THEN RAISE EXCEPTION 'DB の文字コードを UTF8 にしてください。'; END IF;
                    END $$;
                    """)).ConfigureAwait(false);
                foreach(var statement in session.Concat(plan.Before.Select(static item=>item.Sql))){await Line(statement).ConfigureAwait(false);}
                if(!options.SchemaOnly){
                    using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
                    using(var read=ExportRowReader.BeginRead(database,token)){
                        foreach(var table in plan.Tables){
                            var source=new PostgreSqlExportRows(plan.Target,table);
                            await Line(source.Copy+";").ConfigureAwait(false);
                            await source.WriteAsync(read,block=>writer.WriteAsync(block,token),progress,token).ConfigureAwait(false);
                            await Line("\\.").ConfigureAwait(false);
                        }
                    }
                }
                finalizing?.Invoke();
                foreach(var statement in plan.After){await Line(statement.Sql).ConfigureAwait(false);}
                await Line("COMMIT;").ConfigureAwait(false);
                await writer.FlushAsync(token).ConfigureAwait(false);

                Task Line(string text)=>writer.WriteLineAsync(text.AsMemory(),token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staged,destination);
            owned=false;
        }finally{
            if(owned){File.Delete(staged);}
        }
    }
}
