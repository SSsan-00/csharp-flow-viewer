param(
    [Parameter(Mandatory)][string] $Probe,
    [Parameter(Mandatory)][string] $Work,
    [Parameter(Mandatory)][string] $Commit,
    [switch] $Capture,
    [switch] $ExpectKnownFailure
)
$ErrorActionPreference = 'Stop'
$probePath = (Resolve-Path $Probe).Path
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Work)
if ($Commit -notmatch '^[a-fA-F0-9]{40}$') { throw 'Expected a pinned product commit.' }
$inputs = Join-Path $root 'inputs'
$file = Join-Path $inputs 'Control.cs'
$fixture = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'inputs/Control.cs'))
$sourceA = $fixture + "`nstatic class BoundInput { public const int Hidden = 101; }`n"
$sourceB = $sourceA.Replace('Hidden = 101', 'Hidden = 202')
$sourceC = $sourceB.Replace('audit();', 'audit(); audit();')
function Invoke-Stage($stage, $dest, $seeds) {
    dotnet $probePath $stage $inputs $dest $seeds $Commit
    if ($LASTEXITCODE) { throw "$stage failed ($LASTEXITCODE)" }
}
if ($Capture) {
    if ($Commit -ne '77b1f2ce0b9e029be89a2720210f4ad8375569eb' -or (Test-Path $inputs)) {
        throw 'Historical capture requires the pre63 pin and a fresh synthetic project directory.'
    }
    $null = [IO.Directory]::CreateDirectory($root)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'inputs') -Destination $inputs -Recurse
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../../../global.json') -Destination $inputs
    Push-Location $inputs
    try {
        dotnet restore Synthetic.csproj -p:NuGetAudit=false
        if ($LASTEXITCODE) { throw 'Synthetic restore failed.' }
    } finally { Pop-Location }
    [IO.File]::WriteAllText($file, $sourceA)
    Invoke-Stage old-bound-mark (Join-Path $root 'old-a') '-'
    [IO.File]::WriteAllText($file, $sourceB)
    Invoke-Stage old-bound-gray (Join-Path $root 'old-b') '-'
    return
}
$run = Join-Path $root $Commit
if (Test-Path $run) { throw 'Use a fresh result directory for each product.' }
$seeds = [IO.Directory]::CreateDirectory((Join-Path $run 'seeds')).FullName
Copy-Item -LiteralPath (Join-Path $root 'old-a/A.json') -Destination $seeds
Copy-Item -LiteralPath (Join-Path $root 'old-b/B.json') -Destination $seeds
Copy-Item -LiteralPath (Join-Path $root 'old-b/B.json.v1-proof.json') -Destination $seeds
[IO.File]::WriteAllText($file, $sourceA)
Invoke-Stage candidate-bound-bind (Join-Path $seeds 'bind') $seeds
[IO.File]::WriteAllText($file, $sourceB)
$stale = Join-Path $run 'stale'
dotnet $probePath candidate-bound-stale $inputs $stale $seeds $Commit
$status = $LASTEXITCODE
$staleReport = [IO.File]::ReadAllText((Join-Path $stale 'observed.json')) | ConvertFrom-Json
$last = $staleReport.rows[-1]
if ($ExpectKnownFailure) {
    if ($status -eq 0 -or $last.label -ne 'eligible B gray despite stale A mark' -or $last.passed -or
        $last.aDisposition -ne 'InputMismatch' -or $last.aAppliedTarget.Length -ne 64 -or
        $last.bDisposition -ne 'Conflict' -or $last.gray.Count -or $last.mark.Count) {
        throw 'Expected the specific stale-A conflict regression with B held incorrectly.'
    }
} elseif ($status) { throw 'Single eligible B gray or explicit edit/clear controls failed.' }
# Queue both authentic originals through WPF against a graph that matches neither, then
# reopen B so both records reach one publication before either root has been accepted.
[IO.File]::WriteAllText($file, $sourceC)
foreach ($order in 'forward','reverse') {
    Invoke-Stage "candidate-bound-queue-$order" (Join-Path $seeds "queue-$order") $seeds
}
[IO.File]::WriteAllText($file, $sourceB)
foreach ($order in 'forward','reverse') {
    Invoke-Stage "candidate-bound-dual-$order" (Join-Path $run "dual-$order") $seeds
}
$reports = foreach ($stage in 'seeds/bind','stale','seeds/queue-forward','seeds/queue-reverse','dual-forward','dual-reverse') {
    [IO.File]::ReadAllText((Join-Path $run "$stage/observed.json")) | ConvertFrom-Json
}
$summary = [ordered]@{ product=$Commit; knownFailure=[bool]$ExpectKnownFailure; runs=$reports }
[IO.File]::WriteAllText((Join-Path $run 'comparison.json'), ($summary | ConvertTo-Json -Depth 12))
