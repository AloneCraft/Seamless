using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

internal static class SqlPlans {
    static string Quote(string value) => "[" + value.Replace("]", "]]") + "]";
    static void Main(string[] args) {
        var input = JsonSerializer.Deserialize<string[][]>(File.ReadAllText(args[0]))!;
        if (input.Length != 145 ||
            input.Select(v => (v[0], v[1], v[2])).Distinct().Count() != 145)
            throw new InvalidDataException("Invalid view inventory");
        var settings = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"));
        if (settings.DataSource != "127.0.0.1,15468" || Environment.ProcessorCount != 1)
            throw new InvalidOperationException("Dedicated single CPU server required");
        var errors = 0;
        foreach (var view in input) {
            var dir = Path.Combine(args[1], view[0], view[1] + "." + view[2]);
            Directory.CreateDirectory(dir);
            try {
                settings.InitialCatalog = view[0];
                using var db = new SqlConnection(settings.ConnectionString);
                db.Open();
                var query = $"SELECT * FROM {Quote(view[1])}.{Quote(view[2])}";
                using var cmd = db.CreateCommand();
                cmd.CommandTimeout = 180;
                var natural = Capture(db, cmd, query + " OPTION (MAXDOP 1)");
                File.WriteAllText(Path.Combine(dir, "natural.sqlplan"), natural);
                var plan = XDocument.Parse(natural);
                foreach(var item in plan.Descendants().Where(e => e.Name.LocalName == "RunTimeInformation").ToArray()) item.Remove();
                var forced = query + " OPTION (MAXDOP 1, USE PLAN N'" + plan.ToString(SaveOptions.DisableFormatting).Replace("'", "''") + "')";
                // Keep the XML hint on the server between trials. Sending and parsing the
                // literal on every call measures an extra cost absent from normal execution.
                cmd.CommandText = "CREATE PROCEDURE #view_fixed AS " + forced;
                cmd.ExecuteNonQuery();
                const string execute = "EXEC #view_fixed";
                File.WriteAllText(Path.Combine(dir, "forced.sqlplan"), Capture(db, cmd, execute));
                var equality = new Database.Verification.RowBagVerifier().CompareAsync(
                    Values(db, query + " OPTION (MAXDOP 1)").ToAsyncEnumerable(),
                    Values(db, execute).ToAsyncEnumerable(),dir).GetAwaiter().GetResult();
                File.WriteAllText(Path.Combine(dir,"comparison.json"),JsonSerializer.Serialize(new {
                    equality.Equal, equality.ExpectedRows, equality.ActualRows
                }));
                if(!equality.Equal) throw new InvalidDataException(equality.Reason);
                var stats = new List<string>();
                db.InfoMessage += (_, e) => stats.Add(e.Message);
                using(var diag = db.CreateCommand()){
                    diag.CommandText = "SET STATISTICS IO ON; SET STATISTICS TIME ON;";
                    diag.ExecuteNonQuery();
                }
                using var trials = File.CreateText(Path.Combine(dir, "trials.jsonl"));
                for (int i = 0; i <= 6; i++) {
                    stats.Clear();
                    cmd.CommandText = execute;
                    long rows = 0;
                    var start = Stopwatch.GetTimestamp();
                    using(var reader = cmd.ExecuteReader()) {
                        var values = new object[reader.FieldCount];
                        var udts = Enumerable.Range(0, reader.FieldCount).Select(c => reader.GetDataTypeName(c).Contains('.')).ToArray();
                        var hasUdt = udts.Any(v => v);
                        while(reader.Read()) {
                            if (!hasUdt) reader.GetValues(values);
                            else for (var c = 0; c < values.Length; c++)
                                values[c] = reader.IsDBNull(c) ? DBNull.Value : udts[c] ? reader.GetSqlBytes(c).Value : reader.GetValue(c);
                            rows++;
                        }
                        if(reader.NextResult()) throw new InvalidDataException("Unexpected extra result");
                    }
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    trials.WriteLine(JsonSerializer.Serialize(new { iteration=i, ms, rows, statistics=stats }));
                }
            } catch(Exception e) {
                File.WriteAllText(Path.Combine(dir,"error.txt"),e.ToString());
                errors++;
            }
            Console.WriteLine($"{view[0]} {view[1]}.{view[2]} errors={errors}");
        }
        Environment.ExitCode = errors == 0 ? 0 : 1;
    }

    static IEnumerable<object?[]> Values(SqlConnection connection,string query) {
        using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 180;
        using var reader = command.ExecuteReader();
        var udts = Enumerable.Range(0,reader.FieldCount).Select(c=>reader.GetDataTypeName(c).Contains('.')).ToArray();
        while(reader.Read()) {
            var row = new object?[reader.FieldCount];
            for(int c=0;c<row.Length;c++) row[c]=reader.IsDBNull(c)?null:udts[c]?reader.GetSqlBytes(c).Value:reader.GetValue(c);
            yield return row;
        }
    }

    static string Capture(SqlConnection db, SqlCommand command, string sql) {
        using var mode = db.CreateCommand();
        mode.CommandText = "SET STATISTICS XML ON";
        mode.ExecuteNonQuery();
        try {
            command.CommandText = sql;
            using var rows = command.ExecuteReader();
            while(rows.Read()) {}
            if(!rows.NextResult() || !rows.Read()) throw new InvalidDataException("Empty actual plan");
            return rows.GetString(0);
        } finally {
            mode.CommandText = "SET STATISTICS XML OFF";
            mode.ExecuteNonQuery();
        }
    }
}
