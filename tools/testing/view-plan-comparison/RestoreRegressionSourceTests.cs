using System;
using System.Data;
using System.Threading.Tasks;

internal static class RestoreRegressionSourceTests
{
    public static async Task Main()
    {
        await Check(typeof(byte), typeof(short), "AdventureWorks2016_EXT", 1, 1, 1, true);
        await Check(typeof(short), typeof(byte), "AdventureWorks2016_EXT", 1, 1, 1, true);
        await Check(typeof(short), typeof(short), "AdventureWorks2016_EXT", 1, 1, 1, true);
        await Check(typeof(byte), typeof(short), "OtherDatabase", 1, 1, 1, false);
        await Check(typeof(byte), typeof(short), "AdventureWorks2016_EXT", 2, 1, 1, false);
        await Check(typeof(byte), typeof(short), "AdventureWorks2016_EXT", 1, 2, 1, false);
        await Check(typeof(byte), typeof(short), "AdventureWorks2016_EXT", 1, 1, 2, false);
        await Check(typeof(byte), typeof(short), "AdventureWorks2016_EXT", 1, 1, 0, false);
        Console.WriteLine("8 backup header checks passed.");
    }

    private static async Task Check(Type typeColumn, Type positionColumn, string name,
        int backupType, int position, int count, bool expected)
    {
        using var table = new DataTable();
        table.Columns.Add("DatabaseName", typeof(string));
        table.Columns.Add("BackupType", typeColumn);
        table.Columns.Add("Position", positionColumn);
        for (var row = 0; row < count; row++)
        {
            table.Rows.Add(name, backupType, position);
        }

        using var header = table.CreateDataReader();
        if (await RestoreRegressionSource.IsExpectedBackupAsync(header, "AdventureWorks2016_EXT") != expected)
        {
            throw new InvalidOperationException(
                $"Unexpected header decision: {typeColumn.Name}, {positionColumn.Name}, {name}, {backupType}, {position}, {count}.");
        }
    }
}
