using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.MySql;

/// <summary>
/// MySQL への書き出し。新しい DB を作り、表、関数、ビュー、手続き、行、外部キー、トリガーの順に入れる。
/// MySQL は表を作るたびに取引を確定するので、途中で止めたら、この処理が作った DB を消す。前からある DB には触れない。
/// </summary>
/// <param name="connect">接続の文字から、開いた接続を作る。</param>
internal sealed class MySqlDatabaseExporter(Func<string,CancellationToken,Task<DbConnection>> connect):DatabaseExporter{
    // 確かめた版より前では動かさない。
    private static readonly Version minimum=new(8,4);
    // SQL ファイルの1つの文の長さの上限。mysql の初めの設定で受け取れる長さ。
    private const long scriptBytes=16<<20;
    private const string delimiter="//seamless//";
    private static readonly HashSet<string> systemNames=new(StringComparer.OrdinalIgnoreCase){"mysql","information_schema","performance_schema","sys"};

    internal override void ValidateName(string database){
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if(systemNames.Contains(database)){throw new ArgumentException("MySQL が使う DB には書き出せません。 "+database);}
        if(database.Length>64||database.EndsWith(' ')||database.Any(static letter=>char.IsControl(letter)||char.IsSurrogate(letter)||letter is '/' or '\\' or '.')){
            throw new ArgumentException("MySQL の DB の名前に使えません。64文字まで、記号の / \\ . と絵文字は使えません。 "+database);
        }
    }

    /// <summary>書き出せない版なら、その理由。</summary>
    internal static string? VersionProblem(string version)=>version.Contains("MariaDB",StringComparison.OrdinalIgnoreCase)||!Version.TryParse(version.Split('-')[0],out var number)||number<minimum
        ?"MySQL 8.4 以上へ書き出せます。書き出し先の版: "+version:null;
    /// <summary>同じ名前の DB があるか。</summary>
    internal static async Task<bool> ExistsAsync(DbConnection connection,string database,CancellationToken token)=>
        await Read(connection,"SELECT COUNT(*) FROM information_schema.schemata WHERE schema_name="+new MySqlWriter().Literal(database),token).ConfigureAwait(false) is not 0L;

    /// <summary>書き出す物。</summary>
    /// <param name="Definitions">関数、ビュー、手続き。作れる順に並ぶ。</param>
    /// <param name="Triggers">トリガー。行を入れるときに動かないように、最後に作る。</param>
    private sealed record Plan(IReadOnlyList<ExportTable> Tables,IReadOnlyList<CompatibilityIssue> Issues,IReadOnlyList<CompatibilityIssue> Differences,
        MySqlSchemaScript Schema,IReadOnlyList<string> Definitions,IReadOnlyList<string> Triggers,IReadOnlyDictionary<ExportTable,MySqlRowWriter> Writers,string? Collation):DatabaseExportPlan(Tables,Issues,Differences,null);

    internal override DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token){
        var plan=Prepare(catalog,options,database.GetType(),failures,token);
        if(!options.SchemaOnly&&plan.Writers.Count>0){
            using var reader=ExportRowReader.BeginRead(database,token);
            foreach(var (table,writer) in plan.Writers){
                using var rows=Rows(reader,table,plan,null);
                foreach(var problem in writer.Problems(rows,token)){failures.Add(new(table.Schema+"."+table.Name,problem));}
            }
        }
        return plan;
    }
    private static Plan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,Type database,ICollection<ExportFailure> failures,CancellationToken token){
        var excluded=new HashSet<string>(options.ExcludedTables,StringComparer.OrdinalIgnoreCase);
        var excludedViews=new HashSet<string>(options.ExcludedViews,StringComparer.OrdinalIgnoreCase);
        var tables=catalog.Tables.Where(table=>!excluded.Contains(table.Schema+"."+table.Name)).ToArray();
        var issues=new List<CompatibilityIssue>();
        foreach(var issue in catalog.Issues.Where(issue=>!excluded.Contains(issue.Schema+"."+issue.Name)&&!excludedViews.Contains(issue.Schema+"."+issue.Name))){
            failures.Add(new(issue.Schema+"."+issue.Name,(issue.Column is null?"":"列 "+issue.Column+" — ")+issue.Difference));
        }
        // 元の DB の権限と行ごとの守りは、ほかの製品への書き出しと同じく、持っていかない。
        var target=PublishedSqlObjects.BindAuthoredTableRules(database,SqlServer.SqlServerDatabaseExporter.WithoutSourceAccessRestrictions(catalog.Catalog),token);
        target=target with{Schemas=[..target.Schemas.Select(schema=>new SchemaCatalog(schema.Name,[..schema.Tables.Where(table=>!excluded.Contains(schema.Name+"."+table.Name)).Select(table=>Filter(schema.Name,table))],schema.Views,schema.Routines))]};
        var errors=new List<string>();
        // トリガーが呼ぶ手続きと関数は、トリガーを書く所で確かめる。MySQL では、失敗を記録する手続きを呼ばない。
        var withoutTriggers=target with{Schemas=[..target.Schemas.Select(static schema=>schema with{Tables=[..schema.Tables.Select(static table=>table with{Triggers=[]})]})]};
        var fired=MySqlExportTriggers.Fired(target);
        NativeTypeSource? source=null;
        var answers=new List<CompatibilityIssue>();
        var objects=PublishedSqlObjects.ReadObjects(database,withoutTriggers,catalog.Views.Where(view=>!excludedViews.Contains(view.Schema+"."+view.Name)).Select(static view=>(view.Schema,view.Name)),
            catalog.Routines.Select(static routine=>(routine.Schema,routine.Name)),token,excludedViews,errors,SqlVendor.MySql,types=>{
                source=types;
                return new MySqlWriter(types){Excluded=excludedViews,Fired=fired,Differences=answers};
            });
        foreach(var message in errors){
            var separator=message.IndexOf(" — ",StringComparison.Ordinal);
            failures.Add(separator>0?new(message[..separator],message[(separator+3)..]):new(null,message));
        }
        // 列の型は、目録だけで決まる。
        var types=new NativeTypeSource(target,new("","",[],[]));
        var script=MySqlSchemaScript.Create(target,types,failures);
        var triggers=new MySqlExportTriggers(target,source??types,catalog.FullRowTables,objects.Where(static item=>item.Kind==CompatibilityObjectKind.ScalarFunction).Select(static item=>(item.Definition.Schema,item.Definition.Name)).ToHashSet(),failures);
        var definitions=Ordered(objects,target,triggers.Statements,failures);
        var writer=new MySqlWriter(types);
        var writers=new Dictionary<ExportTable,MySqlRowWriter>();
        foreach(var table in tables.Where(table=>failures.All(failure=>failure.Object!=table.Schema+"."+table.Name))){
            var known=target.Schemas.Single(schema=>schema.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
            writers.Add(table,new(writer.Relation(table.Schema,table.Name),[..table.Columns.Where(column=>known.Columns.Single(item=>item.Name==column.Name).ComputedDefinition is null)
                .Select(column=>new MySqlRowColumn(column.Name,writer.Quote(column.Name),types.Column(table.Schema,table.Name,column.Name)!))]));
        }
        return new(tables,issues,[..script.Differences,..answers,..CallDifferences(objects),..triggers.Differences],script,definitions,triggers.Statements,writers,MySqlSupport.Collation(types.DefaultCollation)){Objects=ExportedObject.From(objects)};

        // 外した表を参照する外部キーは作れないので、それも外す。
        TableCatalog Filter(string schema,TableCatalog table){
            foreach(var key in table.ForeignKeys.Where(key=>excluded.Contains(key.ReferencedSchema+"."+key.ReferencedTable))){
                issues.Add(new(CompatibilityObjectKind.Constraint,schema,table.Name,null,"EXCLUDED_FOREIGN_KEY",$"参照先 {key.ReferencedSchema}.{key.ReferencedTable} を外したため、外部キー {key.Name} を作れません。",[]));
            }
            return table with{ForeignKeys=[..table.ForeignKeys.Where(key=>!excluded.Contains(key.ReferencedSchema+"."+key.ReferencedTable))]};
        }
    }
    // 呼び方が、元の手続きと変わる所。
    private static IEnumerable<CompatibilityIssue> CallDifferences(IReadOnlyList<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> objects){
        foreach(var (definition,kind) in objects.Where(static item=>item.Kind==CompatibilityObjectKind.StoredProcedure)){
            CompatibilityIssue Issue(string code,string text)=>new(kind,definition.Schema,definition.Name,null,code,text,[]);
            if(definition.Definition.Contains(MySqlWriter.OmittedDefaults,StringComparison.Ordinal)){yield return Issue("MYSQL_PARAMETER_DEFAULT","MySQL の手続きは引数を省けません。元の既定値は、手続きの説明(COMMENT)に書きました。呼ぶ側が渡してください。");}
            if(definition.Definition.Contains(MySqlWriter.StatusParameter,StringComparison.Ordinal)){yield return Issue("MYSQL_RETURN_VALUE","MySQL の手続きには戻り値がありません。最後に足した出力引数 @@return で受け取ってください。");}
            if(definition.Definition.Contains(MySqlWriter.RefusesOpenTransaction,StringComparison.Ordinal)){yield return Issue("MYSQL_OPEN_TRANSACTION","取引を使う手続きなので、開いている取引の中から呼ぶとエラーになります。MySQL では、取引の中で新しい取引を始めると、外側の取引が確定してしまうためです。");}
        }
    }
    // 関数、ビュー、手続きの順に並べる。ビューは、読むビューを先に作る。関数と手続きは、中で使う物が後からできてもよい。
    private static List<string> Ordered(IReadOnlyList<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> objects,DatabaseCatalog catalog,IReadOnlyList<string> triggers,ICollection<ExportFailure> failures){
        var writer=new MySqlWriter();
        var relations=catalog.Schemas.SelectMany(schema=>schema.Tables.Select(table=>Raw(schema.Name,table.Name))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var views=new Dictionary<string,ExportSourceDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach(var (definition,_) in objects.Where(static item=>item.Kind==CompatibilityObjectKind.View)){
            var name=Raw(definition.Schema,definition.Name);
            if(relations.Add(name)){views.Add(name,definition);}else{failures.Add(new(definition.Schema+"."+definition.Name,"MySQL の名前が、ほかの表かビューと同じになります。 "+name));}
        }
        var result=objects.Where(static item=>item.Kind==CompatibilityObjectKind.ScalarFunction).SelectMany(static item=>Statements(item.Definition)).ToList();
        var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var name in views.Keys){Add(name);}
        result.AddRange(objects.Where(static item=>item.Kind is not(CompatibilityObjectKind.ScalarFunction or CompatibilityObjectKind.View)).SelectMany(static item=>Statements(item.Definition)));
        return [..writer.Prerequisites([..result,..triggers]),..result];

        string Raw(string schema,string name){
            try{return writer.Relation(schema,name);}catch(NotSupportedException){return "";}
        }
        void Add(string name){
            if(!visited.Add(name)){return;}
            var statements=Statements(views[name]).ToArray();
            foreach(var other in views.Keys.Where(other=>statements.Any(statement=>Regex.IsMatch(statement,"(?<! AS) "+Regex.Escape(other),RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)))){Add(other);}
            result.AddRange(statements);
        }
    }
    private static IEnumerable<string> Statements(ExportSourceDefinition definition)=>[definition.Definition,..definition.Following];
    private static ExportRowReader Rows(IDisposable reader,ExportTable table,Plan plan,IProgress<GeneratedTableLoadProgress>? progress){
        var names=plan.Writers[table].Names;
        return new(ExportRowReader.Rows(reader,table.ObjectName),[..table.Columns.Where(column=>names.Contains(column.Name))],progress,table.Schema+"."+table.Name);
    }
    private static Plan Complete(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,CancellationToken token){
        var failures=new List<ExportFailure>();
        var plan=Prepare(catalog,options,database.GetType(),failures,token);
        return failures.Count==0?plan:throw new InvalidDataException("書き出せない物があります。\n"+string.Join("\n",failures.Select(static failure=>failure.Object+" — "+failure.Reason)));
    }
    private static string Create(string name,Plan plan)=>"CREATE DATABASE "+name+" CHARACTER SET utf8mb4"+(plan.Collation is{} collation?" COLLATE "+collation:"");

    internal override async Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        this.ValidateName(options.DatabaseName);
        var plan=Complete(catalog,options,database,token);
        var name=new MySqlWriter().Quote(options.DatabaseName);
        var connection=await connect(options.ConnectionString,token).ConfigureAwait(false);
        try{
            var version=(string)(await Read(connection,"SELECT VERSION()",token).ConfigureAwait(false))!;
            if(VersionProblem(version) is{} old){throw new NotSupportedException(old);}
            if(await ExistsAsync(connection,options.DatabaseName,token).ConfigureAwait(false)){throw new InvalidOperationException($"MySQL に DB '{options.DatabaseName}' が既にあります。別の名前を指定してください。");}
            await Run(connection,MySqlSupport.Session,token).ConfigureAwait(false);
            await Run(connection,"SET autocommit=1,foreign_key_checks=1,unique_checks=1",token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // できたかどうかが分からなくならないように、作る文だけは途中で止めない。前からある DB なら、ここでエラーになる。
            await Run(connection,Create(name,plan),CancellationToken.None).ConfigureAwait(false);
            try{return await this.Fill(connection,name,database,options,plan,progress,finalizing,token).ConfigureAwait(false);}
            catch(Exception error){
                await connection.DisposeAsync().ConfigureAwait(false);
                await this.Remove(options,name,error).ConfigureAwait(false);
                throw;
            }
        }finally{await connection.DisposeAsync().ConfigureAwait(false);}
    }
    private async Task<IReadOnlyDictionary<string,long>> Fill(DbConnection connection,string name,DatabaseContainer database,DatabaseExportOptions options,Plan plan,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        await Run(connection,"USE "+name,token).ConfigureAwait(false);
        foreach(var statement in plan.Schema.Tables.Concat(plan.Definitions)){await Write(connection,statement,token).ConfigureAwait(false);}
        var counts=new Dictionary<string,long>(StringComparer.Ordinal);
        if(!options.SchemaOnly){
            var limit=Convert.ToInt64(await Read(connection,"SELECT @@max_allowed_packet",token).ConfigureAwait(false),CultureInfo.InvariantCulture)-1024;
            using var reader=ExportRowReader.BeginRead(database,token);
            foreach(var table in plan.Tables){
                var full=table.Schema+"."+table.Name;
                using var rows=Rows(reader,table,plan,progress);
                foreach(var statement in plan.Writers[table].Statements(rows,limit)){await Write(connection,statement,token).ConfigureAwait(false);}
                counts.Add(full,rows.Count);
                progress?.Report(new(full,rows.Count,true));
            }
        }
        finalizing?.Invoke();
        foreach(var table in plan.Tables.Where(table=>counts.ContainsKey(table.Schema+"."+table.Name))){
            var expected=counts[table.Schema+"."+table.Name];
            var actual=Convert.ToInt64(await Read(connection,"SELECT COUNT(*) FROM "+plan.Writers[table].Table,token).ConfigureAwait(false),CultureInfo.InvariantCulture);
            if(actual!=expected){throw new InvalidDataException($"表 {table.Schema}.{table.Name} の件数が合いません。書いた {expected} 件、MySQL {actual} 件。");}
        }
        // 外部キーは、行がそろってから、全部の行を確かめて作る。
        foreach(var statement in plan.Schema.ForeignKeys.Concat(plan.Triggers)){await Write(connection,statement,token).ConfigureAwait(false);}
        return counts;
    }
    // この処理が作った DB を消す。元の接続は切れていることがあるので、つなぎ直す。
    private async Task Remove(DatabaseExportOptions options,string name,Exception reason){
        try{
            await using var connection=await connect(options.ConnectionString,CancellationToken.None).ConfigureAwait(false);
            await Run(connection,"DROP DATABASE "+name,CancellationToken.None).ConfigureAwait(false);
        }catch(Exception error){
            throw new InvalidDataException($"書き出しを途中で止めましたが、作りかけの DB '{options.DatabaseName}' を消せませんでした。手で消してください。消せない理由: {error.Message}\n止めた理由:",reason);
        }
    }
    // MySQL の失敗の文だけでは、どの表か、どの定義かが分からない。
    private static async Task Write(DbConnection connection,string statement,CancellationToken token){
        try{await Run(connection,statement,token).ConfigureAwait(false);}
        catch(DbException error)when(!token.IsCancellationRequested){throw new InvalidDataException(Regex.Match(statement,"`(?:[^`]|``)+`").Value+" を書き出せません。",error);}
    }
    private static async Task Run(DbConnection connection,string sql,CancellationToken token){
        await using var command=connection.CreateCommand();
        command.CommandText=sql;
        command.CommandTimeout=0;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
    private static async Task<object?> Read(DbConnection connection,string sql,CancellationToken token){
        await using var command=connection.CreateCommand();
        command.CommandText=sql;
        command.CommandTimeout=0;
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false);
    }

    /// <summary>mysql で流せる SQL ファイルを1つ作る。同じ名前の DB があれば、最初の文で止まる。</summary>
    internal override async Task WriteScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token){
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        this.ValidateName(options.DatabaseName);
        var plan=Complete(catalog,options,database,token);
        var name=new MySqlWriter().Quote(options.DatabaseName);
        var staged=destination+"."+Guid.NewGuid().ToString("N")+".pending";
        var owned=false;
        try{
            await using(var stream=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous)){
                owned=true;
                await using var writer=new StreamWriter(stream,new UTF8Encoding(false)){NewLine="\n"};
                await writer.WriteLineAsync("-- MySQL 8.4 以上で、mysql に読ませて使う。途中で止まったら、作りかけの DB を消してからやり直す。").ConfigureAwait(false);
                // 関数の中の ; で文が切れないように、区切りを変える。
                await writer.WriteLineAsync("DELIMITER "+delimiter).ConfigureAwait(false);
                foreach(var statement in new[]{MySqlSupport.Session,"SET autocommit=1,foreign_key_checks=1,unique_checks=1",Create(name,plan),"USE "+name}.Concat(plan.Schema.Tables).Concat(plan.Definitions)){await Write(statement).ConfigureAwait(false);}
                if(!options.SchemaOnly){
                    using var reader=ExportRowReader.BeginRead(database,token);
                    foreach(var table in plan.Tables){
                        using var rows=Rows(reader,table,plan,progress);
                        foreach(var statement in plan.Writers[table].Statements(rows,scriptBytes)){await Write(statement).ConfigureAwait(false);}
                        progress?.Report(new(table.Schema+"."+table.Name,rows.Count,true));
                    }
                }
                finalizing?.Invoke();
                foreach(var statement in plan.Schema.ForeignKeys.Concat(plan.Triggers)){await Write(statement).ConfigureAwait(false);}

                async Task Write(string statement){
                    await writer.WriteAsync(statement.AsMemory(),token).ConfigureAwait(false);
                    await writer.WriteLineAsync("\n"+delimiter).ConfigureAwait(false);
                }
            }
            File.Move(staged,destination);
            owned=false;
        }finally{
            if(owned){File.Delete(staged);}
        }
    }
}
