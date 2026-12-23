#requires -Version 7.2
# Build with local Dalamud libraries. -ReleasePackage creates the two release
# archives locally and never publishes them.
param(
    [string] $SqPack = '',
    [string] $Launcher = "$env:APPDATA\XIVLauncherCN",
    [switch] $CheckGbr,
    [switch] $ReleasePackage
)
$ErrorActionPreference = 'Stop'

function Write-VerifiedZip([string] $Path, [System.Collections.IDictionary] $Files) {
    $zip = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $Files.GetEnumerator()) {
            $entry = $zip.CreateEntry($file.Key)
            # Fresh builds should produce identical ZIPs for the same input.
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $stream = $entry.Open()
            try { $stream.Write([IO.File]::ReadAllBytes($file.Value)) }
            finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        if ($zip.Entries.Count -ne $Files.Count) { throw 'Incomplete zip archive.' }
        foreach ($file in $Files.GetEnumerator()) {
            $entry = $zip.GetEntry($file.Key)
            if (!$entry) { throw "Missing archive entry: $($file.Key)" }
            $stream = $entry.Open()
            try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
            finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath $file.Value -Algorithm SHA256).Hash) {
                throw "Invalid archive entry: $($file.Key)"
            }
        }
    } finally { $zip.Dispose() }
}

# The source archive excludes the project files and build scripts.
$source = [ordered]@{}
foreach ($file in 'Configuration.cs','Plugin.cs','GatheringLogHelper.json','README.md','LICENSE',
    'images/icon.png','images/icon-transparent.png','images/title-64.png','images/icon.svg') {
    $source[$file] = Join-Path $PSScriptRoot $file
}
foreach ($directory in 'Core','Services','UI','Integration','tests') {
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $directory) -File -Filter '*.cs' | Sort-Object Name)) {
        if ($file.LinkType) { throw "Source files must be regular files: $($file.Name)" }
        $source["$directory/$($file.Name)"] = $file.FullName
    }
}
if (!(Get-Item -LiteralPath $source['LICENSE']).Length) { throw 'Missing license text.' }

$dist = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot 'dist')).FullName
$stage = Join-Path $dist ('.build-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
Push-Location -LiteralPath $PSScriptRoot
try {
    $Launcher = (Resolve-Path -LiteralPath $Launcher).Path
    if ($SqPack) { $SqPack = (Resolve-Path -LiteralPath $SqPack).Path }
    $api = Join-Path $Launcher 'addon\Hooks\dev'
    if (!(Test-Path -LiteralPath "$api\Dalamud.dll")) { throw "Missing Dalamud dev libraries at $api" }
    $properties = @("-p:DalamudLibPath=$api", '-p:UseSharedCompilation=false')
    $root = $PSScriptRoot
    if ($ReleasePackage) {
        Write-VerifiedZip "$stage\Source.zip" $source
        $root = Join-Path $stage 'source'
        [IO.Compression.ZipFile]::ExtractToDirectory("$stage\Source.zip", $root)
        # Compile the exact archived sources. Add the project files only
        # to the temporary build directory after the source archive is closed.
        foreach ($file in 'global.json','Directory.Build.props','GatheringLogHelper.csproj','tests/GatheringLogHelper.Tests.csproj') {
            [IO.File]::Copy("$PSScriptRoot/$file", "$root/$file")
        }
        Set-Location -LiteralPath $root
        # The test project also rebuilds the plugin via ProjectReference.
        $properties += @('-p:DebugType=none', '-p:DebugSymbols=false', '-p:EnableSourceLink=false',
            '-p:EnableSourceControlManagerQueries=false', '-p:IncludeSourceRevisionInInformationalVersion=false')
    }

    & dotnet build GatheringLogHelper.csproj -c Release @properties
    if ($LASTEXITCODE -ne 0) { throw 'Plugin build failed.' }
    $arguments = @('run','--project','tests\GatheringLogHelper.Tests.csproj','-c','Release') + $properties
    if ($SqPack) { $arguments += @('--', $SqPack) }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Offline tests failed.' }
    if ($CheckGbr) {
        & "$PSScriptRoot/tests/bridge/Check-GbrMetadata.ps1" -Launcher $Launcher -TestAssembly "$root\tests\bin\Release\net10.0-windows\GatheringLogHelper.Tests.dll"
    }
    $out = Join-Path $root 'bin\Release\net10.0-windows'
    $manifest = [IO.File]::ReadAllText("$out\GatheringLogHelper.json", [Text.UTF8Encoding]::new($false,$true)) | ConvertFrom-Json
    $dll = "$out\GatheringLogHelper.dll"
    $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll)
    $version = $assembly.Version
    if ($manifest.InternalName -cne $assembly.Name -or $manifest.AssemblyVersion -cne $version.ToString()) {
        throw 'Manifest and assembly must have matching names and versions.'
    }
    $plugin = [ordered]@{ 'LICENSE' = Join-Path $root 'LICENSE' }
    foreach ($file in 'GatheringLogHelper.dll','GatheringLogHelper.json','GatheringLogHelper.deps.json','images/icon.png') {
        $plugin[$file] = Join-Path $out $file
    }
    if ($ReleasePackage) {
        if ([Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion -cne $version.ToString() -or
            [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($dll)) -match '(?i)\.pdb\x00|https?://github\.com/|[a-z]:\\Users\\') {
            throw 'Public assembly contains build, repository or debug metadata.'
        }
        Write-VerifiedZip "$stage\latest.zip" $plugin
        $destination = [IO.Directory]::CreateDirectory("$dist\publish\$version").FullName
        foreach ($file in 'Source.zip','latest.zip') {
            [IO.File]::Move("$stage\$file", "$destination\$file", $true)
            Write-Output "Verified $destination\$file"
        }
    } else {
        $files = [ordered]@{ 'README.md' = $source['README.md']; 'images/icon.png' = $source['images/icon.png']; 'LICENSE' = $source['LICENSE'] }
        foreach ($file in $plugin.Keys) { $files["plugin/$file"] = $plugin[$file] }
        foreach ($file in $source.Keys) { $files["src/$file"] = $source[$file] }
        $zipPath = Join-Path $dist "GatheringLogHelper-$version.zip"
        Write-VerifiedZip "$stage\bundle.zip" $files
        [IO.File]::Move("$stage\bundle.zip", $zipPath, $true)
        Write-Output "Verified $($files.Count) files in $zipPath"
    }
} finally {
    Pop-Location
    $temporary = Get-Item -LiteralPath $stage -Force
    if ($temporary.Parent.FullName -eq $dist -and $temporary.Name -match '^\.build-[0-9a-f]{32}$' -and !$temporary.LinkType) {
        Remove-Item -LiteralPath $temporary.FullName -Force -Recurse
    }
}
