[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ControlAssembly,
    [Parameter(Mandatory)][string]$CandidateAssembly,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [ValidateRange(1,8)][int]$MaxLogicalProcessors = 4,
    [switch]$CandidateFirst
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Preparation/New-TestSqlDatabase.ps1')

$assemblies = [ordered]@{
    control = (Resolve-Path -LiteralPath $ControlAssembly).Path
    candidate = (Resolve-Path -LiteralPath $CandidateAssembly).Path
}
$variants=@('control','candidate')
if($CandidateFirst){$variants=@('candidate','control')}
$root = [IO.Path]::GetFullPath($ArtifactDirectory)
if ([IO.Path]::GetPathRoot($root) -notin 'G:\','F:\' -or (Test-Path -LiteralPath $root)) {
    throw 'Use a new comparison directory on G: or F:.'
}
if ([string]::IsNullOrWhiteSpace($env:SEAMLESS_SQLSERVER_TEST_CONNECTION)) {
    throw 'SEAMLESS_SQLSERVER_TEST_CONNECTION must be set.'
}
[IO.Directory]::CreateDirectory($root) | Out-Null
$fixture = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Preparation/ArchiveQueryStages.sql'))
$resolveDataPath = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Preparation/Resolve-TestSqlDirectory.sql'))
$connectionOptions = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($env:SEAMLESS_SQLSERVER_TEST_CONNECTION)
$connectionOptions['Initial Catalog'] = 'master'
$connectionOptions['Pooling'] = $false
$connectionOptions['Application Name'] = 'Seamless Archive Query Stage Fixture'
$master = [System.Data.SqlClient.SqlConnection]::new($connectionOptions.ConnectionString)

function Invoke-FixtureScalar([System.Data.SqlClient.SqlConnection]$Connection, [string]$Sql) {
    $command = $Connection.CreateCommand()
    try {
        $command.CommandText = $Sql
        return $command.ExecuteScalar()
    } finally { $command.Dispose() }
}

$id = [guid]::NewGuid().ToString('N')
$databases = [ordered]@{
    "Seamless_Archive_${id}_10000" = 10000
    "Seamless_Archive_${id}_100000" = 100000
}
try {
    $master.Open()
    $sqlDataDirectory = Invoke-FixtureScalar $master $resolveDataPath
    [IO.File]::WriteAllText((Join-Path $root 'fixtures.json'),(@{
        Owner = $id; CreatedUtc = [DateTimeOffset]::UtcNow.ToString('O'); Databases = $databases
        SqlDataDirectory = $sqlDataDirectory; MaxLogicalProcessors = $MaxLogicalProcessors
        JoinMatchRate = 0.80; PostJoinDuplicateRate = 0.50; VariantOrder = $variants
    } | ConvertTo-Json -Depth 5))
    foreach ($entry in $databases.GetEnumerator()) {
        $name = $entry.Key
        $databaseId = "SELECT CONVERT(int, ISNULL(DB_ID(N'$name'),0));"
        if (Invoke-FixtureScalar $master $databaseId) {
            throw "Fixture database $name already exists."
        }
        try {
            New-TestSqlDatabase $master $name
            [void](Invoke-FixtureScalar $master "ALTER DATABASE [$name] SET ALLOW_SNAPSHOT_ISOLATION ON;")
            $connectionOptions['Initial Catalog'] = $name
            $database = [System.Data.SqlClient.SqlConnection]::new($connectionOptions.ConnectionString)
            try {
                $database.Open()
                $load = $database.CreateCommand()
                try {
                    $load.CommandText = $fixture
                    $load.Parameters.Add('@Rows',[System.Data.SqlDbType]::Int).Value = $entry.Value
                    [void]$load.ExecuteNonQuery()
                } finally { $load.Dispose() }
                $pages = Invoke-FixtureScalar $database "SELECT SUM(used_page_count) FROM sys.dm_db_partition_stats WHERE object_id=OBJECT_ID(N'dbo.ArchiveRows') AND index_id IN (0,1);"
                Add-Content -LiteralPath (Join-Path $root 'inventory.txt') -Value @(
                    "$name|scan|dbo|ArchiveRows|$pages", "$name|view|dbo|MatchedRows|",
                    "$name|view|dbo|JoinRows|", "$name|view|dbo|DistinctRows|",
                    "$name|view|dbo|JoinBytes|", "$name|view|dbo|DistinctBytes|"
                ) -Encoding utf8
            } finally { $database.Dispose() }

            foreach ($variant in $variants) {
                $parameters = @{
                    Assembly = $assemblies[$variant]; ArtifactDirectory = (Join-Path $root "$($entry.Value)/$variant")
                    Database = $name; Mode = 'Warm'; MaxLogicalProcessors = $MaxLogicalProcessors
                    ProfileMemory = $true; ProfileAllocations = $true
                }
                $result = & (Join-Path $PSScriptRoot 'Invoke-NativeQueryPerformance.ps1') @parameters
                $result
                if ($result.Outcome -ne 'Passed') { throw "$name $variant failed with $($result.Outcome)." }
            }
        } finally {
            if (Invoke-FixtureScalar $master $databaseId) {
                $data = (Join-Path $sqlDataDirectory "$name.mdf").Replace("'","''")
                $log = (Join-Path $sqlDataDirectory "${name}_log.ldf").Replace("'","''")
                $owned = Invoke-FixtureScalar $master @"
SELECT CASE WHEN COUNT(*)=2 AND SUM(CASE WHEN (type=0 AND physical_name=N'$data') OR (type=1 AND physical_name=N'$log') THEN 1 ELSE 0 END)=2 THEN 1 ELSE 0 END
FROM sys.master_files WHERE database_id=DB_ID(N'$name');
"@
                if ($owned -ne 1) { throw "Could not confirm ownership and storage of fixture database $name." }
                [void](Invoke-FixtureScalar $master "DROP DATABASE [$name];")
            }
        }
    }
} finally { $master.Dispose() }
