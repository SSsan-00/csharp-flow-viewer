# Requires the pinned Windows .NET SDK. Only modifies the checkout used for verification.
$ErrorActionPreference = 'Stop'
$project = 'tests/Flow.Tests/Flow.Tests.csproj'
$root = (Get-Location).Path
$results = Join-Path $env:RUNNER_TEMP ('flow-razor-mutations-' + [guid]::NewGuid())
$null = New-Item -ItemType Directory $results
$filter = 'FullyQualifiedName~DurableRazorEvidenceAppliesOnlyExplicitRootsOnTheSameGraphAndContract'
$proof = 'src/Flow.Model/RazorEditEvidence.cs'
$matcher = 'src/Flow.Model/AnnotationMatcher.cs'
$cases = @(
    @{ Name = 'digest'; File = $proof; Original = 'Digest == Hash(recordId, saved)'; Mutated = 'true'; Expected = 'mismatched-proof-digest' },
    @{ Name = 'reason'; File = $proof; Original = 'Reason == reason && Analyzer == analyzer'; Mutated = 'Analyzer == analyzer'; Expected = 'different-partial-reason' },
    @{ Name = 'version'; File = $proof; Original = 'Version == CurrentVersion && SavedRevision'; Mutated = 'SavedRevision'; Expected = 'unknown-proof-version' },
    @{ Name = 'scope'; File = $matcher; Original = 'if (saved.Scope != current.Scope)'; Mutated = 'if (!exactLocal && saved.Scope != current.Scope)'; Expected = 'different-current-dependency' }
)
function Run-Probe([string]$name, [string]$expected) {
    dotnet build $project --configuration Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $name" }
    dotnet test $project --configuration Release --no-build --no-restore --filter $filter --logger "trx;LogFileName=$name.trx" --results-directory $results
    $exitCode = $LASTEXITCODE
    [xml]$trx = Get-Content -LiteralPath (Join-Path $results "$name.trx") -Raw
    $rows = @($trx.TestRun.Results.UnitTestResult)
    if ($rows.Count -ne 1 -or $rows[0].testName -notlike '*DurableRazorEvidence*') { throw "Wrong test selected for $name" }
    if (!$expected) {
        if ($exitCode -ne 0 -or $rows[0].outcome -ne 'Passed') { throw "Clean control failed for $name" }
    } elseif ($exitCode -ne 1 -or $rows[0].outcome -ne 'Failed' -or
         $rows[0].Output.ErrorInfo.Message -notmatch [regex]::Escape($expected)) {
        throw "Mutation $name did not fail at expected assertion: $expected"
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
        [IO.File]::WriteAllText($file, $original.Replace($case.Original, $case.Mutated))
        Run-Probe $case.Name $case.Expected
    } finally {
        [IO.File]::WriteAllBytes($file, $originalBytes)
    }
}
Run-Probe 'clean-after' ''
