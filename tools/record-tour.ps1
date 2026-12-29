# Records the main transitions of the demo app (only the area of its own window) at 120 fps and cuts film strips.
param([string]$Theme = 'dark', [string]$Out = '.work\tmp\tour', [string]$Ffmpeg = $(if ($env:LUMIO_FFMPEG) { $env:LUMIO_FFMPEG } else { 'ffmpeg' }), [int]$Fps = 120)
Set-Location (Split-Path -Parent $PSScriptRoot)
New-Item -ItemType Directory -Force $Out | Out-Null
$exe = (Get-ChildItem .work\art\app\bin -Recurse -Filter Lumio.exe | Select-Object -First 1).FullName
Add-Type -Name W -Namespace T -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out R r, int s);
public struct R { public int L, T, Rr, B; }
'@
[void][T.W]::SetProcessDPIAware()
$app = Start-Process $exe -ArgumentList "--demo --theme $Theme --size 1080x720 --shot $Out\last.png --state tour" -PassThru
$h = [IntPtr]::Zero
for ($i = 0; $i -lt 100 -and $h -eq [IntPtr]::Zero; $i++) { Start-Sleep -Milliseconds 60; $app.Refresh(); $h = $app.MainWindowHandle }
Start-Sleep -Milliseconds 900
$r = New-Object T.W+R
[void][T.W]::DwmGetWindowAttribute($h, 9, [ref]$r, 16)
$w = ($r.Rr - $r.L) -band -2; $t = ($r.B - $r.T) -band -2
$video = "$Out\tour-$Theme.mp4"
$begin = [DateTimeOffset]::Now.ToUnixTimeMilliseconds()
& $Ffmpeg -hide_banner -loglevel error -y -f lavfi -i "ddagrab=output_idx=0:framerate=${Fps}:offset_x=$($r.L):offset_y=$($r.T):video_size=${w}x${t}:draw_mouse=0" -t 17 -c:v h264_nvenc -preset p4 -cq 18 $video 2>&1 | Select-Object -First 5
if (-not $app.WaitForExit(12000)) { $app.Kill() }
"window ${w}x$t at $($r.L),$($r.T), recording began $begin, exit $($app.ExitCode)"
Get-ChildItem "$env:TEMP\LumioDemo\run-$($app.Id)" -Recurse -Filter app.log -ErrorAction SilentlyContinue | Get-Content | Select-String 'tour ' | ForEach-Object { if ($_.Line -match 'tour (\w+) (\d+)') { "$($Matches[1]) $([math]::Round(([long]$Matches[2] - $begin) / 1000, 3))" } } | Tee-Object "$Out\marks-$Theme.txt"
