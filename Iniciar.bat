@echo off
setlocal
rem Para quem baixou o codigo-fonte. Para so usar o app, baixe o instalador em
rem https://github.com/Matheusduar1/AndroidMirror/releases/latest
set "EXE=%~dp0pc-client\bin\Release\net10.0-windows\AndroidMirror.exe"

if not exist "%EXE%" (
    echo Compilando PulseMirror pela primeira vez...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1"
    if errorlevel 1 (
        echo Falha ao compilar o projeto.
        echo Para usar sem compilar, baixe o instalador em:
        echo https://github.com/Matheusduar1/AndroidMirror/releases/latest
        pause
        exit /b 1
    )
)

start "" "%EXE%"
