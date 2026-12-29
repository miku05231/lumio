# Points this shell at the build tools. Set LUMIO_TOOLS to use tools from another place.
# When the folder .work exists, every cache and temporary file stays inside the project.
# tools\local.ps1 (not in git) may set LUMIO_TOOLS, LUMIO_MAKENSIS and LUMIO_FFMPEG for this computer.
if (Test-Path "$PSScriptRoot\local.ps1") { . "$PSScriptRoot\local.ps1" }
$t = $env:LUMIO_TOOLS
if ($t -and (Test-Path $t)) {
    $env:DOTNET_ROOT = "$t\dotnet"
    $env:ANDROID_HOME = "$t\android-sdk"
    $env:GRADLE_USER_HOME = "$t\gradle-home"
    $env:PATH = "$t\dotnet;$t\gradle-8.9\bin;$t\android-sdk\platform-tools;$env:PATH"
}
$work = Join-Path (Split-Path -Parent $PSScriptRoot) '.work'
if (Test-Path $work) {
    $env:GRADLE_USER_HOME = "$work\gradle-home"
    $env:NUGET_PACKAGES = "$work\nuget"
    $env:DOTNET_CLI_HOME = "$work\dotnet-home"
    $env:ANDROID_USER_HOME = "$work\android-home"
    $env:TEMP = $env:TMP = "$work\tmp"
}
if (-not $env:JAVA_HOME -and (Test-Path 'C:\Program Files\Java\jdk-21')) { $env:JAVA_HOME = 'C:\Program Files\Java\jdk-21' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
