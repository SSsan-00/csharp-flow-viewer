param(
    [Parameter(Mandatory)][string]$BaselineProbe,
    [Parameter(Mandatory)][string]$CandidateProbe,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$BaselineSha,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$CandidateSha,
    [Parameter(Mandatory)][string]$Inputs,
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(1,100)][int]$Rounds = 20
)
$ErrorActionPreference = 'Stop'
$inputPath = (Resolve-Path -LiteralPath $Inputs).Path
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $outputPath) { throw 'Use a fresh output directory.' }
$null = New-Item -ItemType Directory -Path $outputPath
$arms = @(
    @{ Name='baseline'; Probe=(Resolve-Path -LiteralPath $BaselineProbe).Path; Sha=$BaselineSha; Reopen='held' },
    @{ Name='candidate'; Probe=(Resolve-Path -LiteralPath $CandidateProbe).Path; Sha=$CandidateSha; Reopen='restored' }
)
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILD_TELEMETRY_OPTOUT = '1'
$os = Get-CimInstance Win32_OperatingSystem
[ordered]@{
    os=$os.Caption; build=$os.BuildNumber; memoryKb=$os.TotalVisibleMemorySize
    cpu=@((Get-CimInstance Win32_Processor).Name); sdk=(& dotnet --version); rounds=$Rounds
    probes=@($arms | ForEach-Object { @{ name=$_.Name; commit=$_.Sha; sha256=(Get-FileHash $_.Probe).Hash } })
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $outputPath 'environment.json') -Encoding utf8
$samples = [System.Collections.Generic.List[object]]::new()
foreach ($round in 1..$Rounds) {
    $cases = if ($round % 2) { 150,5000 } else { 5000,150 }
    foreach ($lines in $cases) {
        $paired = @{}
        foreach ($side in 0..1) {
            $arm = $arms[($side + $round - 1) % $arms.Length]
            $prefix = Join-Path $outputPath ('{0:D3}-{1}-{2}' -f $round,$lines,$arm.Name)
            $opened = @()
            foreach ($operation in 'save',$arm.Reopen) {
                $stage = "razor-partial-cost-$operation-$lines"
                $seed = if ($operation -eq 'save') { '-' } else { "$prefix-save" }
                $observed = & dotnet $arm.Probe $stage $inputPath "$prefix-$operation" $seed $arm.Sha
                if ($LASTEXITCODE -ne 0) { throw "$($arm.Name) $stage failed in round $round." }
                $row = ($observed -join "`n") | ConvertFrom-Json
                $expectedProduct = $row.product.EndsWith($arm.Sha, [StringComparison]::OrdinalIgnoreCase)
                $expectedProof = ($row.proofBytes -gt 2) -eq ($arm.Name -eq 'candidate')
                if ($row.stage -ne $stage -or $row.lines -ne $lines -or !$expectedProduct -or !$expectedProof) {
                    throw "Unexpected evidence for $($arm.Name) $stage in round $round."
                }
                $row | Add-Member -NotePropertyName arm -NotePropertyValue $arm.Name
                $row | Add-Member -NotePropertyName operation -NotePropertyValue $operation
                $row | Add-Member -NotePropertyName round -NotePropertyValue $round
                $row | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath "$prefix-$operation.json" -Encoding utf8
                $samples.Add($row)
                $opened += $row
            }
            if ($opened[0].pid -eq $opened[1].pid) { throw 'Standalone restart not observed.' }
            $paired[$arm.Name] = $opened
        }
        $sameInput = $paired.baseline[0].fileHash
        $sameRoots = $paired.baseline[0].rootWitness | ConvertTo-Json -Compress -Depth 12
        foreach ($row in ($paired.baseline + $paired.candidate)) {
            if ($row.fileHash -cne $sameInput -or ($row.rootWitness | ConvertTo-Json -Compress -Depth 12) -cne $sameRoots) {
                throw "Fixture or exact root mismatch at round $round / $lines."
            }
        }
    }
}
function Summary($values) {
    $sorted = @($values | Where-Object { $null -ne $_ } | Sort-Object)
    $n = $sorted.Count
    if (!$n) { return $null }
    $m = [int][Math]::Floor($n / 2)
    $median = if ($n % 2) { $sorted[$m] } else { ($sorted[$m - 1] + $sorted[$m]) / 2 }
    @{ count=$n; median=$median; p95=$sorted[[Math]::Ceiling(.95 * $n) - 1]; max=$sorted[-1] }
}
$report = foreach ($group in ($samples | Group-Object arm,lines,operation)) {
    $set = $group.Group
    $row = [ordered]@{ arm=$set[0].arm; lines=$set[0].lines; operation=$set[0].operation }
    foreach ($metric in 'openMs','openAllocated','markAndGrayMs','markAllocated','clearMs','clearAllocated',
        'writtenBytes','clearedBytes','proofBytes','managedHeap','warmMs','warmAllocated') {
        $row[$metric] = Summary ($set | ForEach-Object { $_.$metric })
    }
    $row
}
$report | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $outputPath 'summary.json') -Encoding utf8
