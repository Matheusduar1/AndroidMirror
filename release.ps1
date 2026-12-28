<#
Gera os arquivos do release em .\dist:
  PulseMirror-Setup-<versao>.exe     instalador (nao exige administrador)
  PulseMirror-<versao>-portatil.zip  versao portatil
  SHA256SUMS.txt e release-notes.md

O pacote ja inclui o runtime .NET e o ADB. Requisitos para gerar: .NET 10 SDK e Inno Setup 6.
#>
param(
    [string]$InnoSetupCompiler,
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Versao fixa do ADB oficial do Google. Ao atualizar, troque tambem o hash.
$PlatformToolsVersion = "37.0.3"
$PlatformToolsSha256 = "89d108360a3bf2924d3bea837239edaccc22fd6ff5befd3787c4348a9fe4f09d"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csproj = Join-Path $Root "pc-client\AndroidMirror.csproj"
$Dist = Join-Path $Root "dist"
$Cache = Join-Path $Dist "cache"
$App = Join-Path $Dist "PulseMirror"
$Version = ([xml](Get-Content $Csproj -Raw -Encoding UTF8)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1

function Find-InnoSetup {
    $candidates = @(
        $InnoSetupCompiler,
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return $candidate }
    }
    throw "Inno Setup 6 nao encontrado. Instale com 'winget install JRSoftware.InnoSetup' ou use -SkipInstaller."
}

Write-Host "PulseMirror $Version"
foreach ($path in @($App, (Join-Path $Dist "*.exe"), (Join-Path $Dist "*.zip"), (Join-Path $Dist "*.txt"), (Join-Path $Dist "*.md"))) {
    if (Test-Path $path) { Remove-Item $path -Recurse -Force }
}
New-Item -ItemType Directory -Force -Path $Cache | Out-Null

Write-Host "[1/5] Publicando o cliente (executavel unico, com .NET incluido)..."
& dotnet publish $Csproj -c Release -o $App
if ($LASTEXITCODE -ne 0) { throw "Falha no dotnet publish." }
Get-ChildItem $App -File | Where-Object { $_.Name -ne "AndroidMirror.exe" } | Remove-Item -Force
foreach ($required in @("AndroidMirror.exe", "wwwroot\index.html", "Resources\pulsemirror-agent.jar")) {
    if (-not (Test-Path (Join-Path $App $required))) { throw "Arquivo ausente no pacote: $required" }
}

Write-Host "[2/5] Incluindo o ADB $PlatformToolsVersion..."
$ToolsZip = Join-Path $Cache "platform-tools-$PlatformToolsVersion.zip"
if (-not (Test-Path $ToolsZip)) {
    Invoke-WebRequest "https://dl.google.com/android/repository/platform-tools_r$PlatformToolsVersion-win.zip" -OutFile $ToolsZip -UseBasicParsing
}
if ((Get-FileHash $ToolsZip -Algorithm SHA256).Hash -ne $PlatformToolsSha256) {
    Remove-Item $ToolsZip -Force
    throw "Hash do platform-tools nao confere; download descartado."
}
$ToolsDir = Join-Path $Cache "platform-tools-$PlatformToolsVersion"
if (-not (Test-Path $ToolsDir)) { Expand-Archive $ToolsZip $ToolsDir }
$AppTools = New-Item -ItemType Directory -Force -Path (Join-Path $App "platform-tools")
foreach ($file in @("adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "NOTICE.txt")) {
    Copy-Item (Join-Path $ToolsDir "platform-tools\$file") $AppTools.FullName
}
Copy-Item (Join-Path $Root "installer\LEIA-ME.txt") $App

Write-Host "[3/5] Testando o pacote..."
$TestLog = Join-Path $Cache "self-test.log"
$test = Start-Process (Join-Path $App "AndroidMirror.exe") "--self-test" -Wait -PassThru -NoNewWindow `
    -RedirectStandardOutput $TestLog -RedirectStandardError "$TestLog.err"
Get-Content $TestLog, "$TestLog.err" | Write-Host
if ($test.ExitCode -ne 0) { throw "O self-test do pacote falhou." }

Write-Host "[4/5] Criando ZIP e instalador..."
Compress-Archive -Path $App -DestinationPath (Join-Path $Dist "PulseMirror-$Version-portatil.zip") -CompressionLevel Optimal
if (-not $SkipInstaller) {
    $Iscc = Find-InnoSetup
    $WebView2Setup = Join-Path $Cache "MicrosoftEdgeWebview2Setup.exe"
    if (-not (Test-Path $WebView2Setup)) {
        Invoke-WebRequest "https://go.microsoft.com/fwlink/p/?LinkId=2124703" -OutFile $WebView2Setup -UseBasicParsing
    }
    $signature = Get-AuthenticodeSignature $WebView2Setup
    if ($signature.Status -ne "Valid" -or $signature.SignerCertificate.Subject -notmatch "O=Microsoft Corporation") {
        Remove-Item $WebView2Setup -Force
        throw "Assinatura do instalador do WebView2 invalida; download descartado."
    }
    & $Iscc /Qp "/DAppVersion=$Version" (Join-Path $Root "installer\PulseMirror.iss")
    if ($LASTEXITCODE -ne 0) { throw "Falha ao gerar o instalador." }
}

Write-Host "[5/5] Gerando hashes e notas do release..."
$utf8 = New-Object System.Text.UTF8Encoding($false)
$hashes = Get-ChildItem $Dist -File | Where-Object { $_.Extension -in ".exe", ".zip" } | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name
}
[IO.File]::WriteAllText((Join-Path $Dist "SHA256SUMS.txt"), (($hashes -join "`n") + "`n"), $utf8)

$changelog = [IO.File]::ReadAllText((Join-Path $Root "CHANGELOG.md"))
$section = [regex]::Match($changelog, "(?ms)^## $([regex]::Escape($Version))\b[^\n]*\n(.*?)(?=^## |\z)")
if (-not $section.Success) { throw "CHANGELOG.md nao tem a secao da versao $Version." }
$intro = [IO.File]::ReadAllText((Join-Path $Root "installer\release-intro.md")).Replace("{version}", $Version)
[IO.File]::WriteAllText((Join-Path $Dist "release-notes.md"), $intro.TrimEnd() + "`n`n" + $section.Groups[1].Value.Trim() + "`n", $utf8)

Get-ChildItem $Dist -File | ForEach-Object { Write-Host (" - {0} ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB)) }
