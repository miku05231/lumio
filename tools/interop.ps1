# Tests the Kotlin and the C# implementation against each other on this computer, both directions, about 45 s.
# Needs: tools\build.cmd Lumio.Link link    and    tools\gradle.cmd :interop:jar
param([int]$Loss = 3, [int]$Seconds = 8)
Set-Location (Split-Path -Parent $PSScriptRoot)
. "$PSScriptRoot\env.ps1"
$link = (Get-ChildItem .work\art\link\bin\Lumio.Link -Recurse -Filter Lumio.Link.exe | Select-Object -First 1).FullName
$jars = "$env:GRADLE_USER_HOME\caches\modules-2\files-2.1"
$cp = @('android\interop\build\libs\interop.jar', 'android\core\build\libs\core.jar')
foreach ($n in 'kotlin-stdlib-2.0.21.jar', 'kotlinx-coroutines-core-jvm-1.7.3.jar', 'concentus-1.0.2.jar') {
    $f = Get-ChildItem $jars -Recurse -Filter $n -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $f) { throw "$n is not in the Gradle cache" }
    $cp += $f.FullName
}
$java = "$env:JAVA_HOME\bin\java.exe"
$out = '.work\tmp\interop'; New-Item -ItemType Directory -Force $out | Out-Null
$dump = "$out\stream.h264"; if (Test-Path $dump) { Remove-Item $dump }
function Start-Part($name, $exe, $arguments) {
    Start-Process $exe -ArgumentList $arguments -NoNewWindow -PassThru -RedirectStandardOutput "$out\$name.txt" -RedirectStandardError "$out\$name-err.txt"
}
function Stop-Part($p, $ms) { if (-not $p.WaitForExit($ms)) { $p.Kill(); $p.WaitForExit(2000) | Out-Null } }
$kotlin = "-cp `"$($cp -join ';')`" app.lumio.interop.MainKt"

$h = Start-Part 'cs-host' $link "host --allow 127.0.0.1 --listen 127.0.0.1 --no-discovery --seconds $($Seconds + 7) --motion"
Start-Sleep 2
$v = Start-Part 'kt-view' $java "$kotlin viewer 127.0.0.1 --dir $out\a --seconds $Seconds --codecs h264 --fps 60 --input --loss $Loss --no-discovery --dump $dump"
Stop-Part $v 25000; Stop-Part $h 12000
"Kotlin viewer, C# host, $Loss % loss: exit $($v.ExitCode)"
Get-Content "$out\kt-view.txt" -Tail 2; Get-Content "$out\cs-host.txt" -Tail 1; Get-Content "$out\kt-view-err.txt", "$out\cs-host-err.txt" -TotalCount 3

$k = Start-Part 'kt-host' $java "$kotlin host --dir $out\b --yes --no-discovery --video $dump"
Start-Sleep 2
$c = Start-Part 'cs-view' $link 'view 127.0.0.1 --no-discovery --seconds 6 --no-window --codec h264 --data interop --input-test'
Stop-Part $c 20000; if (-not $k.HasExited) { $k.Kill() }
"C# viewer, Kotlin host: exit $($c.ExitCode)"
Get-Content "$out\cs-view.txt" -Tail 1; Get-Content "$out\kt-host-err.txt" -Tail 2
exit ($v.ExitCode -bor $c.ExitCode)
