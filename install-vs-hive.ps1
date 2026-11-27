# Installs the package built by build-vs.ps1 into ReSharper in an experimental Visual Studio hive,
# then starts that Visual Studio. The normal Visual Studio and ReSharper are not changed.
#   .\install-vs-hive.ps1 -Installer <path to JetBrains.ReSharper.<version>.Checked.exe> [-Hive Mcp] [-Solution <sln>]
# The installer version must match the SdkVersion the package was built with.
Param(
    [Parameter(Mandatory = $true)] [string] $Installer,
    [string] $Hive = "Mcp",
    [string] $Solution,
    [switch] $NoLaunch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Id = "ReSharperMcp.CodeIntelligence"
$Package = Get-ChildItem "$PSScriptRoot\visual-studio\out\$Id.*.nupkg" | Sort-Object LastWriteTime | Select-Object -Last 1
if (-not $Package) { throw "No package in visual-studio\out. Run build-vs.ps1 first." }
$Version = $Package.BaseName.Substring($Id.Length + 1)

$VsWhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$Vs = [xml] (& $VsWhere -format xml -products *)
$Instance = $Vs.instances.instance | Sort-Object installationVersion | Select-Object -Last 1
$VsMajor = ($Instance.installationVersion -split '\.')[0]
$DevEnv = "$($Instance.installationPath)\Common7\IDE\devenv.exe"

function Invoke-Installer {
    $p = Start-Process -FilePath $Installer -PassThru -Wait -ArgumentList `
        "/VsVersion=$VsMajor.0", "/SpecificProductNames=ReSharper", "/Hive=$Hive", "/Silent=True"
    if ($p.ExitCode -ne 0) { throw "Installer failed with exit code $($p.ExitCode). Logs: $env:TEMP\JetLogs" }
}

$Settings = "$env:LOCALAPPDATA\JetBrains\ReSharperPlatformVs$VsMajor\vAny_$($Instance.instanceId)$Hive"
if (-not (Test-Path $Settings)) {
    Write-Host "Installing ReSharper into hive $Hive"
    Invoke-Installer
    New-Item -ItemType Directory -Force $Settings | Out-Null
}

Set-Content -Path "$Settings\packages.config" -Encoding utf8 -Value `
    "<?xml version=`"1.0`" encoding=`"utf-8`"?><packages><package id=`"$Id`" version=`"$Version`" /></packages>"

# Same layout as nuget install: the package next to its extracted folder.
$Plugins = "$env:LOCALAPPDATA\JetBrains\plugins"
New-Item -ItemType Directory -Force $Plugins | Out-Null
Remove-Item "$Plugins\$Id.$Version" -Recurse -Force -ErrorAction Ignore
Copy-Item $Package.FullName "$Plugins\$Id.$Version.nupkg" -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory("$Plugins\$Id.$Version.nupkg", "$Plugins\$Id.$Version")

Write-Host "Adding $Id $Version to hive $Hive"
Invoke-Installer

if (-not $NoLaunch) {
    $Arguments = @("/rootSuffix", $Hive)
    if ($Solution) { $Arguments += "`"$Solution`"" }
    Start-Process -FilePath $DevEnv -ArgumentList $Arguments
}
