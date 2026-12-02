#Requires -Version 7
<#
.SYNOPSIS
    Tests, publishes the agent and builds the MSI.
.DESCRIPTION
    1. dotnet test (whole solution)
    2. dotnet publish the agent: self-contained, single-file, win-x64 -> artifacts/publish/agent
    3. build the WiX installer from that folder -> artifacts/msi/HyperVolume.Agent-<version>.msi
    Stops at the first failure. Warnings are errors (Directory.Build.props).
.PARAMETER SkipInstaller
    Run steps 1 and 2 only (no WiX restore or build).
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [switch] $SkipInstaller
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

Push-Location $root
try {
    $version = (dotnet msbuild $agentProject -getProperty:Version -nologo).Trim()
    Write-Host "HyperVolume $version ($Configuration)"

    Invoke-Step 'Test' {
        dotnet test (Join-Path $root 'HyperVolume.slnx') --configuration $Configuration --nologo
    }

    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    Invoke-Step 'Publish agent (self-contained, single-file, win-x64)' {
        dotnet publish $agentProject --configuration $Configuration --runtime win-x64 --self-contained `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            --output $publishDir --nologo
    }

    if ($SkipInstaller) {
        Write-Host "Installer skipped. Agent published to $publishDir" -ForegroundColor Yellow
        return
    }

    if (Test-Path $msiDir) { Remove-Item $msiDir -Recurse -Force }
    Invoke-Step 'Build installer' {
        dotnet build $installerProject --configuration $Configuration `
            -p:AgentPublishDir="$publishDir\" --output $msiDir --nologo
    }

    $msi = Join-Path $msiDir "HyperVolume.Agent-$version.msi"
    if (-not (Test-Path $msi)) { throw "Installer build succeeded but $msi was not produced." }
    Write-Host "MSI: $msi" -ForegroundColor Green
}
finally {
    Pop-Location
}
