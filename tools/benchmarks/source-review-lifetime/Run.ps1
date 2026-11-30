param(
    [Parameter(Mandatory)][string]$Output,
    [string]$ViewerRoot = (Join-Path $PSScriptRoot '../../..')
)
$ErrorActionPreference = 'Stop'
if ($env:MSBUILD_TELEMETRY_OPTOUT -ne '1' -or $env:POWERSHELL_TELEMETRY_OPTOUT -ne '1' -or $env:DOTNET_CLI_TELEMETRY_OPTOUT -ne '1') { throw 'Use Run.cmd to opt out before the shell, .NET and MSBuild processes start.' }
$root = (Resolve-Path -LiteralPath $ViewerRoot).Path
$out = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $out) { throw 'Use a fresh output directory.' }
$null = New-Item -ItemType Directory -Path $out
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:MSBUILDDISABLENUGETSDKRESOLVER = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
Push-Location $root
try {
    $sha = git rev-parse HEAD
    if ($LASTEXITCODE -or !$sha) { throw 'Cannot resolve product commit' }
    $status = git status --porcelain -- src Directory.Build.props global.json
    if ($LASTEXITCODE -or $status) { throw 'Use a clean, committed product tree.' }
    $sdk = dotnet --version
    if ($LASTEXITCODE -or $sdk -notmatch '^9\.') { throw 'Expected .NET 9 SDK' }
    $bin = Join-Path $out 'bin'
    $dll = Join-Path $bin 'LifetimeBench.dll'
    $data = Join-Path $out 'fixtures'
    $restore = "-p:RestoreSources=$env:USERPROFILE\.nuget\packages"
    dotnet build (Join-Path $PSScriptRoot 'LifetimeBench.csproj') -c Release -m:1 -nr:false -p:UseSharedCompilation=false -o $bin "-p:ViewerRoot=$root" $restore -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Build failed' }
    dotnet $dll generate $data
    if ($LASTEXITCODE) { throw 'Fixture generation failed' }
    dotnet restore (Join-Path $data 'Synthetic.csproj') $restore -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Synthetic fixture restore failed' }
    dotnet $dll run $data (Join-Path $out 'samples.jsonl') $sha $sdk
    if ($LASTEXITCODE) { throw 'Incomplete run; keep partial samples for diagnosis.' }
} finally { Pop-Location }
