[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Application,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$Worker,
    [string]$DesktopName,
    [switch]$ProbeOnly,
    [switch]$LiveOnly,
    [switch]$SingleFLinqOnly,
    [switch]$PairFLinqOnly,
    [switch]$PairFLinqTimingOnly,
    [switch]$DatabaseOptimizationOnly,
    [string]$DatabaseReportPath,
    [string]$MembershipReplayPath
)
$ErrorActionPreference='Stop'
if(-not [IO.Path]::IsPathRooted($Application) -or -not [IO.Path]::IsPathRooted($OutputDirectory)){throw 'Absolute paths are required'}
if([IO.Path]::GetPathRoot($OutputDirectory) -ne 'F:\'){throw 'GUI artifacts must be on F'}
if($DatabaseReportPath -and (!$DatabaseOptimizationOnly -or ![IO.Path]::IsPathRooted($DatabaseReportPath) -or !(Test-Path -LiteralPath $DatabaseReportPath -PathType Leaf))){
    throw 'The DB report test requires an absolute existing JSON path and DatabaseOptimizationOnly'
}
if($MembershipReplayPath -and (!$DatabaseOptimizationOnly -or ![IO.Path]::IsPathRooted($MembershipReplayPath) -or !(Test-Path -LiteralPath $MembershipReplayPath -PathType Leaf))){
    throw 'The replay test requires an absolute existing record and DatabaseOptimizationOnly'
}
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$env:TEMP=$OutputDirectory;$env:TMP=$OutputDirectory
$env:SEAMLESS_BENCHMARK_DATA_ROOT=Join-Path $OutputDirectory 'profile'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class IsolatedGuiNative{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    public struct StartupInfo{
        public int cb;public string reserved;public string desktop;public string title;
        public int x,y,width,height,xChars,yChars,fill,flags;
        public short show,reservedLength;public IntPtr reservedPointer,input,output,error;
    }
    [StructLayout(LayoutKind.Sequential)]public struct ProcessInfo{public IntPtr process,thread;public int pid,tid;}
    [StructLayout(LayoutKind.Sequential)]public struct BasicLimit{
        public long processTime,jobTime;public uint flags;public UIntPtr minWorking,maxWorking;
        public uint activeProcesses;public UIntPtr affinity;public uint priority,scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]public struct IoCounters{public ulong reads,writes,others,readBytes,writeBytes,otherBytes;}
    [StructLayout(LayoutKind.Sequential)]public struct ExtendedLimit{
        public BasicLimit basic;public IoCounters io;public UIntPtr processMemory,jobMemory,peakProcess,peakJob;
    }
    [StructLayout(LayoutKind.Sequential)]public struct Rect{public int left,top,right,bottom;}
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]public static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,uint flags,uint access,IntPtr security);
    [DllImport("user32.dll",SetLastError=true)]public static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll",SetLastError=true)]public static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
    [DllImport("user32.dll")]public static extern IntPtr GetThreadDesktop(uint tid);
    [DllImport("kernel32.dll")]public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool GetUserObjectInformation(IntPtr handle,int index,StringBuilder text,int length,out int needed);
    public static string Name(IntPtr handle){int needed;var text=new StringBuilder(256);if(!GetUserObjectInformation(handle,2,text,512,out needed))throw new System.ComponentModel.Win32Exception();return text.ToString();}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]public static extern bool CreateProcess(string app,StringBuilder args,IntPtr processSecurity,IntPtr threadSecurity,bool inherit,uint flags,IntPtr environment,string directory,ref StartupInfo startup,out ProcessInfo process);
    [DllImport("kernel32.dll",SetLastError=true)]public static extern IntPtr CreateJobObject(IntPtr attributes,string name);
    [DllImport("kernel32.dll",SetLastError=true)]public static extern bool SetInformationJobObject(IntPtr job,int type,ref ExtendedLimit info,uint length);
    [DllImport("kernel32.dll",SetLastError=true)]public static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll")]public static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")]public static extern uint WaitForSingleObject(IntPtr handle,uint milliseconds);
    [DllImport("kernel32.dll")]public static extern bool GetExitCodeProcess(IntPtr process,out uint code);
    [DllImport("kernel32.dll")]public static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")]public static extern bool GetWindowRect(IntPtr window,out Rect rect);
    [DllImport("user32.dll")]public static extern bool PrintWindow(IntPtr window,IntPtr dc,uint flags);
    [DllImport("user32.dll")]public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    public delegate bool EnumWindow(IntPtr window,IntPtr parameter);
    [DllImport("user32.dll")]static extern bool EnumDesktopWindows(IntPtr desktop,EnumWindow callback,IntPtr parameter);
    [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr window,out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowText(IntPtr window,StringBuilder text,int length);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetClassName(IntPtr window,StringBuilder text,int length);
    public static string DescribeWindows(int pid){
        var windows=new StringBuilder();
        EnumDesktopWindows(GetThreadDesktop(GetCurrentThreadId()),delegate(IntPtr window,IntPtr unused){
            int owner;GetWindowThreadProcessId(window,out owner);
            if(owner==pid){
                var title=new StringBuilder(512);var name=new StringBuilder(256);
                GetWindowText(window,title,title.Capacity);GetClassName(window,name,name.Capacity);
                windows.AppendLine(name+" ["+title+"]");
            }
            return true;
        },IntPtr.Zero);
        return windows.ToString();
    }
    public static IntPtr MainWindow(int pid){
        IntPtr found=IntPtr.Zero;
        EnumDesktopWindows(GetThreadDesktop(GetCurrentThreadId()),delegate(IntPtr window,IntPtr unused){
            int owner;GetWindowThreadProcessId(window,out owner);
            if(owner==pid){var text=new StringBuilder(512);GetWindowText(window,text,512);if(text.ToString()=="Seamless Dynamic Benchmark"){found=window;return false;}}
            return true;
        },IntPtr.Zero);
        return found;
    }
}
'@
if(-not $Worker){
    & "$PSScriptRoot/../../TestSeamless/Invoke-LocalProcess.ps1" -InitializeOnly | Out-Null
    $DesktopName='SeamlessGui_'+[Guid]::NewGuid().ToString('N')
    $desktop=[IsolatedGuiNative]::CreateDesktop($DesktopName,[IntPtr]::Zero,[IntPtr]::Zero,0,0x00C3,[IntPtr]::Zero)
    if($desktop -eq [IntPtr]::Zero){throw [ComponentModel.Win32Exception]::new()}
    $job=[IntPtr]::Zero;$process=[IsolatedGuiNative+ProcessInfo]::new()
    try{
        $job=[IsolatedGuiNative]::CreateJobObject([IntPtr]::Zero,$null)
        $limits=[IsolatedGuiNative+ExtendedLimit]::new();$limits.basic.flags=0x2000
        if(-not [IsolatedGuiNative]::SetInformationJobObject($job,9,[ref]$limits,[Runtime.InteropServices.Marshal]::SizeOf($limits))){throw [ComponentModel.Win32Exception]::new()}
        $hostPath=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $command='"'+$hostPath+'" -NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -File "'+$PSCommandPath+'" -Worker -Application "'+$Application+'" -OutputDirectory "'+$OutputDirectory+'" -DesktopName '+$DesktopName
        if($ProbeOnly){$command+=' -ProbeOnly'}
        if($LiveOnly){$command+=' -LiveOnly'}
        if($SingleFLinqOnly){$command+=' -SingleFLinqOnly'}
        if($PairFLinqOnly){$command+=' -PairFLinqOnly'}
        if($PairFLinqTimingOnly){$command+=' -PairFLinqTimingOnly'}
        if($DatabaseOptimizationOnly){$command+=' -DatabaseOptimizationOnly'}
        if($DatabaseReportPath){$command+=' -DatabaseReportPath "'+$DatabaseReportPath+'"'}
        if($MembershipReplayPath){$command+=' -MembershipReplayPath "'+$MembershipReplayPath+'"'}
        $startup=[IsolatedGuiNative+StartupInfo]::new();$startup.cb=[Runtime.InteropServices.Marshal]::SizeOf($startup);$startup.desktop='winsta0\'+$DesktopName
        if(-not [IsolatedGuiNative]::CreateProcess($hostPath,[Text.StringBuilder]::new($command),[IntPtr]::Zero,[IntPtr]::Zero,$false,0x08000004,[IntPtr]::Zero,$OutputDirectory,[ref]$startup,[ref]$process)){throw [ComponentModel.Win32Exception]::new()}
        if(-not [IsolatedGuiNative]::AssignProcessToJobObject($job,$process.process)){throw [ComponentModel.Win32Exception]::new()}
        [void][IsolatedGuiNative]::ResumeThread($process.thread)
        $deadline=[DateTime]::UtcNow.AddMinutes(15)
        while([IsolatedGuiNative]::WaitForSingleObject($process.process,1000) -eq 258){if([DateTime]::UtcNow -gt $deadline){throw 'GUI worker timed out'}}
        [uint32]$exitCode=0;[void][IsolatedGuiNative]::GetExitCodeProcess($process.process,[ref]$exitCode)
        if($exitCode -ne 0){throw "GUI worker failed with exit code $exitCode. See $OutputDirectory"}
        Get-Content -LiteralPath (Join-Path $OutputDirectory 'gui-result.json') -Raw
    }finally{
        if($job -ne [IntPtr]::Zero){[void][IsolatedGuiNative]::CloseHandle($job)}
        if($process.thread -ne [IntPtr]::Zero){[void][IsolatedGuiNative]::CloseHandle($process.thread)}
        if($process.process -ne [IntPtr]::Zero){[void][IsolatedGuiNative]::CloseHandle($process.process)}
        [void][IsolatedGuiNative]::CloseDesktop($desktop)
    }
    return
}
$app=$null
try{
    $currentDesktop=[IsolatedGuiNative]::Name([IsolatedGuiNative]::GetThreadDesktop([IsolatedGuiNative]::GetCurrentThreadId()))
    $input=[IsolatedGuiNative]::OpenInputDesktop(0,$false,1)
    try{$inputDesktop=[IsolatedGuiNative]::Name($input)}finally{[void][IsolatedGuiNative]::CloseDesktop($input)}
    if($currentDesktop -ne $DesktopName -or $currentDesktop -eq $inputDesktop){throw 'The GUI worker is not on its isolated desktop'}
    [void][IsolatedGuiNative]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase,System.Drawing
    $start=[Diagnostics.ProcessStartInfo]::new($Application);$start.UseShellExecute=$false;$start.WorkingDirectory=$OutputDirectory
    $app=[Diagnostics.Process]::Start($start)
    $created=$app.StartTime.ToUniversalTime().ToString('o');$deadline=[DateTime]::UtcNow.AddSeconds(90)
    do{
        if($app.HasExited){throw "GUI exited before its window was ready. Exit=$($app.ExitCode)"}
        $app.Refresh();$window=[IsolatedGuiNative]::MainWindow($app.Id)
        if($window -ne [IntPtr]::Zero){break}
        Start-Sleep -Milliseconds 250
    }while([DateTime]::UtcNow -lt $deadline)
    if($window -eq [IntPtr]::Zero){
        $ownedWindows=[IsolatedGuiNative]::DescribeWindows($app.Id)
        throw "The GUI did not expose its window. PID=$($app.Id) CPU=$($app.TotalProcessorTime) Windows=$ownedWindows"
    }
    if([IO.Path]::GetFullPath($app.MainModule.FileName) -ne [IO.Path]::GetFullPath($Application)){throw 'The launched application path differs'}
    Start-Sleep -Seconds 2
    $root=[Windows.Automation.AutomationElement]::FromHandle($window)
    $elements=$root.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
    $tree=@(foreach($element in $elements){$info=$element.Current;[pscustomobject]@{Name=$info.Name;ID=$info.AutomationId;Type=$info.ControlType.ProgrammaticName;Offscreen=$info.IsOffscreen;PID=$info.ProcessId;Patterns=(@($element.GetSupportedPatterns() | ForEach-Object ProgrammaticName) -join ',')}})
    $tree | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'uia-tree.json') -Encoding utf8
    $checks=[Collections.Generic.List[string]]::new()
    function Find-UI([string]$ID){
        return $root.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$ID))
    }
    function Require-UI([string]$ID){
        $until=[DateTime]::UtcNow.AddSeconds(5)
        do{
            $element=Find-UI $ID
            if($element){return $element}
            Start-Sleep -Milliseconds 75
        }while([DateTime]::UtcNow -lt $until)
        throw "Missing UI element $ID"
    }
    function Invoke-UI([string]$ID){
        $element=Require-UI $ID
        $scroll=$null
        if($element.Current.IsOffscreen -and $element.TryGetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern,[ref]$scroll)){$scroll.ScrollIntoView()}
        $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    function Show-UI([string]$ID){
        $element=Require-UI $ID;$scroll=$null
        if($element.TryGetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern,[ref]$scroll)){$scroll.ScrollIntoView()}
        $until=[DateTime]::UtcNow.AddSeconds(5)
        while($element.Current.IsOffscreen -and [DateTime]::UtcNow -lt $until){Start-Sleep -Milliseconds 50}
        if($element.Current.IsOffscreen){throw "The target remains outside the visible viewport $ID"}
    }
    function Read-UI([string]$ID){
        $element=Require-UI $ID;$pattern=$null
        if($element.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern,[ref]$pattern)){return $pattern.DocumentRange.GetText(4096)}
        if($element.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$pattern)){return $pattern.Current.Value}
        return $element.Current.Name
    }
    function Select-ProofCase([string]$Name){
        Show-UI 'DB最適化.単独ケース'
        $picker=Require-UI 'DB最適化.単独ケース'
        $expand=$picker.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $expand.Expand()
        $condition=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$Name)
        $until=[DateTime]::UtcNow.AddSeconds(8)
        do{
            $option=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
            if($option){break}
            Start-Sleep -Milliseconds 100
        }while([DateTime]::UtcNow -lt $until)
        if(!$option){throw "単独ケースの選択肢を取得できません。 $Name"}
        $option.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if($expand.Current.ExpandCollapseState -eq 'Expanded'){$expand.Collapse()}
    }
    function Record-Step([string]$Step){
        $checks.Add($Step)
        [ordered]@{Status='Running';ProcessID=$app.Id;CreationUtc=$created;Desktop=$currentDesktop;Checks=@($checks)} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'gui-progress.json') -Encoding utf8
    }
    function Capture-UI([string]$Name){
        $rect=[IsolatedGuiNative+Rect]::new();[void][IsolatedGuiNative]::GetWindowRect($window,[ref]$rect)
        $bitmap=[Drawing.Bitmap]::new($rect.right-$rect.left,$rect.bottom-$rect.top)
        $graphics=[Drawing.Graphics]::FromImage($bitmap);$dc=$graphics.GetHdc()
        try{$captured=[IsolatedGuiNative]::PrintWindow($window,$dc,2)}finally{$graphics.ReleaseHdc($dc);$graphics.Dispose()}
        if(-not $captured){$bitmap.Dispose();throw 'Window rendering capture failed'}
        try{$bitmap.Save((Join-Path $OutputDirectory ($Name+'.png')),[Drawing.Imaging.ImageFormat]::Png)}finally{$bitmap.Dispose()}
    }
    function Read-CodeText([string]$Marker){
        $texts=$root.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
        foreach($element in $texts){
            $pattern=$null
            $value=$element.Current.Name
            if($element.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern,[ref]$pattern)){$value=$pattern.DocumentRange.GetText(-1)}
            if($value.Contains($Marker)){return [pscustomobject]@{Element=$element;Text=$value}}
        }
        throw "The visible code text is absent: $Marker"
    }
    function Read-FLinqProof([string]$Name,[string]$Id){
        Select-ProofCase $Name
        Invoke-UI 'DB最適化.存在判定を比較'
        $until=[DateTime]::UtcNow.AddMinutes(10)
        do{
            $status=Read-UI '回帰ケース.状態'
            if($status -match '完了:|失敗|中止しました'){break}
            Start-Sleep -Milliseconds 400
        }while([DateTime]::UtcNow -lt $until)
        $observed=Read-UI '回帰ケース.詳細'
        if(!$status.Contains('完了: 合格 1 / 失敗 0 / 未実行 0') -or !$observed.Contains($Id) -or !$observed.Contains('Passed fallback=0')){
            throw "FLinqの展開検証に失敗しました。 $status $observed"
        }
        $jsonl=($status -split '保存先: ')[-1].Trim()
        $result=Get-Content -Raw -Encoding utf8 -LiteralPath $jsonl|ConvertFrom-Json
        if($result.ID -ne $Id -or $result.Status -ne 'Passed' -or $result.FallbackCount -ne 0 -or
            !$result.RunId -or !$observed.Contains("実行ID  $($result.RunId)")){
            throw 'FLinq試験記録と画面の実行IDを照合できません。'
        }
        return [pscustomobject]@{ Details=$observed; GeneratedPath="$jsonl.generated.cs"; Result=$result }
    }
    function Test-SingleFLinqProof{
        $proof=Read-FLinqProof 'FLinq　TryGetNonEnumeratedCount の展開' 'Test.System.Linq.Intercept.Chain1.TryGetNonEnumeratedCount.count'
        if(!$proof.Details.Contains('countOptimized: TryGetNonEnumeratedCount=1, result=True, count=4') -or
            !(Select-String -Quiet -SimpleMatch -LiteralPath $proof.GeneratedPath -Pattern '<c>countOptimized()</c>')){
            throw '件数取得の実行カウンターまたは生成コードを照合できません。'
        }
        $proof.Details | Set-Content -Encoding utf8 -LiteralPath (Join-Path $OutputDirectory 'flinq-proof.txt')
    }
    function Test-PairFLinqProof{
        $id='Test.System.Linq.Intercept.Optimization.IndependentExpansionPair.CountAndProjectionHaveIndependentExecutionEvidence[0]'
        $proof=Read-FLinqProof 'FLinq　件数取得と射影の組み合わせ' $id
        foreach($method in @('CountGenerated','ProjectGenerated','RunGeneratorDefault')){
            if(!(Select-String -Quiet -SimpleMatch -LiteralPath $proof.GeneratedPath -Pattern "<c>$method()</c>")){
                throw "組み合わせの生成コードに $method がありません。"
            }
        }
        foreach($step in @('Baseline','CountOnly','ProjectionOnly','Both','GeneratorDefault')){
            if(!$proof.Details.Contains($step)){throw "組み合わせの実行証跡に $step がありません。"}
        }
        $proof.Details | Set-Content -Encoding utf8 -LiteralPath (Join-Path $OutputDirectory 'flinq-pair-proof.txt')
    }
    function Test-PairFLinqTiming{
        $id='Test.System.Linq.Intercept.Optimization.IndependentExpansionPair.CompareCountAndProjectionPerformance[0]'
        $proof=Read-FLinqProof 'FLinq　件数取得と射影の性能比較' $id
        $timing=$proof.Result.Output|ConvertFrom-Json
        if($timing.Kind -ne 'IndependentFLinqExpansionPairTiming' -or $timing.Seed -ne 456 -or $timing.SteadyRounds -ne 10 -or
           $timing.Summary.Count -ne 5 -or $timing.Samples.Count -ne 55 -or !$proof.Details.Contains('定常 10 組') -or
           !$proof.Details.Contains('既定 − この方式') -or !$proof.Details.Contains('2件を併用したときの追加差')){
            throw '組み合わせの計測結果を保存記録と画面で確認できません。'
        }
        $proof.Details | Set-Content -Encoding utf8 -LiteralPath (Join-Path $OutputDirectory 'flinq-pair-timing.txt')
    }
    function Read-LiveStageMarks{
        $conditions=[Windows.Automation.Condition[]]@(foreach($mark in @('○','✔','▶')){
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$mark)
        })
        $marks=$root.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.OrCondition]::new($conditions))
        return ($marks | ForEach-Object {$_.Current.Name}) -join ''
    }
    function Run-SeedReplay([string]$Name){
        Invoke-UI '動的ライブ.シード再現'
        $until=[DateTime]::UtcNow.AddSeconds(15)
        do{
            $state=Read-UI '動的ライブ.状態'
            if($state.StartsWith('検証エラー') -or $state.StartsWith('別の操作')){throw $state}
            if($state -eq '開始しています' -and (Require-UI '動的ライブ.一時停止').Current.IsEnabled){break}
            Start-Sleep -Milliseconds 50
        }while([DateTime]::UtcNow -lt $until)
        if($state -ne '開始しています'){throw "The new live replay did not start. $state"}
        Invoke-UI '動的ライブ.一時停止'
        $copyEnabled=(Require-UI '動的ライブ.テストコピー').Current.IsEnabled
        $oldBadge=Find-UI '動的ライブ.判定'
        if(($copyEnabled -or ($oldBadge -and !$oldBadge.Current.IsOffscreen)) -and (Read-UI '動的ライブ.状態') -eq '開始しています'){
            throw "$Name before first result: copy=$copyEnabled badge=$([bool]$oldBadge)"
        }
        if((Read-LiveStageMarks) -ne '○○▶'){throw 'Seed replay must not mark skipped stages complete'}
        $until=[DateTime]::UtcNow.AddMinutes(3)
        do{
            $state=Read-UI '動的ライブ.状態'
            if($state.StartsWith('検証エラー') -or $state.StartsWith('別の操作')){throw $state}
            $badge=Find-UI '動的ライブ.判定'
            if((Require-UI '動的ライブ.停止').Current.IsEnabled -and $state -match '\[SystemArray / Int\] #2 Seed=' -and $badge){
                $judgement=Read-UI '動的ライブ.判定'
                if($judgement.StartsWith('✖')){throw ($judgement+' '+(Read-UI '動的ライブ.診断'))}
                if($judgement -eq '✔ 展開・結果一致'){break}
            }
            Start-Sleep -Milliseconds 50
        }while([DateTime]::UtcNow -lt $until)
        if($judgement -ne '✔ 展開・結果一致'){throw "The seed replay did not pass. $state $judgement"}
        if(!(Require-UI '動的ライブ.テストコピー').Current.IsEnabled){throw 'The displayed result cannot be copied'}
        $source=Read-CodeText 'RunFLinqUnoptimized'
        $expanded=Read-CodeText 'namespace Intercept'
        if(-not $source.Text.Contains('RunZLinq') -or -not $source.Text.Contains('RunSystem')){throw 'The generated source omits comparison implementations'}
        $scroll=$null
        if($expanded.Element.TryGetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern,[ref]$scroll)){$scroll.ScrollIntoView()}
        if($expanded.Element.Current.IsOffscreen){throw 'Expanded source is outside the visible viewport'}
        $snapshots.Add([pscustomobject]@{State=$state;Judgement=$judgement;Diagnostic=(Read-UI '動的ライブ.診断');Source=$source.Text;Expanded=$expanded.Text})
        if((Require-UI '動的ライブ.開始').Current.BoundingRectangle.Location -ne $liveStart.Location -or
            (Require-UI '動的ライブ.停止').Current.BoundingRectangle.Location -ne $liveStop.Location){
            throw 'Live actions moved after a result arrived'
        }
        Capture-UI $Name
    }
    function Stop-LiveReplay{
        Invoke-UI '動的ライブ.停止'
        $until=[DateTime]::UtcNow.AddSeconds(20)
        while(-not (Require-UI '動的ライブ.開始').Current.IsEnabled -and [DateTime]::UtcNow -lt $until){Start-Sleep -Milliseconds 100}
        if((Require-UI '動的ライブ.停止').Current.IsEnabled -or (Read-UI '動的ライブ.状態') -ne '停止しました'){throw 'The live run did not stop'}
        if((Read-LiveStageMarks) -ne '○○○'){throw 'Stopped replay still has an active or completed stage'}
        $pause=(Require-UI '動的ライブ.一時停止').Current
        if($pause.IsEnabled -or $pause.Name -ne '一時停止'){throw "Unexpected pause control after stop: $($pause.Name)"}
    }
    Capture-UI 'startup'
    if($SingleFLinqOnly){
        Invoke-UI 'DB最適化.タブ'
        Test-SingleFLinqProof
        Record-Step 'SingleFLinqThroughCaseSelector'
    }elseif($PairFLinqOnly){
        Invoke-UI 'DB最適化.タブ'
        Test-PairFLinqProof
        Record-Step 'PairFLinqThroughCaseSelector'
    }elseif($PairFLinqTimingOnly){
        Invoke-UI 'DB最適化.タブ'
        Test-PairFLinqTiming
        Record-Step 'PairFLinqTimingThroughCaseSelector'
    }elseif($DatabaseOptimizationOnly){
        Invoke-UI 'DB最適化.タブ'
        Show-UI 'DB最適化.検索'
        $search=Require-UI 'DB最適化.検索'
        $editCondition=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Edit)
        $editor=$search.FindFirst([Windows.Automation.TreeScope]::Descendants,$editCondition)
        if(!$editor){throw 'The DB optimization search editor is missing'}
        $editor.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('27')
        $until=[DateTime]::UtcNow.AddSeconds(8)
        while((Read-UI 'DB最適化.説明') -notmatch '外側の行' -and [DateTime]::UtcNow -lt $until){Start-Sleep -Milliseconds 100}
        if((Read-UI 'DB最適化.説明') -notmatch '外側の行'){throw 'The selected strategy description was not visible'}
        if((Read-UI 'DB最適化.用語説明') -notmatch '全商品の平均価格'){throw 'The glossary description was not visible'}
        if((Read-UI 'DB最適化.戦略詳細') -notmatch 'PersistedSingleLookup'){throw '正本のD01の英語語幹が画面にありません。'}
        [void](Require-UI 'DB最適化.結果を開く')
        Record-Step 'DatabaseOptimizationCatalogAndGlossaryVisible'
        Capture-UI 'database-optimization'
        Show-UI 'DB最適化.存在判定を比較'
        Invoke-UI 'DB最適化.存在判定を比較'
        $until=[DateTime]::UtcNow.AddSeconds(45)
        do{
            $label=Find-UI 'DB最適化.存在判定の比較結果'
            if($label){
                $membership=Read-UI 'DB最適化.存在判定の比較結果'
                if((Require-UI 'DB最適化.存在判定を比較').Current.IsEnabled -and $membership -match '左8192行・右1024行|比較を完了できませんでした'){break}
            }
            Start-Sleep -Milliseconds 200
        }while([DateTime]::UtcNow -lt $until)
        if(([regex]::Matches($membership,'全行一致・実経路一致')).Count -ne 6 -or
            ([regex]::Matches($membership,'性能試験(合格|不合格)')).Count -ne 6 -or
            ([regex]::Matches($membership,'シード456')).Count -ne 6 -or
            ([regex]::Matches($membership,'シード789')).Count -ne 6){
            throw "The six membership comparisons did not report both seeds and their executed routes. $membership"
        }
        $membership | Set-Content -LiteralPath (Join-Path $OutputDirectory 'membership-results.txt') -Encoding utf8
        if($membership -match '性能試験不合格'){
            $failureFiles=@(Get-ChildItem -LiteralPath (Join-Path $env:SEAMLESS_BENCHMARK_DATA_ROOT 'CalibrationRuns') -Filter '*.json')
            if($failureFiles.Count -ne 1){throw 'Expected one saved comparison run for the failed cases'}
            $record=Get-Content -Raw -Encoding utf8 -LiteralPath $failureFiles[0].FullName | ConvertFrom-Json
            $failures=@($record.results | Where-Object {$_.Performance.Failed})
            if(!$failures.Count -or @($failures | Where-Object {$_.FailureInputs.Count -ne 3}).Count){
                throw 'A failed case lacks its training and validation inputs'
            }
        }
        Record-Step 'MembershipCalibrationComparedBothSeeds'
        if($MembershipReplayPath){
            $original=Get-Content -Raw -Encoding utf8 -LiteralPath $MembershipReplayPath | ConvertFrom-Json
            $sqlReplay=$original.kind -eq 'SqlMembershipReplay'
            if($sqlReplay){Select-ProofCase '候補11　整数の存在判定（保存した実表SQL）'}
            Show-UI 'DB最適化.再現元'
            (Require-UI 'DB最適化.再現元').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($MembershipReplayPath)
            if($sqlReplay){Invoke-UI 'DB最適化.存在判定を比較'}else{Invoke-UI 'DB最適化.再実行'}
            $until=[DateTime]::UtcNow.AddSeconds(45)
            do{
                $replayed=Read-UI 'DB最適化.存在判定の比較結果'
                if($replayed -match '再実行記録　|再実行できませんでした'){break}
                Start-Sleep -Milliseconds 200
            }while([DateTime]::UtcNow -lt $until)
            $sourceId=if($sqlReplay){$original.sourceRunId}else{$original.executionId}
            if(!$replayed.Contains($sourceId) -or $replayed -notmatch '再実行記録　'){throw "Replay was not recorded. $replayed"}
            $path=($replayed -split '再実行記録　')[-1].Trim()
            $again=Get-Content -Raw -Encoding utf8 -LiteralPath $path | ConvertFrom-Json
            if($sqlReplay){
                if($again.replayOf -ne $sourceId -or !$again.runId -or $again.runId -eq $sourceId -or $again.profiles.Count -ne 1){throw '元実行とSQL再実行の対応が不正です。'}
                $picked=$again.profiles[0]
                foreach($saved in $original.inputs){
                    $trial=$picked.fixedComparisonsBySeed.([string]$saved.seed)
                    if($trial.outputRows -ne $saved.expectedRows -or $trial.automatic.actualRoute -ne $original.selectedRoute -or
                        $trial.automatic.profileSha256 -ne $original.profileSha256 -or $trial.automatic.timingBoundary -ne 'PreparedExecuteToAllRows'){
                        throw 'SQL再実行の行数、実経路、校正指紋または計時境界が不一致です。'
                    }
                }
                $details=Read-UI 'DB最適化.計測詳細'
                foreach($saved in $original.inputs){
                    $trial=$picked.fixedComparisonsBySeed.([string]$saved.seed)
                    $fixedTime=([double]$trial.fixed.SqlPredicate.median).ToString('G6')
                    $paired=([double]$trial.automatic.pairedAutoMinusSqlPredicate.median).ToString('G6')
                    if(!$details.Contains("従来のSQL述語固定  $fixedTime ms    自動 − SQL述語固定の組内差  $paired ms")){
                        throw '通常SQL述語の固定実測と自動との組内差が元の比較記録に一致しません。'
                    }
                }
                if(!$details.Contains($again.runId) -or !$details.Contains($sourceId) -or !$details.Contains('準備済みクエリのExecute開始から全行取得まで')){throw '共通画面にSQL再実行の結果がありません。'}
                $details | Set-Content -LiteralPath (Join-Path $OutputDirectory 'sql-replay-details.txt') -Encoding utf8
            }else{
                $failed=@($original.results | Where-Object {$_.Performance.Failed})
                if($again.replayOf -ne $sourceId -or $again.executionId -eq $again.replayOf -or $again.results.Count -ne $failed.Count){throw 'Invalid replay identity or case count'}
                for($i=0;$i -lt $failed.Count;$i++){
                    $before=$failed[$i]
                    $after=$again.results[$i]
                    if($after.Selected -ne $before.Selected -or $after.OutputRows -ne $before.OutputRows -or
                        @($after.Samples | Where-Object {$_.Phase -in @('検証','再検証')}).Count -ne 36){throw 'Replayed rows, route, or validation trials differ'}
                }
            }
            $replayed | Set-Content -LiteralPath (Join-Path $OutputDirectory 'membership-replay.txt') -Encoding utf8
            Record-Step 'MembershipCalibrationReplayedSavedFailure'
            if($sqlReplay){
                if(!$details.Contains("左の入力 $($original.inputs[0].outerValues.Count) 行") -or !$details.Contains("右の照合値 $($original.inputs[0].innerValues.Count) 個")){
                    throw 'SQL再生画面の左右の入力件数が保存した入力と一致しません。'
                }
                Test-SingleFLinqProof
                Record-Step 'SingleFLinqAndSqlCalibrationThroughSameCaseSelector'
            }
        }
        if($DatabaseReportPath){
            $report=Get-Content -LiteralPath $DatabaseReportPath -Raw -Encoding utf8 | ConvertFrom-Json
            $calibration=$report.PSObject.Properties.Name -contains 'profiles'
            $expectedCount=if($calibration){@($report.profiles).Count}else{160}
            Show-UI 'DB最適化.計測ファイルパス'
            $field=Require-UI 'DB最適化.計測ファイルパス'
            $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($DatabaseReportPath)
            Invoke-UI 'DB最適化.結果を開く'
            $until=[DateTime]::UtcNow.AddSeconds(12)
            do{
                $status=Read-UI 'DB最適化.読込状態'
                if($status -match "  ${expectedCount}件$"){break}
                Start-Sleep -Milliseconds 100
            }while([DateTime]::UtcNow -lt $until)
            if($status -notmatch "  ${expectedCount}件$"){throw "計測結果の件数が不一致です。$status"}
            Show-UI 'DB最適化.計測結果'
            $details=Read-UI 'DB最適化.計測詳細'
            if($calibration){
                $first=$report.profiles[0]
                foreach($value in @($report.runId,$first.comparisonId,$first.selectedRoute,'自動 − 未選択方式固定','自動 − 選択方式固定','固定方式の組内差')){
                    if(!$details.Contains($value)){throw "校正結果の表示が不足しています。$value"}
                }
                if($first.performance -eq 'Fail' -and !$details.Contains('性能不合格')){throw '性能不合格が表示されません。'}
                if($first.conditions.inputKind -eq 'SqlWhereLiteralList' -and !$details.Contains('計時範囲')){throw 'SQL比較の計時範囲が表示されません。'}
                $details | Set-Content -LiteralPath (Join-Path $OutputDirectory 'calibration-details.txt') -Encoding utf8
            }elseif($details -notmatch '初回全行取得' -or $details -notmatch '全行一致' -or $details -notmatch 'SQL Server実行計画'){
                throw 'The selected result lacks its execution timings or evidence'
            }
            Record-Step 'DatabaseReportLoadedThroughPathField'
            Capture-UI 'database-results'
        }
    }elseif(-not $ProbeOnly){
        foreach($id in @('動的ライブ.開始','動的ライブ.停止','動的ライブ.一時停止','動的ライブ.Source','動的ライブ.要素型','動的ライブ.Seed','動的ライブ.試行番号','動的ライブ.シード再現','動的ライブ.テストコピー','動的詳細.Query再実行','動的詳細.Query縮小')){[void](Require-UI $id)}
        foreach($id in @('動的設定.実行','動的結果.全選択チェック','動的結果.タブ.System','動的結果.タブ.Seamless')){
            if(Find-UI $id){throw "Obsolete UI control $id"}
        }
        $liveStart=(Require-UI '動的ライブ.開始').Current.BoundingRectangle
        $liveStop=(Require-UI '動的ライブ.停止').Current.BoundingRectangle
        $liveSource=(Require-UI '動的ライブ.Source').Current.BoundingRectangle
        $detailReplay=(Require-UI '動的詳細.Query再実行').Current.BoundingRectangle
        $windowBounds=$root.Current.BoundingRectangle
        $middle=$windowBounds.Left+$windowBounds.Width/2
        if($liveStart.Right -gt $liveStop.Left -or $liveStop.Right -gt $middle -or $liveStart.Top -ge $liveSource.Top -or $detailReplay.Right -gt $middle){
            throw 'The live and query actions must be at the upper left of their panes'
        }
        Record-Step 'ActionsOnLeft'
        (Require-UI '動的ライブ.Seed').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('0x10182026')
        $trial=(Require-UI '動的ライブ.試行番号').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $trial.SetValue('-1')
        Invoke-UI '動的ライブ.シード再現'
        $until=[DateTime]::UtcNow.AddSeconds(5)
        do{
            if((Require-UI '動的ライブ.停止').Current.IsEnabled){throw 'Invalid trial number started a run'}
            $state=Read-UI '動的ライブ.状態'
            if($state.Contains('試行番号')){break}
            Start-Sleep -Milliseconds 50
        }while([DateTime]::UtcNow -lt $until)
        if(!$state.Contains('試行番号') -or $trial.Current.Value -ne '-1'){throw "Invalid trial feedback or input lost: $state"}
        Record-Step 'InvalidTrialRejected'
        $trial.SetValue('2')
        Record-Step 'LiveTabControls'
        $snapshots=[Collections.Generic.List[object]]::new()
        Run-SeedReplay 'first-result'
        Record-Step 'SelectedCasePassedWithoutFallback'
        if(-not $LiveOnly){
            Run-SeedReplay 'repeated-result'
            Record-Step 'RepeatedCasePassedWithoutFallback'
        }
        Stop-LiveReplay
        Record-Step 'LiveResultLifetime'
        $snapshots | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'live-results.json') -Encoding utf8
        Record-Step 'SavedExpandedSourceVisible'
    }
    $status='Passed';if($ProbeOnly){$status='Probed'}
    $assemblyStream=[IO.File]::OpenRead([IO.Path]::ChangeExtension($Application,'.dll'))
    $sha256=[Security.Cryptography.SHA256]::Create()
    try{$assemblyHash=[BitConverter]::ToString($sha256.ComputeHash($assemblyStream)).Replace('-','')}finally{$assemblyStream.Dispose();$sha256.Dispose()}
    [ordered]@{Status=$status;ProcessID=$app.Id;CreationUtc=$created;Executable=$app.MainModule.FileName;AssemblySHA256=$assemblyHash;Desktop=$currentDesktop;InputDesktop=$inputDesktop;ElementCount=$tree.Count;Checks=@($checks);DataRoot=$env:SEAMLESS_BENCHMARK_DATA_ROOT} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'gui-result.json') -Encoding utf8
}catch{
    $failure=$_
    $failure | Out-String | Set-Content -LiteralPath (Join-Path $OutputDirectory 'gui-error.log') -Encoding utf8
    try{
        if($root){
            $root.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {[pscustomobject]@{Name=$_.Current.Name;ID=$_.Current.AutomationId;Type=$_.Current.ControlType.ProgrammaticName;Offscreen=$_.Current.IsOffscreen;Patterns=(@($_.GetSupportedPatterns() | ForEach-Object ProgrammaticName) -join ',')}} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'failure-tree.json') -Encoding utf8
            Capture-UI 'failure'
        }
    }catch{$_ | Out-String | Add-Content -LiteralPath (Join-Path $OutputDirectory 'gui-error.log') -Encoding utf8}
    [ordered]@{Status='Failed';Error=$failure.ToString();Checks=@($checks)} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'gui-progress.json') -Encoding utf8
    throw $failure
}finally{
    if($app -and -not $app.HasExited){[void]$app.CloseMainWindow();if(-not $app.WaitForExit(10000)){$app.Kill()}}
}
