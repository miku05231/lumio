# Builds the Simplified Chinese per-user Windows installer (installer\Lumio.nsi) with NSIS 3.
#
# Input:  dist\win-x64 (made by tools\publish-windows.ps1)
# Output: dist\Lumio-<version>-win-x64-setup.exe
#
# Usage: pwsh -NoProfile -File tools\build-installer.ps1 [-Makensis <path to makensis.exe>] [-Folder win-x64-next]
# makensis is looked up from -Makensis, $env:LUMIO_MAKENSIS and PATH.

param([string]$Makensis, [ValidatePattern('^[\w-]+$')][string]$Folder = 'win-x64')

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'env.ps1')

function Fail([string]$message) {
    [Console]::Error.WriteLine('build-installer: ' + $message)
    exit 1
}

$props = Get-Content (Join-Path $root 'windows\Directory.Build.props') -Raw -Encoding UTF8
$version = '1.4.1'
if ($props -match '<Version>([^<]+)</Version>') { $version = $Matches[1].Trim() }
$dist = Join-Path $root 'dist'
$payload = Join-Path $dist $Folder
$script = Join-Path $root 'installer\Lumio.nsi'
$outFile = Join-Path $dist ("Lumio-$version-win-x64-setup.exe")
$log = Join-Path $root '.work\installer-build.txt'
$icon = Join-Path $root 'windows\Lumio.App\Assets\lumio.ico'

if (-not (Test-Path $script)) { Fail "the installer script is missing: $script" }
if (-not (Test-Path (Join-Path $payload 'Lumio.exe'))) {
    Fail "the app payload is missing: $payload\Lumio.exe. Run tools\publish-windows.ps1 first; the installer is only built from a complete portable folder."
}
if (-not (Test-Path (Join-Path $payload 'Lumio.dll'))) { Fail "the app payload is incomplete: $payload\Lumio.dll is missing. Run tools\publish-windows.ps1 first." }
if (-not (Test-Path $icon)) { Fail "the installer icon is missing: $icon" }

if (-not $Makensis) { $Makensis = $env:LUMIO_MAKENSIS }
if (-not $Makensis) {
    $cmd = Get-Command makensis -ErrorAction SilentlyContinue
    if ($cmd) { $Makensis = $cmd.Source }
}
if (-not $Makensis -or -not (Test-Path $Makensis)) {
    Fail 'makensis (NSIS 3) was not found. Pass -Makensis <makensis.exe>, set LUMIO_MAKENSIS, or install NSIS 3 so that makensis is on PATH.'
}

$files = @(Get-ChildItem -LiteralPath $payload -Recurse -File)
$bytes = ($files | Measure-Object -Property Length -Sum).Sum
$estimatedKb = [int][Math]::Ceiling($bytes / 1KB)
New-Item -ItemType Directory -Path (Join-Path $root '.work') -Force | Out-Null
if (Test-Path $outFile) { Remove-Item -LiteralPath $outFile -Force }

Write-Host "build-installer: building Lumio $version installer from $($files.Count) payload files ($([Math]::Round($bytes / 1MB, 1)) MB) ..."
$arguments = @(
    '/V2',
    '/INPUTCHARSET', 'UTF8',
    "/DVERSION=$version",
    "/DESTIMATED_KB=$estimatedKb",
    "/DOUTFILE=$outFile",
    "/DPAYLOAD=$payload",
    $script
)
& $Makensis @arguments *> $log
$code = $LASTEXITCODE
if ($code -ne 0 -or -not (Test-Path $outFile)) {
    Write-Host "build-installer: NSIS failed (exit code $code); the installer was not built." -ForegroundColor Red
    foreach ($line in (Get-Content $log -Encoding UTF8 | Select-Object -Last 25)) { Write-Host ('  ' + $line) }
    Write-Host "Full log: $log"
    exit 1
}
$warning = @(Select-String -Path $log -Pattern 'warning' -Encoding UTF8 | Select-Object -First 10)
foreach ($w in $warning) { Write-Host ('  ' + $w.Line.Trim()) }
$info = Get-Item -LiteralPath $outFile
Write-Host ("build-installer: dist\{0}: {1:N1} MB, NSIS exit code 0" -f $info.Name, ($info.Length / 1MB))
exit 0
