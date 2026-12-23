# Run GLH's own metadata probe, including isolated in-memory compatibility tests.
param(
    [string] $Launcher = "$env:APPDATA\XIVLauncherCN",
    [string] $GbrDirectory,
    [string] $TestAssembly
)
$ErrorActionPreference = 'Stop'
$api = Join-Path $Launcher 'addon\Hooks\dev'
if (!$GbrDirectory) {
    $folder = Get-ChildItem -LiteralPath "$Launcher\installedPlugins\GatherbuddyReborn" -Directory |
        Where-Object { $_.Name -as [version] -and (Test-Path -LiteralPath "$($_.FullName)\GatherBuddyReborn.dll") } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (!$folder) { throw 'No installed GBR build found. Use -GbrDirectory to specify its folder.' }
    $GbrDirectory = $folder.FullName
}
$GbrDirectory = (Resolve-Path -LiteralPath $GbrDirectory).Path
Write-Output "Checking GBR in $GbrDirectory"
if ($TestAssembly) {
    & dotnet $TestAssembly --check-gbr $GbrDirectory $api
} else {
    & dotnet run --project "$PSScriptRoot\..\GatheringLogHelper.Tests.csproj" -c Release "-p:DalamudLibPath=$api" -p:UseSharedCompilation=false -- --check-gbr $GbrDirectory $api
}
if ($LASTEXITCODE -ne 0) { throw "GBR compatibility check failed ($LASTEXITCODE)." }
