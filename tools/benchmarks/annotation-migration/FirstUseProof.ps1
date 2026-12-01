param(
    [Parameter(Mandatory)][string] $Probe,
    [Parameter(Mandatory)][string] $Work,
    [Parameter(Mandatory)][string] $Commit,
    [switch] $Capture,
    [switch] $ExpectKnownFailure
)
$ErrorActionPreference = 'Stop'
$Probe = (Resolve-Path -LiteralPath $Probe).Path
if ($Commit -notmatch '^[a-fA-F0-9]{40}$') { throw 'Supply the tested product commit.' }
$Work = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Work)
$inputDir = Join-Path $Work 'inputs'
$oldDir = Join-Path $Work 'old-save'
$control = Join-Path $inputDir 'Control.cs'
if ($Capture) {
    if ($Commit -ne '77b1f2ce0b9e029be89a2720210f4ad8375569eb' -or (Test-Path -LiteralPath $Work)) {
        throw 'Capture requires the pinned pre63 product and a fresh work directory.'
    }
    $null = [IO.Directory]::CreateDirectory($Work)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'inputs') -Destination $inputDir -Recurse
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../../../global.json') -Destination $inputDir
    $initial = [IO.File]::ReadAllText($control)
    [IO.File]::WriteAllText($control, $initial + "`nstatic class FirstProofInput { public const int Hidden = 101; }`n")
    Push-Location $inputDir
    try {
        dotnet restore Synthetic.csproj -p:NuGetAudit=false
        if ($LASTEXITCODE) { throw 'Synthetic project restore failed.' }
    } finally { Pop-Location }
    dotnet $Probe old-save $inputDir $oldDir '-' $Commit
    if ($LASTEXITCODE) { throw 'Authentic historical capture failed.' }
    return
}
$oldSeeds = Join-Path $oldDir 'v1'
$original = Join-Path $oldSeeds 'Control.cs.json'
$proofPath = $original + '.v1-proof.json'
function ReadJson($path) { [IO.File]::ReadAllText($path) | ConvertFrom-Json }
function Hash($path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function InputHash($value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::Unicode.GetBytes($value))).Replace('-', '') }
    finally { $sha.Dispose() }
}
$originalProof = ReadJson $proofPath
$historicalSource = [IO.File]::ReadAllText($control)
$changedSource = $historicalSource.Replace('Hidden = 101', 'Hidden = 202')
if ($originalProof.OriginalSha256 -ne (Hash $original) -or $originalProof.InputSha256 -ne (InputHash $historicalSource) -or
    $historicalSource.Length -ne $changedSource.Length -or $historicalSource -eq $changedSource) {
    throw 'Expected the original captured source and same-length distinct input B.'
}
$result = Join-Path $Work $Commit
if (Test-Path -LiteralPath $result) { throw 'Choose a fresh output for the pin under test.' }
$null = [IO.Directory]::CreateDirectory($result)
$cases = @()
try {
    foreach ($name in 'verified','bare','input-mismatch','owner-mismatch') {
        $seeds = [IO.Directory]::CreateDirectory((Join-Path $result "$name-seeds")).FullName
        $state = Join-Path $seeds 'Control.cs.json'
        [IO.File]::Copy($original, $state)
        if ($name -eq 'owner-mismatch') {
            $mismatch = ReadJson $proofPath
            $mismatch.OwnerSha256 = (ReadJson (Join-Path $oldSeeds 'Changed.cs.json.v1-proof.json')).OwnerSha256
            if ($mismatch.OwnerSha256 -eq $originalProof.OwnerSha256) { throw 'Need distinct recorded owner.' }
            [IO.File]::WriteAllText($state + '.v1-proof.json', ($mismatch | ConvertTo-Json))
        } elseif ($name -ne 'bare') {
            [IO.File]::Copy($proofPath, $state + '.v1-proof.json')
        }
        $inputText = if ($name -in 'input-mismatch','bare') { $changedSource } else { $historicalSource }
        [IO.File]::WriteAllText($control, $inputText)
        $output = Join-Path $result $name
        dotnet $Probe candidate-first-use $inputDir $output $seeds $Commit
        if ($LASTEXITCODE) { throw "WPF first-use probe failed for $name." }
        $report = ReadJson (Join-Path $output 'observed.json')
        $o = $report.observations[0]
        if ($o.inputSha -ne (InputHash $inputText) -or $o.key -ne $originalProof.Diagram -or $o.originalSha -ne $originalProof.OriginalSha256) {
            throw "Unexpected input, source record or key during $name."
        }
        $shouldApply = $name -in 'verified','bare'
        $applied = $o.mark.Count -eq 1 -and $o.mark[0] -eq $o.audit -and $o.gray.Count -eq 0 -and
            $o.selected -eq $o.audit -and $o.viewport.X -eq 17 -and $o.viewport.Y -eq 29 -and $o.viewport.Scale -eq 1.25 -and
            $o.receipt.Mark -eq 'Applied' -and $o.receipt.Selection -eq 'Applied'
        $held = $o.mark.Count -eq 0 -and $o.gray.Count -eq 0 -and $null -eq $o.selected -and $null -eq $o.viewport -and
            $o.receipt.Mark -eq 'InputMismatch' -and $o.receipt.Selection -eq 'InputMismatch'
        $matches = ($shouldApply -and $applied) -or (!$shouldApply -and $held)
        $cases += [ordered]@{ case=$name; expected=if ($shouldApply) { 'Applied' } else { 'InputMismatch' }
            passed=$matches; fullyApplied=$applied; observed=$o }
    }
} finally { [IO.File]::WriteAllText($control, $historicalSource) }
$failed = @($cases | Where-Object { !$_.passed } | ForEach-Object { $_.case })
$summary = [ordered]@{ product=$Commit; os=$report.os; runtime=$report.runtime; probeSha=(Hash $Probe)
    products=$report.products; oldGenerator=$originalProof.GeneratorCommit; originalProof=$originalProof;
    historicalProbeReportSha=(Hash (Join-Path $oldDir 'observed.json')); passed=(4-$failed.Count); cases=$cases }
[IO.File]::WriteAllText((Join-Path $result 'comparison.json'), ($summary | ConvertTo-Json -Depth 12))
if ($ExpectKnownFailure) {
    if (($failed -join ',') -ne 'input-mismatch,owner-mismatch' -or @($cases | Where-Object { !$_.fullyApplied }).Count) {
        throw "Suspect build did not reproduce both known wrong applications: $failed"
    }
} elseif ($failed.Count) { throw "First-use proof assertions failed: $failed" }
