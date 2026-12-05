param(
    [Parameter(Mandatory)][string]$BaselineProbe,
    [Parameter(Mandatory)][string]$CandidateProbe,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$BaselineSha,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$CandidateSha,
    [Parameter(Mandatory)][string]$Fixtures,
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(1,100)][int]$Rounds = 20
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Fixtures).Path
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $out) { throw 'Use a fresh output directory.' }
$arms = @(
    @{ name='baseline'; probe=(Resolve-Path -LiteralPath $BaselineProbe).Path; sha=$BaselineSha },
    @{ name='candidate'; probe=(Resolve-Path -LiteralPath $CandidateProbe).Path; sha=$CandidateSha }
)
$null = New-Item -ItemType Directory $out
$os = Get-CimInstance Win32_OperatingSystem
$machine = [ordered]@{ os=$os.Caption; version=$os.Version; build=$os.BuildNumber;
    memoryKb=$os.TotalVisibleMemorySize; cpu=@((Get-CimInstance Win32_Processor).Name);
    sdk=(& dotnet --version); rounds=$Rounds; gcMode='product default; forced managed heap measurement at end';
    fixtureManifest=(Get-FileHash (Join-Path $root 'manifest.json')).Hash;
    probes=@($arms | ForEach-Object { @{ name=$_.name; commit=$_.sha; probeHash=(Get-FileHash $_.probe).Hash } }) }
$machine | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'environment.json') -Encoding utf8
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILD_TELEMETRY_OPTOUT = '1'
$env:CFV_REVIEW_DETAIL = '1'
$cases = @('small','csharp','razor','javascript')
$samples = [System.Collections.Generic.List[object]]::new()
foreach ($round in 1..$Rounds) {
    foreach ($i in 0..3) {
        $case = $cases[($i + $round - 1) % $cases.Length]
        foreach ($j in 0..1) {
            $arm = $arms[($j + $round - 1) % $arms.Length]
            $dir = Join-Path $out ('{0:D3}-{1}-{2}' -f $round,$case,$arm.name)
            foreach ($op in 'save','reopen') {
                $report = "$dir-$op.json"
                $observed = & dotnet $arm.probe restore-cost $root $case $dir $op
                if ($LASTEXITCODE -ne 0) { throw "$case $op failed on $($arm.name), round $round." }
                $row = ($observed -join "`n") | ConvertFrom-Json
                if ($row.kind -ne $case -or $row.operation -ne $op -or
                    !$row.productVersion.EndsWith($arm.sha, [StringComparison]::OrdinalIgnoreCase)) {
                    throw "Wrong product or outcome: $($arm.name), $case, $op, $($row.productVersion)"
                }
                $row | ConvertTo-Json -Depth 24 | Set-Content -LiteralPath $report -Encoding utf8
                $row | Add-Member -NotePropertyName arm -NotePropertyValue $arm.name
                $row | Add-Member -NotePropertyName round -NotePropertyValue $round
                $samples.Add($row)
            }
        }
        foreach ($op in 'save','reopen') {
            $pair = @($samples | Where-Object { $_.round -eq $round -and $_.kind -eq $case -and $_.operation -eq $op })
            if ($pair.Count -ne 2) { throw 'Paired result missing.' }
            foreach ($field in 'sha256','evidence','footer','fileCoverage','destinations') {
                if (($pair[0].$field | ConvertTo-Json -Compress -Depth 12) -cne ($pair[1].$field | ConvertTo-Json -Compress -Depth 12)) {
                    throw "Different $field on round $round / $case / $op"
                }
            }
        }
    }
}
function Summary($values) {
    $ordered = @($values | Where-Object { $null -ne $_ } | Sort-Object)
    if (!$ordered.Count) { return $null }
    $p50 = if ($ordered.Count % 2) { $ordered[[math]::Floor($ordered.Count / 2)] } else {
        ($ordered[$ordered.Count / 2 - 1] + $ordered[$ordered.Count / 2]) / 2
    }
    @{ count=$ordered.Count; median=$p50; p95=$ordered[[math]::Ceiling(.95 * $ordered.Count) - 1]; maximum=$ordered[-1] }
}
$report = foreach ($group in ($samples | Group-Object arm,kind,operation)) {
    $set = $group.Group
    [ordered]@{ case=$set[0].kind; arm=$set[0].arm; operation=$set[0].operation;
        restoreMs=(Summary ($set.fileAndCoverageMs)); markMs=(Summary ($set.saveAndPaintMs | Where-Object { $_ -gt 0 }));
        clearMs=(Summary ($set.clearAndPaintMs)); warmMs=(Summary ($set | ForEach-Object { $_.warmMs }));
        allocated=(Summary ($set.allocatedBeforeWarm)); warmAllocated=(Summary ($set.warmAllocated));
        managedHeap=(Summary ($set.retainedManagedBytes));
        jsonBytes=(Summary ($set | ForEach-Object { ($_.storage | Measure-Object bytes -Sum).Sum }));
        warmMigrationCalls=(Summary ($set | ForEach-Object { ($_.warmMigration | Measure-Object calls -Sum).Sum }));
        warmFingerprintCalls=(Summary ($set | ForEach-Object { @($_.warmFingerprints).Count })) }
}
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $out 'summary.json') -Encoding utf8
