@echo off
setlocal
set "EXE=%~dp0pc-client\bin\Release\net10.0-windows\AndroidMirror.exe"

if not exist "%EXE%" (
    echo Compilando PulseMirror pela primeira vez...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1"
    if errorlevel 1 (
        echo Falha ao compilar o projeto.
        pause
        exit /b 1
    )
)

start "" "%EXE%" --no-console
