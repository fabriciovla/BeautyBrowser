# Arma el instalador de BeautyBrowser: artifacts\BeautyBrowserSetup.exe
#
#   powershell -File installer\build-installer.ps1            (todo)
#   powershell -File installer\build-installer.ps1 -SkipApp   (reusa artifacts\app ya publicado)
#
# 1. Publica la app (Release, autocontenida: .NET + Windows App SDK + Chromium adentro).
# 2. La comprime en installer\BeautyInstaller\payload.zip.
# 3. Publica el instalador como un único .exe que lleva ese zip adentro.
param([switch]$SkipApp)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root      = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$artifacts = Join-Path $root "artifacts"
$app       = Join-Path $artifacts "app"
$payload   = Join-Path $PSScriptRoot "BeautyInstaller\payload.zip"
$setupOut  = Join-Path $artifacts "installer"

if (-not (Test-Path (Join-Path $root "assets\BeautyBrowser.ico"))) { & (Join-Path $PSScriptRoot "make-icon.ps1") }

if (-not $SkipApp) {
    Write-Host "1/3 Publicando BeautyBrowser…" -ForegroundColor Cyan
    if (Test-Path $app) { Remove-Item $app -Recurse -Force }
    dotnet publish (Join-Path $root "src\BeautyBrowser\BeautyBrowser.csproj") -c Release -r win-x64 --self-contained true -o $app
    if ($LASTEXITCODE -ne 0) { throw "No se pudo publicar la app." }
}
foreach ($required in "BeautyBrowser.exe", "libcef.dll", "locales\es-419.pak", "BeautyBrowser.ico") {
    if (-not (Test-Path (Join-Path $app $required))) { throw "Falta $required en la app publicada." }
}

Write-Host "2/3 Comprimiendo la app…" -ForegroundColor Cyan
if (Test-Path $payload) { Remove-Item $payload -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($app, $payload, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "3/3 Armando el instalador…" -ForegroundColor Cyan
if (Test-Path $setupOut) { Remove-Item $setupOut -Recurse -Force }
dotnet publish (Join-Path $PSScriptRoot "BeautyInstaller\BeautyInstaller.csproj") -c Release -o $setupOut
if ($LASTEXITCODE -ne 0) { throw "No se pudo armar el instalador." }

$setup = Join-Path $artifacts "BeautyBrowserSetup.exe"
Copy-Item (Join-Path $setupOut "BeautyBrowserSetup.exe") $setup -Force
$mb = [math]::Round((Get-Item $setup).Length / 1048576)
Write-Host "Listo: $setup ($mb MB)" -ForegroundColor Green
