# Builds the ReSharper for Visual Studio package: visual-studio\out\ReSharperMcp.CodeIntelligence.<version>.nupkg
Param(
    [string] $SdkVersion = "2026.2.2",
    [string] $Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
# The quoting of NuspecProperties below needs Windows PowerShell's argument passing, also under pwsh 7.3+.
$PSNativeCommandArgumentPassing = "Legacy"

$Root = $PSScriptRoot
$Project = "$Root\src\ReSharperMcp\ReSharperMcp.csproj"
$Output = "$Root\visual-studio\out"

if (-not $Version) {
    $PluginXml = [xml] (Get-Content "$Root\rider-plugin\src\main\resources\META-INF\plugin.xml")
    $Version = $PluginXml.'idea-plugin'.version
}

# SDK 2026.2.x targets wave 262.
$Parts = $SdkVersion.Split(".")
$Wave = [int] ($Parts[0].Substring(2) + $Parts[1])

dotnet build $Project -c Release "-p:SdkVersion=$SdkVersion"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$Properties = "\`"version=$Version;wave=$Wave.0;nextWave=$($Wave + 1).0\`""
dotnet pack $Project -c Release --no-build "-p:SdkVersion=$SdkVersion" `
    "-p:NuspecFile=$Root\visual-studio\ReSharperMcp.nuspec" `
    "-p:NuspecBasePath=$Root\visual-studio" `
    "-p:NuspecProperties=$Properties" `
    -o $Output
if ($LASTEXITCODE -ne 0) { throw "Pack failed" }

Write-Host "Package: $Output\ReSharperMcp.CodeIntelligence.$Version.nupkg"
