#Requires -Version 7
<#
.SYNOPSIS
    Tests, publishes the agent and builds the MSI.
.DESCRIPTION
    1. dotnet test (whole solution)
    2. dotnet publish the agent: self-contained, single-file, win-x64 -> artifacts/publish/agent
    3. build the WiX installer from that folder -> artifacts/msi/HyperVolume.Agent-<version>.msi
    Stops at the first failure. Warnings are errors (Directory.Build.props).
    Needs an elevated PowerShell: the auth tests write real pool key files, whose DACL grants only SYSTEM and
    Administrators, so a non-elevated test process can't write or read them.
.PARAMETER SkipInstaller
    Run steps 1 and 2 only (no WiX restore or build).
.PARAMETER Version
    Build as this version instead of Directory.Build.props' Version: passed as -p:Version to every step, so the
    assemblies, the agent's reported version and the MSI name agree (the release workflow passes the tag's version,
    e.g. 0.1.0-rc.1). SemVer X.Y.Z with an optional pre-release suffix; the MSI's ProductVersion is X.Y.Z (MSI versions
    are numeric). Empty = Directory.Build.props.
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [switch] $SkipInstaller,
    [string] $Version
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $true

$root = $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publishDir = Join-Path $artifacts 'publish' 'agent'
$msiDir = Join-Path $artifacts 'msi'
$agentProject = Join-Path $root 'src' 'HyperVolume.Agent' 'HyperVolume.Agent.csproj'
$installerProject = Join-Path $root 'installer' 'HyperVolume.Installer' 'HyperVolume.Installer.wixproj'

function Invoke-Step {
    param([string] $Name, [scriptblock] $Action)
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE) { throw "$Name failed with exit code $LASTEXITCODE." }
}

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'build.ps1 must run in an elevated PowerShell (Run as administrator): the auth tests write pool key files ' +
        'that only SYSTEM and Administrators can access, so they fail without elevation.'
}

Push-Location $root
try {
    $versionArgs = @()
    if ($Version) {
        if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$') {
            throw "-Version '$Version' is not X.Y.Z or X.Y.Z-<pre-release>."
        }
        $versionArgs = @("-p:Version=$Version")
    }
    $buildVersion = (dotnet msbuild $agentProject -getProperty:Version -nologo @versionArgs).Trim()
    Write-Host "HyperVolume $buildVersion ($Configuration)"

    Invoke-Step 'Test' {
        dotnet test (Join-Path $root 'HyperVolume.slnx') --configuration $Configuration --nologo @versionArgs
    }

    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    Invoke-Step 'Publish agent (self-contained, single-file, win-x64)' {
        dotnet publish $agentProject --configuration $Configuration --runtime win-x64 --self-contained `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            --output $publishDir --nologo @versionArgs
    }

    if ($SkipInstaller) {
        Write-Host "Installer skipped. Agent published to $publishDir" -ForegroundColor Yellow
        return
    }

    if (Test-Path $msiDir) { Remove-Item $msiDir -Recurse -Force }
    Invoke-Step 'Build installer' {
        dotnet build $installerProject --configuration $Configuration `
            -p:AgentPublishDir="$publishDir\" --output $msiDir --nologo @versionArgs
    }

    $msi = Join-Path $msiDir "HyperVolume.Agent-$buildVersion.msi"
    if (-not (Test-Path $msi)) { throw "Installer build succeeded but $msi was not produced." }
    Write-Host "MSI: $msi" -ForegroundColor Green
}
finally {
    Pop-Location
}
