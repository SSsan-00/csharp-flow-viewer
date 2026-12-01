param(
    [Parameter(Mandatory)][string] $Probe,
    [Parameter(Mandatory)][string] $Seeds,
    [Parameter(Mandatory)][string] $Commit,
    [Parameter(Mandatory)][string] $Output,
    [string] $OldProbe
)
$ErrorActionPreference = 'Stop'
$Probe = (Resolve-Path -LiteralPath $Probe).Path
$Seeds = (Resolve-Path -LiteralPath $Seeds).Path
if ([IO.Path]::GetExtension($Probe) -ne '.dll') { throw 'Supply the compiled MigrationProbe.dll.' }
if ($Commit -notmatch '^[a-fA-F0-9]{40}$') { throw 'Supply the candidate product commit.' }
if (Test-Path -LiteralPath $Output) { throw 'Choose a fresh experiment directory.' }
$root = [IO.Directory]::CreateDirectory($Output).FullName
$inputPath = Join-Path $root 'inputs'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'inputs') -Destination $inputPath -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../../../global.json') -Destination $inputPath
Push-Location $inputPath
try {
    dotnet restore Synthetic.csproj -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Synthetic project restore failed.' }
} finally { Pop-Location }
$control = Join-Path $inputPath 'Control.cs'
$initial = [IO.File]::ReadAllText($control)
foreach ($round in @('a', 'b', 'return')) {
    $value = if ($round -eq 'b') { '2' } else { '1' }
    [IO.File]::WriteAllText($control, $initial + "`nstatic class BindingInput { public const int Value = $value; }`n")
    $result = Join-Path $root $round
    dotnet $Probe "candidate-binding-$round" $inputPath $result $Seeds $Commit
    if ($LASTEXITCODE -ne 0) { throw "Receipt rebinding round $round failed." }
    $Seeds = Join-Path $result 'v1'
}
if ($OldProbe) {
    $OldProbe = (Resolve-Path -LiteralPath $OldProbe).Path
    $oldSha = '77b1f2ce0b9e029be89a2720210f4ad8375569eb'
    $rollback = Join-Path $root 'rollback'
    dotnet $OldProbe old-rollback $inputPath $rollback $Seeds $oldSha
    if ($LASTEXITCODE) { throw 'Pre63 rollback failed.' }
    $preserved = (Get-Content -LiteralPath (Join-Path $rollback 'observed.json') -Raw | ConvertFrom-Json).observations[0].preserved
    foreach ($item in $preserved.PSObject.Properties) {
        $file = Join-Path (Join-Path $rollback 'profile/file-states/v2') $item.Name
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $item.Value) { throw 'Old shutdown changed v2 data.' }
    }
}
