param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
function Stats([object[]]$values) {
    $sorted=@($values | ForEach-Object { [double]$_ } | Sort-Object)
    if ($sorted.Count -eq 0) { return $null }
    $i=[int][math]::Floor($sorted.Count/2)
    $median=if($sorted.Count % 2){$sorted[$i]}else{($sorted[$i-1]+$sorted[$i])/2}
    [ordered]@{n=$sorted.Count;median=[math]::Round($median,3);p95=[math]::Round($sorted[[int][math]::Ceiling($sorted.Count*.95)-1],3);max=[math]::Round($sorted[-1],3)}
}
function Timed([object[]]$rows) {
    $jumps=@($rows | ForEach-Object { $_.warm })
    $productJumps=foreach($row in $rows) {
        $events=@($row.phases | Where-Object Phase -eq 'unannotated-node')
        $warm=@($row.warm | Where-Object {$null -ne $_})
        if ($events.Count -lt 1+$warm.Count) { throw "Missing product jump timings for $($row.selected)." }
        for($i=0;$i -lt $warm.Count;$i++) {
            [pscustomobject]@{found=$warm[$i].Found;ms=$events[$events.Count-$warm.Count+$i].Milliseconds}
        }
    }
    [ordered]@{
        loadProjectMs=Stats $rows.projectMs; parseMs=Stats $rows.parseMs; sourceInteractiveMs=Stats $rows.interactiveMs
        reviewMs=Stats $rows.reviewCoverageAndPaintMs; firstObservedPaintMs=Stats @($rows.firstPaintObservedMs | Where-Object {$null -ne $_})
        jumpFoundMs=Stats @($jumps | Where-Object Found | ForEach-Object OperationMs)
        jumpMissingMs=Stats @($jumps | Where-Object { !$_.Found } | ForEach-Object OperationMs)
        coldJumpMs=Stats $rows.coldJump.OperationMs; dispatcherIdleMs=Stats $jumps.UntilIdleMs
        productWarmFoundMs=Stats @($productJumps | Where-Object found | ForEach-Object ms)
        productWarmMissingMs=Stats @($productJumps | Where-Object { !$_.found } | ForEach-Object ms)
        productWarmMs=Stats @($productJumps | ForEach-Object ms)
        productJumpMs=Stats @($rows.phases|Where-Object Phase -eq 'unannotated-node'|ForEach-Object Milliseconds)
        sourceReviewSnapshotBuilds=@($rows.phases|Where-Object Phase -eq 'source-review-snapshot').Count
        peakWorkingSetBytes=Stats $rows.memory.PeakWorkingSet64; managedHeapBytes=Stats $rows.memory.ManagedHeapBytes
        coldAllocatedBytes=Stats $rows.coldAllocated; warmAllocatedBytes=Stats $rows.warmAllocated
    }
}
$a=@(Get-ChildItem -LiteralPath $Before -Filter '*.json' | Where-Object Name -ne 'host.json' | Sort-Object Name)
$b=@(Get-ChildItem -LiteralPath $After -Filter '*.json' | Where-Object Name -ne 'host.json' | Sort-Object Name)
if ($a.Count -eq 0 -or (($a.Name -join '|') -ne ($b.Name -join '|'))) { throw 'Before/after sample file sets differ.' }
$pairs=foreach($i in 0..($a.Count-1)) {
    $old=Get-Content -LiteralPath $a[$i].FullName -Raw | ConvertFrom-Json
    $new=Get-Content -LiteralPath $b[$i].FullName -Raw | ConvertFrom-Json
    foreach($key in 'selected','Lines','Sha256','seed','sourceLength','density','savedSha','roots','entries','reviewedEntries','graphCandidateOccurrences','savedGroups','paintRanges','coverage','runtime','architecture','dimensions','cutoffBehavior') {
        if ($old.$key -cne $new.$key) { throw "Functional input/output differs in $($a[$i].Name): $key." }
    }
    $fields='Series','Index','Origin','Forward','Found','Offset','Length','Kind','EntryId','NodeId'
    $expected=@($old.coldJump; $old.warm) | Select-Object -Property $fields | ConvertTo-Json -Compress
    $actual=@($new.coldJump; $new.warm) | Select-Object -Property $fields | ConvertTo-Json -Compress
    if ($expected -cne $actual) { throw "Navigation transcript differs in $($a[$i].Name)." }
    if (@($new.phases | Where-Object Phase -eq 'source-review-snapshot').Count -gt 1) {
        throw "The candidate rebuilt an unchanged snapshot in $($a[$i].Name)."
    }
    [pscustomobject]@{old=$old;new=$new;key=$old.selected}
}
$report=foreach($group in ($pairs|Group-Object key)) {
    [ordered]@{case=$group.Name;beforeSha=$group.Group[0].old.sha;afterSha=$group.Group[0].new.sha;equal=$true;
        before=Timed $group.Group.old;after=Timed $group.Group.new}
}
$report | ConvertTo-Json -Depth 9
