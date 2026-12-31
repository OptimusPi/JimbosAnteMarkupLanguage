@echo off
setlocal
set "PORT=%~1"
if "%PORT%"=="" set "PORT=8787"

echo Starting local Motely Search Party server on http://127.0.0.1:%PORT%
start "" "http://127.0.0.1:%PORT%/"
dotnet "%~dp0Motely.Party\bin\Release\net11.0\Motely.Party.dll" serve --host 127.0.0.1 --port %PORT%
pause
