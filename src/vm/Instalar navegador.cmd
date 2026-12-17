@echo off
set "script=%~dp0InstalarNavegador.ps1"
if not exist "%script%" set "script=%SystemRoot%\Setup\Scripts\InstalarNavegador.ps1"
if not exist "%script%" (
    echo Nao encontrei o InstalarNavegador.ps1.
    pause
    exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%script%"
