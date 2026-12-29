<#
    Builds the Windows gallery: design/screens/windows/<state>-<theme>.png at 1080x720 for every
    state in both themes, plus devices, settings and session-dock at 880x600 and 1600x1000.
    Each picture is of the app's own window only (--shot / --state of the Windows app), taken at
    the requested effective size. The app is built first if tools/build.cmd has not produced it yet.

    Usage:  pwsh tools/shots-windows.ps1                (all 40 pictures)
            pwsh tools/shots-windows.ps1 -OnlyThemes dark
            pwsh tools/shots-windows.ps1 -OnlyStates files,settings -OnlySizes 1080x720
#>
[CmdletBinding()]
param(
    [string]$OutDir,
    [string[]]$OnlyStates = @(),
    [string[]]$OnlyThemes = @('light', 'dark'),
    [string[]]$OnlySizes = @('1080x720', '880x600', '1600x1000'),
    [int]$TimeoutSeconds = 13,
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
# pwsh -File passes "files,settings" as one string, so split the list parameters here too.
$OnlyStates = @($OnlyStates | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$OnlyThemes = @($OnlyThemes | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$OnlySizes = @($OnlySizes | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $OutDir) { $OutDir = Join-Path $Root 'design\screens\windows' }
$Exe = Join-Path $Root '.work\art\app\bin\Lumio.App\release_win-x64\Lumio.exe'
if (-not $NoBuild) {
    & cmd /c "`"$Root\tools\build.cmd`" Lumio.App app" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }
}
if (-not (Test-Path $Exe)) { throw "Lumio.exe not found at $Exe; run tools\build.cmd Lumio.App app first" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$work = Join-Path $Root '.work\tmp'
New-Item -ItemType Directory -Force -Path $work | Out-Null
$env:LUMIO_DATA_DIR = Join-Path $work 'lumio-app-state'

$states = 'devices', 'devices-empty', 'pairing-host', 'files', 'files-empty', 'settings',
          'session-pairing', 'session', 'session-dock', 'session-quality', 'session-shortcuts',
          'session-stats', 'session-reconnecting', 'session-ended'
$wide = 'devices', 'settings', 'session-dock'

Add-Type -AssemblyName System.Drawing
$made = 0
$failed = 0
$clock = [Diagnostics.Stopwatch]::StartNew()
foreach ($theme in $OnlyThemes) {
    foreach ($state in $states) {
        if ($OnlyStates.Count -gt 0 -and $OnlyStates -notcontains $state) { continue }
        foreach ($size in $OnlySizes) {
            if ($size -eq '1080x720') {
                $name = "$state-$theme.png"
            } elseif ($wide -contains $state) {
                $name = "$state-$theme-$size.png"
            } else { continue }
            $dest = Join-Path $OutDir $name
            if (Test-Path $dest) { Remove-Item $dest -Force }
            $stdout = Join-Path $work 'shot-out.txt'
            $stderr = Join-Path $work 'shot-err.txt'
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $p = Start-Process -FilePath $Exe -ArgumentList '--demo', '--shot', $dest, '--state', $state, '--theme', $theme, '--size', $size -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
            if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
                try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
                Write-Host ("FAIL {0}  timeout after {1} s (process {2} stopped)" -f $name, $TimeoutSeconds, $p.Id)
                $failed++
                continue
            }
            $sw.Stop()
            $ok = $false
            $dims = 'missing'
            if ($p.ExitCode -eq 0 -and (Test-Path $dest)) {
                try {
                    $img = [System.Drawing.Image]::FromFile($dest)
                    $dims = "$($img.Width)x$($img.Height)"
                    $img.Dispose()
                    $ok = ($dims -eq $size)
                } catch { $dims = 'unreadable' }
            }
            if ($ok) {
                $made++
                Write-Host ("ok   {0,-36} {1,5} ms  {2}" -f $name, $sw.ElapsedMilliseconds, $dims)
            } else {
                $failed++
                Write-Host ("FAIL {0}  exit {1}  {2}" -f $name, $p.ExitCode, $dims)
                if (Test-Path $stderr) { Get-Content $stderr -TotalCount 6 | ForEach-Object { Write-Host "     $_" } }
            }
        }
    }
}
$clock.Stop()
Write-Host ("{0} pictures written, {1} failed, {2:0.0} s total -> {3}" -f $made, $failed, $clock.Elapsed.TotalSeconds, $OutDir)
if ($failed -gt 0) { exit 1 }
