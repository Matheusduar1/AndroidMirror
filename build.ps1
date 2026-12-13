$ErrorActionPreference = "Stop"

Stop-Process -Name "AndroidMirror" -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

function Find-JdkHome {
    if ($env:JAVA_HOME -and (Test-Path (Join-Path $env:JAVA_HOME "bin\javac.exe"))) {
        $verOut = (& (Join-Path $env:JAVA_HOME "bin\javac.exe") -version 2>&1 | Out-String)
        if ($verOut -match 'javac\s+(\d+)' -and [int]$Matches[1] -ge 11) {
            return $env:JAVA_HOME
        }
    }

    $searchRoots = @(
        "C:\Program Files\Eclipse Adoptium",
        "C:\Program Files\Java",
        "C:\Program Files\Microsoft"
    )
    $candidates = foreach ($dir in $searchRoots) {
        if (Test-Path $dir) {
            Get-ChildItem -Path $dir -Directory -Filter "jdk*" -ErrorAction SilentlyContinue |
                Where-Object { Test-Path (Join-Path $_.FullName "bin\javac.exe") }
        }
    }

    $best = $candidates | Sort-Object Name -Descending | Select-Object -First 1
    if ($best) {
        return $best.FullName
    }

    $javacCmd = Get-Command javac.exe -ErrorAction SilentlyContinue
    if ($javacCmd) {
        return Split-Path (Split-Path $javacCmd.Source -Parent) -Parent
    }

    throw "JDK 11+ nao encontrado. Instale um JDK moderno ou defina JAVA_HOME."
}

function Find-AndroidSdk {
    $sdkCandidates = @(
        $env:ANDROID_HOME,
        $env:ANDROID_SDK_ROOT,
        (Join-Path $env:LOCALAPPDATA "Android\Sdk")
    ) | Where-Object { $_ -and (Test-Path $_) }

    foreach ($sdk in $sdkCandidates) {
        if ((Test-Path (Join-Path $sdk "platforms")) -and (Test-Path (Join-Path $sdk "build-tools"))) {
            return $sdk
        }
    }

    throw "Android SDK nao encontrado. Defina ANDROID_HOME ou instale o SDK em %LOCALAPPDATA%\Android\Sdk."
}

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$JdkHome = Find-JdkHome
$AndroidSdk = Find-AndroidSdk

$AndroidJar = Get-ChildItem -Path (Join-Path $AndroidSdk "platforms") -Directory |
    Sort-Object { if ($_.Name -match 'android-(\d+)') { [int]$Matches[1] } else { 0 } } -Descending |
    ForEach-Object { Join-Path $_.FullName "android.jar" } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1

$D8Bat = Get-ChildItem -Path (Join-Path $AndroidSdk "build-tools") -Directory |
    Sort-Object Name -Descending |
    ForEach-Object { Join-Path $_.FullName "d8.bat" } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1

if (-not $AndroidJar) { throw "Nenhum android.jar encontrado em $AndroidSdk\platforms." }
if (-not $D8Bat) { throw "Nenhum d8.bat encontrado em $AndroidSdk\build-tools." }

$env:JAVA_HOME = $JdkHome

$JavaSrcDir = Join-Path $Root "android-server\src"
$ClassesDir = Join-Path $Root "android-server\build\classes"
$ResourcesDir = Join-Path $Root "pc-client\Resources"
$OutputJar = Join-Path $ResourcesDir "pulsemirror-agent.jar"

Write-Host "[1/3] Compilando agente Java (JDK: $JdkHome)..."
if (Test-Path $ClassesDir) {
    Remove-Item -Recurse -Force $ClassesDir
}
New-Item -ItemType Directory -Force -Path $ClassesDir | Out-Null
New-Item -ItemType Directory -Force -Path $ResourcesDir | Out-Null

$JavaFiles = Get-ChildItem -Path $JavaSrcDir -Recurse -Filter "*.java" | Select-Object -ExpandProperty FullName
& (Join-Path $JdkHome "bin\javac.exe") -encoding UTF-8 -source 11 -target 11 -cp $AndroidJar -d $ClassesDir @JavaFiles
if ($LASTEXITCODE -ne 0) {
    throw "Falha na compilacao javac."
}

Write-Host "[2/3] Empacotando DEX com d8..."
$ClassFiles = Get-ChildItem -Path $ClassesDir -Recurse -Filter "*.class" | Select-Object -ExpandProperty FullName
& $D8Bat --min-api 26 --lib $AndroidJar --output $OutputJar @ClassFiles
if ($LASTEXITCODE -ne 0) {
    throw "Falha ao empacotar pulsemirror-agent.jar com d8."
}

Write-Host "[3/3] Compilando cliente Windows (.NET 10)..."
$Csproj = Join-Path $Root "pc-client\AndroidMirror.csproj"
& dotnet build $Csproj -c Release
if ($LASTEXITCODE -ne 0) {
    throw "Falha ao compilar AndroidMirror.csproj."
}

Write-Host ""
Write-Host "Build concluido com sucesso!"
Write-Host " - Agente Android: $OutputJar"
Write-Host " - Cliente PC:     $(Join-Path $Root 'pc-client\bin\Release\net10.0-windows\AndroidMirror.exe')"
