# Publishes Lumio for Windows x64 into dist\win-x64 and makes dist\Lumio-<version>-win-x64.zip.
#
# The app is published self-contained with the real transport (RealCore=true). The FFmpeg DLLs and the optional
# virtual display driver package (with its licence texts) are placed in the ffmpeg\ and vdd\ folders of the
# output. Debug symbols are stripped; every output file is searched for the name of this user and for paths of this
# machine. The script stops before the zip is made when the app does not build or a check fails.
#
# Usage: pwsh -NoProfile -File tools\publish-windows.ps1 [-Folder win-x64-next]   another folder below dist while the usual one is in use
param([ValidatePattern('^[\w-]+$')][string]$Folder = 'win-x64')

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'env.ps1')

function Fail([string]$message) {
    [Console]::Error.WriteLine('publish-windows: ' + $message)
    exit 1
}

$props = Get-Content (Join-Path $root 'windows\Directory.Build.props') -Raw -Encoding UTF8
$version = '1.3.0'
if ($props -match '<Version>([^<]+)</Version>') { $version = $Matches[1].Trim() }
$dist = Join-Path $root 'dist'
$outDir = Join-Path $dist $Folder
$zipPath = Join-Path $dist ("Lumio-$version-win-x64.zip")
$artifacts = Join-Path $root '.work\art\net'
$stageRoot = Join-Path $root '.work\tmp\net-publish'
$stage = Join-Path $stageRoot 'win-x64'
$log = Join-Path $root '.work\publish-net.txt'
$project = Join-Path $root 'windows\Lumio.App\Lumio.App.csproj'
$runtime = Join-Path $root 'runtime\ffmpeg'
$vdd = Join-Path $root 'windows\Lumio.Media\Vendor\vdd'

if (-not (Test-Path $project)) { Fail "the app project is missing: $project" }
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) { Fail 'dotnet was not found on PATH (DOTNET_ROOT from tools\env.ps1 was applied)' }

# A fresh staging folder, so nothing from an earlier run can end up in the distribution.
if (Test-Path $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
New-Item -ItemType Directory -Path $stageRoot -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $stageRoot 'publish') -Force | Out-Null

Write-Host "publish-windows: publishing Lumio.App $version with RealCore=true (self-contained, win-x64) ..."
$publishDir = Join-Path $stageRoot 'publish'
$arguments = @(
    'publish', $project,
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:RealCore=true', '-p:Platform=x64', '-p:UseSharedCompilation=false', '-m:1',
    '--artifacts-path', $artifacts,
    "-p:PublishDir=$($publishDir -replace '\\', '/')/",
    '-v', 'q', '-clp:ErrorsOnly'
)
& dotnet @arguments *> $log
$code = $LASTEXITCODE
if ($code -ne 0) {
    $errors = @(Select-String -Path $log -Pattern 'error [A-Z]+[0-9]+|error MSB[0-9]+|error :' -Encoding UTF8 | Select-Object -First 12 | ForEach-Object { $_.Line.Trim() })
    Write-Host ''
    Write-Host "publish-windows: Lumio.App did not build with RealCore=true (dotnet exit code $code), so nothing was published." -ForegroundColor Red
    Write-Host 'Fix the build errors and run tools\publish-windows.ps1 again. First errors from the log:'
    foreach ($e in $errors) { Write-Host ('  ' + $e) }
    Write-Host "Full log: $log"
    exit 1
}

if (-not (Test-Path (Join-Path $publishDir 'Lumio.exe'))) { Fail "dotnet publish finished but $publishDir\Lumio.exe is missing (see $log)" }
if (-not (Test-Path (Join-Path $publishDir 'Lumio.dll'))) { Fail "dotnet publish finished but $publishDir\Lumio.dll is missing (see $log)" }

# FFmpeg: the DLLs the media engine loads. Copy them explicitly even if the project already did.
New-Item -ItemType Directory -Path (Join-Path $publishDir 'ffmpeg') -Force | Out-Null
$ffmpeg = @(Get-ChildItem -LiteralPath $runtime -Filter '*.dll' -File -ErrorAction SilentlyContinue)
if ($ffmpeg.Count -eq 0) { Fail "no FFmpeg DLLs in $runtime" }
foreach ($f in $ffmpeg) { Copy-Item -LiteralPath $f.FullName -Destination (Join-Path (Join-Path $publishDir 'ffmpeg') $f.Name) -Force }
# Vendor driver package and its licence texts (MttVDD and nefcon).
if (-not (Test-Path $vdd)) { Fail "the vendor driver folder is missing: $vdd" }
New-Item -ItemType Directory -Path (Join-Path $publishDir 'vdd') -Force | Out-Null
$vddFiles = @(Get-ChildItem -LiteralPath $vdd -File)
foreach ($f in $vddFiles) { Copy-Item -LiteralPath $f.FullName -Destination (Join-Path (Join-Path $publishDir 'vdd') $f.Name) -Force }
foreach ($required in @('MttVDD.dll', 'MttVDD.inf', 'MttVDD.cat', 'nefconw.exe', 'LICENSE.txt', 'LICENSE-nefcon.txt')) {
    if (-not (Test-Path (Join-Path (Join-Path $publishDir 'vdd') $required))) { Fail "the vendor driver package is incomplete: vdd\$required is missing" }
}

# adb, which starts the helper for full control on a phone (Apache 2.0, licence text beside it).
$adb = Join-Path $root 'runtime\adb'
New-Item -ItemType Directory -Path (Join-Path $publishDir 'adb') -Force | Out-Null
foreach ($required in @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll', 'NOTICE.txt')) {
    if (-not (Test-Path (Join-Path $adb $required))) { Fail "runtime\adb\$required is missing (copy it from the Android platform-tools)" }
    Copy-Item -LiteralPath (Join-Path $adb $required) -Destination (Join-Path (Join-Path $publishDir 'adb') $required) -Force
}

# SDL, which reads the controllers of every maker (zlib licence, text beside it).
$sdl = Join-Path $root 'runtime\sdl'
New-Item -ItemType Directory -Path (Join-Path $publishDir 'sdl') -Force | Out-Null
foreach ($required in @('SDL3.dll', 'LICENSE.txt')) {
    if (-not (Test-Path (Join-Path $sdl $required))) { Fail "runtime\sdl\$required is missing (copy it from the SDL release for Windows x64)" }
    Copy-Item -LiteralPath (Join-Path $sdl $required) -Destination (Join-Path (Join-Path $publishDir 'sdl') $required) -Force
}

# The licence travels with the program.
foreach ($text in @('LICENSE', 'THIRD-PARTY.md')) { Copy-Item -LiteralPath (Join-Path $root $text) -Destination (Join-Path $publishDir ($text -replace '^LICENSE$', 'LICENSE.txt')) -Force }
Copy-Item -LiteralPath (Join-Path $root 'licenses') -Destination $publishDir -Recurse -Force

# No debug symbols in a release.
Get-ChildItem -LiteralPath $publishDir -Recurse -File -Filter '*.pdb' | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

# Checks on the staged tree, before it becomes dist.
$files = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File)
$pdbs = @($files | Where-Object { $_.Extension -ieq '.pdb' })
if ($pdbs.Count -gt 0) { Fail ('debug symbols are still present: ' + (($pdbs | ForEach-Object Name) -join ', ')) }
$banned = @($files | Where-Object { $_.Name -match '\.(pdb|ipdb|iobj|exp|lib)$' })
if ($banned.Count -gt 0) { Fail ('build leftovers are still present: ' + (($banned | ForEach-Object Name) -join ', ')) }

# The user name and local paths of this machine must not be inside any shipped file.
# The name is looked for as a path component, in UTF-8/ASCII and UTF-16 form; a short bare name would match random
# bytes in a large DLL and is therefore only searched for when it is long enough to mean something.
$user = $env:USERNAME
$profileDir = $env:USERPROFILE
$needles = New-Object System.Collections.Generic.List[string]
function Add-Needle([string]$text) {
    if ($text -and $text.Length -ge 3 -and -not $needles.Contains($text)) { $needles.Add($text) | Out-Null }
}
$roots = @($root, ($root -replace '\\', '/'), $profileDir, ($profileDir -replace '\\', '/'))
foreach ($r in $roots) {
    if ($r) {
        Add-Needle $r
        Add-Needle ($r + '\')
        Add-Needle ($r + '/')
    }
}
# The work folder of this checkout (.work) is inside the root and is covered by it. Explicitly include the artifact
# and temp folders in case a file records only those.
Add-Needle (Join-Path $root '.work')
Add-Needle ((Join-Path $root '.work') -replace '\\', '/')
if ($user) {
    Add-Needle ('\' + $user + '\')
    Add-Needle ('/' + $user + '/')
    if ($user.Length -ge 6) { Add-Needle $user }
}
$needleList = @($needles)
$latin = [System.Text.Encoding]::GetEncoding(28591)
# The same needles as they look when a UTF-16LE string is read as Latin-1.
$wideList = @($needleList | ForEach-Object { $latin.GetString([System.Text.Encoding]::Unicode.GetBytes($_)) })
$hits = New-Object System.Collections.Generic.List[string]
foreach ($f in $files) {
    $text = $latin.GetString([System.IO.File]::ReadAllBytes($f.FullName))
    for ($i = 0; $i -lt $needleList.Count; $i++) {
        if ($text.IndexOf($needleList[$i], [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $hits.Add(($f.FullName.Substring($publishDir.Length + 1) + ' -> ' + $needleList[$i])) | Out-Null
            break
        }
        if ($text.IndexOf($wideList[$i], [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $hits.Add(($f.FullName.Substring($publishDir.Length + 1) + ' -> ' + $needleList[$i] + ' (UTF-16)')) | Out-Null
            break
        }
    }
}
if ($hits.Count -gt 0) {
    Write-Host ''
    Write-Host "publish-windows: the output still holds the user name or a local path of this machine; nothing was published:" -ForegroundColor Red
    foreach ($h in ($hits | Select-Object -First 40)) { Write-Host ('  ' + $h) }
    exit 1
}

# Installer input: replace dist\win-x64 with the staged tree, then zip it.
if (Test-Path $outDir) { Remove-Item -LiteralPath $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
Copy-Item -Path (Join-Path $publishDir '*') -Destination $outDir -Recurse -Force
if (Test-Path $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($outDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
$zipInfo = Get-Item -LiteralPath $zipPath
$archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $entries = @($archive.Entries | Where-Object { $_.Name })
    if ($entries.Count -ne $files.Count) { Fail "the zip has $($entries.Count) files but the publish folder has $($files.Count)" }
} finally { $archive.Dispose() }
Remove-Item -LiteralPath $stageRoot -Recurse -Force

$bytes = ($files | Measure-Object -Property Length -Sum).Sum
$ffmpegBytes = ($files | Where-Object { $_.FullName.StartsWith((Join-Path $publishDir 'ffmpeg') + '\') } | Measure-Object -Property Length -Sum).Sum
Write-Host ("publish-windows: dist\win-x64: {0} files, {1:N1} MB (FFmpeg {2:N1} MB, vendor driver {3} files, PDB 0)" -f $files.Count, ($bytes / 1MB), ($ffmpegBytes / 1MB), $vddFiles.Count)
Write-Host ("publish-windows: dist\{0}: {1:N1} MB, {2} entries, checked {3} files for the user name and local paths" -f $zipInfo.Name, ($zipInfo.Length / 1MB), $entries.Count, $files.Count)
exit 0
