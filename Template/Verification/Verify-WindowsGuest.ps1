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
    function Install-Prerequisite($file,$options,$log) {
        if(!$InstallPrerequisites){throw "必要なソフトを導入してください: $file"}
        $path=Join-Path $PSScriptRoot $file
        $signature=Get-AuthenticodeSignature $path
        if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation,'){throw "署名を確認できません: $file"}
        $process=Start-Process -FilePath $path -ArgumentList $options -Wait -PassThru
        if($process.ExitCode -ne 0){
            if($log -and (Test-Path -LiteralPath $log)){
                Write-Host "導入の記録の末尾: $log"
                Get-Content -LiteralPath $log -Tail 30 | ForEach-Object { Write-Host $_ }
            }
            throw "$file exit=$($process.ExitCode)"
        }
    }
    if(!(Test-Path 'C:\Program Files\dotnet\sdk\10.0.405\dotnet.dll')){
        Install-Prerequisite 'sdk.exe' '/install /passive /norestart'
    }
    function Find-Code {
        $folders=@("$env:LOCALAPPDATA\Programs\Microsoft VS Code","$env:ProgramFiles\Microsoft VS Code")
        # 決まった場所に無くても、Windows の登録情報に導入先があれば使う(二重に導入しない)。
        $keys='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*','HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
        $folders+=Get-ItemProperty $keys -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like 'Microsoft Visual Studio Code*' -and $_.InstallLocation } |
            ForEach-Object { $_.InstallLocation.TrimEnd('\') }
        foreach($folder in $folders){
            $path=Join-Path $folder 'bin\code.cmd'
            if(Test-Path -LiteralPath $path){return $path}
        }
    }
    $code=Find-Code
    if(!$code){
        $log="$root\vscode.log"
        Install-Prerequisite 'VSCodeSetup.exe' "/SILENT /NORESTART /MERGETASKS=!runcode /LOG=`"$log`"" $log
        $code=Find-Code
        if(!$code){throw 'VS Code が見つかりません'}
    }
    Write-Host "VS Code: $code"
    function Invoke-Dotnet {
        & dotnet @args
        if($LASTEXITCODE){throw "dotnet $args exit=$LASTEXITCODE"}
    }
    Set-Location $stage
    Invoke-Dotnet new install (Get-Item .\feed\SeamlessDB.Templates*.nupkg).FullName
    Invoke-Dotnet new seamlessdb -n Blank -o Blank
    if((Get-ChildItem Blank -Recurse -Filter *.csproj).Count -ne 4){throw '空の構成のプロジェクト数が不正です。'}
    if(Select-String -Path Blank/Blank.Schema/Schema.cs,Blank/Blank.Client/Program.cs -Pattern 'struct |AllRows|CountRows'){
        throw '空の構成に見本が残っています。'
    }
    Invoke-Dotnet build Blank/Blank.slnx -c Release --source "$stage\feed" '-p:NuGetAudit=false' '-m:1'
    'PASS empty solution'
    Invoke-Dotnet new uninstall SeamlessDB.Templates
    $registered=@(Invoke-Dotnet new uninstall)
    if($registered | Where-Object {$_.Trim() -eq 'SeamlessDB.Templates'}){throw 'テンプレートの削除失敗'}
    Invoke-Dotnet new install (Get-Item .\feed\SeamlessDB.Templates*.nupkg).FullName
    Invoke-Dotnet new seamlessdb -n Shop -o Shop
    # 読み書きを確かめる表は、検証用のスキーマで足す。
    Copy-Item "$PSScriptRoot\ShopSchema.cs.txt" .\Shop\Shop.Schema\Schema.cs -Force
    Remove-Item .\Shop\Shop.Schema\EmptyDatabase.cs
    'PASS template reinstall'
    Set-Location Shop
    Invoke-Dotnet --version
    Invoke-Dotnet restore Shop.slnx --source "$stage\feed" '-p:NuGetAudit=false'
    foreach($config in 'Debug','Release'){
        Invoke-Dotnet build Shop.slnx --no-restore -c $config '-m:1'
        foreach($role in 'Client','Server','Schema','Migration'){
            # Schema の DLL 名には世代の番号が付く。
            $name="Shop.$role";if($role -eq 'Schema'){$name='Shop.Schema_G*'}
            if(!(Test-Path "Shop.$role\bin\$config\net10.0\$name.dll")){throw "$role $config"}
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
    $info.RedirectStandardError=$true
    $info.CreateNoWindow=$true
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $server=[Diagnostics.Process]::Start($info)
    try{
        $errors=$server.StandardError.ReadToEndAsync()
        $line=$server.StandardOutput.ReadLineAsync()
        # 合格は 60 秒以内。超えた場合も、遅いのか止まったのかを区別できるように 300 秒まで様子を見る。
        $ready=$line.Wait(300000)
        $seconds=[math]::Round($watch.Elapsed.TotalSeconds,1)
        "Server 起動 $seconds 秒"
        if(!$ready -or $seconds -gt 60 -or $line.Result -notmatch '^SeamlessDB listening on 127\.0\.0\.1:(\d+)$'){
            $first='(出力なし)';if($ready){$first=$line.Result}
            "Server 1行目: $first"
            "Server 終了済み: $($server.HasExited)"
            if(!$server.HasExited){$server.Kill();$server.WaitForExit()}
            if($errors.Wait(10000)){"Server エラー出力: $($errors.Result)"}
            throw 'Server 起動失敗'
        }
        $result=Invoke-Dotnet Shop.Client\bin\Release\net10.0\Shop.Client.dll $Matches[1]
        if($result -notcontains 'PASS: Count, FindByPrice, AddItem, SetPrice, DeleteItem'){throw 'CRUD 未完了'}
        $result
    }finally{
        if(!$server.HasExited){$server.Kill();$server.WaitForExit()}
        $server.Dispose()
    }
    Set-Location $stage
    $env:PATH="$(Split-Path -Parent $code);$env:PATH"
    $package=Get-Content .\Editors\package.json -Raw -Encoding UTF8 | ConvertFrom-Json
    $id=$package.publisher+'.'+$package.name
    foreach($action in 'install','update','remove','reinstall'){
        & .\Editors\Install-VSCode.ps1 -ExtensionsRoot "$stage\extensions" -UserDataDir "$root\profile" -Uninstall:($action -eq 'remove')
        $list=@(& $code --user-data-dir "$root\profile" --extensions-dir "$stage\extensions" --list-extensions --show-versions)
        if($LASTEXITCODE){throw "VS Code $action"}
        $versions=@($list | Where-Object { $_.StartsWith("$id@") })
        if($action -eq 'remove' -and $versions.Count){throw "削除後も登録済み: $versions"}
        if($action -ne 'remove'){
            if($versions.Count -ne 1 -or $versions[0] -ne "$id@$($package.version)"){throw "VS Code $action $list"}
            $panel="$stage\extensions\$id-$($package.version)\appPanel.js"
            if((Get-FileHash $panel).Hash -ne (Get-FileHash .\Editors\appPanel.js).Hash){throw "panel $action"}
        }
        "PASS $action"
    }
    "PASS Windows guest: Debug Release CRUD VSCode"
}catch{Write-Output $_.Exception.Message;throw}finally{
    Pop-Location
    Stop-Transcript
    Write-Output "$root\acceptance.log"
}
