param(
    [Parameter(Mandatory)][string]$Work,
    [Parameter(Mandatory)][ValidateSet('old-scroll-save','baseline-scroll-reopen','candidate-scroll')][string]$Stage,
    [Parameter(Mandatory)][string]$Binary,
    [Parameter(Mandatory)][string]$Commit
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Work).Path
$scope = Join-Path $root 'scroll-inputs'
if ($Stage -eq 'old-scroll-save') {
    if (Test-Path -LiteralPath $scope) { throw 'Choose a fresh synthetic scroll fixture.' }
    New-Item -ItemType Directory -Path $scope | Out-Null
    foreach ($file in 'global.json','Synthetic.csproj','NuGet.Config') {
        Copy-Item -LiteralPath "$root/inputs/$file" -Destination $scope
    }
    $padding = "// scroll fixture`n" * 150
    $body = [IO.File]::ReadAllText("$root/inputs/Changed.cs")
    [IO.File]::WriteAllText("$scope/Changed.cs", $padding + $body + $padding)
    Push-Location $scope
    try {
        dotnet restore Synthetic.csproj -p:NuGetAudit=false
        if ($LASTEXITCODE) { throw 'Scroll fixture restore failed.' }
    } finally { Pop-Location }
}
$seed = if ($Stage -eq 'old-scroll-save') { '-' } else { "$root/old-scroll-save/v1" }
dotnet $Binary $Stage $scope "$root/$Stage" $seed $Commit
if ($LASTEXITCODE) { throw "Source selection or nonzero scroll assertion failed in $Stage" }
