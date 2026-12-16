param([string]$DataRoot,[string]$CacheRoot,[string]$BuildRoot)

function Assert-Stage1Directory([string]$Path,[string]$Kind){
    if(![IO.Path]::IsPathFullyQualified($Path) -or
        ![IO.Path]::GetFullPath($Path).StartsWith("F:\Seamless\datagrip-stage1-$Kind-",[StringComparison]::OrdinalIgnoreCase)){
        throw "Use a dedicated F:/Seamless/datagrip-stage1-$Kind- directory."
    }
}
Assert-Stage1Directory $DataRoot data
Assert-Stage1Directory $CacheRoot cache
if($BuildRoot){Assert-Stage1Directory $BuildRoot data}
