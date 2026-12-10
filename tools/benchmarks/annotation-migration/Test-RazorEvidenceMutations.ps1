# Requires the pinned Windows .NET SDK. Only modifies the checkout used for verification.
$ErrorActionPreference = 'Stop'
$project = 'tests/Flow.Tests/Flow.Tests.csproj'
$root = (Get-Location).Path
$results = Join-Path $env:RUNNER_TEMP ('flow-razor-mutations-' + [guid]::NewGuid())
$null = New-Item -ItemType Directory $results
$defaultTest = 'DurableRazorEvidenceAppliesOnlyExplicitRootsOnTheSameGraphAndContract'
$proof = 'src/Flow.Model/RazorEditEvidence.cs'
$matcher = 'src/Flow.Model/AnnotationMatcher.cs'
$cases = @(
    @{ Name = 'digest'; File = $proof; Original = 'Digest == Hash(recordId, saved)'; Mutated = 'true'; Expected = 'mismatched-proof-digest' },
    @{ Name = 'reason'; File = $proof; Original = 'Reason == reason && Analyzer == analyzer'; Mutated = 'Analyzer == analyzer'; Expected = 'different-partial-reason' },
    @{ Name = 'version'; File = $proof; Original = 'Version == CurrentVersion && SavedRevision'; Mutated = 'SavedRevision'; Expected = 'unknown-proof-version' },
    @{ Name = 'scope'; File = $matcher; Original = 'if (saved.Scope != current.Scope)'; Mutated = 'if (!exactLocal && saved.Scope != current.Scope)'; Expected = 'different-current-dependency' },
    @{ Name = 'edges'; File = $matcher; Original = 'saved.Vertices.All(v => current.Index.ById.GetValueOrDefault(v.Id) == v)'; Mutated = 'true'; Expected = 'different-current-control-edges'; Graph = $true },
    @{ Name = 'unverified-root'; File = $matcher; Original = 'provenGray?.Contains(id) == false'; Mutated = 'provenGray is null && false'; Expected = 'unrelated root is not certified' },
    @{ Name = 'stale-writer'; File = 'src/Flow.Model/AnnotationStateStore.cs'; Original = 'previous != state.CommittedHash || '; Mutated = ''; Expected = 'Commit(stale)'; Test = 'StaleWriterCannotUndoACommittedClearOrResumeWithAChangedFile' },
    @{ Name = 'split-commit'; File = 'src/Flow.Model/AnnotationStateStore.cs'; Original = 'WriteAtomic(StatePath, bytes, overwrite: previous is not null);'; Mutated = 'if (next.RazorEdits.Count > 0) { WriteAtomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(next with { RazorEdits = [] }), overwrite: previous is not null); throw new IOException("simulated failure before the second write"); } WriteAtomic(StatePath, bytes, overwrite: previous is not null);'; Expected = 'split commit exposed new roots'; Test = 'ACommitNeverPublishesRazorRootsWithoutTheirProof' },
    @{ Name = 'unverified-dependency'; File = 'src/Flow.Analysis/RazorSourceFile.cs'; Original = 'if (VerifiedModelAbsence && requests.Count == 0'; Mutated = 'if (requests.Count == 0'; Expected = 'missing script without HTTP'; Test = 'UnresolvedPageModelAllowsExactLocalBrowserRestoreButNotMigration'; Count = 2 },
    @{ Name = 'unverified-conditional'; File = 'src/Flow.Analysis/RazorSourceFile.cs'; Original = ' && document.HasOnlyClosedConditionals()'; Mutated = ''; Expected = 'Model.Check()'; Test = 'UnresolvedPageModelAllowsExactLocalBrowserRestoreButNotMigration'; Count = 2 },
    @{ Name = 'dynamic-binding'; File = 'src/Flow.Analysis/RazorSourceFile.cs'; Original = 'if (!graph.IsPartial || javaScript.HasUnresolvedRegistration)'; Mutated = 'if (!graph.IsPartial)'; Expected = 'String(window.name)'; Test = 'UnresolvedPageModelAllowsExactLocalBrowserRestoreButNotMigration'; Count = 2 },
    @{ Name = 'unverified-raw-sibling'; File = 'src/Flow.Analysis/RazorSourceFile.cs'; Original = 'return Volatile.Read(ref rawOverviewEvidence) > 0;'; Mutated = 'return true;'; Expected = 'arbitrary sibling output cannot pass the page witness'; Test = 'UnresolvedPageModelAllowsExactLocalBrowserRestoreButNotMigration'; Count = 2 },
    @{ Name = 'ignore-related-request'; File = 'src/Flow.Analysis/RazorSourceFile.cs'; Original = 'if (IsIndependentRawFunction(entryId, graph, scriptRequests))'; Mutated = 'if (entryId != -1)'; Expected = 'a function calling the recognized sender is not independent'; Test = 'UnresolvedPageModelAllowsExactLocalBrowserRestoreButNotMigration'; Count = 2 },
    @{ Name = 'omit-quoted-value-slot'; File = 'src/Flow.Analysis/RazorJavaScript.cs'; Original = '.Where(quotedValues.Contains)).DistinctBy'; Mutated = '.Where(_ => false)).DistinctBy'; Expected = '@Model.Value'; Test = 'UnresolvedPageModelAllowsExactLocalBrowserRestoreButNotMigration'; Count = 2 }
)
function Run-Probe([string]$name, [string]$expected, [string]$test = $defaultTest, [int]$count = 1) {
    $filter = "FullyQualifiedName~$test"
    dotnet build $project --configuration Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $name" }
    dotnet test $project --configuration Release --no-build --no-restore --filter $filter --logger "trx;LogFileName=$name.trx" --results-directory $results
    $exitCode = $LASTEXITCODE
    [xml]$trx = Get-Content -LiteralPath (Join-Path $results "$name.trx") -Raw
    $rows = @($trx.TestRun.Results.UnitTestResult)
    if ($rows.Count -ne $count) { throw "Wrong number of tests selected for $name" }
    foreach ($row in $rows) {
        if ($row.testName -notlike "*$test*") { throw "Wrong test selected for $name" }
        if (!$expected) {
            if ($exitCode -ne 0 -or $row.outcome -ne 'Passed') { throw "Clean control failed for $name" }
        } elseif ($exitCode -ne 1 -or $row.outcome -ne 'Failed' -or
            $row.Output.ErrorInfo.Message -notmatch [regex]::Escape($expected)) {
            throw "Mutation $name did not fail at expected assertion: $expected"
        }
    }
    Write-Host "PASS mutation check $name : $expected"
}
dotnet restore $project
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
Run-Probe 'clean-before' ''
foreach ($case in $cases) {
    $file = Join-Path $root $case.File
    $originalBytes = [IO.File]::ReadAllBytes($file)
    $original = [IO.File]::ReadAllText($file)
    if ([regex]::Matches($original, [regex]::Escape($case.Original)).Count -ne 1) {
        throw "Mutation site for $($case.Name) is not unique"
    }
    try {
        $mutated = $original.Replace($case.Original, $case.Mutated)
        if ($case.Graph) {
            # Remove the redundant exact graph checks as one invariant, not as cosmetic test mutations.
            $mutated = $mutated.Replace(' && SameEdges(saved.Edges, current.State.Edges)', '').Replace(' && saved.Edges.Length == current.State.Edges.Length', '')
        }
        [IO.File]::WriteAllText($file, $mutated)
        $test = if ($case.Test) { $case.Test } else { $defaultTest }
        $count = if ($case.ContainsKey('Count')) { [int]$case['Count'] } else { 1 }
        Run-Probe $case.Name $case.Expected $test $count
    } finally {
        [IO.File]::WriteAllBytes($file, $originalBytes)
    }
}
Run-Probe 'clean-after' ''
