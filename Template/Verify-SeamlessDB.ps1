# 指定フィードの配布物を新規ソリューションに導入し、別プロセス間で実際に CRUD する。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Feed,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$FallbackPackages
)
$ErrorActionPreference='Stop'
$null=& (Join-Path $PSScriptRoot '../TestSeamless/Invoke-LocalProcess.ps1') -InitializeOnly -MaxLogicalProcessors 2
$Feed=(Resolve-Path -LiteralPath $Feed).Path
$root=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath $root){throw "未使用の検証先を指定してください: $root"}
[void][IO.Directory]::CreateDirectory($root)
$env:DOTNET_CLI_HOME=Join-Path $root 'cli'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_NOLOGO='true'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'
$env:NUGET_PACKAGES=Join-Path $root 'packages'
function Invoke-Dotnet([string[]]$Arguments){
    & dotnet @Arguments
    if($LASTEXITCODE -ne 0){throw "dotnet $($Arguments -join ' ') => $LASTEXITCODE"}
}
$version=([xml](Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot 'SeamlessDB.Templates.nuspec'))).package.metadata.version
$package=Join-Path $Feed "SeamlessDB.Templates.$version.nupkg"
Invoke-Dotnet @('new','install',$package)
$app=Join-Path $root 'Shop'
Invoke-Dotnet @('new','seamlessdb','-n','Shop','-o',$app)
# 読み書きを確かめる表は、検証用のスキーマで足す。
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Verification/ShopSchema.cs.txt') -Destination (Join-Path $app 'Shop.Schema/Schema.cs') -Force
Remove-Item -LiteralPath (Join-Path $app 'Shop.Schema/EmptyDatabase.cs')
$hyphenated=Join-Path $root 'Blue-Shop'
Invoke-Dotnet @('new','seamlessdb','-n','Blue-Shop','-o',$hyphenated)
function Assert-SeamlessTemplateProjects($directory,$name){
    $projects=@(([xml](Get-Content (Join-Path $directory "$name.slnx") -Raw -Encoding UTF8)).Solution.Project)
    $roles=@('Schema','Server','Client','Migration')
    if($projects.Count -ne $roles.Count){throw "$name のプロジェクト数が不正です: $($projects.Count)"}
    foreach($role in $roles){
        $path="$name.$role/$name.$role.csproj"
        if($projects.Path -cnotcontains $path -or !(Test-Path -LiteralPath (Join-Path $directory $path) -PathType Leaf)){
            throw "ソリューションの登録または出力が不正です: $path"
        }
    }
}
Assert-SeamlessTemplateProjects $hyphenated 'Blue_Shop'
Assert-SeamlessTemplateProjects $app 'Shop'
$solution=Join-Path $app 'Shop.slnx'
$configPath=Join-Path $root 'NuGet.Config'
$sources=[xml]'<configuration><packageSources><clear/><add key="Seamless" value=""/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>'
$sources.configuration.packageSources.add[0].SetAttribute('value',$Feed)
$restore=@('restore',$solution,'--configfile',$configPath,'-p:NuGetAudit=false')
if($FallbackPackages){
    $null=$sources.configuration.packageSources.RemoveChild($sources.configuration.packageSources.add[1])
    $restore+="-p:RestoreFallbackFolders=$FallbackPackages"
}
$sources.Save($configPath)
Invoke-Dotnet $restore
foreach($config in 'Debug','Release'){Invoke-Dotnet @('build',$solution,'--no-restore','-c',$config,'-m:1','-nr:false','-p:EmitCompilerGeneratedFiles=true','-p:UseSharedCompilation=false')}
$interceptors=@(Get-ChildItem (Join-Path $app 'Shop.Schema/obj/Release') -Recurse -Filter '*.RpcDispatch.FLinq.g.cs')
if($interceptors.Count -ne 1 -or !(Select-String -LiteralPath $interceptors[0].FullName -Pattern 'FindByPrice' -Quiet)){throw '価格帯検索の FLinq 実装がありません。'}
# 利用者がスキーマを編集した後、差分ビルドで公開面と実行経路が両方更新されることを確認する。
$schemaFile=Join-Path $app 'Shop.Schema/Schema.cs'
$schema=[IO.File]::ReadAllText($schemaFile)
$marker='public int Count()'
if(!$schema.Contains($marker)){throw '検証対象のスキーマが見つかりません。'}
$extra='private int Hidden(int value)=>value+1; public int Next(int value)=>Hidden(value); '
[IO.File]::WriteAllText($schemaFile,$schema.Replace($marker,$extra+$marker))
$client=Join-Path $app 'Shop.Client'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Verification/SeamlessDBClient.cs.txt') -Destination (Join-Path $client 'Program.cs') -Force
[IO.File]::SetLastWriteTimeUtc((Join-Path $client 'Program.cs'),[DateTime]::UtcNow)
Invoke-Dotnet @('build',$solution,'--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false')
$start=[Diagnostics.ProcessStartInfo]::new((Get-Command dotnet).Source)
# Windows PowerShell 5.1 でも動く書き方にそろえる(ArgumentList・WaitAsync・Kill(true) は無い)。
$start.Arguments='"{0}" 0' -f (Join-Path $app 'Shop.Server/bin/Release/net10.0/Shop.Server.dll')
$start.UseShellExecute=$false
$start.CreateNoWindow=$true
$start.RedirectStandardOutput=$true
# 最初の起動を、管理領域の作成中と最初の公開中に止める。その後の起動で普通に使えることは、下の読み書きで確かめる。
foreach($mark in '.seamless/store-*','.seamless/test/drafts/Shop'){
    $interrupted=[Diagnostics.Process]::Start($start)
    try{
        $limit=[DateTime]::UtcNow.AddSeconds(60)
        while(!(Test-Path -Path (Join-Path $app $mark))){
            if($interrupted.HasExited -or [DateTime]::UtcNow -gt $limit){throw "起動を止める時点を見つけられませんでした: $mark"}
            Start-Sleep -Milliseconds 5
        }
    }finally{
        if(!$interrupted.HasExited){$interrupted.Kill()}
        $interrupted.WaitForExit()
        $interrupted.Dispose()
    }
}
$server=[Diagnostics.Process]::Start($start)
try{
    $line=$server.StandardOutput.ReadLineAsync()
    if(!$line.Wait(30000)){throw '30秒以内にサーバーが起動しませんでした。'}
    $ready=$line.Result
    if($ready -notmatch '^SeamlessDB listening on 127\.0\.0\.1:(\d+)$'){throw "起動結果: $ready"}
    $result=Invoke-Dotnet @((Join-Path $client 'bin/Release/net10.0/Shop.Client.dll'),$Matches[1])
    if($result -notcontains 'PASS: Count, FindByPrice, AddItem, SetPrice, DeleteItem'){throw "検証クライアントの完了結果がありません: $result"}
    $result
}finally{
    if(!$server.HasExited){$server.Kill();$server.WaitForExit()}
    $server.Dispose()
}
