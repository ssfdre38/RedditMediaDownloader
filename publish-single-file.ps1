param(
    [string]$Runtime = "win-x64",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root "RedditMediaDownloader.App\RedditMediaDownloader.App.csproj"
$outDir = Join-Path $root "publish\$Runtime"

$scFlag = if ($SelfContained) { "true" } else { "false" }

Write-Host "Publishing Reddit Media Downloader ($Runtime, SelfContained=$scFlag) to $outDir ..." -ForegroundColor Cyan
dotnet publish $proj -c Release -r $Runtime --self-contained $scFlag `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $outDir

Write-Host "Done! Executable ready at: $(Join-Path $outDir 'RedditMediaDownloader.exe')" -ForegroundColor Green
