param(
    [Parameter(Mandatory)][string]$InputDirectory,
    [Parameter(Mandatory)][guid]$RunId
)
$ErrorActionPreference='Stop'
$attempt=$null
$lease=$null
$attached=$false
$report=$null
$iso=$null
$name=$null
$ownedInput=$false

function Invoke-VBox {
    param([Parameter(ValueFromRemainingArguments)][string[]]$Arguments)
    $result=& $manager @Arguments 2>&1
    if($LASTEXITCODE -ne 0){throw [IO.IOException]::new(($result|Out-String).Trim())}
    return $result
}

function Clear-Input {
    if(!$ownedInput -or !(Test-Path -LiteralPath $inputRoot)){return}
    $resolved=(Resolve-Path -LiteralPath $inputRoot).ProviderPath
    if($resolved -ne [IO.Path]::Combine($parent,$RunId.ToString('N'))){
        throw [IO.IOException]::new('試験領域の実体が一致しません。')
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}

function Assert-Isolated([string[]]$config) {
    if($config -notcontains ('name="'+$name+'"') -or $config -notcontains 'SecureBoot="on"' -or
        $config -notcontains 'nic1="none"' -or ($config -match '^nic[1-8]="(?!none")|^SharedFolderName|^vrde="on"') -or
        $config -notcontains 'clipboard="disabled"' -or $config -notcontains 'draganddrop="disabled"'){
        throw [InvalidOperationException]::new('VM の名前、Secure Boot、ネットワークまたは共有の設定が一致しません。')
    }
}

try {
    $settingsPath=$env:SEAMLESS_REHEARSAL_VM_CONFIG
    if(!$settingsPath -or ![IO.Path]::IsPathFullyQualified($settingsPath) -or !(Test-Path -LiteralPath $settingsPath)){
        throw [InvalidOperationException]::new('復元試験 VM の設定ファイルがありません。')
    }
    $settings=Get-Content -Raw -LiteralPath $settingsPath | ConvertFrom-Json
    foreach($path in $settings.profile,$settings.runtime,$settings.workRoot){
        if(!$path -or ![IO.Path]::IsPathFullyQualified($path)){throw [InvalidOperationException]::new('VM のパス設定が不正です。')}
    }
    $machine=[guid]$settings.machineId
    $name=[string]$settings.machineName
    if($machine -eq [guid]::Empty -or !$name){throw [InvalidOperationException]::new('専用 VM が指定されていません。')}
    $env:VBOX_USER_HOME=$settings.profile
    $program=Join-Path $env:ProgramFiles 'Oracle\VirtualBox'
    $manager=Join-Path $program 'VBoxManage.exe'
    $headless=Join-Path $program 'VBoxHeadless.exe'
    if(!(Test-Path -LiteralPath $manager) -or !(Test-Path -LiteralPath $headless)){
        throw [InvalidOperationException]::new('VirtualBox の実行ファイルがありません。')
    }
    $root=[IO.Path]::GetFullPath($settings.workRoot)
    New-Item -Path $root -ItemType Directory -Force | Out-Null
    $lease=[IO.File]::Open((Join-Path $root 'virtualbox-rehearsal.lock'),'OpenOrCreate','ReadWrite','None')
    $attempt=Join-Path $root $RunId.ToString('N')
    if(Test-Path -LiteralPath $attempt){throw [InvalidOperationException]::new('同じ試験 ID の作業領域があります。')}
    New-Item -Path $attempt -ItemType Directory | Out-Null
    $env:TEMP=$attempt
    $env:TMP=$attempt
    $config=Invoke-VBox showvminfo $machine --machinereadable
    Assert-Isolated $config
    if($config -notcontains 'VMState="poweroff"' -or $config -notcontains '"SATA-1-0"="emptydrive"'){
        throw [InvalidOperationException]::new('専用 VM が使用中か、試験用の光学ドライブが空いていません。')
    }
    $inputRoot=[IO.Path]::GetFullPath($InputDirectory)
    if([IO.Path]::GetFileName($inputRoot) -ne $RunId.ToString('N')){
        throw [InvalidOperationException]::new('試験の作業領域と実行 ID が一致しません。')
    }
    $parent=[IO.Path]::GetDirectoryName($inputRoot)
    $ownedInput=[IO.Path]::GetFileName($parent) -eq 'backup-rehearsals' -and
        !( (Get-Item -LiteralPath $inputRoot).Attributes -band [IO.FileAttributes]::ReparsePoint )
    if(!$ownedInput){throw [InvalidOperationException]::new('試験の管理領域を識別できません。')}
    $manifest=Get-Content -Raw -LiteralPath (Join-Path $inputRoot 'backup\manifest.json') | ConvertFrom-Json
    $server=Get-Item -LiteralPath (Join-Path $settings.runtime 'server\Server.dll')
    if($manifest.productVersion -ne $server.VersionInfo.ProductVersion -or $manifest.operatingSystem -ne 'Windows' -or $manifest.architecture -ne 'X64'){
        throw [InvalidOperationException]::new('試験用の製品ランタイムがバックアップのバージョン、OS、CPU と一致しません。')
    }
    Copy-Item -Recurse -LiteralPath (Join-Path $settings.runtime 'server'),(Join-Path $settings.runtime 'dotnet') -Destination $inputRoot
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public static class BackupRehearsalIsoOutput
{
    public static void Write(object imageStream, string destination)
    {
        var source = (IStream) imageStream;
        var buffer = new byte[1024 * 1024];
        var readCount = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                while (true)
                {
                    Marshal.WriteInt32(readCount, 0);
                    source.Read(buffer, buffer.Length, readCount);
                    var count = Marshal.ReadInt32(readCount);
                    if (count == 0) break;
                    output.Write(buffer, 0, count);
                }
                output.Flush(true);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(readCount);
        }
    }
}
'@
    $iso=Join-Path $attempt 'rehearsal.iso'
    $image=New-Object -ComObject IMAPI2FS.MsftFileSystemImage
    $image.FileSystemsToCreate=4
    $image.FreeMediaBlocks=0
    $image.WorkingDirectory=$attempt
    $image.VolumeName='SEAMLESS_REHEARSAL'
    $directoryItem=$null
    $media=$null
    $imageStream=$null
    try{
        $directoryItem=$image.Root
        $directoryItem.AddTree($inputRoot,$false)
        $media=$image.CreateResultImage()
        $imageStream=$media.ImageStream
        [BackupRehearsalIsoOutput]::Write($imageStream,$iso)
    }finally{
        foreach($comObject in $imageStream,$media,$directoryItem,$image){
            if($null -ne $comObject){[Runtime.InteropServices.Marshal]::FinalReleaseComObject($comObject) | Out-Null}
        }
    }
    Clear-Input
    $serial=Join-Path $attempt 'guest.log'
    $config=Invoke-VBox showvminfo $machine --machinereadable
    Assert-Isolated $config
    if($config -notcontains 'VMState="poweroff"' -or $config -notcontains '"SATA-1-0"="emptydrive"'){
        throw [InvalidOperationException]::new('ISO の準備中に専用 VM の状態が変わりました。')
    }
    Invoke-VBox modifyvm $machine --uart-mode1=file $serial --boot1=disk --boot2=none --boot3=none --boot4=none | Out-Null
    Invoke-VBox storageattach $machine --storagectl=SATA --port=1 --device=0 --type=dvddrive "--medium=$iso" | Out-Null
    $attached=$true
    $config=Invoke-VBox showvminfo $machine --machinereadable
    Assert-Isolated $config
    $expected='"SATA-1-0"="'+$iso.Replace('\','\\')+'"'
    if($config -notcontains $expected){throw [IO.IOException]::new('今回の読み取り専用 ISO が接続されていません。')}
    $config | Set-Content -Encoding utf8NoBOM -LiteralPath (Join-Path $attempt 'configuration.txt')
    $launch=@{
        FilePath=$headless
        ArgumentList=@('--startvm',$machine.ToString(),'--vrde','off')
        WorkingDirectory=$attempt
        WindowStyle='Hidden'
        RedirectStandardOutput=Join-Path $attempt 'stdout.log'
        RedirectStandardError=Join-Path $attempt 'stderr.log'
        PassThru=$true
    }
    $process=Start-Process @launch
    if(!$process.WaitForExit(1800000)){
        Invoke-VBox controlvm $machine acpipowerbutton | Out-Null
        $process.WaitForExit(60000) | Out-Null
        throw [IO.IOException]::new('専用 VM の復元試験が時間内に完了しませんでした。')
    }
    $process.Refresh()
    if($process.ExitCode -ne 0){throw [IO.IOException]::new("専用 VM を起動できませんでした。終了コード $($process.ExitCode)")}
    if(!(Test-Path -LiteralPath $serial)){throw [IO.IOException]::new('ゲストの復元試験結果がありません。')}
    $raw=Get-Content -Raw -Encoding UTF8 -LiteralPath $serial
    $reports=@([regex]::Matches(($raw ?? ''),'SEAMLESS-VM ([^\r\n]+)') | ForEach-Object { $_.Groups[1].Value|ConvertFrom-Json })
    if($reports.Count -ne 1 -or $reports[0].machine -ne $name){throw [IO.IOException]::new('今回の専用 VM の復元試験結果を特定できません。')}
    $report=$reports[0]
}catch{
    $status=if($_.Exception -is [InvalidOperationException] -or (!$attempt -and $_.Exception -is [IO.IOException])){'Blocked'}else{'Failed'}
    $report=[pscustomobject]@{stage='host';status=$status;machine=$name;message=$_.Exception.Message}
}finally{
    try {
        if($attached){
            $last=Invoke-VBox showvminfo $machine --machinereadable
            if($last -notcontains 'VMState="poweroff"'){throw [IO.IOException]::new('専用 VM の停止を確認できません。')}
            Invoke-VBox storageattach $machine --storagectl=SATA --port=1 --device=0 --type=dvddrive --medium=emptydrive | Out-Null
            Invoke-VBox closemedium dvd $iso | Out-Null
        }
        if($iso -and (Test-Path -LiteralPath $iso)){Remove-Item -LiteralPath $iso}
    }catch{
        $report=[pscustomobject]@{stage='host';status='Failed';machine=$name;message="試験用媒体を片付けられませんでした。 $($_.Exception.Message)"}
    }finally{
        try{
            Clear-Input
        }catch{
            $report=[pscustomobject]@{stage='host';status='Failed';machine=$name;message="試験領域を片付けられませんでした。 $($_.Exception.Message)"}
        }finally{
            if($lease){$lease.Dispose()}
        }
    }
}
$report | ConvertTo-Json -Depth 16 -Compress
