param([Parameter(Mandatory)][string[]]$Samples)
$ErrorActionPreference='Stop'
$inv=[Globalization.CultureInfo]::InvariantCulture
function Summary([double[]]$x) {
    if (!$x.Count) { throw 'Missing samples' }
    [Array]::Sort($x)
    [ordered]@{ min=$x[0]; median=$(if ($x.Count%2) {$x[[int][math]::Floor($x.Count/2)]} else {($x[$x.Count/2-1]+$x[$x.Count/2])/2}); p95=$x[[int][math]::Ceiling(.95*$x.Count)-1]; p99=$x[[int][math]::Ceiling(.99*$x.Count)-1]; max=$x[-1] }
}
foreach($path in $Samples) {
    $rows=@(Get-Content -LiteralPath $path -Encoding utf8 | ForEach-Object { $_ | ConvertFrom-Json })
    $hostRow=@($rows|Where-Object phase -eq host)
    $complete=@($rows|Where-Object phase -eq complete)
    $visits=@($rows|Where-Object phase -eq settled)
    $gc=@($rows|Where-Object phase -eq afterFullGC)
    $end=@($rows|Where-Object phase -eq retiredFullGC)
    $index=@($rows|Where-Object phase -eq isolatedIndex)
    if ($hostRow.Count -ne 1 -or $complete.Count -ne 1 -or $rows[-1].phase -ne 'complete' -or $visits.Count -ne 108 -or $index.Count -ne 3 -or $end.Count -ne 3) { throw "Incomplete run: $path" }
    $first=$visits[0]; $last=$visits[-1]
    [ordered]@{
        sha=$hostRow[0].sha; sdk=$hostRow[0].sdk; gcMode=$hostRow[0].gcLatency; serverGC=$hostRow[0].serverGC
        samplesSha256=(Get-FileHash -LiteralPath $path).Hash
        visitToVisitMs=Summary (1..($visits.Count-1)|ForEach-Object { $visits[$_].elapsedMs-$visits[$_-1].elapsedMs })
        visitToVisitAllocatedBytes=Summary (1..($visits.Count-1)|ForEach-Object { $visits[$_].allocatedBytes-$visits[$_-1].allocatedBytes })
        managedBytesSettled=Summary $visits.managedBytes; privateBytesSettled=Summary $visits.privateBytes; workingSetSettled=Summary $visits.workingSet
        afterFullGC=$gc | Select-Object visit,reviews,reviewRefsAlive,managedBytes,privateBytes,workingSet
        retired=$end | Select-Object reviewRefsAlive,managedBytes,privateBytes,workingSet
        intervalProcessCoresUsed=($last.cpuMs-$first.cpuMs)/($last.elapsedMs-$first.elapsedMs)
        indexes=$index; result=$complete[0]
    } | ConvertTo-Json -Depth 8
}