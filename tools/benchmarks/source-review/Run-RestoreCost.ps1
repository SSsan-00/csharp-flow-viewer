param(
    [Parameter(Mandatory)][string]$Probe,
    [Parameter(Mandatory)][string]$Fixtures,
    [Parameter(Mandatory)][string]$Output,
    [switch]$Detailed,
    [switch]$KeepSavedProfiles
)
$ErrorActionPreference = 'Stop'
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $out) { throw "Use a fresh output directory." }
$probeFile = (Resolve-Path -LiteralPath $Probe).Path
$fixtureRoot = (Resolve-Path -LiteralPath $Fixtures).Path
$null = New-Item -ItemType Directory -Path $out
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILD_TELEMETRY_OPTOUT = '1'
$env:CFV_REVIEW_DETAIL = [int]$Detailed.IsPresent
foreach ($kind in 'small', 'csharp', 'razor', 'javascript') {
    $state = Join-Path $out $kind
    foreach ($operation in 'save', 'reopen') {
        $report = Join-Path $out "$kind-$operation.json"
        $observed = & dotnet $probeFile restore-cost $fixtureRoot $kind $state $operation
        if ($LASTEXITCODE) { throw "$kind $operation failed." }
        $parsed = $observed | ConvertFrom-Json
        if ($parsed.kind -ne $kind -or $parsed.operation -ne $operation) { throw "Unexpected result." }
        [IO.File]::WriteAllText($report, $observed)
        if ($KeepSavedProfiles -and $operation -eq 'save') {
            $saved = Join-Path $out 'saved-profiles'
            $null = New-Item -ItemType Directory -Path $saved -Force
            Copy-Item -LiteralPath $state -Destination (Join-Path $saved $kind) -Recurse
        }
        Write-Output "$kind $operation complete"
    }
}
