param(
    [string]$Version = "3.0.0",
    [string]$Runtime = "win-x64",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root "RedditMediaDownloader.App\RedditMediaDownloader.App.csproj"
$publishDir = Join-Path $root "publish\$Runtime"
$distDir = Join-Path $root "dist"

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

if (-not $SkipTests) {
    Write-Host "[1/4] Running Release tests..." -ForegroundColor Cyan
    dotnet test (Join-Path $root "RedditMediaDownloader.slnx") -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet test failed with exit code $LASTEXITCODE"
    }
}

Write-Host "[2/4] Publishing self-contained single-file ($Runtime) v$Version..." -ForegroundColor Cyan
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
dotnet publish $proj -c Release -r $Runtime --self-contained true `
    -p:Version=$Version `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exePath = Join-Path $publishDir "RedditMediaDownloader.exe"
if (-not (Test-Path $exePath)) {
    throw "Expected published executable not found at $exePath"
}

Write-Host "[3/4] Packaging portable executable & archive..." -ForegroundColor Cyan
$portableExe = Join-Path $distDir "RedditMediaDownloader-v$Version-$Runtime-Portable.exe"
$portableZip = Join-Path $distDir "RedditMediaDownloader-v$Version-$Runtime-Portable.zip"
Copy-Item $exePath $portableExe -Force

$stagingDir = Join-Path $env:TEMP "rmd_portable_stage_$Version"
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null
Copy-Item $exePath (Join-Path $stagingDir "RedditMediaDownloader.exe")
Copy-Item (Join-Path $root "README.md") (Join-Path $stagingDir "README.md")
Copy-Item (Join-Path $root "LICENSE") (Join-Path $stagingDir "LICENSE")
if (Test-Path $portableZip) { Remove-Item $portableZip -Force }
Compress-Archive -Path "$stagingDir\*" -DestinationPath $portableZip -CompressionLevel Optimal
Remove-Item $stagingDir -Recurse -Force

Write-Host "[4/4] Compiling Windows Installer via Inno Setup 6..." -ForegroundColor Cyan
$isccCandidates = @(
    (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$iscc = $isccCandidates | Select-Object -First 1
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) not found. Install Inno Setup 6 to build the Windows installer."
}

$issPath = Join-Path $root "installer\RedditMediaDownloader.iss"
& $iscc "/DAppVersion=$Version" $issPath
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup failed with exit code $LASTEXITCODE"
}

# Generate SHA256SUMS.txt
$setupExe = Join-Path $distDir "RedditMediaDownloader-v$Version-$Runtime-Setup.exe"
$assets = @($setupExe, $portableExe, $portableZip) | Where-Object { Test-Path $_ }
$checksumFile = Join-Path $distDir "SHA256SUMS.txt"
$lines = foreach ($file in $assets) {
    $hash = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $file)"
}
Set-Content -Path $checksumFile -Value $lines -Encoding ASCII

Write-Host "`nRelease artifacts ready in $distDir :" -ForegroundColor Green
Get-ChildItem $distDir | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
