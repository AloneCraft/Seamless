using System;
using System.Data.Common;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Seamless.Database.SqlServer;

internal static class RestoreRegressionSource
{
    private const string DataDirectory = "/var/opt/mssql/data";

    public static async Task Main(string[] args)
    {
        if (args.Length != 2 || args[0] is not ("AdventureWorks2016_EXT" or "TPC_C"))
        {
            throw new ArgumentException("Specify a regression source database and its staged backup.");
        }

        var database = args[0];
        var backup = args[1];
        if (!OperatingSystem.IsLinux()
            || !Path.IsPathFullyQualified(backup)
            || Path.GetFullPath(backup) != backup
            || !File.Exists(backup))
        {
            throw new InvalidOperationException("A staged backup in the dedicated Linux environment is required.");
        }

        var options = new SqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"))
        {
            InitialCatalog = "master",
            Pooling = false,
            ApplicationName = "SeamlessDB query regression source restore",
        };
        if (options.DataSource != "127.0.0.1,15468")
        {
            throw new InvalidOperationException("Expected the dedicated SQL Server endpoint.");
        }

        await using var connection = new SqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF (SELECT host_platform FROM sys.dm_os_host_info)<>N'Linux'
                OR CONVERT(int,SERVERPROPERTY('ProductMajorVersion'))<>17
                OR NOT EXISTS (SELECT 1 FROM sys.dm_exec_connections WHERE session_id=@@SPID AND local_tcp_port=15468)
                OR NOT EXISTS (
                    SELECT 1 FROM sys.master_files
                    WHERE database_id=DB_ID(N'AdventureWorks2025') AND file_id=1
                      AND physical_name=N'/var/opt/mssql/data/AdventureWorks2025.mdf')
                THROW 51000,N'Expected the dedicated regression fixture.',1;
            IF DB_ID(@database) IS NOT NULL
                THROW 51001,N'The regression source database already exists.',1;
            """;
        command.Parameters.AddWithValue("@database", database);
        await command.ExecuteNonQueryAsync();
        command.Parameters.Clear();

        var backupLiteral = "N'" + backup.Replace("'", "''", StringComparison.Ordinal) + "'";
        command.CommandTimeout = 0;
        command.CommandText = $"RESTORE HEADERONLY FROM DISK={backupLiteral};";
        await using (var header = await command.ExecuteReaderAsync())
        {
            if (!await IsExpectedBackupAsync(header, database))
            {
                throw new InvalidDataException("Expected one full backup set for the required regression source.");
            }
        }

        command.CommandText = $"RESTORE VERIFYONLY FROM DISK={backupLiteral};";
        await command.ExecuteNonQueryAsync();
        var storage = new SqlServerSampleStorage(DataDirectory, DataDirectory);
        await new SqlServerSamplePreparer(options.ConnectionString, storage: storage)
            .RestoreBackupAsync(database, backup);
        Console.WriteLine($"Restored regression source {database} from a verified full backup.");
    }

    internal static async Task<bool> IsExpectedBackupAsync(DbDataReader header, string database) =>
        await header.ReadAsync()
        && header.GetString(header.GetOrdinal("DatabaseName")) == database
        && IsOne(header.GetValue(header.GetOrdinal("BackupType")))
        && IsOne(header.GetValue(header.GetOrdinal("Position")))
        && !await header.ReadAsync();

    private static bool IsOne(object value) => value switch
    {
        byte number => number == 1,
        short number => number == 1,
        _ => false,
    };
}
