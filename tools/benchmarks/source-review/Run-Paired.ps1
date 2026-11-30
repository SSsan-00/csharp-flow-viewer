param(
    [switch]$Detailed,
    [Parameter(Mandatory)][string]$BaselineProbe,
    [Parameter(Mandatory)][string]$CandidateProbe,
    [Parameter(Mandatory)][string]$BaselineSha,
    [Parameter(Mandatory)][string]$CandidateSha,
    [Parameter(Mandatory)][string]$Fixtures,
    [Parameter(Mandatory)][string]$Output,
    [string[]]$Cases = @('csharp','razor','javascript'),
    [ValidateRange(1,100)][int]$Rounds = 20,
    [ValidateRange(1,1000)][int]$Clicks = 100,
    [ValidateRange(0,1000)][int]$Warmup = 5,
    [ValidateSet('none','sparse','dense','all','stale')][string]$Density = 'none'
)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILD_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_NOLOGO = '1'
$env:CFV_REVIEW_DETAIL = if ($Detailed) {'1'} else {'0'}
$Fixtures=(Resolve-Path -LiteralPath $Fixtures).Path
$Output=[IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $Output) { throw 'Choose a fresh paired output directory.' }
if ($BaselineSha -notmatch '^[0-9a-f]{40}$' -or $CandidateSha -notmatch '^[0-9a-f]{40}$') { throw 'Use full committed product SHAs.' }
$a=[ordered]@{label='A'; probe=(Resolve-Path -LiteralPath $BaselineProbe).Path; sha=$BaselineSha; dir=(Join-Path $Output A)}
$b=[ordered]@{label='B'; probe=(Resolve-Path -LiteralPath $CandidateProbe).Path; sha=$CandidateSha; dir=(Join-Path $Output B)}
foreach($arm in @($a,$b)) {
    $arm['probeSha']=(Get-FileHash -LiteralPath $arm.probe).Hash
    $arm['assemblySha']=(Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $arm.probe) 'csharp-flow-viewer.dll')).Hash
    $arm['coreAssemblies']=@(
        Get-ChildItem -LiteralPath (Split-Path -Parent $arm.probe) -Filter 'Flow.*.dll' |
            Sort-Object Name | ForEach-Object { [ordered]@{name=$_.Name; sha=(Get-FileHash -LiteralPath $_.FullName).Hash} }
    )
}
if ($a.probeSha -cne $b.probeSha) { throw 'Use the same probe binary in both arms. Stage copies of one probe build with the product assemblies for the other arm.' }
New-Item -ItemType Directory -Path $a.dir,$b.dir | Out-Null
foreach ($arm in @($a,$b)) {
    $products=@([ordered]@{name='csharp-flow-viewer.dll';sha256=$arm.assemblySha}; foreach ($assembly in $arm.coreAssemblies) { [ordered]@{name=$assembly.name;sha256=$assembly.sha} })
    [ordered]@{sha=$arm.sha;detailed=[bool]$Detailed;probeSha=$arm.probeSha;products=$products;cases=$Cases;rounds=$Rounds;clicks=$Clicks;warmup=$Warmup;series=1;seriesPolicy='every'} |
        ConvertTo-Json -Depth 6 | Set-Content (Join-Path $arm.dir host.json) -Encoding utf8NoBOM
}
Push-Location $Fixtures
try {
    $sdk=dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^9\.') { throw 'The pinned fixture SDK must resolve to .NET 9.' }
    $power=powercfg.exe /getactivescheme
    $pScheme=([regex]::Match(($power -join ' '),'[a-fA-F0-9-]{36}')).Value
    $os=Get-CimInstance -ErrorAction SilentlyContinue Win32_OperatingSystem
    $meta=[ordered]@{
        dateUtc=(Get-Date).ToUniversalTime().ToString('o'); sdk=$sdk; runtimes=@(dotnet --list-runtimes)
        os=$os.Caption; osVersion=$os.Version; build=$os.BuildNumber; cpu=@((Get-CimInstance -ErrorAction SilentlyContinue Win32_Processor).Name)
        ramBytes=(Get-CimInstance -ErrorAction SilentlyContinue Win32_ComputerSystem).TotalPhysicalMemory; powerScheme=$pScheme; cases=$Cases
        rounds=$Rounds; warmup=$Warmup; clicks=$Clicks; density=$Density
        coldDefinition='Fresh WPF process and empty application caches; OS filesystem caches are not flushed.'
        ui='Offscreen WPF/AvalonEdit, dark theme, native list fallback; no WebView2.'
        order='For each rotated case, alternate A-B / B-A (ABBA).'
        arms=@($a,$b)
    }
    $meta | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Output 'host.json') -Encoding utf8NoBOM
    foreach($round in 1..$Rounds) {
        $arms=if($round % 2 -ne 0){@($a,$b)}else{@($b,$a)}
        for($index=0;$index -lt $Cases.Length;$index++) {
            $case=$Cases[($index+$round-1)%$Cases.Length]
            foreach($arm in $arms) {
                $start=(Get-Date).ToUniversalTime()
                $cpu=(Get-CimInstance -ErrorAction SilentlyContinue Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'").PercentProcessorTime
                $result=dotnet $arm.probe measure $Fixtures $case $Clicks $Warmup 1 $arm.sha $Density
                if ($LASTEXITCODE -ne 0) { throw "$($arm.label) case '$case', paired round $round failed." }
                $sample=$result | ConvertFrom-Json
                if (@($sample.warm).Count -ne $Clicks -or @($sample.phases | Where-Object Phase -eq 'unannotated-node').Count -ne 1 + $Warmup + $Clicks) {
                    throw "$($arm.label) case '$case', paired round $round returned an incomplete operation trace."
                }
                $sample | Add-Member -NotePropertyMembers @{startUtc=$start.ToString('o');cpuAtStart=$cpu;wallMs=((Get-Date).ToUniversalTime()-$start).TotalMilliseconds}
                $sample | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath (Join-Path $arm.dir "$case-$round.json") -Encoding utf8NoBOM
                '{0} {1}/{2} {3}: coverage {4:F1} ms, warm {5}/{6}' -f $arm.label,$round,$Rounds,$case,$sample.reviewCoverageAndPaintMs,@($sample.warm | Where-Object Found).Count,$Clicks
            }
        }
    }
}
finally { Pop-Location }
& (Join-Path $PSScriptRoot Compare.ps1) -Before $a.dir -After $b.dir |
    Set-Content -LiteralPath (Join-Path $Output 'comparison.json') -Encoding utf8NoBOM
