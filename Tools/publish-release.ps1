# Builds the single-file PCAnalyzer.exe and publishes it as a release that installed copies pick up.
# Usage: powershell -File Tools/publish-release.ps1 -Version 1.2.0 -Notes "What changed"
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = "Bug fixes and improvements."
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "PCAnalyzer\PCAnalyzer.csproj"
(Get-Content $project) -replace '<Version>.*</Version>', "<Version>$Version</Version>" | Set-Content $project -Encoding utf8
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o (Join-Path $root "dist")
gh release create "v$Version" (Join-Path $root "dist\PCAnalyzer.exe") -R Yllkr/pc-analyzer-releases --title "PC Analyzer $Version" --notes $Notes
