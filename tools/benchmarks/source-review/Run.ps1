param(
    [switch]$Detailed,
    [Parameter(Mandatory)][string]$Fixtures,
    [Parameter(Mandatory)][string]$Output,
    [string]$ViewerRoot = (Join-Path $PSScriptRoot '../../..'),
    [string[]]$Cases = @('csharp','razor','javascript','small'),
    [ValidateSet('none','seed','sparse','dense','all','stale')][string]$Density = 'none',
    [ValidateRange(1,100)][int]$ColdSeries = 1,
    [ValidateRange(1,100)][int]$WarmSeries = 1,
    [ValidateRange(1,1000)][int]$Clicks = 100,
    [ValidateRange(0,1000)][int]$Warmup = 5
)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILD_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_NOLOGO = '1'
$env:CFV_REVIEW_DETAIL = if ($Detailed) {'1'} else {'0'}
$repo=(Resolve-Path -LiteralPath $ViewerRoot).Path
$Fixtures=[IO.Path]::GetFullPath($Fixtures)
$Output=[IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $Output) { throw 'Choose a fresh output directory.' }
$sha=git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Could not identify exact viewer commit.' }
$dirty=git -C $repo status --porcelain --untracked-files=normal -- src Directory.Build.props global.json
if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Use a committed product tree (src, Directory.Build.props and global.json must be clean).' }
New-Item -ItemType Directory -Path $Output | Out-Null
Push-Location $repo
try {
    $sdk=dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^9\.') { throw 'Expected the .NET 9 SDK resolved by the viewer checkout.' }
    $hostBuild=Join-Path $PSScriptRoot 'SourceReviewBench.csproj'
    $binary=Join-Path $Output 'bin'
    dotnet build $hostBuild -c Release -o $binary -m:1 -nr:false -p:UseSharedCompilation=false "-p:ViewerRoot=$repo" "-p:RestoreSources=$env:USERPROFILE\.nuget\packages" -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=true
    if ($LASTEXITCODE -ne 0) { throw 'Bench build failed; populate the regular NuGet cache first.' }
    $dll=Join-Path $binary 'SourceReviewBench.dll'
    if (!(Test-Path -LiteralPath $Fixtures)) {
        dotnet $dll generate $Fixtures
        if ($LASTEXITCODE -ne 0) { throw 'Fixture creation failed.' }
    }
    $fixtureSdk = Join-Path $Fixtures 'global.json'
    if ((Get-FileHash -LiteralPath $fixtureSdk).Hash -ne (Get-FileHash -LiteralPath (Join-Path $repo 'global.json')).Hash) {
        throw 'The fixture SDK must be the same SDK selection as the viewer checkout.'
    }
    dotnet restore (Join-Path $Fixtures 'Synthetic.csproj') "-p:RestoreSources=$env:USERPROFILE\.nuget\packages" -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=true
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic project restore failed.' }
    $hostInfo=[ordered]@{
        detailed=[bool]$Detailed;probeSha=(Get-FileHash -LiteralPath $dll).Hash;cases=$Cases;rounds=$ColdSeries;clicks=$Clicks;warmup=$Warmup;series=$WarmSeries;seriesPolicy='first'
        products=@(Get-ChildItem -LiteralPath $binary -Filter '*.dll' | Where-Object { $_.Name -eq 'csharp-flow-viewer.dll' -or $_.Name -like 'Flow.*.dll' } |
            ForEach-Object { [ordered]@{name=$_.Name;sha256=(Get-FileHash -LiteralPath $_.FullName).Hash} })
        sha=$sha; sdk=$sdk; dateUtc=(Get-Date).ToUniversalTime().ToString('o'); density=$Density
        cpu=@((Get-CimInstance -ErrorAction SilentlyContinue Win32_Processor).Name); ramBytes=(Get-CimInstance -ErrorAction SilentlyContinue Win32_ComputerSystem).TotalPhysicalMemory
        power=((& powercfg.exe /getactivescheme) -join ' '); cpuAtStart=(Get-CimInstance -ErrorAction SilentlyContinue Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'").PercentProcessorTime
        hostSha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash
    }
    $hostInfo | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $Output 'host.json') -Encoding utf8NoBOM
    foreach ($case in $Cases) {
        if ($case -notin @('csharp','razor','javascript','javascript-razor','small','giant')) { throw "Unknown synthetic case '$case'." }
        for ($round=1; $round -le $ColdSeries; $round++) {
            $warm=if ($round -eq 1) { $WarmSeries } else { 0 }
            $prepare=if ($warm -gt 0) { $Warmup } else { 0 }
            $result = dotnet $dll measure $Fixtures $case $Clicks $prepare $warm $sha $Density
            if ($LASTEXITCODE -ne 0) { throw "Bench case '$case', cold round $round failed." }
            $result | Set-Content (Join-Path $Output "$case-$round.json") -Encoding utf8NoBOM
            $decoded=$result | ConvertFrom-Json
            $success=@($decoded.warm | Where-Object Found).Count
            $total=@($decoded.warm).Count
            Write-Output ("{0} cold {1}: coverage {2:F1} ms; warm found {3}/{4}" -f $case,$round,$decoded.reviewCoverageAndPaintMs,$success,$total)
        }
    }
}
finally { Pop-Location }
