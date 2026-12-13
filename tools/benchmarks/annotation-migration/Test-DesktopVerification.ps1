param([Parameter(Mandatory)][string]$Output)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$inputPath = Join-Path $PSScriptRoot 'held-input'
$project = Join-Path $PSScriptRoot 'probe/MigrationProbe.csproj'
$Output = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $Output) { throw "Use a fresh output directory: $Output" }
$sha = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$bin = Join-Path $Output 'bin'
dotnet build $project --configuration Release "-p:ViewerRoot=$root" "-p:ProbeOutput=$bin"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$probe = Join-Path $bin 'MigrationProbe.dll'

# Every stage launches a fresh process and profile. Seed names refer to
# earlier stages of this case, never to the installed app's profile.
function Test-Sequence(
    [string]$Name,
    [string[]]$Stages,
    [hashtable]$SeedOverrides = @{}
) {
    $first = $Stages[0]
    $case = Join-Path $Output "$Name-$first"
    foreach ($stage in $Stages) {
        $seed = if ($SeedOverrides.ContainsKey($stage)) { $SeedOverrides[$stage] } else { $first }
        $seeds = if ($stage -eq $first) { '-' } else { Join-Path $case $seed }
        $test = "$Name-$stage"
        Write-Host "=== $test ==="
        dotnet $probe $test $inputPath (Join-Path $case $stage) $seeds $sha
        if ($LASTEXITCODE -ne 0) { throw "$test failed (exit $LASTEXITCODE); see $case" }
    }
}

foreach ($stage in 'file-switch', 'overview-switch', 'call-return') {
    Test-Sequence 'razor' @($stage)
}
Test-Sequence 'razor-durable' @('save', 'reopen', 'native', 'no-proof', 'clear', 'cleared-reopen', 'write-conflict') @{
    'cleared-reopen' = 'clear'
}
Test-Sequence 'razor-durable' @('many-records', 'reopen')
Test-Sequence 'search' @('save', 'reopen', 'invalid-regex')

foreach ($scenario in @(
    'razor-unresolved-model'
    'razor-raw-values'
    'razor-raw-values-function'
    'razor-raw-values-mixed'
    'razor-raw-values-mixed-requests'
    'razor-opaque-output'
    'razor-opaque-mixed'
    'razor-opaque-legacy-load'
    'razor-opaque-window-onload'
    'razor-opaque-onload-call'
    'razor-source-provenance'
)) {
    Test-Sequence $scenario @('save', 'reopen', 'changed')
}
Test-Sequence 'razor-source-only' @('save', 'reopen', 'clear', 'cleared', 'changed-source') @{ cleared = 'clear' }
Test-Sequence 'current-annotations' @('save', 'reopen')
Test-Sequence 'review-snapshot' @('save', 'unchanged', 'comment', 'clear', 'revert', 'code') @{ revert = 'clear' }
