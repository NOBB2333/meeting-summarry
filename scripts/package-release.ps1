#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Publish and optionally archive self-contained OpenCap Desktop packages for Windows, macOS, and Linux.
.EXAMPLE
    pwsh -File scripts/package-release.ps1 -Rid win-x64 -Version 4.0.0
    pwsh -File scripts/package-release.ps1 -Rid win-x64 -OutputDir release -FolderName OpenCap -ModelsSourceDir models -SkipArchive
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('win-x64', 'linux-x64', 'linux-arm64', 'osx-arm64', 'osx-x64')]
    [string]$Rid,
    [string]$Version = '4.0.0',
    [ValidateSet('Development', 'Production')]
    [string]$Flavor = 'Production',
    [string]$OutputDir = 'dist',
    [string]$FolderName = '',
    [string]$ModelsSourceDir = '',
    [switch]$SkipArchive
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$root = Split-Path -Parent $PSScriptRoot
$dist = if ([IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $root $OutputDir }
$resolvedFolderName = if ([string]::IsNullOrWhiteSpace($FolderName)) { "OpenCap-$Version-$Rid" } else { $FolderName.Trim() }
if ([string]::IsNullOrWhiteSpace($resolvedFolderName) -or $resolvedFolderName.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
    throw "Invalid FolderName: '$FolderName'"
}

$stageBase = Join-Path $root "artifacts/publish/$Rid"
$stageDir = if ($SkipArchive) { Join-Path $dist $resolvedFolderName } else { Join-Path $stageBase $resolvedFolderName }

if ($SkipArchive) {
    if (Test-Path $stageDir) {
        Get-ChildItem -Path $stageDir -Force | Where-Object {
            -not ([string]::IsNullOrWhiteSpace($ModelsSourceDir) -and $_.Name -eq 'models')
        } | Remove-Item -Recurse -Force
    }
}
else {
    if (Test-Path $stageBase) { Remove-Item $stageBase -Recurse -Force }
}

New-Item -ItemType Directory -Force -Path $dist | Out-Null
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

Push-Location $root
try {
    if ($Rid.StartsWith('osx-')) {
        & bash (Join-Path $root 'scripts/package-macos-app.sh') $Rid $Version $Flavor $dist
        if ($LASTEXITCODE -ne 0) { throw "package-macos-app.sh failed with exit code $LASTEXITCODE" }
        return
    }

    $publishArgs = @(
        'publish', 'src/OpenCap.App/OpenCap.App.csproj',
        '-c', 'Release',
        '-r', $Rid,
        '--self-contained', 'true',
        "-p:OpenCapBuildFlavor=$Flavor",
        "-p:Version=$Version",
        '-p:DebugType=None',
        '-p:DebugSymbols=false',
        '-o', $stageDir
    )
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    Get-ChildItem -Path $stageDir -Include '*.pdb', '*.dbg', '*.xml' -Recurse -File | Remove-Item -Force

    if (-not [string]::IsNullOrWhiteSpace($ModelsSourceDir)) {
        $resolvedModelsDir = if ([IO.Path]::IsPathRooted($ModelsSourceDir)) { $ModelsSourceDir } else { Join-Path $root $ModelsSourceDir }
        if (-not (Test-Path $resolvedModelsDir -PathType Container)) {
            throw "ModelsSourceDir not found: $resolvedModelsDir"
        }
        $targetModelsDir = Join-Path $stageDir 'models'
        New-Item -ItemType Directory -Force -Path $targetModelsDir | Out-Null
        Copy-Item -Path (Join-Path $resolvedModelsDir '*') -Destination $targetModelsDir -Recurse -Force
        Write-Host "Copied models to: $targetModelsDir"
    }

    if ($SkipArchive) {
        Write-Host "Published standalone folder: $stageDir"
        return
    }

    if ($Rid.StartsWith('win-')) {
        $zipPath = Join-Path $dist "$resolvedFolderName.zip"
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
        Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal
        Write-Host "Packaged: $zipPath"
    }
    else {
        $tarPath = Join-Path $dist "$resolvedFolderName.tar.gz"
        if (Test-Path $tarPath) { Remove-Item $tarPath -Force }
        & tar -C $stageBase -czf $tarPath $resolvedFolderName
        if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE" }
        Write-Host "Packaged: $tarPath"
    }
}
finally {
    Pop-Location
}
