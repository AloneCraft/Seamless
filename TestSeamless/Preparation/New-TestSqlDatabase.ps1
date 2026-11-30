function New-TestSqlDatabase([System.Data.SqlClient.SqlConnection]$Master,[string]$Name) {
    if ($Name -notmatch '^[A-Za-z0-9_]{1,128}$') { throw 'Invalid test database name.' }
    $command=$Master.CreateCommand()
    $command.CommandTimeout=120
    try {
        $command.CommandText=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Resolve-TestSqlDirectory.sql'))
        $directory=[string]$command.ExecuteScalar()
        $data=(Join-Path $directory "$Name.mdf").Replace("'","''")
        $log=(Join-Path $directory "${Name}_log.ldf").Replace("'","''")
        $command.CommandText="CREATE DATABASE [$Name] ON PRIMARY (NAME=N'${Name}_data',FILENAME=N'$data') LOG ON (NAME=N'${Name}_log',FILENAME=N'$log');"
        [void]$command.ExecuteNonQuery()
        $command.CommandText="SELECT COUNT(*) FROM sys.master_files WHERE database_id=DB_ID(N'$Name') AND ((type=0 AND physical_name=N'$data') OR (type=1 AND physical_name=N'$log'));"
        if ($command.ExecuteScalar() -ne 2) { throw "Could not verify G drive data and log files for $Name." }
    } finally {
        $command.Dispose()
    }
}
