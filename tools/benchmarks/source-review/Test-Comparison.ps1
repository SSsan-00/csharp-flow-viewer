# Negative controls for the comparator, never edits an original sample.
param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After,
      [Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
if (Test-Path -LiteralPath $Output) { throw 'Select a new evidence directory.' }
$null=New-Item -ItemType Directory -Path $Output
& "$PSScriptRoot/Compare.ps1" -Before $Before -After $After | Out-Null
$case=@(Get-ChildItem -LiteralPath $After -Filter '*-1.json' | Where-Object {
    $r=Get-Content $_.FullName -Raw | ConvertFrom-Json
    $r.detailed -and @($r.painted).Count -gt 0 -and @($r.warm).Count -gt 0
}) | Select-Object -First 1
if (!$case) { throw 'Controls require a paired detailed run with real nonempty painted ranges and warm jumps.' }
$dirs=@(foreach($x in 'A','B'){(New-Item -ItemType Directory (Join-Path $Output $x)).FullName})
foreach($i in 0,1) {
    $original=@($Before,$After)[$i]
    $manifest=Get-Content (Join-Path $original host.json) -Raw | ConvertFrom-Json
    $manifest.rounds=1
    $manifest.cases=@((Get-Content (Join-Path $original $case.Name) -Raw|ConvertFrom-Json).selected)
    $manifest|ConvertTo-Json -Depth 10|Set-Content (Join-Path $dirs[$i] host.json) -Encoding utf8NoBOM
    Copy-Item -LiteralPath (Join-Path $original $case.Name) -Destination $dirs[$i]
}
$observed=Get-Content -LiteralPath $case.FullName -Raw
$controls=@(
    @('paint-offset','Paint range/color differs',{ param($r) $r.painted[0].offset++ }),
    @('paint-length','Paint range/color differs',{ param($r) $r.painted[0].length++ }),
    @('paint-color','Paint range/color differs',{ param($r) $r.painted[0].background='#FFABCDEF' }),
    @('missing-index','Snapshot event count mismatch',{ param($r) $r.phases=@($r.phases|Where-Object Phase -ne 'source-review-snapshot') }),
    @('duplicate-index','Snapshot event count mismatch',{ param($r) $r.phases+=@($r.phases|Where-Object Phase -eq 'source-review-snapshot')[0] }),
    @('commit','Arm identity mismatch',{ param($r) $r.sha='0'*40 }),
    @('assembly-digest','Product provenance mismatch',{ param($r) $r.products[0].sha256='0'*64 }),
    @('assembly-revision','Product provenance mismatch',{ param($r) $r.products[0].version='1.0.0+'+('0'*40) }),
    @('missing-click','Incomplete warm transcript',{ param($r) $r.warm=@($r.warm|Select-Object -Skip 1) }),
    @('wrong-label','Navigation transcript differs',{ param($r) $j=@($r.coldJump;$r.warm)|Where-Object Found|Select-Object -First 1; if (!$j) { throw 'Control requires a successful jump.' }; $j.Label+=' mutated' }),
    @('wrong-node','Navigation transcript differs',{ param($r) $j=@($r.coldJump;$r.warm)|Where-Object Found|Select-Object -First 1; $j.NodeId='wrong-id' }),
    @('warm-rescan','Warm aggregate rescan',{ param($r) $r.warm[0].AggregateEntryVisits=1 }),
    @('missing-counter','Aggregate traversal counter mismatch',{ param($r) $r.counters.PSObject.Properties.Remove('review-entry-visit') })
)
$results=foreach($c in $controls) {
    $row=$observed|ConvertFrom-Json
    & $c[2] $row
    $row|ConvertTo-Json -Depth 12 -Compress|Set-Content -LiteralPath (Join-Path $dirs[1] $case.Name) -Encoding utf8NoBOM
    $message=$null
    try { & "$PSScriptRoot/Compare.ps1" -Before $dirs[0] -After $dirs[1] | Out-Null }
    catch { $message=$_.Exception.Message }
    if (!$message -or !$message.StartsWith($c[1],[StringComparison]::Ordinal)) {
        throw "Control '$($c[0])' failed: expected '$($c[1])', actual '$message'."
    }
    [ordered]@{mutation=$c[0];expected=$c[1];actual=$message}
}
$results|ConvertTo-Json|Set-Content (Join-Path $Output controls.json) -Encoding utf8NoBOM
Write-Host "$($results.Count) intended comparison failures detected; unmodified paired evidence passed."
