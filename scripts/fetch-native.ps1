<#
.SYNOPSIS
    Downloads the latest Windows x64 libmpv-2.dll and yt-dlp.exe into AuraPlayer/Native/.
.EXAMPLE
    .\scripts\fetch-native.ps1
#>

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$nativeDir = Join-Path $repoRoot 'Native'
New-Item -ItemType Directory -Force -Path $nativeDir | Out-Null

Write-Host '[1/2] Downloading latest yt-dlp.exe...' -ForegroundColor Cyan
$ytDlpDest = Join-Path $nativeDir 'yt-dlp.exe'
Invoke-WebRequest -Uri 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe' -OutFile $ytDlpDest
Write-Host "      Saved: $ytDlpDest" -ForegroundColor Green

Write-Host '[2/2] Fetching latest libmpv-2.dll from shinchiro/mpv-winbuild-cmake...' -ForegroundColor Cyan
$release = Invoke-RestMethod -Uri 'https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases/latest' -Headers @{ 'User-Agent' = 'AuraPlayer-Setup' }
$asset = $release.assets | Where-Object { $_.name -match '^mpv-dev-x86_64-\d+.*\.7z$' -and $_.name -notmatch 'v3' } | Select-Object -First 1
if (-not $asset) {
    $asset = $release.assets | Where-Object { $_.name -match 'mpv-dev-x86_64.*\.7z$' } | Select-Object -First 1
}
if (-not $asset) {
    throw 'Could not locate an x86_64 mpv-dev archive in the latest release.'
}

$archivePath = Join-Path $nativeDir 'mpv-dev.7z'
$extractDir = Join-Path $nativeDir '_extract'

Write-Host "      Downloading $($asset.name)..." -ForegroundColor DarkGray
Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $archivePath

New-Item -ItemType Directory -Force -Path $extractDir | Out-Null
tar -xf $archivePath -C $extractDir

$dlls = Get-ChildItem -Path $extractDir -Recurse -Filter 'libmpv-2.dll'
if (-not $dlls) {
    throw 'libmpv-2.dll was not found inside the downloaded archive.'
}

foreach ($dll in $dlls) {
    Copy-Item -Path $dll.FullName -Destination $nativeDir -Force
    Write-Host "      Saved: $(Join-Path $nativeDir $dll.Name)" -ForegroundColor Green
}

Remove-Item -Path $extractDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path $archivePath -Force -ErrorAction SilentlyContinue

Write-Host 'Done! You can now build AuraPlayer with: dotnet build -r win-x64 -c Release' -ForegroundColor Cyan
