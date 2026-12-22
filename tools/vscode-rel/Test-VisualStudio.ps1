[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExtensionsRoot,
    [string]$ServerPath,
    [string]$VisualStudioPath
)
$ErrorActionPreference='Stop'
# ユーザーの VS には登録しない。配布用のビルドと同じコンパイラ、CPS および共通参照を使う。
. (Join-Path $PSScriptRoot 'Install-VisualStudio.ps1') -BuildOnly -ExtensionsRoot $ExtensionsRoot -ServerPath $ServerPath -VisualStudioPath $VisualStudioPath
$exe=Join-Path $target 'EditorTests.exe'
$references=@(($debugReferences+$relReferences) | Sort-Object -Unique)
$tests=@('SeamlessAttach.test.cs','RelationalWorkspaceEdit.test.cs') | ForEach-Object { Join-Path $source "VisualStudio\$_" }
& $compiler /nologo /target:exe "/out:$exe" $references $debugSources $relSources $tests
if($LASTEXITCODE -ne 0){throw 'Visual Studio 拡張の試験のビルドに失敗しました。'}
$search=@($ide,"$ide\PrivateAssemblies","$ide\PublicAssemblies") + @(($debugLibs+$libs) | Where-Object { [IO.Path]::IsPathRooted($_) } | ForEach-Object { Split-Path -Parent $_ })
# CPS の基底型が使う Dataflow は VS が指定する共有アセンブリから読み込む。
$assemblyConfig=[xml](Get-Content -Raw -LiteralPath "$ide\devenv.exe.config")
foreach($entry in $assemblyConfig.configuration.runtime.assemblyBinding.dependentAssembly){
    if($entry.assemblyIdentity.name -eq 'System.Threading.Tasks.Dataflow' -and $entry.codeBase.href){
        $search+=Split-Path -Parent ([IO.Path]::GetFullPath((Join-Path $ide $entry.codeBase.href)))
    }
}
& $exe @search
if($LASTEXITCODE -ne 0){throw 'Visual Studio 拡張の試験に失敗しました。'}
