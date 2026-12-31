@echo off
setlocal
set "ROOM=%~1"
if "%ROOM%"=="" set "ROOM=main"
set "SERVER=%~2"
if "%SERVER%"=="" set "SERVER=https://seedfinder.app"
set "NAME=%~3"
if "%NAME%"=="" set "NAME=%COMPUTERNAME%"

set "THREADS=%~4"
if "%THREADS%"=="" set "THREADS=14"

echo Starting Motely Search Party worker (%THREADS% CPU cores, .NET 11 SIMD)
echo   Server: %SERVER%
echo   Room:   %ROOM%
echo   Name:   %NAME%
echo.

dotnet "%~dp0Motely.Party\bin\Release\net11.0\Motely.Party.dll" join --server "%SERVER%" --room "%ROOM%" --name "%NAME%" --threads %THREADS%
pause
