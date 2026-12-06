#Requires -Version 7
<#
.SYNOPSIS
    Builds the HyperVolume CSI driver container image (linux/amd64) with docker buildx.
.DESCRIPTION
    Builds src/HyperVolume.Csi/Dockerfile from the repository root and tags it
    <Registry>/hypervolume-csi:<Version> and <Registry>/hypervolume-csi:dev, where Version is the product version
    in Directory.Build.props. Without -Push the image is loaded into the local Docker image store; with -Push it is
    pushed instead (log in first: docker login ghcr.io). No .NET SDK is needed on the machine: the build runs in the
    Dockerfile's SDK stage.

    Works from PowerShell 7 on Windows (Docker Desktop, Linux containers) and pwsh on Linux.
.PARAMETER Registry
    Registry and namespace for the tags. Default ghcr.io/odickins.
.PARAMETER Push
    Push both tags instead of loading the image locally.
.PARAMETER NoCache
    Build without the buildx layer cache.
.PARAMETER Ocfs2
    Build the OCFS2 driver image instead (src/HyperVolume.Csi.Ocfs2/Dockerfile, Debian trixie-slim + ocfs2-tools):
    <Registry>/hypervolume-ocfs2:<Version> and :dev. Without it the existing image is built exactly as before.
.EXAMPLE
    ./build-csi.ps1
.EXAMPLE
    ./build-csi.ps1 -Registry registry.example.com/storage -Push
.EXAMPLE
    ./build-csi.ps1 -Ocfs2
#>
[CmdletBinding()]
param(
    [string] $Registry = 'ghcr.io/odickins',
    [switch] $Push,
    [switch] $NoCache,
    [switch] $Ocfs2
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $true

$root = $PSScriptRoot
$dockerfile = if ($Ocfs2) { Join-Path $root 'src' 'HyperVolume.Csi.Ocfs2' 'Dockerfile' } else { Join-Path $root 'src' 'HyperVolume.Csi' 'Dockerfile' }

# The single product version (CLAUDE.md "Coding conventions"), read without needing the .NET SDK.
$props = [xml](Get-Content -Raw (Join-Path $root 'Directory.Build.props'))
$version = @($props.Project.PropertyGroup | ForEach-Object { $_.SelectSingleNode('Version') } | Where-Object { $_ }) |
    Select-Object -First 1 | ForEach-Object { $_.InnerText.Trim() }
if (-not $version) { throw 'No <Version> in Directory.Build.props.' }

$revision = 'unknown'
if (Get-Command git -ErrorAction SilentlyContinue) {
    try {
        $revision = (git -C $root rev-parse HEAD 2>$null).Trim()
        if (git -C $root status --porcelain --untracked-files=no) { $revision += '-dirty' }
    }
    catch { $revision = 'unknown' }   # not a git checkout (e.g. a source archive)
}

$image = "$($Registry.TrimEnd('/'))/$(if ($Ocfs2) { 'hypervolume-ocfs2' } else { 'hypervolume-csi' })"
$tags = @("${image}:$version", "${image}:dev")

$arguments = @(
    'buildx', 'build',
    '--platform', 'linux/amd64',
    '--file', $dockerfile,
    '--build-arg', "VERSION=$version",
    '--build-arg', "REVISION=$revision"
)
foreach ($tag in $tags) { $arguments += @('--tag', $tag) }
$arguments += if ($Push) { '--push' } else { '--load' }
if ($NoCache) { $arguments += '--no-cache' }
$arguments += $root

Write-Host "==> docker $($arguments -join ' ')" -ForegroundColor Cyan
& docker @arguments
if ($LASTEXITCODE) { throw "docker buildx build failed with exit code $LASTEXITCODE." }

$verb = if ($Push) { 'Pushed' } else { 'Built' }
Write-Host "$verb $($tags -join ', ') (revision $revision)" -ForegroundColor Green
