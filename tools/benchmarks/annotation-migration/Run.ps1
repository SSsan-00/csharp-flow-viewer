param(
    [Parameter(Mandatory)][string]$Pre63,
    [Parameter(Mandatory)][string]$Baseline,
    [Parameter(Mandatory)][string]$Work,
    [string]$Candidate
)
$ErrorActionPreference = 'Stop'
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Work)
if (Test-Path -LiteralPath $root) { throw 'Use a fresh directory for work, synthetic inputs and isolated profiles.' }
$oldSha = '77b1f2ce0b9e029be89a2720210f4ad8375569eb'
$baseSha = 'aec50ec24df0163ef72d25ba46c301a728853f29'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILD_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'

function Build-Probe([string]$checkout, [string]$sha, [string]$label) {
    $tree = (Resolve-Path -LiteralPath $checkout).Path
    $actual = git -C $tree rev-parse HEAD
    if ($LASTEXITCODE -or $actual -ne $sha) { throw "Unexpected product commit in $tree" }
    $dirty = git -C $tree status --porcelain -- src Directory.Build.props global.json
    if ($LASTEXITCODE -or $dirty) { throw "Use a committed product tree: $tree" }
    $dest = Join-Path $root "bin-$label"
    $probeRoot = Join-Path $root "probe-$label"
    New-Item -ItemType Directory -Path "$probeRoot/probe" | Out-Null
    Copy-Item -LiteralPath "$PSScriptRoot/IsolatedViewer.cs" -Destination $probeRoot
    Get-ChildItem -LiteralPath "$PSScriptRoot/probe" -File | Copy-Item -Destination "$probeRoot/probe"
    $encoder = (Resolve-Path -LiteralPath "$PSScriptRoot/../../../src/Flow.Analysis/AnnotationInputEvidence.cs").Path
    Push-Location $tree
    try {
        $sdk = dotnet --version
        if ($LASTEXITCODE -or $sdk -notmatch '^9\.') { throw 'Expected .NET SDK 9 selected by global.json' }
        dotnet build "$probeRoot/probe/MigrationProbe.csproj" -c Release "-p:ProbeOutput=$dest" "-p:ViewerRoot=$tree" "-p:EvidenceSource=$encoder" -p:NuGetAudit=false -m:1 | Out-Host
        if ($LASTEXITCODE) { throw "Probe build failed: $label" }
    } finally { Pop-Location }
    return (Join-Path $dest 'MigrationProbe.dll')
}

function Invoke-Stage([string]$binary, [string]$stage, [string]$seed, [string]$sha) {
    $source = if ($seed) { Join-Path $root "$seed/v1" } else { '-' }
    dotnet $binary $stage "$root/inputs" "$root/$stage" $source $sha
    if ($LASTEXITCODE) { throw "Failed assertion in $stage" }
    & "$PSScriptRoot/Compare.ps1" -Report "$root/$stage/observed.json" -Commit $sha
}

New-Item -ItemType Directory -Path $root | Out-Null
Copy-Item -LiteralPath "$PSScriptRoot/inputs" -Destination $root -Recurse
Copy-Item -LiteralPath "$Pre63/global.json" -Destination "$root/inputs/global.json"
Push-Location "$root/inputs"
try {
    dotnet restore Synthetic.csproj -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Synthetic project restore failed' }
} finally { Pop-Location }

$oldDll = Build-Probe $Pre63 $oldSha 'pre63'
Invoke-Stage $oldDll 'old-save' '' $oldSha
Invoke-Stage $oldDll 'old-reopen' 'old-save' $oldSha
Invoke-Stage $oldDll 'old-hidden-save' '' $oldSha
& "$PSScriptRoot/Collision.ps1" -Mode historical -Work $root -Binary $oldDll -Commit $oldSha
& "$PSScriptRoot/SourceScroll.ps1" -Stage old-scroll-save -Work $root -Binary $oldDll -Commit $oldSha
$baseDll = Build-Probe $Baseline $baseSha 'baseline'
Invoke-Stage $baseDll 'baseline-reopen' 'old-save' $baseSha
Invoke-Stage $baseDll 'baseline-save' '' $baseSha
& "$PSScriptRoot/SourceScroll.ps1" -Stage baseline-scroll-reopen -Work $root -Binary $baseDll -Commit $baseSha
if ($Candidate) {
    $sha = git -C $Candidate rev-parse HEAD
    if ($LASTEXITCODE) { throw 'Cannot identify candidate commit' }
    $finalDll = Build-Probe $Candidate $sha 'candidate'
    Invoke-Stage $finalDll 'candidate-exact' 'baseline-save' $sha
    Invoke-Stage $finalDll 'candidate-bare' 'old-save' $sha
    Invoke-Stage $finalDll 'candidate-proof' 'old-save' $sha
    Invoke-Stage $finalDll 'candidate-manual' 'old-save' $sha
    Invoke-Stage $finalDll 'candidate-hidden' 'old-hidden-save' $sha
    & "$PSScriptRoot/Collision.ps1" -Mode candidate -Work $root -Binary $finalDll -Commit $sha
    & "$PSScriptRoot/SourceScroll.ps1" -Stage candidate-scroll -Work $root -Binary $finalDll -Commit $sha
    & "$PSScriptRoot/ReceiptRebinding.ps1" -Probe $finalDll -OldProbe $oldDll -Seeds "$root/old-save/v1" -Commit $sha -Output "$root/receipt-rebinding"
}
