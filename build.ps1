<#
.SYNOPSIS
    DiskAtlas build script: restores, builds and publishes the single-file exe.

.EXAMPLE
    .\build.ps1
    Builds Release and publishes to .\dist\DiskAtlas.exe

.EXAMPLE
    .\build.ps1 -Configuration Debug -Output bin\debug
#>
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [string]$Output = "dist",

    [switch]$SkipPublish,

    [switch]$Help
)

$ErrorActionPreference = "Stop"

if ($Help) {
    Get-Help $PSCommandPath -Detailed
    return
}

$root = $PSScriptRoot
$project = Join-Path $root "DiskAtlas\DiskAtlas.csproj"
$outputPath = if ([System.IO.Path]::IsPathRooted($Output)) { $Output } else { Join-Path $root $Output }

if (-not (Test-Path -LiteralPath $project)) {
    throw "Project not found: $project"
}

Write-Host "==> Restore" -ForegroundColor Cyan
dotnet restore $project --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)" }

Write-Host "==> Build ($Configuration)" -ForegroundColor Cyan
dotnet build $project -c $Configuration --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

if ($SkipPublish) {
    return
}

Write-Host "==> Publish single-file (win-x64, self-contained)" -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $outputPath)) {
    New-Item -ItemType Directory -Path $outputPath | Out-Null
}

dotnet publish $project `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    /p:PublishSingleFile=true `
    /p:IncludeNativeLibrariesForSelfExtract=true `
    /p:EnableCompressionInSingleFile=true `
    -o $outputPath `
    --nologo -v minimal

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$exe = Join-Path $outputPath "DiskAtlas.exe"
if (-not (Test-Path -LiteralPath $exe)) {
    throw "publish finished but DiskAtlas.exe was not produced"
}

$size = [math]::Round((Get-Item -LiteralPath $exe).Length / 1MB, 2)
Write-Host ("==> Built {0} ({1} MB)" -f $exe, $size) -ForegroundColor Green
