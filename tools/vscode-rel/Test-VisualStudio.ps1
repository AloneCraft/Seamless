[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExtensionsRoot,
    [string]$ServerPath,
    [string]$VisualStudioPath
)
$ErrorActionPreference='Stop'
# ユーザーの VS には登録しない。配布用のビルドと同じコンパイラ、CPS および共通参照を使う。
. (Join-Path $PSScriptRoot 'Install-VisualStudio.ps1') -BuildOnly -ExtensionsRoot $ExtensionsRoot -ServerPath $ServerPath -VisualStudioPath $VisualStudioPath
$exe=Join-Path $target 'AttachTests.exe'
& $compiler /nologo /target:exe "/out:$exe" $debugReferences $debugSources (Join-Path $source 'VisualStudio\SeamlessAttach.test.cs')
if($LASTEXITCODE -ne 0){throw 'アタッチ試験のビルドに失敗しました。'}
$search=@($ide,"$ide\PrivateAssemblies","$ide\PublicAssemblies") + @($debugLibs | Where-Object { [IO.Path]::IsPathRooted($_) } | ForEach-Object { Split-Path -Parent $_ })
# CPS の基底型が使う Dataflow は VS が指定する共有アセンブリから読み込む。
$assemblyConfig=[xml](Get-Content -Raw -LiteralPath "$ide\devenv.exe.config")
foreach($entry in $assemblyConfig.configuration.runtime.assemblyBinding.dependentAssembly){
    if($entry.assemblyIdentity.name -eq 'System.Threading.Tasks.Dataflow' -and $entry.codeBase.href){
        $search+=Split-Path -Parent ([IO.Path]::GetFullPath((Join-Path $ide $entry.codeBase.href)))
    }
}
& $exe @search
if($LASTEXITCODE -ne 0){throw 'アタッチ試験に失敗しました。'}
