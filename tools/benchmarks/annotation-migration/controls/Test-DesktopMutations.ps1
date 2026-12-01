param(
    [Parameter(Mandatory)][string]$Revision,
    [Parameter(Mandatory)][string]$Inputs,
    [Parameter(Mandatory)][string]$ProvedSeeds,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../../..')).Path
$inputsRoot = (Resolve-Path -LiteralPath $Inputs).Path
$seeds = (Resolve-Path -LiteralPath $ProvedSeeds).Path
foreach ($changed in 'Changed.cs','Pages_Changed.cshtml','wwwroot_Changed.js') {
    if (!(Test-Path -LiteralPath (Join-Path $seeds "$changed.json.v1-proof.json"))) {
        throw "Missing historical proof for $changed in $seeds."
    }
}
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $out) { throw 'Choose a fresh work and evidence directory.' }
$null = New-Item -ItemType Directory -Path $out
$tree = Join-Path $out 'product'
& git -C $repo worktree add --detach $tree $Revision
if ($LASTEXITCODE) { throw 'Could not create the isolated control worktree.' }
$sha = & git -C $tree rev-parse HEAD
$harness = Join-Path $repo 'tools/benchmarks/annotation-migration'
$driver = Join-Path $out 'driver'
$null = New-Item -ItemType Directory -Path (Join-Path $driver 'probe')
Copy-Item -LiteralPath (Join-Path $harness 'IsolatedViewer.cs') -Destination $driver
Get-ChildItem (Join-Path $harness 'probe') -File | Where-Object Extension -In '.cs','.csproj' |
    Copy-Item -Destination (Join-Path $driver 'probe')
Copy-Item -LiteralPath (Join-Path $repo 'Directory.Build.props') -Destination $driver
$project = Join-Path $driver 'probe/MigrationProbe.csproj'
$bin = Join-Path $out 'bin'
$sourcePath = Join-Path $tree 'src/Flow.Desktop/MainWindow.AnnotationMigration.cs'
$originalBytes = [IO.File]::ReadAllBytes($sourcePath)
$original = [IO.File]::ReadAllText($sourcePath)
function Build([string]$label) {
    & dotnet build $project -c Release "-p:ViewerRoot=$tree" -o $bin -nr:false -m:1 -p:NuGetAudit=false *> (Join-Path $out "$label-build.log")
    if ($LASTEXITCODE) { throw "$label did not build." }
}
function Test-Stage([string]$stage, [string]$label, [string]$expectedFailure) {
    $log = Join-Path $out "$label-test.log"
    [ordered]@{
        revision = $sha
        stage = $label
        sourceSha256 = (Get-FileHash -LiteralPath $sourcePath).Hash
        desktopSha256 = (Get-FileHash -LiteralPath (Join-Path $bin 'csharp-flow-viewer.dll')).Hash
        probeSha256 = (Get-FileHash -LiteralPath (Join-Path $bin 'MigrationProbe.dll')).Hash
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out "$label-hashes.json") -Encoding utf8
    & dotnet (Join-Path $bin 'MigrationProbe.dll') $stage $inputsRoot (Join-Path $out $label) $seeds $sha *> $log
    $code = $LASTEXITCODE
    if ($expectedFailure) {
        if ($code -eq 0 -or !([IO.File]::ReadAllText($log).Contains($expectedFailure))) {
            throw "$label did not fail the expected assertion (exit $code)."
        }
    } elseif ($code) { throw "$label failed (exit $code)." }
    Write-Output "$label exit=$code"
}
$mutations = @(
    @{ Name = 'publication'; Stage = 'candidate-race-import'
       Old = 'if (revision != annotationRevision || !ReferenceEquals(annotationFiles, files))'
       New = 'if (false)'; Error = 'stale publication lost/added an explicit mark' },
    @{ Name = 'viewport'; Stage = 'candidate-native-proof'
       Old = 'new(review.HasHistoricalProof ? review.Match.Selected : null, null)'
       New = 'new(review.HasHistoricalProof ? review.Match.Selected : null, files.View?.Viewport)'
       Error = 'SVG restore' }
)
Push-Location $tree
try {
    Build 'baseline'
    foreach ($m in $mutations) {
        Test-Stage $m.Stage "$($m.Name)-baseline" ''
        if ([regex]::Matches($original, [regex]::Escape($m.Old)).Count -ne 1) { throw "$($m.Name) mutation site changed." }
        [IO.File]::WriteAllText($sourcePath, $original.Replace($m.Old, $m.New))
        try {
            Build "$($m.Name)-mutant"
            Test-Stage $m.Stage "$($m.Name)-mutant" $m.Error
        } finally { [IO.File]::WriteAllBytes($sourcePath, $originalBytes) }
        Build "$($m.Name)-restored"
        Test-Stage $m.Stage "$($m.Name)-restored" ''
    }
} finally { Pop-Location }
