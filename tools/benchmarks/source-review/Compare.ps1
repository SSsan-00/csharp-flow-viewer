param([Parameter(Mandatory)][string]$Before,[Parameter(Mandatory)][string]$After)
$ErrorActionPreference='Stop'
function Stats([object[]]$values) {
    $sorted=@($values | ForEach-Object { [double]$_ } | Sort-Object)
    if ($sorted.Count -eq 0) { return $null }
    $i=[int][math]::Floor($sorted.Count/2)
    $median=if($sorted.Count % 2){$sorted[$i]}else{($sorted[$i-1]+$sorted[$i])/2}
    [ordered]@{n=$sorted.Count;median=[math]::Round($median,3);p95=[math]::Round($sorted[[int][math]::Ceiling($sorted.Count*.95)-1],3);p99=[math]::Round($sorted[[int][math]::Ceiling($sorted.Count*.99)-1],3);max=[math]::Round($sorted[-1],3)}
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
    $phaseTimes=[ordered]@{}
    foreach($group in ($rows.phases | Group-Object Phase)) { $phaseTimes[$group.Name]=Stats @($group.Group.Milliseconds) }
    [ordered]@{
        localCounts=if($rows[0].counters.PSObject.Properties['review-entry-visit']) {
            $m=[ordered]@{}
            foreach($name in 'review-entry-visit','flow-cache-hit','flow-cache-miss','csharp-navigation-entry-visit') {
                $m[$name]=Stats @($rows | ForEach-Object { [long]$_.counters.$name })
            }; $m
        }
        phasesMs=$phaseTimes; systemCpuPercent=Stats @($rows|ForEach-Object {$_.systemCpuPercent}|Where-Object {$null -ne $_})
        cpuAtStartPercent=Stats @($rows|ForEach-Object {$_.cpuAtStart}|Where-Object {$null -ne $_})
        csharpWarmEntriesVisited=if($rows[0].selected -in @('csharp','small','giant') -and $rows[0].counters.PSObject.Properties['review-entry-visit']) { Stats $jumps.CSharpNavigationEntryVisits }
        gcCollectionsPerProcess=@($rows | ForEach-Object { ,$_.memory.Gc })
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
function Samples($directory) {
    $manifest=Get-Content -LiteralPath (Join-Path $directory 'host.json') -Raw | ConvertFrom-Json
    if ($manifest.sha -notmatch '^[a-fA-F0-9]{40}$' -or $manifest.probeSha -notmatch '^[A-Fa-f0-9]{64}$' -or
        @($manifest.products).Count -lt 2 -or $manifest.rounds -lt 1 -or @($manifest.cases).Count -lt 1) {
        throw "Invalid arm manifest: $directory"
    }
    $files=@(Get-ChildItem -LiteralPath $directory -Filter '*.json' | Where-Object Name -ne 'host.json' | Sort-Object Name)
    $names=@(foreach ($case in $manifest.cases) { foreach ($r in 1..$manifest.rounds) { "$case-$r.json" } })
    if (($files.Name -join '|') -cne (($names | Sort-Object) -join '|')) { throw "Sample inventory mismatch: $directory" }
    return @{manifest=$manifest;files=$files}
}
function Validate($row,$arm,$file,$candidate) {
    if ($row.schema -ne 2 -or $row.sha -cne $arm.sha -or $row.probeSha256 -cne $arm.probeSha) { throw "Arm identity mismatch: $file" }
    if (@($row.products).Count -ne @($arm.products).Count) { throw "Product inventory mismatch: $file" }
    foreach($p in $arm.products) {
        $match=@($row.products | Where-Object name -ceq $p.name)
        if ($p.sha256 -notmatch '^[a-fA-F0-9]{64}$' -or $match.Count -ne 1 -or $match[0].sha256 -cne $p.sha256 -or
            $match[0].version -notmatch ("(?:^|[+.])"+$arm.sha+'$')) { throw "Product provenance mismatch: $file ($($p.name))" }
    }
    if ($file -notmatch ('^'+[regex]::Escape($row.selected)+'-(\d+)\.json$')) { throw "Sample case mismatch: $file" }
    $round=[int]$Matches[1]
    $series=if ($arm.seriesPolicy -eq 'first' -and $round -gt 1) {0} else {$arm.series}
    $warmup=if($series -eq 0){0}else{$arm.warmup}
    if ($row.clicks -ne $arm.clicks -or $row.series -ne $series -or $row.warmup -ne $warmup -or
        @($row.warm).Count -ne $series*$arm.clicks) { throw "Incomplete warm transcript: $file" }
    $jumps=@($row.phases | Where-Object Phase -eq 'unannotated-node')
    if ($jumps.Count -ne 1+$warmup+$series*$arm.clicks) { throw "Jump event count mismatch: $file" }
    if (@($row.phases | Where-Object Phase -eq 'source-review-snapshot').Count -ne 1) { throw "Snapshot event count mismatch: $file" }
    if (!$row.PSObject.Properties['painted'] -or $null -eq $row.painted -or $row.paintRanges -ne @($row.painted).Count) { throw "Missing paint transcript: $file" }
    if ($row.navigationOracle -cne 'linear-per-entry-sites') { throw "Missing independent navigation check: $file" }
    foreach ($jump in @($row.coldJump; $row.warm)) {
        foreach ($field in 'Offset','Length','Kind','Label','EntryId','NodeId') {
            if (!$jump.PSObject.Properties[$field] -or $jump.Found -ne ($null -ne $jump.$field)) { throw "Incomplete target identity: $file" }
        }
        if ($jump.Found -and ($jump.Offset -lt 0 -or $jump.Length -le 0 -or $jump.Offset+$jump.Length -gt $row.sourceLength)) { throw "Invalid target source span: $file" }
    }
    if ($null -eq $row.detailed -or $row.detailed -ne $arm.detailed) { throw "Trace mode mismatch: $file" }
    if ($candidate -and $arm.detailed) {
        if (!$row.counters.PSObject.Properties['review-entry-visit'] -or $row.counters.'review-entry-visit' -ne $row.entries) { throw "Aggregate traversal counter mismatch: $file" }
        if (@($row.warm | Where-Object AggregateEntryVisits -ne 0).Count) { throw "Warm aggregate rescan: $file" }
        if ($row.selected -in @('razor','javascript','javascript-razor') -and
            @($row.phases | Where-Object Phase -eq 'review-index-search').Count -ne $jumps.Count) { throw "Missing binary search observations: $file" }
    }
}
$beforeArm=Samples $Before
$afterArm=Samples $After
$a=$beforeArm.files; $b=$afterArm.files
if (($a.Name -join '|') -cne ($b.Name -join '|') -or $beforeArm.manifest.probeSha -cne $afterArm.manifest.probeSha) { throw 'Different sample inventory or probe binary.' }
$pairs=foreach($i in 0..($a.Count-1)) {
    $old=Get-Content -Encoding utf8 -LiteralPath $a[$i].FullName -Raw | ConvertFrom-Json
    $new=Get-Content -Encoding utf8 -LiteralPath $b[$i].FullName -Raw | ConvertFrom-Json
    Validate $old $beforeArm.manifest $a[$i].Name $false
    Validate $new $afterArm.manifest $b[$i].Name $true
    foreach($key in 'detailed','clicks','series','warmup','selected','Lines','Sha256','seed','sourceLength','density','savedSha','roots','entries','reviewedEntries','graphCandidateOccurrences','savedGroups','paintRanges','coverage','runtime','architecture','dimensions','cutoffBehavior') {
        if (!$old.PSObject.Properties[$key] -or !$new.PSObject.Properties[$key] -or $old.$key -cne $new.$key) { throw "Functional input/output differs in $($a[$i].Name): $key." }
    }
    if ((ConvertTo-Json -InputObject @($old.painted) -Compress) -cne (ConvertTo-Json -InputObject @($new.painted) -Compress)) { throw "Paint range/color differs: $($a[$i].Name)" }
    $fields='Series','Index','Origin','Forward','Found','Offset','Length','Kind','Label','EntryId','NodeId'
    $expected=@($old.coldJump; $old.warm) | Select-Object -Property $fields | ConvertTo-Json -Compress
    $actual=@($new.coldJump; $new.warm) | Select-Object -Property $fields | ConvertTo-Json -Compress
    if ($expected -cne $actual) { throw "Navigation transcript differs in $($a[$i].Name)." }
    [pscustomobject]@{old=$old;new=$new;key=$old.selected;sample=$a[$i].Name;beforeHash=(Get-FileHash -LiteralPath $a[$i].FullName).Hash;afterHash=(Get-FileHash -LiteralPath $b[$i].FullName).Hash}
}
$report=foreach($group in ($pairs|Group-Object key)) {
    [ordered]@{case=$group.Name;beforeSha=$group.Group[0].old.sha;afterSha=$group.Group[0].new.sha;equal=$true;
        trials=@($group.Group | Select-Object sample,beforeHash,afterHash)
        before=Timed $group.Group.old;after=Timed $group.Group.new}
}
$report | ConvertTo-Json -Depth 10
