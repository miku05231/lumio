@echo off
rem gradle.cmd <tasks>     output: .work\gradle.txt
setlocal
call "%~dp0env.cmd"
cd /d "%~dp0..\android"
call .\gradlew.bat --offline --no-daemon --console=plain %* > ..\.work\gradle.txt 2>&1
set code=%errorlevel%
powershell -NoProfile -Command "Get-Content ..\.work\gradle.txt -Tail 60"
exit /b %code%
