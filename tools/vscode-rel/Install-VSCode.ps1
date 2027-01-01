[CmdletBinding()]
param(
    # 入れる先の拡張機能のフォルダ。既定は VS Code の拡張機能のフォルダ(%USERPROFILE%\.vscode\extensions)。
    [string]$ExtensionsRoot=(Join-Path $env:USERPROFILE '.vscode\extensions'),
    [string]$ServerPath,
    [string]$UserDataDir,
    # 入れた物を消す。
    [switch]$Uninstall
)
# 関係代数言語(.rel)の文法と LSP クライアントを VS Code に入れる。
# プロファイルの登録情報も更新するため、ローカル VSIX を VS Code CLI で管理する。
$ErrorActionPreference='Stop'
$source=$PSScriptRoot
$package=Get-Content -LiteralPath (Join-Path $source 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$id=$package.publisher+'.'+$package.name
$code=(Get-Command code -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$options=@('--extensions-dir',$ExtensionsRoot)
if($UserDataDir){$options+=@('--user-data-dir',$UserDataDir)}
function Invoke-EditorCli {
    & $code @options @args
    if($LASTEXITCODE){throw "VS Code CLI exit=$LASTEXITCODE"}
}
if($Uninstall){
    if(@(Invoke-EditorCli --list-extensions) -contains $id){
        Invoke-EditorCli --uninstall-extension $id
    }
    return
}
$prepared=Test-Path -LiteralPath (Join-Path $source 'editor-kit.json')
if(!$ServerPath){
    $ServerPath=if($prepared){Join-Path $source 'LanguageServer/Server.dll'}else{Join-Path $source '../../Seamless/Database/Server/bin/Debug/net10.0/Server.dll'}
}
$dll=(Get-Item -LiteralPath $ServerPath).FullName
if(-not (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($dll,'runtimeconfig.json')))){throw '実行可能な Server.dll を指定してください。'}
$work=Join-Path ([IO.Path]::GetTempPath()) ('seamless-vsix-'+[guid]::NewGuid().ToString('N'))
$target=Join-Path $work 'extension'
New-Item -ItemType Directory -Path $work | Out-Null
try{
New-Item -ItemType Directory -Force -Path (Join-Path $target 'syntaxes') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $target 'snippets') | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'package.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'package-lock.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'extension.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'attach.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'localGuard.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'managementBridge.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'explorer.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'appPanel.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'newSolution.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'ui') -Destination $target -Recurse
Set-Content -LiteralPath (Join-Path $target 'server-path.txt') -Value $dll -Encoding UTF8
if($prepared){
    Copy-Item -LiteralPath (Join-Path $source 'node_modules') -Destination $target -Recurse -Force
}else{
    & npm ci --prefix $target --ignore-scripts --no-audit --no-fund
    if($LASTEXITCODE -ne 0){throw 'LSP クライアントの依存関係を復元できませんでした。'}
}
Copy-Item -LiteralPath (Join-Path $source 'language-configuration.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'syntaxes\rel.tmLanguage.json') -Destination (Join-Path $target 'syntaxes')
Copy-Item -LiteralPath (Join-Path $source 'snippets\seamless-csharp.json') -Destination (Join-Path $target 'snippets')
Copy-Item -LiteralPath (Join-Path $source 'snippets\seamless-rel.json') -Destination (Join-Path $target 'snippets')
$manifest=@"
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
 <Metadata>
  <Identity Language="en-US" Id="$($package.name)" Version="$($package.version)" Publisher="$($package.publisher)" />
  <DisplayName>$([Security.SecurityElement]::Escape($package.displayName))</DisplayName>
  <Description xml:space="preserve">$([Security.SecurityElement]::Escape($package.description))</Description>
  <Properties><Property Id="Microsoft.VisualStudio.Code.Engine" Value="$($package.engines.vscode)" /></Properties>
 </Metadata>
 <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code"/></Installation>
 <Dependencies/>
 <Assets><Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true" /></Assets>
</PackageManifest>
"@
[IO.File]::WriteAllText("$work/extension.vsixmanifest",$manifest)
[IO.File]::WriteAllText("$work/[Content_Types].xml",'<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="vsixmanifest" ContentType="text/xml"/><Default Extension="json" ContentType="application/json"/><Default Extension="js" ContentType="application/javascript"/><Default Extension="html" ContentType="text/html"/><Default Extension="css" ContentType="text/css"/><Default Extension="ttf" ContentType="font/ttf"/><Default Extension="txt" ContentType="text/plain"/></Types>')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$vsix=Join-Path $work "$id.vsix"
$archive=[IO.Compression.ZipFile]::Open($vsix,'Create')
try{
    foreach($file in Get-ChildItem -LiteralPath $work -File -Recurse -Force){
        if($file.FullName -eq $vsix){continue}
        $name=$file.FullName.Substring($work.Length+1).Replace('\','/')
        $null=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$file.FullName,$name)
    }
}finally{$archive.Dispose()}
Invoke-EditorCli --install-extension $vsix --force
if(@(Invoke-EditorCli --list-extensions --show-versions) -notcontains "$id@$($package.version)"){throw "VS Code 未登録: $id"}
}finally{
    Remove-Item -LiteralPath $work -Recurse -Force
}
Write-Output 'VS Code を開き直して .rel の編集を開始してください。'
