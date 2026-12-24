param(
    [string]$Version = "3.4.1",
    [string]$Runtime = "win-x64",
    [switch]$SkipTests,
    [switch]$SkipCrossPlatformServers
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root "RedditMediaDownloader.App\RedditMediaDownloader.App.csproj"
$serverProj = Join-Path $root "RedditMediaDownloader.Server\RedditMediaDownloader.Server.csproj"
$publishDir = Join-Path $root "publish\$Runtime"
$distDir = Join-Path $root "dist"

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

if (-not $SkipTests) {
    Write-Host "[1/5] Running Release tests..." -ForegroundColor Cyan
    dotnet test (Join-Path $root "RedditMediaDownloader.slnx") -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet test failed with exit code $LASTEXITCODE"
    }
}

Write-Host "[2/5] Publishing Desktop self-contained single-file ($Runtime) v$Version..." -ForegroundColor Cyan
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
    throw "dotnet publish (Desktop) failed with exit code $LASTEXITCODE"
}

$exePath = Join-Path $publishDir "RedditMediaDownloader.exe"
if (-not (Test-Path $exePath)) {
    throw "Expected published executable not found at $exePath"
}

Write-Host "[3/5] Packaging Desktop portable executable & archive..." -ForegroundColor Cyan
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

Write-Host "[4/5] Compiling Windows Installer via Inno Setup 6..." -ForegroundColor Cyan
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

$setupExe = Join-Path $distDir "RedditMediaDownloader-v$Version-$Runtime-Setup.exe"
$releaseAssets = [System.Collections.Generic.List[string]]@($setupExe, $portableExe, $portableZip)

if (-not $SkipCrossPlatformServers) {
    Write-Host "[5/5] Publishing Cross-Platform Headless Server binaries (Windows / Linux / macOS)..." -ForegroundColor Cyan
    $serverRids = @("win-x64", "linux-x64", "linux-arm64", "osx-arm64", "osx-x64")

    foreach ($rid in $serverRids) {
        Write-Host "  -> Publishing RedditMediaDownloader.Server ($rid)..." -ForegroundColor Yellow
        $srvPub = Join-Path $root "publish\server-$rid"
        if (Test-Path $srvPub) { Remove-Item $srvPub -Recurse -Force }

        dotnet publish $serverProj -c Release -r $rid --self-contained true `
            -p:Version=$Version `
            -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=true `
            -p:DebugType=none `
            -p:DebugSymbols=false `
            -o $srvPub
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish (Server $rid) failed with exit code $LASTEXITCODE"
        }

        Copy-Item (Join-Path $root "README.md") (Join-Path $srvPub "README.md")
        Copy-Item (Join-Path $root "LICENSE") (Join-Path $srvPub "LICENSE")

        if ($rid.StartsWith("win-")) {
            $outArc = Join-Path $distDir "RedditMediaDownloader-Server-v$Version-$rid.zip"
            if (Test-Path $outArc) { Remove-Item $outArc -Force }
            Compress-Archive -Path "$srvPub\*" -DestinationPath $outArc -CompressionLevel Optimal
            $releaseAssets.Add($outArc)
        } else {
            $outArc = Join-Path $distDir "RedditMediaDownloader-Server-v$Version-$rid.tar.gz"
            if (Test-Path $outArc) { Remove-Item $outArc -Force }
            tar -czf $outArc -C $srvPub .
            if ($LASTEXITCODE -ne 0) {
                throw "tar failed for $rid"
            }
            $releaseAssets.Add($outArc)
        }
    }
}

# Generate SHA256SUMS.txt for this version's assets
$assets = $releaseAssets | Where-Object { Test-Path $_ }
$checksumFile = Join-Path $distDir "SHA256SUMS.txt"
$lines = foreach ($file in $assets) {
    $hash = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $file)"
}
Set-Content -Path $checksumFile -Value $lines -Encoding ASCII

Write-Host "`nRelease artifacts ready in $distDir :" -ForegroundColor Green
Get-ChildItem $distDir -Filter "*v$Version*" | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
