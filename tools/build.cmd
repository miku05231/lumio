@echo off
rem build.cmd <project> <artifacts name> [more dotnet arguments]     output: .work\build-<artifacts name>.txt
setlocal
for /f "tokens=2*" %%a in ("%*") do set "rest=%%b"
call "%~dp0env.cmd"
cd /d "%~dp0.."
dotnet build windows\%1\%1.csproj -c Release -v q -clp:ErrorsOnly -m:1 -p:UseSharedCompilation=false --artifacts-path .work\art\%2 %rest% > .work\build-%2.txt 2>&1
set code=%errorlevel%
type .work\build-%2.txt
exit /b %code%
