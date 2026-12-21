# Windows PowerShell 5.1 / 新規の検証用 Windows ゲスト専用
[CmdletBinding()]
param([switch]$InstallPrerequisites)
$ErrorActionPreference='Stop'
$root=Join-Path $env:USERPROFILE ('Acceptance-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $root | Out-Null
Start-Transcript "$root\acceptance.log"
Push-Location $root
try {
    $stage=Join-Path $root '配布 試験'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory("$PSScriptRoot\offline.zip",$stage)
    $env:DOTNET_CLI_HOME="$root\cli"
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_NOLOGO='true'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
    $env:NUGET_PACKAGES="$root\packages"
    $env:PATH="C:\Program Files\dotnet;$env:PATH"
    function Install-Prerequisite($file,$options) {
        if(!$InstallPrerequisites){throw "必要なソフトを導入してください: $file"}
        $path=Join-Path $PSScriptRoot $file
        $signature=Get-AuthenticodeSignature $path
        if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation,'){throw "署名を確認できません: $file"}
        $process=Start-Process -FilePath $path -ArgumentList $options -Wait -PassThru
        if($process.ExitCode -ne 0){throw "$file exit=$($process.ExitCode)"}
    }
    if(!(Test-Path 'C:\Program Files\dotnet\sdk\10.0.405\dotnet.dll')){
        Install-Prerequisite 'sdk.exe' '/install /passive /norestart'
    }
    function Find-Code {
        foreach($path in "$env:LOCALAPPDATA\Programs\Microsoft VS Code\bin\code.cmd","$env:ProgramFiles\Microsoft VS Code\bin\code.cmd"){
            if(Test-Path -LiteralPath $path){return $path}
        }
    }
    $code=Find-Code
    if(!$code){
        Install-Prerequisite 'VSCodeSetup.exe' '/SILENT /NORESTART /MERGETASKS=!runcode'
        $code=Find-Code
        if(!$code){throw 'VS Code が見つかりません'}
    }
    function Invoke-Dotnet {
        & dotnet @args
        if($LASTEXITCODE){throw "dotnet $args exit=$LASTEXITCODE"}
    }
    Set-Location $stage
    Invoke-Dotnet new install (Get-Item .\feed\SeamlessDB.Templates*.nupkg).FullName
    Invoke-Dotnet new seamlessdb -n Shop -o Shop
    Set-Location Shop
    Invoke-Dotnet --version
    Invoke-Dotnet restore Shop.slnx --source "$stage\feed" '-p:NuGetAudit=false'
    foreach($config in 'Debug','Release'){
        Invoke-Dotnet build Shop.slnx --no-restore -c $config '-m:1'
        foreach($role in 'Client','Server','Schema','Migration'){
            if(!(Test-Path "Shop.$role\bin\$config\net10.0\Shop.$role.dll")){throw "$role $config"}
        }
    }
    $schema="$pwd\Shop.Schema\Schema.cs"
    $text=[IO.File]::ReadAllText($schema)
    [IO.File]::WriteAllText($schema,$text.Replace('public int Count()', 'private int Hidden(int x)=>x+1; public int Next(int x)=>Hidden(x); public int Count()'))
    Copy-Item "$PSScriptRoot\SeamlessDBClient.cs.txt" .\Shop.Client\Program.cs -Force
    Invoke-Dotnet build Shop.slnx --no-restore -c Release '-m:1'
    $info=New-Object Diagnostics.ProcessStartInfo
    $info.FileName=(Get-Command dotnet.exe).Source
    $info.WorkingDirectory=$pwd.Path
    $info.Arguments='Shop.Server\bin\Release\net10.0\Shop.Server.dll 0'
    $info.UseShellExecute=$false
    $info.RedirectStandardOutput=$true
    $info.CreateNoWindow=$true
    $server=[Diagnostics.Process]::Start($info)
    try{
        $line=$server.StandardOutput.ReadLineAsync()
        if(!$line.Wait(60000) -or $line.Result -notmatch '^SeamlessDB listening on 127\.0\.0\.1:(\d+)$'){throw 'Server 起動失敗'}
        $result=Invoke-Dotnet Shop.Client\bin\Release\net10.0\Shop.Client.dll $Matches[1]
        if($result -notcontains 'PASS: Count, FindByPrice, AddItem, SetPrice, DeleteItem'){throw 'CRUD 未完了'}
        $result
    }finally{
        if(!$server.HasExited){$server.Kill();$server.WaitForExit()}
        $server.Dispose()
    }
    Set-Location $stage
    foreach($action in 'install','update','remove','reinstall'){
        & .\Editors\Install-VSCode.ps1 -ExtensionsRoot "$stage\extensions" -Uninstall:($action -eq 'remove')
        $items=@(Get-ChildItem "$stage\extensions" -Directory)
        if($items.Count -ne [int]($action -ne 'remove')){throw $action}
        if($action -ne 'remove'){
            $grid=Join-Path $items[0].FullName 'dataGridPanel.js'
            if((Get-FileHash $grid).Hash -ne (Get-FileHash .\Editors\dataGridPanel.js).Hash){throw "grid $action"}
            $list=& $code --user-data-dir "$root\profile" --extensions-dir "$stage\extensions" --list-extensions --show-versions
            if($LASTEXITCODE -or !($list -match '^seamless-local\.seamless-rel@0\.2\.0$')){throw "VS Code $action $list"}
        }
        "PASS $action"
    }
    "PASS Windows guest: Debug Release CRUD VSCode"
}catch{Write-Output $_.Exception.Message;throw}finally{
    Pop-Location
    Stop-Transcript
    Write-Output "$root\acceptance.log"
}
