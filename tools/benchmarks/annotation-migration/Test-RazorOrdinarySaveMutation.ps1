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
function Probe([string]$stage, [string]$label, [string]$expected = '', [string]$from = $seed) {
    $log = Join-Path $Output "$label-test.txt"
    $dest = if ($label -eq 'seed') { $seed } else { Join-Path $Output $label }
    if ($label -eq 'seed') { $from = '-' }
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

# Deliberately oppose the authentic pre-clear proof to current explicit-clear keys.
Probe 'razor-durable-clear' 'tombstone-seed'
$clearedSeed = Join-Path $Output 'tombstone-seed'
Probe 'razor-durable-clear-tombstone' 'tombstone-clean-before' '' $clearedSeed
$migration = Join-Path $root 'src/Flow.Desktop/MainWindow.AnnotationMigration.cs'
$migrationBytes = [IO.File]::ReadAllBytes($migration)
$migrationText = [IO.File]::ReadAllText($migration)
$pattern = 'bool cleared = files\.State\.EditedTargets\.Contains\(LocalClearKey\(localId, id\)\)\s*\|\| stable is not null && files\.State\.EditedTargets\.Contains\(ClearedTargetKey\(stable\)\)\s*\|\| kind == AnnotationRootKind\.Mark && savedReview\?\.ClearedMarks\.Contains\(id, StringComparer\.Ordinal\) == true;'
if ([regex]::Matches($migrationText, $pattern).Count -ne 1) { throw 'Ambiguous tombstone mutation site.' }
try {
    [IO.File]::WriteAllText($migration, [regex]::Replace($migrationText, $pattern, 'bool cleared = false;'))
    Build 'ignore-tombstones'
    Probe 'razor-durable-clear-tombstone' 'ignore-tombstones' 'newer clear tombstones must veto' $clearedSeed
} finally {
    [IO.File]::WriteAllBytes($migration, $migrationBytes)
}
Build 'tombstone-clean-after'
Probe 'razor-durable-clear-tombstone' 'tombstone-clean-after' '' $clearedSeed

# Treating already-present imported roots as explicit user edits must be detected
# after the import archive and its receipt have actually committed.
Probe 'razor-durable-import-proof' 'import-clean-before'
$imports = Join-Path $root 'src/Flow.Desktop/MainWindow.Annotations.cs'
$importsBytes = [IO.File]::ReadAllBytes($imports)
$importsText = [IO.File]::ReadAllText($imports)
$importNeedle = 'if (fileStatePath is not null && !CommitFileState(restored))'
$importMutant = 'if (fileStatePath is not null && !CommitFileState(restored, before[key].Marked.Concat(before[key].GrayRoots).ToArray()))'
if ([regex]::Matches($importsText, [regex]::Escape($importNeedle)).Count -ne 1) { throw 'Ambiguous import mutation site.' }
try {
    [IO.File]::WriteAllText($imports, $importsText.Replace($importNeedle, $importMutant))
    Build 'certify-on-import'
    Probe 'razor-durable-import-proof' 'certify-on-import' 'import must not mint or renew Razor edit evidence'
} finally {
    [IO.File]::WriteAllBytes($imports, $importsBytes)
}
Build 'import-clean-after'
Probe 'razor-durable-import-proof' 'import-clean-after'

# The real Razor producer holds an old projection while a new edit commits.
Probe 'razor-durable-publication-race' 'publication-clean-before'
Probe 'razor-durable-race-reopen' 'publication-restart-before' '' (Join-Path $Output 'publication-clean-before')
$guard = 'if (revision != annotationRevision || !ReferenceEquals(annotationFiles, files))'
if ([regex]::Matches($migrationText, [regex]::Escape($guard)).Count -ne 1) { throw 'Ambiguous publication mutation site.' }
try {
    [IO.File]::WriteAllText($migration, $migrationText.Replace($guard, 'if (false)'))
    Build 'publish-obsolete-razor-proof'
    Probe 'razor-durable-publication-race' 'publish-obsolete-razor-proof' 'stale Razor proof projection must be recomputed'
} finally {
    [IO.File]::WriteAllBytes($migration, $migrationBytes)
}
Build 'publication-clean-after'
Probe 'razor-durable-publication-race' 'publication-clean-after'
Probe 'razor-durable-race-reopen' 'publication-restart-after' '' (Join-Path $Output 'publication-clean-after')

# Actual OS termination before/after the atomic replacement, while the store
# still owns its write lock. The only injection is a blocking observation point.
$stateSource = Join-Path $root 'src/Flow.Model/AnnotationStateStore.cs'
$stateBytes = [IO.File]::ReadAllBytes($stateSource)
$stateText = [IO.File]::ReadAllText($stateSource)
$move = 'File.Move(temp, path, overwrite);'
if ([regex]::Matches($stateText, [regex]::Escape($move)).Count -ne 1) { throw 'Ambiguous atomic move site.' }
$pause = @'
if (Environment.GetEnvironmentVariable("FLOW_PROBE_COMMIT_CHECKPOINT") is { Length: > 0 } checkpoint)
            {
                File.WriteAllLines(checkpoint + ".tmp", [path, temp]);
                File.Move(checkpoint + ".tmp", checkpoint);
                System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
            }
'@
foreach ($phase in 'before','after') {
    try {
        $instrumented = if ($phase -eq 'before') { "$pause`n            $move" } else { "$move`n            $pause" }
        [IO.File]::WriteAllText($stateSource, $stateText.Replace($move, $instrumented))
        Build "kill-$phase"
        $target = Join-Path $Output "kill-$phase"
        $stdout = Join-Path $Output "kill-$phase-stdout.txt"
        $stderr = Join-Path $Output "kill-$phase-stderr.txt"
        $argsLine = '"{0}" razor-durable-crash-attempt "{1}" "{2}" "{3}" {4}' -f (Join-Path $bin 'MigrationProbe.dll'),$inputs,$target,$seed,$commit
        $writer = Start-Process dotnet -ArgumentList $argsLine -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        try {
            $checkpoint = Join-Path $target 'checkpoint.ready'
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while (!(Test-Path -LiteralPath $checkpoint) -and !$writer.HasExited -and $timer.Elapsed.TotalSeconds -lt 75) {
                Start-Sleep -Milliseconds 25
            }
            if (!(Test-Path -LiteralPath $checkpoint) -or $writer.HasExited) {
                Get-Content -LiteralPath $stdout,$stderr
                throw "Writer did not reach the atomic $phase checkpoint."
            }
            $stateFile,$tempFile = Get-Content -LiteralPath $checkpoint
            $profile = (Join-Path $target 'profile') + [IO.Path]::DirectorySeparatorChar
            if (!$stateFile.StartsWith($profile,[StringComparison]::OrdinalIgnoreCase) -or !$tempFile.StartsWith($stateFile + '.')) {
                throw 'Expected an isolated store path and its neighboring temporary file.'
            }
            $oldHash = (Get-FileHash -LiteralPath (Join-Path $target 'before-shutdown.json')).Hash
            $candidateFile = if ($phase -eq 'before') { $tempFile } else { $stateFile }
            $candidateHash = (Get-FileHash -LiteralPath $candidateFile).Hash
            $newState = Get-Content -LiteralPath $candidateFile -Raw | ConvertFrom-Json -AsHashtable
            $oldState = Get-Content -LiteralPath (Join-Path $target 'before-shutdown.json') -Raw | ConvertFrom-Json -AsHashtable
            $active = $newState.ActiveDiagram
            if ($candidateHash -eq $oldHash -or $newState.Revision -ne ($oldState.Revision + 1) -or
                $newState.Diagrams[$active].Marked.Count -ne 0 -or $newState.Diagrams[$active].GrayRoots.Count -ne 2 -or
                $newState.RazorEdits[$active].Gray.Count -ne 2) {
                throw "Paused candidate must contain the atomic new roots and proof ($phase)."
            }
            Stop-Process -Id $writer.Id -Force
            if (!$writer.WaitForExit(10000)) { throw 'Writer failed to terminate.' }
            $expectedHash = if ($phase -eq 'before') { $oldHash } else { $candidateHash }
            if ((Get-FileHash -LiteralPath $stateFile).Hash -ne $expectedHash) {
                throw "Committed state changed unexpectedly after killing writer ($phase)."
            }
            Write-Host "PASS actual Windows kill $phase publication PID=$($writer.Id) old=$oldHash next=$candidateHash"
        } finally { if (!$writer.HasExited) { Stop-Process -Id $writer.Id -Force } }
    } finally { [IO.File]::WriteAllBytes($stateSource, $stateBytes) }
}
Build 'post-termination-clean'
Probe 'razor-durable-crash-reopen' 'old-state-after-kill' '' (Join-Path $Output 'kill-before')
Probe 'razor-durable-race-reopen' 'new-state-after-kill' '' (Join-Path $Output 'kill-after')
