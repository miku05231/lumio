# Tests the phone app in an Android emulator, so that nobody has to lend a phone.
#   . tools\emulator.ps1            only the helpers
#   tools\emulator.ps1 test         starts the emulator when needed, installs the newest release build, runs every check (about 4 minutes)
#   tools\emulator.ps1 test -Only pad,pair,text,session
#   tools\emulator.ps1 stop         switches the emulator off
# It has no window and takes neither mouse nor keyboard. No other Lumio may listen on this computer meanwhile.
# The other side is Lumio.Link: as a host it only counts input, it never injects any.
param([string]$Do = '', [string[]]$Only = @('pad', 'pair', 'text', 'session'))

$EMU = if ($env:LUMIO_EMULATOR) { $env:LUMIO_EMULATOR } else { 'E:\AndroidEmulator' }
$SERIAL = 'emulator-5580'
$ADB = "$EMU\sdk\platform-tools\adb.exe"
$HERE = Split-Path $PSScriptRoot
$SHOTS = "$HERE\.work\tmp\emu"
$LINK = "$HERE\.work\art\link\bin\Lumio.Link\release_win-x64\Lumio.Link.exe"
$APK = "$HERE\android\app\build\outputs\apk\release\app-release.apk"
$SERVICE = 'app.lumio.cast/app.lumio.cast.service.LumioAccessibilityService'
New-Item -ItemType Directory -Force $SHOTS | Out-Null

function A { & $ADB -s $SERIAL @args 2>&1 | ForEach-Object { "$_" } }
function Sh([string]$c) { (& $ADB -s $SERIAL shell $c 2>&1 | ForEach-Object { "$_" }) -join "`n" }

function Start-Emulator {
  if ((& $ADB devices) -match $SERIAL) { return }
  $env:ANDROID_SDK_ROOT = $env:ANDROID_HOME = "$EMU\sdk"; $env:ANDROID_AVD_HOME = "$EMU\avd"; $env:ANDROID_EMULATOR_HOME = "$EMU\home"
  $null = Start-Process "$EMU\sdk\emulator\emulator.exe" '-avd lumio37 -no-window -no-audio -no-boot-anim -no-snapshot -gpu host -port 5580 -no-metrics' -WindowStyle Hidden -RedirectStandardOutput "$EMU\emulator.log" -RedirectStandardError "$EMU\emulator-errors.log"
  $end = (Get-Date).AddSeconds(150)
  do { Start-Sleep 3; $up = Sh 'getprop sys.boot_completed' } while ($up.Trim() -ne '1' -and (Get-Date) -lt $end)
  if ($up.Trim() -ne '1') { throw 'the emulator did not start' }
}

# What is on the screen. Reading it interrupts accessibility services for a moment.
function Dump {
  $x = Sh 'uiautomator dump /data/local/tmp/ui.xml >/dev/null 2>&1; cat /data/local/tmp/ui.xml'
  [regex]::Matches($x, '<node [^>]*>') | ForEach-Object {
    $n = $_.Value
    $g = { param($k) [Net.WebUtility]::HtmlDecode([regex]::Match($n, "\b$k=`"([^`"]*)`"").Groups[1].Value) }
    $b = [regex]::Match($n, 'bounds="\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]"')
    [pscustomobject]@{
      Text = & $g 'text'; Desc = & $g 'content-desc'; Class = (& $g 'class') -replace '.*\.', ''; Focused = (& $g 'focused') -eq 'true'
      X = ([int]$b.Groups[1].Value + [int]$b.Groups[3].Value) / 2; Y = ([int]$b.Groups[2].Value + [int]$b.Groups[4].Value) / 2
    }
  }
}
function Seen { Dump | Where-Object { $_.Text -or $_.Desc } | ForEach-Object { "$($_.Class) [$($_.Text)|$($_.Desc)] $([int]$_.X),$([int]$_.Y)" } }
function Tap([string]$name, [int]$wait = 8) {
  $end = (Get-Date).AddSeconds($wait)
  do {
    $n = Dump | Where-Object { $_.Text -like $name -or $_.Desc -like $name } | Select-Object -Last 1
    if ($n) { $null = Sh "input tap $([int]$n.X) $([int]$n.Y)"; return "tapped $name" }
    Start-Sleep -Milliseconds 400
  } while ((Get-Date) -lt $end)
  "NOT FOUND $name"
}
function Shot([string]$n) { $null = Sh 'screencap -p /data/local/tmp/s.png'; $null = A pull /data/local/tmp/s.png "$SHOTS\$n.png"; "$SHOTS\$n.png" }

# How many colours the middle of the screen has, where an upright phone shows a wide picture. An empty stage has a handful: the black and the pointer.
# Everything else here only knows that frames arrive; whether anybody can see them, only the pixels tell.
function Colours([string]$png) {
  Add-Type -AssemblyName System.Drawing
  $b = [System.Drawing.Bitmap]::new($png); $seen = [System.Collections.Generic.HashSet[int]]::new()
  try {
    $tall = $b.Width * 9 / 16; $top = ($b.Height - $tall) / 2
    foreach ($i in 0..59) { foreach ($j in 1..32) { $null = $seen.Add($b.GetPixel([int]($b.Width * (0.2 + 0.79 * $i / 60)), [int]($top + $tall * $j / 34)).ToArgb()) } }
  } finally { $b.Dispose() }
  $seen.Count
}

# The computer hosts. The emulator sits behind its own small network and hears no broadcasts, so the host tells it directly;
# there the host seems to be 10.0.2.2, the emulator's name for this computer.
function Start-Host([int]$seconds = 120) {
  $script:HOSTLOG = "$SHOTS\host.txt"
  $null = A emu redir del udp:57830; $null = A emu redir add udp:57830:47830
  $script:LINKP = Start-Process $LINK "host --allow 127.0.0.1 --seconds $seconds --name Test-PC --tell 127.0.0.1:57830 --motion" -PassThru -WindowStyle Hidden -RedirectStandardOutput $HOSTLOG
}
function HostLines([int]$skip = 0) { @(Get-Content $HOSTLOG -Encoding utf8 | Select-Object -Skip $skip) }

# The emulator casts: the test viewer on this computer reaches it at 127.0.0.1.
function Start-View([string]$more = '--seconds 6', [string]$who = 'view') {
  foreach ($r in 'tcp:47831', 'udp:47832') { $null = A emu redir del $r; $null = A emu redir add "$($r):$($r.Split(':')[1])" }
  $script:VIEWLOG = "$SHOTS\view.txt"
  $script:LINKP = Start-Process $LINK "view 127.0.0.1 --no-window --no-audio --size 1080x2400 --data $who $more" -PassThru -WindowStyle Hidden -RedirectStandardOutput $VIEWLOG
}
function ViewLines { @(Get-Content $VIEWLOG -Encoding utf8 | ForEach-Object { $_.Substring(0, [Math]::Min(260, $_.Length)) }) }
function Stop-Link { if ($LINKP -and -not $LINKP.HasExited) { Stop-Process -Id $LINKP.Id; Start-Sleep -Milliseconds 500 } }

# The system forgets the accessibility service, a little later, whenever the app is stopped by force or installed.
function Enable-Service {
  $end = (Get-Date).AddSeconds(12)
  do {
    $null = Sh "settings put secure enabled_accessibility_services $SERVICE; settings put secure accessibility_enabled 1"
    Start-Sleep -Milliseconds 1500
    $on = (Sh 'settings get secure enabled_accessibility_services; dumpsys accessibility | grep "Bound services"') -match '(?s)LumioAccessibilityService.*Bound services:\{Service'
  } while (-not $on -and (Get-Date) -lt $end)
  if (-not $on) { throw 'the accessibility service does not start' }
}
function Restart-App { Stop-Link; $null = Sh 'cmd statusbar collapse; am force-stop app.lumio.cast; am force-stop com.google.android.contacts'; Start-Sleep 1 }
function Start-Cast {
  $null = Sh 'am start -n app.lumio.cast/.MainActivity'; Start-Sleep 2
  $r = @((Tap '投屏'), (Tap '开始投屏'), (Tap 'Share screen')) -match 'NOT FOUND'
  if ($r) { throw "cast: $r" }
  Start-Sleep 1
}

# Taps that end the moment they begin: none may be lost, and each must last long enough for a game to see it.
function Test-Pad {
  Restart-App; Start-Host 120
  try {
    $null = Sh 'am start -n app.lumio.cast/.MainActivity'; Start-Sleep 5
    $r = @((Tap '*Test-PC*' 12)); Start-Sleep 4; $r += Tap '流光标志'; Start-Sleep 1; $r += Tap '游戏手柄'; Start-Sleep 2
    if ($r -match 'NOT FOUND') { return "FAIL pad: $($r -match 'NOT FOUND')" }
    $a = @{}; Dump | Where-Object Text | ForEach-Object { $a[$_.Text] = $_ }
    # The cross has no text; in the layout for upright phones its centre is here.
    $c = @(@('up', 432, 1840, '0x0001'), @('down', 432, 2000, '0x0002'), @('left', 352, 1920, '0x0004'), @('right', 512, 1920, '0x0008'),
      @('LT', $a['LT'].X, $a['LT'].Y, 'LT 2[45]\d'), @('RT', $a['RT'].X, $a['RT'].Y, 'RT 2[45]\d'), @('A', $a['A'].X, $a['A'].Y, '0x1000'), @('LB', $a['LB'].X, $a['LB'].Y, '0x0100'))
    foreach ($t in $c) {
      $n = (HostLines).Count
      $null = Sh ("input tap $([int]$t[1]) $([int]$t[2]); sleep 0.07;" * 10); Start-Sleep -Milliseconds 300
      $l = @(HostLines $n | Select-String 'input pad' | ForEach-Object Line)
      $down = @($l | Where-Object { $_ -match $t[3] }).Count; $up = @($l | Where-Object { $_ -match 'buttons 0x0000 LT 0 RT 0' }).Count
      # The network moves single times by a few hundredths; the middle one shows whether presses are held.
      $held = @($l | ForEach-Object { if ($_ -match 'buttons 0x0000 LT 0 RT 0 .*after ([\d.]+) s') { [double]$Matches[1] } } | Sort-Object)
      $middle = if ($held.Count) { $held[[int][Math]::Floor($held.Count / 2)] } else { 0 }
      "$(if ($down -eq 10 -and $up -eq 10 -and $middle -ge 0.03) { 'ok  ' } else { 'FAIL' }) pad $($t[0]): $down of 10 taps arrived, $up ended, held for $middle s"
    }
  } finally { Stop-Link }
}

# A computer that was never here before asks while the app shows its cast page, and once more while it is out of sight.
function Test-Pair {
  Restart-App; Start-Cast
  try {
    $who = 'new-' + [guid]::NewGuid().ToString('N').Substring(0, 6)
    Start-View '--seconds 3' $who; Start-Sleep 3
    if ((Seen) -match '想连接') { 'ok   pair: the question shows on the cast page' } else { "FAIL pair: no question on the cast page, $(Shot 'pair-page')" }
    $null = Tap '拒绝' 4; Start-Sleep 1; Stop-Link
    $null = Sh 'input keyevent KEYCODE_HOME'; Start-Sleep 1; Start-View '--seconds 3' $who; Start-Sleep 3
    $null = Sh 'cmd statusbar expand-notifications'; Start-Sleep 1
    if ((Tap '*想连接这台手机*' 5) -match 'NOT FOUND') { return "FAIL pair: no readable notification, $(Shot 'pair-shade')" }
    Start-Sleep 1; $r = Tap '允许' 5; Start-Sleep 3
    if ($r -notmatch 'NOT FOUND' -and (ViewLines) -match 'phase Streaming') { 'ok   pair: allowed from the notification, the picture follows' } else { "FAIL pair: $r, $((ViewLines | Select-String phase) -join ' | ')" }
  } finally { Stop-Link; Remove-Item -Recurse -Force -Confirm:$false "$(Split-Path $LINK)\data-$who" -ErrorAction SilentlyContinue }
}

# Text from this computer into a field of another app, over the accessibility service alone (without the helper of "full control").
function Test-Text {
  Restart-App; Enable-Service; Start-Cast
  try {
    $null = Sh 'input swipe 540 1900 540 900 300'; Start-Sleep 1
    # The switch keeps its position from run to run; the note under it tells which one it is.
    if (-not ((Seen) -match '服务已开启')) { $null = Sh 'input tap 910 1488'; Start-Sleep 1 }
    # Let in here, once: the next session of the same viewer goes on without a question.
    Start-View '--seconds 30' 'text'; Start-Sleep 2; if ((Seen) -match '想连接') { $null = Tap '允许' 3 }; Start-Sleep 2; Stop-Link
    $null = Sh 'am start -a android.intent.action.INSERT -t vnd.android.cursor.dir/contact'; Start-Sleep 3
    $f = Dump | Where-Object Class -eq 'EditText' | Select-Object -First 1
    if (-not $f) { return 'FAIL text: the contacts app shows no field' }
    Start-View "--seconds 7 --do `"2 tap $([math]::Round($f.X / 1080, 3)) $([math]::Round($f.Y / 2400, 3)); 4 text 你好，流光 Lumio; 5 text ✓第二次`"" 'text'
    Start-Sleep 9
    $got = (Dump | Where-Object { $_.Class -eq 'EditText' -and $_.Focused } | Select-Object -First 1).Text
    if ($got -eq '你好，流光 Lumio✓第二次') { "ok   text: $got" } else { "FAIL text: [$got], $(Shot 'text'), $((ViewLines | Select-String 'does|phase|notice') -join ' | ')" }
  } finally { Stop-Link; $null = Sh 'am force-stop com.google.android.contacts' }
}

# The phone watches: end a session and open the next one with the same computer at once, again and again. Each must show a picture,
# none may be refused as busy, and a tap beside the control sheet closes it without reaching the computer.
function Test-Session {
  Restart-App; Start-Host 120
  try {
    $null = Sh 'am start -n app.lumio.cast/.MainActivity'; Start-Sleep 5
    $pc = Dump | Where-Object { $_.Text -like '*Test-PC*' } | Select-Object -Last 1
    if (-not $pc) { return 'FAIL session: the computer is not listed' }
    $rounds = 5
    for ($i = 1; $i -le $rounds; $i++) {
      $n = (HostLines).Count
      $null = Sh "input tap $([int]$pc.X) $([int]$pc.Y)"; Start-Sleep -Milliseconds 2500
      $seen = @(Seen)
      if ($seen -match '断开连接|正在|连不上|已断开') { "FAIL session ${i}: $($seen[0..5] -join ' ')"; $null = Shot "session-$i"; return }
      if (-not (@(HostLines $n) -match 'sent (?!0\.0)')) { "FAIL session ${i}: the computer sends nothing"; return }
      if ($i -eq 1) {
        $colours = Colours (Shot 'session-picture')
        "$(if ($colours -ge 20) { 'ok  ' } else { 'FAIL' }) session: the picture can be seen ($colours colours in the middle)"
        $r = Tap '流光标志'; Start-Sleep -Milliseconds 600; $n = (HostLines).Count
        $open = [bool]((Seen) -match '断开连接'); $null = Sh 'input tap 540 500'; Start-Sleep -Milliseconds 500
        $shut = -not ((Seen) -match '断开连接'); $sent = @(HostLines $n | Select-String 'input touch|input button').Count
        "$(if ($open -and $shut -and $sent -eq 0) { 'ok  ' } else { 'FAIL' }) session: a tap on the picture closes the sheet (open $open, closed $shut, sent to the computer $sent)"
      }
      $r = Tap '流光标志'; Start-Sleep -Milliseconds 400; $stop = Dump | Where-Object Text -eq '断开连接' | Select-Object -First 1
      if (-not $stop) { "FAIL session ${i}: no way to end it"; return }
      # The next tap on the device follows within a tenth of a second.
      $null = Sh "input tap $([int]$stop.X) $([int]$stop.Y); sleep 0.1$(if ($i -lt $rounds) { "; input tap $([int]$pc.X) $([int]$pc.Y); sleep 2.5" })"
      if ($i -lt $rounds) {
        $seen = @(Seen); $r = Tap '流光标志' 3
        if ($r -match 'NOT FOUND') { "FAIL session ${i}: the next one at once does not open: $($seen[0..6] -join ' ')"; $null = Shot "session-again-$i"; return }
        Start-Sleep -Milliseconds 400; $null = Tap '断开连接' 3; Start-Sleep -Milliseconds 900
      }
    }
    "ok   session: $(2 * $rounds - 1) sessions one after the other, the next one a tenth of a second after the last"
    $dead = @(A logcat -d -b crash | Select-String 'app.lumio.cast').Count
    "$(if ($dead) { 'FAIL' } else { 'ok  ' }) session: $dead crashes"
  } finally { Stop-Link }
}

$Only = $Only -split ','
if ($Do -eq 'stop') { A emu kill; return }
if ($Do -eq 'test') {
  if (Get-NetTCPConnection -LocalPort 47831 -State Listen -ErrorAction SilentlyContinue | Where-Object { (Get-Process -Id $_.OwningProcess).ProcessName -like 'Lumio*' }) { throw 'another Lumio is running on this computer' }
  Start-Emulator
  if ((A install -r $APK) -notcontains 'Success') { throw 'the app cannot be installed' }
  $null = Sh 'pm grant app.lumio.cast android.permission.POST_NOTIFICATIONS; pm grant app.lumio.cast android.permission.RECORD_AUDIO; settings put global window_animation_scale 0; settings put global transition_animation_scale 0'
  # The listeners for casting stand in the way of a host on this computer, so they come only when they are needed.
  foreach ($r in 'tcp:47831', 'udp:47832') { $null = A emu redir del $r }
  $lines = foreach ($t in $Only) { try { & "Test-$t" } catch { "FAIL $($t): $($_.Exception.Message)" } }
  $lines; Restart-App
  $bad = @(@($lines) -match '^FAIL').Count
  "$(@($lines).Count) checks, $bad failed"
  exit [int]($bad -gt 0)
}
