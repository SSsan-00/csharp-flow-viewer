param(
    [Parameter(Mandatory)][string]$Work,
    [Parameter(Mandatory)][ValidateSet('historical','candidate')][string]$Mode,
    [Parameter(Mandatory)][string]$Binary,
    [Parameter(Mandatory)][string]$Commit,
    [string]$CandidateOutput
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Work).Path
$inputRoot = Join-Path $root 'collision-inputs'

function Run-Collision([string]$stage, [string]$seed) {
    $destination = if ($stage -eq 'candidate-collision' -and $CandidateOutput) { $CandidateOutput } else { "$root/$stage" }
    dotnet $Binary $stage $inputRoot $destination $seed $Commit
    if ($LASTEXITCODE) { throw "Failed collision assertions in $stage." }
    return
}

if ($Mode -eq 'historical') {
    if (Test-Path -LiteralPath $inputRoot) { throw 'Use a fresh collision fixture directory' }
    Copy-Item -Recurse -LiteralPath "$PSScriptRoot/collision-inputs" -Destination $root
    foreach ($file in 'global.json','Synthetic.csproj','NuGet.Config') {
        Copy-Item -LiteralPath "$root/inputs/$file" -Destination $inputRoot
    }
    Push-Location $inputRoot
    try {
        dotnet restore Synthetic.csproj -p:NuGetAudit=false
        if ($LASTEXITCODE) { throw 'Collision project restore failed' }
    } finally { Pop-Location }
    Run-Collision 'old-collision-save' '-'
    foreach ($relative in 'Changed.cs','Pages/Changed.cshtml','wwwroot/Changed.js') {
        $path = Join-Path $inputRoot $relative
        $body = [IO.File]::ReadAllText($path)
        if ([regex]::Matches($body, '101').Count -ne 1) { throw 'Unexpected fixture source' }
        [IO.File]::WriteAllText($path, $body.Replace('101','202'))
    }
    $stage = 'old-collision-reopen'
} else { $stage = 'candidate-collision' }
Run-Collision $stage "$root/old-collision-save/v1"
$before = Get-Content -LiteralPath "$root/old-collision-save/observed.json" -Raw | ConvertFrom-Json
$resultDir = if ($Mode -eq 'candidate' -and $CandidateOutput) { $CandidateOutput } else { "$root/$stage" }
$after = Get-Content -LiteralPath "$resultDir/observed.json" -Raw | ConvertFrom-Json
if ($before.observations.Count -ne 3 -or $after.observations.Count -ne 3) { throw 'Expected three languages' }
foreach ($a in $after.observations) {
    $b = $before.observations | Where-Object file -ceq $a.file
    if ($a.sourceSha256 -ceq $b.sourceSha256 -or $a.originalSha256 -cne $b.originalSha256 -or
        $a.audit.Source.Offset -ne $b.audit.Source.Offset -or $a.audit.Source.Length -ne $b.audit.Source.Length) {
        throw 'Expected only a same-length source edit with preserved call position and historical bytes.'
    }
    if ($Mode -eq 'historical' -and ($a.mermaid -cne $b.mermaid -or $a.key -cne $b.key -or $a.selected -cne $b.selected)) {
        throw 'The old renderer did not reproduce the exact old key and selection.'
    }
    if ($Mode -eq 'candidate' -and ($a.mark.Count -or $a.gray.Count -or $a.selected -or $a.viewport)) {
        throw 'A stale historical proof restored diagram state.'
    }
    if ($Mode -eq 'candidate' -and ($a.receipts.Count -ne 3 -or @($a.receipts | Where-Object Disposition -cne 'InputMismatch').Count)) {
        throw 'Expected a retained input mismatch for the mark, gray root and selection.'
    }
}
