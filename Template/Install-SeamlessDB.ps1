[CmdletBinding()]
param([string]$Feed=(Join-Path $PSScriptRoot '../Work/SeamlessDB/feed'),[switch]$BuildOnly)
$ErrorActionPreference='Stop'
$repository=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$null=& (Join-Path $repository 'TestSeamless/Invoke-LocalProcess.ps1') -InitializeOnly -MaxLogicalProcessors 2
$Feed=[IO.Path]::GetFullPath($Feed)
[void][IO.Directory]::CreateDirectory($Feed)
$spec=Join-Path $PSScriptRoot 'SeamlessDB.Templates.nuspec'
$version=([xml](Get-Content -LiteralPath $spec -Raw -Encoding UTF8)).package.metadata.version
function Invoke-Dotnet([string[]]$Arguments){
    & dotnet @Arguments
    if($LASTEXITCODE -ne 0){throw "dotnet $($Arguments -join ' ') => $LASTEXITCODE"}
}
Push-Location $repository
try{
    Invoke-Dotnet @('pack','Seamless/Database/Server/Server.csproj','-c','Release','-o',$Feed,"-p:PackageVersion=$version",'-m:1','-nr:false','-p:UseSharedCompilation=false')
    Invoke-Dotnet @('pack',$spec,'-o',$Feed,'-p:NoDefaultExcludes=true')
    $templatePackage=Join-Path $Feed "SeamlessDB.Templates.$version.nupkg"
    if($BuildOnly){
        & (Join-Path $PSScriptRoot 'VisualStudio/Register-SeamlessDB.ps1') -TemplatePackage $templatePackage -BuildOnly
        return
    }
    $sources=@(Invoke-Dotnet @('nuget','list','source','--format','Short'))
    if(!($sources | Where-Object {$_.Trim() -eq "E $Feed"})){
        Invoke-Dotnet @('nuget','add','source',$Feed,'--name','SeamlessDB-local')
    }
    # SDK 10.0.405 では同じローカルパッケージの強制再導入で登録が重複し、生成できなくなる。
    $installed=@(Invoke-Dotnet @('new','uninstall'))
    if($installed | Where-Object {$_.Trim() -eq 'SeamlessDB.Templates'}){
        Invoke-Dotnet @('new','uninstall','SeamlessDB.Templates')
    }
    Invoke-Dotnet @('new','install',$templatePackage)
    & (Join-Path $PSScriptRoot 'VisualStudio/Register-SeamlessDB.ps1') -TemplatePackage $templatePackage
}finally{Pop-Location}
