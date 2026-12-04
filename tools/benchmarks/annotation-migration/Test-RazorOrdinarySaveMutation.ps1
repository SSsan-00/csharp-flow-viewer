param([Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
$source = Join-Path $root 'src/Flow.Desktop/MainWindow.FileState.cs'
$probe = 'tools/benchmarks/annotation-migration/probe/MigrationProbe.csproj'
$inputs = Join-Path $root 'tools/benchmarks/annotation-migration/held-input'
$bin = Join-Path $Output 'bin'
$seed = Join-Path $Output 'seed'
$commit = git rev-parse HEAD
$null = New-Item -ItemType Directory -Path $Output
function Build([string]$label) {
    dotnet build $probe -c Release "-p:ViewerRoot=$root" -o $bin *> (Join-Path $Output "$label-build.txt")
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $label" }
}
function Probe([string]$stage, [string]$label, [string]$expected = '') {
    $log = Join-Path $Output "$label-test.txt"
    $dest = if ($label -eq 'seed') { $seed } else { Join-Path $Output $label }
    $from = if ($label -eq 'seed') { '-' } else { $seed }
    dotnet "$bin/MigrationProbe.dll" $stage $inputs $dest $from $commit *> $log
    $exitCode = $LASTEXITCODE
    Get-Content -LiteralPath $log
    if ($expected ? ($exitCode -ne 1 -or !([IO.File]::ReadAllText($log).Contains($expected))) : ($exitCode -ne 0)) {
        throw "Unexpected outcome for $label (exit $exitCode)"
    }
    Write-Host "PASS desktop mutation $label"
}
Build 'clean-before'
Probe 'razor-durable-save' 'seed'
Probe 'razor-durable-no-proof' 'clean-before'

# An incorrect writer might certify all captured/held marks whenever it saves
# the view, without distinguishing a real edit. Inject only that alternative.
$bytes = [IO.File]::ReadAllBytes($source)
$content = [IO.File]::ReadAllText($source)
$needle = 'savedViewport = current.Scope.Complete'
if ([regex]::Matches($content, [regex]::Escape($needle)).Count -ne 1) { throw 'Ambiguous mutation site.' }
$mutant = @'
if (explicitTargets is null && ActiveRazorProofReason() is { } ordinaryReason
                    && next.Diagrams.GetValueOrDefault(active) is { } retained
                    && RazorEditEvidence.Capture(active, retained, checked(next.Revision + 1),
                        ordinaryReason, razorProofAnalyzer, retained.Marked, retained.GrayRoots) is { } unwitnessed)
                    next.RazorEdits[active] = unwitnessed;
                savedViewport = current.Scope.Complete
'@
try {
    [IO.File]::WriteAllText($source, $content.Replace($needle, $mutant.TrimEnd()))
    Build 'ordinary-save'
    Probe 'razor-durable-no-proof' 'ordinary-save' 'normal save must not certify held legacy roots'
} finally {
    [IO.File]::WriteAllBytes($source, $bytes)
}
Build 'clean-after'
Probe 'razor-durable-no-proof' 'clean-after'
