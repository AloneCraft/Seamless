using Microsoft.Data.SqlClient;

namespace Seamless.Tests;

internal static class SqlServerTestStorage{
    // 検証用SQL Server DBを作成する試験で、同じインスタンスへの作成・削除を直列にする。
    internal const string CollectionName="SQL Server fixture storage";

    internal static async Task<string> ResolveAsync(SqlConnection master){
        using var resource=typeof(SqlServerTestStorage).Assembly.GetManifestResourceStream("Seamless.Tests.Resolve-TestSqlDirectory.sql")
            ??throw new InvalidOperationException("検証用 SQL Server のパス確認用 SQL がありません。");
        using var reader=new StreamReader(resource);
        var sql=await reader.ReadToEndAsync();
        await using var command=new SqlCommand(sql,master);
        var linuxDirectory=OperatingSystem.IsLinux()
            ?Environment.GetEnvironmentVariable("SEAMLESS_TEST_SQLSERVER_LINUX_DATA_DIRECTORY")
            :null;
        if(linuxDirectory is not null&&(!Path.IsPathFullyQualified(linuxDirectory)||linuxDirectory=="/"||
            !StringComparer.Ordinal.Equals(linuxDirectory,Path.TrimEndingDirectorySeparator(Path.GetFullPath(linuxDirectory))))){
            throw new InvalidOperationException("検証用 SQL Server の Linux 保存先は正規化した絶対パスで指定してください。");
        }
        command.Parameters.Add("@expectedLinuxDirectory",global::System.Data.SqlDbType.NVarChar,260).Value=(object?)linuxDirectory??DBNull.Value;
        return (string)(await command.ExecuteScalarAsync()
            ??throw new InvalidOperationException("検証用 SQL Server の保存先を確認できません。"));
    }

    internal static async Task VerifyFilesAsync(SqlConnection master,string database,string directory,string? dataFileStem=null){
        var data=Path.Combine(directory,(dataFileStem??database)+".mdf");
        var log=Path.Combine(directory,database+"_log.ldf");
        await using var command=new SqlCommand("""
            SELECT CASE WHEN COUNT(CASE WHEN (type=0 AND physical_name=@data) OR (type=1 AND physical_name=@log) THEN 1 END)=2
                AND COUNT(CASE WHEN LEFT(physical_name,LEN(@directory))<>@directory THEN 1 END)=0
                THEN 1 ELSE 0 END
            FROM sys.master_files WHERE database_id=DB_ID(@name)
            """,master);
        command.Parameters.AddWithValue("@name",database);
        command.Parameters.AddWithValue("@data",data);
        command.Parameters.AddWithValue("@log",log);
        command.Parameters.AddWithValue("@directory",directory+Path.DirectorySeparatorChar);
        if(await command.ExecuteScalarAsync() is not 1){throw new InvalidOperationException("検証用 DB のデータとログが指定した保存先にありません: "+database);}
    }

    internal static async Task RestoreFileAsync(SqlConnection master,string masterConnectionString,string database,string directory,string file,string? collation=null,string? dataFileStem=null){
        static string Literal(string value)=>"N'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
        static string Identifier(string value)=>"["+value.Replace("]","]]",StringComparison.Ordinal)+"]";
        if(collation is not null&&(collation.Length is 0 or >128||collation.Any(static c=>!char.IsAsciiLetterOrDigit(c)&&c!='_'))){
            throw new ArgumentException("SQL Server の照合順序名が正しくありません。",nameof(collation));
        }
        var prefix=Path.Combine(directory,database);
        var data=Path.Combine(directory,(dataFileStem??database)+".mdf");
        var createSql=$"CREATE DATABASE {Identifier(database)} ON (NAME={Literal(database)},FILENAME={Literal(data)})"
            +$" LOG ON (NAME={Literal(database+"_log")},FILENAME={Literal(prefix+"_log.ldf")})"
            +(collation is null?"":" COLLATE "+collation);
        await using(var create=new SqlCommand(createSql,master)){await create.ExecuteNonQueryAsync();}
        await VerifyFilesAsync(master,database,directory,dataFileStem);
        // 開いた接続から認証情報が除かれるため、別セッションには呼び出し元の設定を使う。
        var settings=new SqlConnectionStringBuilder(masterConnectionString){InitialCatalog=database,Pooling=false};
        await using var target=new SqlConnection(settings.ConnectionString);
        await target.OpenAsync();
        using var script=File.OpenText(file);
        var batch=new global::System.Text.StringBuilder();
        var lineNumber=0;
        while(await script.ReadLineAsync() is{} line){
            lineNumber++;
            if(line.Equals("GO",StringComparison.Ordinal)){
                await using var restore=new SqlCommand(batch.ToString(),target);
                try{await restore.ExecuteNonQueryAsync();}
                catch(SqlException error){throw new InvalidDataException($"{file} の {lineNumber} 行目で終わるバッチに失敗しました。",error);}
                batch.Clear();
            }else{batch.AppendLine(line);}
        }
        if(batch.Length!=0){throw new InvalidDataException("SQL ファイルの最後にバッチ区切りの GO がありません。 "+file);}
    }

    internal static async Task DropAsync(SqlConnection master,string database,string directory,string? dataFileStem=null){
        // 時間切れなどの重い失敗の後は、State が Open でも接続が壊れている。つなぎ直さないと、DB が残り、元の失敗の理由も隠れる。
        await master.CloseAsync();
        await master.OpenAsync();
        await using var exists=new SqlCommand("SELECT DB_ID(@name);",master);
        exists.Parameters.AddWithValue("@name",database);
        var physicalPaths=new List<string>();
        if(await exists.ExecuteScalarAsync() is not DBNull and not null){
            await VerifyFilesAsync(master,database,directory,dataFileStem);
            await using(var paths=new SqlCommand("SELECT physical_name FROM sys.master_files WHERE database_id=DB_ID(@name);",master)){
                paths.Parameters.AddWithValue("@name",database);
                await using var entries=await paths.ExecuteReaderAsync();
                while(await entries.ReadAsync()){physicalPaths.Add(entries.GetString(0));}
            }
            var quoted="["+database.Replace("]","]]",StringComparison.Ordinal)+"]";
            // 復元先の接続を閉じた通常経路では、削除前のアクセスモード変更が不要。
            await using var drop=new SqlCommand($"""
                BEGIN TRY
                    DROP DATABASE {quoted};
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER()<>3702 THROW;
                    ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE {quoted};
                END CATCH;
                """,master);
            await drop.ExecuteNonQueryAsync();
        }
        await using var files=new SqlCommand("""
            SELECT CASE WHEN DB_ID(@name) IS NULL AND dataFile.file_exists=0 AND logFile.file_exists=0 THEN 1 ELSE 0 END
            FROM sys.dm_os_file_exists(@data) dataFile CROSS JOIN sys.dm_os_file_exists(@log) logFile;
            """,master);
        files.Parameters.AddWithValue("@name",database);
        files.Parameters.AddWithValue("@data",Path.Combine(directory,(dataFileStem??database)+".mdf"));
        files.Parameters.AddWithValue("@log",Path.Combine(directory,database+"_log.ldf"));
        if(await files.ExecuteScalarAsync() is not 1){
            throw new InvalidOperationException("検証用 DB とファイルの削除を確認できません: "+database);
        }
        foreach(var path in physicalPaths){
            await using var physical=new SqlCommand("SELECT CASE WHEN file_exists=1 OR file_is_a_directory=1 THEN 1 ELSE 0 END FROM sys.dm_os_file_exists(@path);",master);
            physical.Parameters.AddWithValue("@path",path);
            if(await physical.ExecuteScalarAsync() is not 0){
                throw new InvalidOperationException("検証用 DB の物理ファイルまたはディレクトリが残っています: "+path);
            }
        }
    }
}
