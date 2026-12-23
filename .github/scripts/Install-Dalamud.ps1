#requires -Version 7.2
param([Parameter(Mandatory)] [string] $Launcher)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# CN Soil distribution matching the local API 15 development libraries.
$release = '26-12-21-01'
$expected = '7F154FE21520E482455066A9E39819BE7325EA9CA82BDDE6410EDB396EC7D49B'
$target = [IO.Path]::GetFullPath((Join-Path $Launcher 'addon/Hooks/dev'))
if (Test-Path -LiteralPath $target) { throw "Expected a fresh temporary launcher folder: $target" }
[void][IO.Directory]::CreateDirectory($target)
$archive = Join-Path $Launcher "dalamud-$release.7z"
Invoke-WebRequest -Uri "https://dalamud-dis.atmoomen.top/$release/latest.7z" -OutFile $archive -MaximumRetryCount 2 -RetryIntervalSec 5
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -cne $expected) {
    throw "Unexpected archive digest for Dalamud CN $release."
}
& tar.exe -xf $archive -C $target
if ($LASTEXITCODE -ne 0) { throw 'Could not extract the verified Dalamud archive.' }
$version = [Reflection.AssemblyName]::GetAssemblyName("$target/Dalamud.dll").Version
if ($version -ne [version]'15.0.4.3') { throw "Unexpected Dalamud version $version." }
Write-Output "Verified Dalamud CN $release ($version)"
