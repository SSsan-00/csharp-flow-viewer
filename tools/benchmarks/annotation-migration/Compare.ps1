param(
    [Parameter(Mandatory)][string]$Report,
    [Parameter(Mandatory)][string]$Commit,
    [switch]$TestComparator
)
$ErrorActionPreference = 'Stop'
$expectations = Import-Csv -LiteralPath "$PSScriptRoot/expected.csv"
$fixedOld = Get-Content -LiteralPath "$PSScriptRoot/observed/old-save/observed.json" -Raw | ConvertFrom-Json
$fixedCurrent = Get-Content -LiteralPath "$PSScriptRoot/observed/baseline-save/observed.json" -Raw | ConvertFrom-Json
$json = Get-Content -Raw -LiteralPath $Report
function Compare-Report($data) {
    $cases = if ($data.hiddenSelection) { $expectations | Where-Object OldReturn } else { $expectations }
    if ($data.commit -cne $Commit -or $data.observations.Count -ne $cases.Count) { throw 'commit or case count' }
    $old = $data.stage -in 'old-save','old-reopen'
    foreach ($e in $cases) {
        $rows = @($data.observations | Where-Object file -ceq $e.File)
        if ($rows.Count -ne 1) { throw "duplicate or missing $($e.File)" }
        $r = $rows[0]
        $graphs = if ($old) { $fixedOld } else { $fixedCurrent }
        $fixed = $graphs.observations | Where-Object file -ceq $e.File
        if ($r.key -cne $fixed.key -or $r.mermaidSha256 -cne $fixed.mermaidSha256 -or $r.mermaid -cne $fixed.mermaid) {
            throw "diagram differs from fixed pre-candidate observation $($e.File)"
        }
        $audit = if ($old) { $e.OldAudit } else { $e.CurrentAudit }
        $mark = $data.stage -notin 'baseline-reopen','candidate-bare' -or !$e.OldReturn
        if ($r.sourceSha256 -cne $e.SourceSha256 -or $r.audit.Id -cne $audit -or
            $r.audit.Source.Offset -ne [int]$e.Offset -or $r.audit.Source.Length -ne [int]$e.Length) { throw "source/anchor $($e.File)" }
        $nodes = @($r.diagram.Nodes | Where-Object Id -ceq $audit)
        if ($nodes.Count -ne 1 -or $nodes[0].Kind -ne 2) { throw "expected call $($e.File)" }
        $expectedMarks = if ($mark) { $audit } else { '' }
        if (($r.mark -join '|') -cne $expectedMarks) { throw "explicit mark $($e.File)" }
        $expectedGray = if ($old) { $e.OldReturn } else { '' }
        if (($r.gray -join '|') -cne $expectedGray) { throw "explicit gray $($e.File)" }
        if ($data.stage -in 'baseline-reopen','candidate-bare','candidate-proof') {
            if (($r.key -ceq $r.savedKey) -ne (!$e.OldReturn)) { throw "legacy key $($e.File)" }
        } elseif ($r.key -cne $r.savedKey) { throw "exact key $($e.File)" }
        if ($data.stage -like 'candidate-*') {
            $expectedRows = if ($e.OldReturn -and $data.stage -ne 'candidate-exact') { 3 } else { 2 }
            $receipts = @($r.receipts | Where-Object OriginalHash -ceq $r.originalSha256)
            if ($receipts.Count -ne $expectedRows) { throw "missing or duplicate outcomes $($e.File)" }
            foreach ($receipt in $receipts) {
                $outcome = if ($data.stage -eq 'candidate-bare' -and $e.OldReturn) { 'Insufficient' }
                    elseif ($e.OldReturn -and $data.stage -eq 'candidate-proof' -and
                        ($receipt.Kind -eq 'Gray' -or ($receipt.Kind -eq 'Selection' -and $data.hiddenSelection))) { 'Hidden' }
                    else { 'Applied' }
                if ($receipt.Disposition -cne $outcome) { throw "unexpected $($receipt.Kind) outcome $($e.File): $($receipt.Disposition)" }
            }
        }
    }
}
Compare-Report ($json | ConvertFrom-Json)
if ($TestComparator) {
    foreach ($fault in 'offset','length','root','commit','input') {
        $copy = $json | ConvertFrom-Json
        $row = $copy.observations[0]
        switch ($fault) {
            offset { $row.audit.Source.Offset++ }
            length { $row.audit.Source.Length++ }
            root   { $row.mark = @(); $row.gray = @($row.audit.Id) }
            commit { $copy.commit = ('0' * 40) }
            input  { $row.sourceSha256 = ('0' * 64) }
        }
        $detected = $false
        try { Compare-Report $copy } catch { $detected = $true }
        if (!$detected) { throw "Comparator missed $fault" }
        Write-Output "Comparator detected $fault"
    }
}
