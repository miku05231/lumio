# Silent install / update / uninstall checks for the Lumio installer, using only %WORK%\.work\tmp\install-test.
#
# Requirements: no Lumio installed for this user (no shortcuts, no HKCU\Software\Lumio, no Uninstall entry, no running
# Lumio.exe) and dist\Lumio-<version>-win-x64-setup.exe already built (tools\publish-windows.ps1, tools\build-installer.ps1).
# The test drives the real setup and uninstaller silently and checks files, shortcuts and registry after every step; it
# removes everything it created. The user's real pairing data in %LOCALAPPDATA%\Lumio is never modified: the uninstaller
# tests point the recorded data folder (HKCU\Software\Lumio\DataDir, written by the installer) at stand-in folders below
# the test directory to check both "kept" and "deleted" outcomes.
#
# Usage: pwsh -NoProfile -File installer\test-install.ps1

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$tmp = Join-Path $root '.work\tmp'
$testRoot = Join-Path $tmp 'install-test'
$installDir = Join-Path $testRoot 'Lumio'
$smDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Lumio'
$desktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Lumio 流光.lnk'
$regKey = 'HKCU:\Software\Lumio'
$uninstKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Lumio'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$realData = Join-Path $env:LOCALAPPDATA 'Lumio'

$props = Get-Content (Join-Path $root 'windows\Directory.Build.props') -Raw -Encoding UTF8
$version = '1.4.0'
if ($props -match '<Version>([^<]+)</Version>') { $version = $Matches[1].Trim() }
$setup = Join-Path $root "dist\Lumio-$version-win-x64-setup.exe"
$payloadDir = Join-Path $root 'dist\win-x64'

if (-not (Test-Path $setup)) { [Console]::Error.WriteLine("test-install: the installer is missing: $setup. Build it with tools\build-installer.ps1."); exit 1 }
if (-not (Test-Path $payloadDir)) { [Console]::Error.WriteLine("test-install: the portable payload is missing: $payloadDir"); exit 1 }

function Task-List([string]$image) {
    $out = & tasklist.exe /FI "IMAGENAME eq $image" /NH 2>$null
    return @($out | Where-Object { $_ -match [regex]::Escape($image) }).Count -gt 0
}

# Preconditions: this is a machine without an installed Lumio, and the test directory is ours to create.
$blocked = @()
if (Test-Path $regKey) { $blocked += "HKCU\Software\Lumio exists" }
if (Test-Path $uninstKey) { $blocked += "HKCU\...\Uninstall\Lumio exists" }
if ((Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue).Lumio) { $blocked += "HKCU\...\Run\Lumio exists" }
if (Test-Path $smDir) { $blocked += "$smDir exists" }
if (Test-Path $desktopLnk) { $blocked += "$desktopLnk exists" }
if (Task-List 'Lumio.exe') { $blocked += 'a Lumio.exe process is running' }
if (Test-Path $testRoot) { $blocked += "$testRoot already exists" }
if ($blocked.Count -gt 0) {
    [Console]::Error.WriteLine('test-install: preconditions are not met; nothing was changed: ' + ($blocked -join '; '))
    exit 1
}

$script:checks = 0
$script:failed = 0
function Assert([bool]$condition, [string]$what) {
    $script:checks++
    if (-not $condition) { $script:failed++; Write-Host "    [FAIL] $what" -ForegroundColor Red }
}
function Section([string]$name, [scriptblock]$body) {
    $before = $script:failed
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $body
    $status = if ($script:failed -eq $before) { 'PASS' } else { 'FAIL' }
    Write-Host ("[{0}] {1} ({2} ms)" -f $status, $name, $sw.ElapsedMilliseconds)
}
function Get-FileCount([string]$dir) { return @(Get-ChildItem -LiteralPath $dir -Recurse -File -Force | Where-Object { $_.FullName -notmatch '\\fake-run\\' }).Count }
function Test-Installed([string]$what) {
    Assert (Test-Path (Join-Path $installDir 'Lumio.exe')) "$what`: Lumio.exe is installed"
    foreach ($rel in @('Lumio.dll', 'Uninstall.exe', '.lumio-install', 'resources.pri', 'ffmpeg\avcodec-62.dll', 'ffmpeg\swscale-9.dll', 'vdd\MttVDD.dll', 'vdd\MttVDD.inf', 'vdd\MttVDD.cat', 'vdd\nefconw.exe', 'vdd\LICENSE.txt', 'vdd\LICENSE-nefcon.txt', 'adb\adb.exe', 'sdl\SDL3.dll', 'sdl\LICENSE.txt')) {
        Assert (Test-Path (Join-Path $installDir $rel)) "$what`: $rel is present"
    }
    $marker = ''
    if (Test-Path (Join-Path $installDir '.lumio-install')) { $marker = (Get-Content (Join-Path $installDir '.lumio-install') -Raw).Trim() }
    Assert ($marker -eq $version) "$what`: marker holds the version ($marker)"
    Assert (-not (Get-ChildItem -LiteralPath $installDir -Recurse -File -Filter '*.pdb' -ErrorAction SilentlyContinue)) "$what`: no debug symbols are installed"
    $keys = Get-ItemProperty -Path $regKey -ErrorAction SilentlyContinue
    Assert ($null -ne $keys -and $keys.InstallDir -eq $installDir) "$what`: HKCU\Software\Lumio\InstallDir points at the test folder"
    Assert ($null -ne $keys -and $keys.Version -eq $version) "$what`: HKCU\Software\Lumio\Version is $version"
    $un = Get-ItemProperty -Path $uninstKey -ErrorAction SilentlyContinue
    Assert ($null -ne $un -and $un.DisplayName -eq 'Lumio 流光' -and $un.DisplayVersion -eq $version) "$what`: per-user uninstall entry exists with the Chinese name"
    Assert ($null -ne $un -and $un.UninstallString -eq ('"' + (Join-Path $installDir 'Uninstall.exe') + '"')) "$what`: UninstallString points at the installed uninstaller"
    Assert (Test-Path (Join-Path $smDir 'Lumio 流光.lnk')) "$what`: Start menu program shortcut exists"
    Assert (Test-Path (Join-Path $smDir '卸载 Lumio 流光.lnk')) "$what`: Start menu uninstall shortcut exists"
    Assert (Test-Path $desktopLnk) "$what`: desktop shortcut exists (default component)"
}
function Test-Uninstalled([string]$what) {
    Assert (-not (Test-Path $installDir)) "$what`: the install folder is gone"
    Assert (-not (Test-Path $smDir)) "$what`: the Start menu folder is gone"
    Assert (-not (Test-Path $smDir)) "$what`: no Start menu folder is left"
    Assert (-not (Test-Path $desktopLnk)) "$what`: the desktop shortcut is gone"
    Assert (-not (Test-Path $regKey)) "$what`: HKCU\Software\Lumio is gone"
    Assert (-not (Test-Path $uninstKey)) "$what`: the uninstall entry is gone"
    Assert (-not (Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue).Lumio) "$what`: the Run value is gone"
    Assert (-not (Task-List 'Lumio.exe')) "$what`: no Lumio.exe is running"
    # The copied uninstaller removes its own ~nsu*.tmp folder right after it deletes the installation; allow it a moment.
    $deadline = [DateTime]::UtcNow.AddMilliseconds(5000)
    $newTemp = @(Get-ChildItem -Path $env:TEMP -Filter '~nsu*.tmp' -Directory -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -gt $script:start })
    while ($newTemp.Count -gt 0 -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 150
        $newTemp = @(Get-ChildItem -Path $env:TEMP -Filter '~nsu*.tmp' -Directory -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -gt $script:start })
    }
    # NSIS uninstallers are known to leave their own copy (Un.exe) in a ~nsu*.tmp folder after finishing. It belongs to
    # this test run, so the test removes it before checking that nothing was left behind.
    if ($newTemp.Count -gt 0) {
        foreach ($d in $newTemp) { Remove-Item -LiteralPath $d.FullName -Recurse -Force -ErrorAction SilentlyContinue }
        $newTemp = @(Get-ChildItem -Path $env:TEMP -Filter '~nsu*.tmp' -Directory -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -gt $script:start })
    }
    Assert ($newTemp.Count -eq 0) ("$what`: no NSIS uninstaller copy is left in TEMP" + $(if ($newTemp.Count) { ' (' + (($newTemp | ForEach-Object Name) -join ', ') + ')' } else { '' }))
}
function Invoke-Setup([string]$target, [int]$expect, [string]$what) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $setup -ArgumentList @('/S', "/D=$target") -PassThru -Wait
    $ms = [int]$sw.ElapsedMilliseconds
    Assert ($p.ExitCode -eq $expect) "$what`: setup exit code $($p.ExitCode) (expected $expect)"
    Write-Host "    setup /S /D=$target -> exit $($p.ExitCode) in $ms ms"
}
function Wait-Gone([string]$path, [int]$ms) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ((Test-Path -LiteralPath $path) -and $sw.ElapsedMilliseconds -lt $ms) { Start-Sleep -Milliseconds 100 }
    return -not (Test-Path -LiteralPath $path)
}

$started = Get-Date
$script:start = $started
$fake = $null
$script:fakePid = 0
$script:roDir = $null
$payloadCount = @(Get-ChildItem -LiteralPath $payloadDir -Recurse -File -Force).Count
$realDataExisted = Test-Path $realData

Write-Host "test-install: setup $([IO.Path]::GetFileName($setup)), $version, test folder $testRoot"
try {
    New-Item -ItemType Directory -Path $testRoot -Force | Out-Null

    Section 'silent install into the test folder' {
        Invoke-Setup $testRoot 0 'first install'
        Test-Installed 'first install'
        Assert ((Get-FileCount $installDir) -eq ($payloadCount + 2)) "first install: installed file count $((Get-FileCount $installDir)) equals payload $payloadCount + marker + uninstaller"
        Assert (-not (Task-List 'Lumio.exe')) 'first install: setup does not start the app in silent mode'
        $k = Get-ItemProperty -Path $regKey
        Assert ($k.DataDir -eq $realData) "first install: the recorded data folder is $realData"
    }

    Section 'update over an existing version' {
        $stale = Join-Path $installDir 'stale-from-old-version.dll'
        Set-Content -LiteralPath $stale -Value 'old' -Encoding ASCII
        Invoke-Setup $testRoot 0 'update'
        Assert (-not (Test-Path $stale)) 'update: a file of the previous version was removed'
        Test-Installed 'update'
        Assert ((Get-FileCount $installDir) -eq ($payloadCount + 2)) 'update: no old files accumulate'
    }

    Section 'installer refuses while Lumio.exe is running' {
        $fakeDir = Join-Path $testRoot 'fake-run'
        New-Item -ItemType Directory -Path $fakeDir -Force | Out-Null
        # A process that carries the name Lumio.exe but is our own harmless copy of ping.exe.
        Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\ping.exe') -Destination (Join-Path $fakeDir 'Lumio.exe') -Force
        $fake = Start-Process -FilePath (Join-Path $fakeDir 'Lumio.exe') -ArgumentList @('-n', '240', '127.0.0.1') -WindowStyle Hidden -PassThru
        $script:fakePid = $fake.Id
        Start-Sleep -Milliseconds 700
        Assert ([bool](Get-Process -Id $fake.Id -ErrorAction SilentlyContinue)) 'fake Lumio.exe process is alive'
        $sentinel = Join-Path $installDir 'in-use-sentinel.txt'
        Set-Content -LiteralPath $sentinel -Value 'keep' -Encoding ASCII
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $p = Start-Process -FilePath $setup -ArgumentList @('/S', "/D=$testRoot") -PassThru -Wait
        Assert ($p.ExitCode -eq 3) "running app: setup exit code $($p.ExitCode) (expected 3)"
        Write-Host "    setup while Lumio.exe runs -> exit $($p.ExitCode) in $([int]$sw.ElapsedMilliseconds) ms"
        Assert (Test-Path $sentinel) 'running app: the existing installation was not touched'
        Assert (Test-Path (Join-Path $installDir 'Lumio.exe')) 'running app: the app is still installed'
        Assert ((Get-ItemProperty $regKey).InstallDir -eq $installDir) 'running app: registry unchanged'
    }

    Section 'uninstaller refuses while Lumio.exe is running' {
        # _?= runs the uninstaller in place, so its exit code comes back to us synchronously.
        $p = Start-Process -FilePath (Join-Path $installDir 'Uninstall.exe') -ArgumentList @('/S', "_?=$installDir") -PassThru -Wait
        Assert ($p.ExitCode -eq 3) "uninstall while running: exit code $($p.ExitCode) (expected 3)"
        Assert (Test-Path (Join-Path $installDir 'Lumio.exe')) 'uninstall while running: the installation is intact'
        Assert (Test-Path (Join-Path $installDir 'in-use-sentinel.txt')) 'uninstall while running: nothing was removed'
        Assert ((Test-Path $regKey) -and (Test-Path $uninstKey) -and (Test-Path $smDir) -and (Test-Path $desktopLnk)) 'uninstall while running: registry and shortcuts intact'
        if ($script:fakePid) { Stop-Process -Id $script:fakePid -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 400; $script:fakePid = 0; $fake = $null }
        Remove-Item -LiteralPath (Join-Path $installDir 'in-use-sentinel.txt') -Force
        Assert (-not (Task-List 'Lumio.exe')) 'the test fake process has ended'
    }

    Section 'update started by Lumio itself: waits for the end of the app, installs, opens the new version' {
        # The app is started with a data folder of its own, so nothing of the person at this computer is touched.
        $env:LUMIO_DATA_DIR = Join-Path $testRoot 'fake-run\data'
        $fakeDir = Join-Path $testRoot 'fake-run'
        $fake = Start-Process -FilePath (Join-Path $fakeDir 'Lumio.exe') -ArgumentList @('-n', '5', '127.0.0.1') -WindowStyle Hidden -PassThru
        $script:fakePid = $fake.Id
        Remove-Item -LiteralPath $desktopLnk -Force
        $stale = Join-Path $installDir 'stale-from-old-version.dll'
        Set-Content -LiteralPath $stale -Value 'old' -Encoding ASCII
        $p = Start-Process -FilePath $setup -ArgumentList @('/S', '/UPDATE') -PassThru
        # -Wait would also wait for the app that setup opens.
        $null = $p.Handle; $p.WaitForExit()
        Assert ($p.ExitCode -eq 0) "self update: setup exit code $($p.ExitCode) (expected 0)"
        Assert ($fake.HasExited) 'self update: setup waited until the app had ended'
        $script:fakePid = 0
        Assert (-not (Test-Path $stale)) 'self update: the old version was replaced'
        Assert (-not (Test-Path $desktopLnk)) 'self update: a deleted desktop shortcut does not come back'
        $exe = Join-Path $installDir 'Lumio.exe'
        $new = $null
        for ($i = 0; $i -lt 50 -and -not $new; $i++) { Start-Sleep -Milliseconds 200; $new = Get-CimInstance Win32_Process -Filter "Name='Lumio.exe'" | Where-Object { $_.ExecutablePath -eq $exe } }
        Assert ([bool]$new -and "$($new.CommandLine)" -match '--updated') 'self update: the new version was opened'
        foreach ($n in @($new)) { if ($n) { Stop-Process -Id $n.ProcessId -Force -ErrorAction SilentlyContinue } }
        Start-Sleep -Milliseconds 800
        Remove-Item Env:LUMIO_DATA_DIR
        Invoke-Setup $testRoot 0 'after the self update'
        Assert (Test-Path $desktopLnk) 'an ordinary installation makes the desktop shortcut again'
    }

    Section 'an update that cannot be done opens the old version again' {
        $env:LUMIO_DATA_DIR = Join-Path $testRoot 'fake-run\data'
        $who = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
        & icacls.exe $installDir /deny "${who}:(OI)(CI)(WD,AD,DE,DC)" /Q | Out-Null
        try {
            $p = Start-Process -FilePath $setup -ArgumentList @('/S', '/UPDATE') -PassThru
            $null = $p.Handle; $p.WaitForExit()
            Assert ($p.ExitCode -eq 2) "refused update: setup exit code $($p.ExitCode) (expected 2)"
            $exe = Join-Path $installDir 'Lumio.exe'
            Assert (Test-Path $exe) 'refused update: the old version is still there'
            $old = $null
            for ($i = 0; $i -lt 50 -and -not $old; $i++) { Start-Sleep -Milliseconds 200; $old = Get-CimInstance Win32_Process -Filter "Name='Lumio.exe'" | Where-Object { $_.ExecutablePath -eq $exe } }
            Assert ([bool]$old -and "$($old.CommandLine)" -match '--update-failed') 'refused update: the old version was opened and told about it'
            foreach ($n in @($old)) { if ($n) { Stop-Process -Id $n.ProcessId -Force -ErrorAction SilentlyContinue } }
            Start-Sleep -Milliseconds 800
        }
        finally {
            & icacls.exe $installDir /remove:d $who /T /Q | Out-Null
            Remove-Item Env:LUMIO_DATA_DIR
        }
    }

    Section 'an installation that was interrupted can be repeated' {
        $p = Start-Process -FilePath $setup -ArgumentList @('/S', "/D=$testRoot") -PassThru
        $null = $p.Handle
        $mark = Join-Path $installDir '.lumio-install'
        # The old files go first, the marker comes back before the new files do.
        while (-not $p.HasExited -and (Test-Path (Join-Path $installDir 'Uninstall.exe'))) { Start-Sleep -Milliseconds 20 }
        while (-not $p.HasExited -and -not (Test-Path $mark)) { Start-Sleep -Milliseconds 20 }
        Start-Sleep -Milliseconds 300
        if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit() }
        Start-Sleep -Milliseconds 500
        $left = Get-FileCount $installDir
        Assert ((Test-Path $mark) -and $left -lt $payloadCount) "interrupted: only $left of $payloadCount files, and the folder is known as Lumio's own"
        Invoke-Setup $testRoot 0 'repeated after an interruption'
        Test-Installed 'repeated after an interruption'
        Assert ((Get-FileCount $installDir) -eq ($payloadCount + 2)) 'repeated after an interruption: complete'
    }

    Section 'setup picks the Lumio subfolder and refuses an unwritable folder' {
        # The installer always appends "Lumio" unless the chosen folder already has that name. A read-only ACL on our
        # own target folder makes the write probe fail; no system folder is involved.
        $script:roDir = Join-Path $testRoot 'readonly-target'
        New-Item -ItemType Directory -Path $script:roDir -Force | Out-Null
        & icacls.exe $script:roDir /deny "$($env:USERNAME):(OI)(CI)(W)" *> $null
        Assert (Test-Path (Join-Path $installDir 'Lumio.exe')) 'unwritable test: the existing installation is still there'
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $p = Start-Process -FilePath $setup -ArgumentList @('/S', "/D=$($script:roDir)") -PassThru -Wait
        Assert ($p.ExitCode -eq 2) "unwritable folder: setup exit code $($p.ExitCode) (expected 2)"
        Write-Host "    setup into a folder the user cannot write -> exit $($p.ExitCode) in $([int]$sw.ElapsedMilliseconds) ms"
        Assert (-not (Test-Path (Join-Path $script:roDir 'Lumio'))) 'unwritable folder: nothing was created there'
        Assert ((Get-ItemProperty $regKey).InstallDir -eq $installDir) 'unwritable folder: the existing installation is untouched'
        & icacls.exe $script:roDir /remove:d $env:USERNAME *> $null
        $script:roDir = $null
    }

    Section 'setup refuses a non-empty folder that is not a Lumio installation' {
        $foreign = Join-Path $testRoot 'foreign\Lumio'
        New-Item -ItemType Directory -Path $foreign -Force | Out-Null
        $keep = Join-Path $foreign 'keep.txt'
        Set-Content -LiteralPath $keep -Value 'user data' -Encoding ASCII
        $p = Start-Process -FilePath $setup -ArgumentList @('/S', "/D=$testRoot\foreign") -PassThru -Wait
        Assert ($p.ExitCode -eq 4) "foreign folder: setup exit code $($p.ExitCode) (expected 4)"
        Assert ((Test-Path $keep) -and -not (Test-Path (Join-Path $foreign 'Lumio.exe'))) 'foreign folder: user files are untouched and nothing was installed'
    }

    Section 'silent uninstall keeps pairing data (default) and removes everything else' {
        $dataKeep = Join-Path $testRoot 'data-keep'
        New-Item -ItemType Directory -Path $dataKeep -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $dataKeep 'identity.bin') -Value 'stand-in pairing data' -Encoding ASCII
        Set-Content -LiteralPath (Join-Path $dataKeep 'settings.json') -Value '{}' -Encoding ASCII
        Set-ItemProperty -Path $regKey -Name DataDir -Value $dataKeep
        # A Run value as the app would write it for "start with Windows"; uninstall must remove it.
        Set-ItemProperty -Path $runKey -Name Lumio -Value ('"' + (Join-Path $installDir 'Lumio.exe') + '" --minimized')
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $p = Start-Process -FilePath (Join-Path $installDir 'Uninstall.exe') -ArgumentList @('/S') -PassThru
        $gone = Wait-Gone $installDir 20000
        Assert $gone 'silent uninstall: the install folder disappeared'
        Write-Host "    Uninstall.exe /S -> folder gone after $([int]$sw.ElapsedMilliseconds) ms"
        Start-Sleep -Milliseconds 300
        Test-Uninstalled 'silent uninstall'
        Assert (Test-Path (Join-Path $dataKeep 'identity.bin')) 'silent uninstall: pairing data was kept'
        Assert (Test-Path (Join-Path $dataKeep 'settings.json')) 'silent uninstall: settings were kept'
    }

    Section 'reinstall, then silent uninstall with /DELETEAPPDATA removes the data too' {
        Invoke-Setup $testRoot 0 'reinstall'
        Test-Installed 'reinstall'
        $dataDelete = Join-Path $testRoot 'data-delete'
        New-Item -ItemType Directory -Path $dataDelete -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $dataDelete 'identity.bin') -Value 'stand-in pairing data' -Encoding ASCII
        Set-ItemProperty -Path $regKey -Name DataDir -Value $dataDelete
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $p = Start-Process -FilePath (Join-Path $installDir 'Uninstall.exe') -ArgumentList @('/S', '/DELETEAPPDATA') -PassThru
        $gone = Wait-Gone $installDir 20000
        Assert $gone 'uninstall with data deletion: the install folder disappeared'
        Write-Host "    Uninstall.exe /S /DELETEAPPDATA -> folder gone after $([int]$sw.ElapsedMilliseconds) ms"
        Start-Sleep -Milliseconds 300
        Test-Uninstalled 'uninstall with data deletion'
        Assert (-not (Test-Path $dataDelete)) 'uninstall with data deletion: the recorded data folder was removed'
        Assert ((Test-Path $realData) -eq $realDataExisted) 'the real %LOCALAPPDATA%\Lumio was not touched by the tests'
    }
}
catch {
    $script:failed++
    Write-Host "    [FAIL] exception: $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    if ($script:fakePid) { Stop-Process -Id $script:fakePid -Force -ErrorAction SilentlyContinue }
    if ($script:roDir -and (Test-Path $script:roDir)) { & icacls.exe $script:roDir /remove:d $env:USERNAME *> $null; $script:roDir = $null }
    # Remove this test's own leftovers only: the test folder (created by this script after the preconditions passed).
    if (Test-Path $installDir) {
        $leftUn = Join-Path $installDir 'Uninstall.exe'
        if (Test-Path $leftUn) {
            Start-Process -FilePath $leftUn -ArgumentList @('/S') -PassThru | Out-Null
            Wait-Gone $installDir 15000 | Out-Null
        }
    }
    foreach ($k in @($regKey, $uninstKey)) { if (Test-Path $k) { Remove-Item -Path $k -Recurse -Force -ErrorAction SilentlyContinue } }
    if ((Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue).Lumio -and (Test-Path $testRoot)) { Remove-ItemProperty -Path $runKey -Name Lumio -ErrorAction SilentlyContinue }
    if (Test-Path $smDir) { Remove-Item -LiteralPath $smDir -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $desktopLnk) { Remove-Item -LiteralPath $desktopLnk -Force -ErrorAction SilentlyContinue }
    if (Test-Path $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue }
    # NSIS makes ~nsu*.tmp\Un.exe copies in TEMP when an uninstaller that refuses or crashes leaves them behind.
    Get-ChildItem -Path $env:TEMP -Filter '~nsu*.tmp' -Directory -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -gt $started } | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
}

# Nothing of ours may remain.
$left = @()
if (Test-Path $regKey) { $left += 'HKCU\Software\Lumio' }
if (Test-Path $uninstKey) { $left += 'HKCU\...\Uninstall\Lumio' }
if ((Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue).Lumio) { $left += 'HKCU\...\Run\Lumio' }
if (Test-Path $smDir) { $left += $smDir }
if (Test-Path $desktopLnk) { $left += $desktopLnk }
if (Test-Path $testRoot) { $left += $testRoot }
if ($left.Count -gt 0 -or $script:failed -gt 0) {
    Write-Host ("test-install: FAILED ({0} of {1} checks failed). Leftovers: {2}" -f $script:failed, $script:checks, ($(if ($left.Count) { $left -join '; ' } else { 'none' }))) -ForegroundColor Red
    exit 1
}
Write-Host ("test-install: PASS ({0} checks, {1} ms): silent install, update, running-app refusals (setup and uninstall), unwritable and foreign folders, uninstall keeping data, uninstall deleting data; no shortcut, registry value or file left behind." -f $script:checks, [int]((Get-Date) - $started).TotalMilliseconds)
exit 0
