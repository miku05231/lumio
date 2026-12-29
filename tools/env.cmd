@echo off
rem Same as env.ps1 for cmd.exe
rem tools\local.cmd (not in git) may set LUMIO_TOOLS for this computer.
if exist "%~dp0local.cmd" call "%~dp0local.cmd"
set "LUMIO_WORK=%~dp0..\.work"
if not "%LUMIO_TOOLS%"=="" (
  set "DOTNET_ROOT=%LUMIO_TOOLS%\dotnet"
  set "ANDROID_HOME=%LUMIO_TOOLS%\android-sdk"
  set "PATH=%LUMIO_TOOLS%\dotnet;%LUMIO_TOOLS%\android-sdk\platform-tools;%PATH%"
)
if "%JAVA_HOME%"=="" set "JAVA_HOME=C:\Program Files\Java\jdk-21"
if exist "%LUMIO_WORK%" (
  set "GRADLE_USER_HOME=%LUMIO_WORK%\gradle-home"
  set "NUGET_PACKAGES=%LUMIO_WORK%\nuget"
  set "DOTNET_CLI_HOME=%LUMIO_WORK%\dotnet-home"
  set "ANDROID_USER_HOME=%LUMIO_WORK%\android-home"
  set "TEMP=%LUMIO_WORK%\tmp"
  set "TMP=%LUMIO_WORK%\tmp"
)
set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1
set MSBUILDDISABLENODEREUSE=1
