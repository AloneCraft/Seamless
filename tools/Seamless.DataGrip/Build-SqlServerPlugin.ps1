[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$IdeRoot,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference='Stop'
$product=Get-Content -LiteralPath (Join-Path $IdeRoot 'product-info.json') -Raw | ConvertFrom-Json
if($product.productCode -ne 'DB' -or $product.buildNumber -notmatch '^263\.'){
    throw 'DataGrip build 263 is required.'
}
$output=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath $output){throw 'Choose a new output directory.'}
$classes=Join-Path $output 'classes'
New-Item -ItemType Directory -Path $classes | Out-Null
$project=Join-Path $PSScriptRoot 'sqlserver-plugin'
$modules=Join-Path $IdeRoot 'plugins/DatabaseTools/lib/modules'
$classpath=(Get-ChildItem -LiteralPath (Join-Path $IdeRoot 'lib'),$modules -Filter '*.jar' -File).FullName -join ';'
$source=Get-ChildItem -LiteralPath (Join-Path $project 'src') -Filter '*.java' -Recurse -File
$arguments=Join-Path $output 'javac.args'
$quote={param($path) '"'+$path.Replace('\','/')+'"'}
[IO.File]::WriteAllLines($arguments,@('-cp',(& $quote $classpath),'-d',(& $quote $classes))+@($source | ForEach-Object { & $quote $_.FullName }))

$java=Join-Path $IdeRoot 'jbr/bin/java.exe'
& $java -XX:ActiveProcessorCount=8 "-Djava.io.tmpdir=$output" -m jdk.compiler/com.sun.tools.javac.Main "@$arguments"
if($LASTEXITCODE){throw 'DataGrip compatibility plugin compilation failed.'}
Copy-Item -LiteralPath (Join-Path $project 'resources/META-INF') -Destination $classes -Recurse
$jar=Join-Path $output 'seamless-datagrip-sqlserver.jar'
& (Get-Command jar).Source --create --file $jar -C $classes .
if($LASTEXITCODE){throw 'DataGrip compatibility plugin packaging failed.'}
Get-Item -LiteralPath $jar
