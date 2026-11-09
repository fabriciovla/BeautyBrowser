<#
.SYNOPSIS
  Compila CEF (Chromium) con codecs H.264/AAC y lo deja listo para BeautyBrowser.

.DESCRIPTION
  El CEF del paquete NuGet viene sin codecs propietarios: no reproduce YouTube en vivo, X/Twitter, Instagram, etc.
  Este script compila EXACTAMENTE la misma versión (CEF 156.0.15+gcf671c0, Chromium 156.0.8078.80, la que espera
  CefSharp) con proprietary_codecs=true y copia el resultado a third_party\cef-codecs. Al compilar BeautyBrowser,
  esos archivos reemplazan solos a los del paquete (ver target UseCefWithCodecs en BeautyBrowser.csproj).

  Reanudable: si se corta, volvé a correrlo con los mismos parámetros y sigue desde donde quedó.

  Requisitos (el script los revisa antes de empezar):
    - ~100 GB libres en el disco de -Dir
    - Visual Studio con "Desarrollo para el escritorio con C++" (+ ATL/MFC)
    - Windows SDK 10.0.26100 con "Debugging Tools for Windows"
    - Git y Python 3
  Tiempo: con 16 GB de RAM, entre 6 y 14 horas. Conviene un archivo de paginación grande (32 GB o más).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\build-cef-codecs.ps1
  powershell -ExecutionPolicy Bypass -File tools\build-cef-codecs.ps1 -Dir D:\cef
#>
param(
    [string]$Dir = 'C:\cef',      # dónde se baja y compila Chromium (ruta corta, sin espacios)
    [int]$MinFreeGB = 100,
    [switch]$SkipChecks
)

$ErrorActionPreference = 'Stop'

# --- Versión: tiene que coincidir con chromiumembeddedframework.runtime 156.0.15 (README del paquete) ---
$CefBranch = '8078'      # Chromium 156.0.8078.x
$CefCommit = 'cf671c0'   # CEF 156.0.15+gcf671c0

$repo = Split-Path $PSScriptRoot -Parent
$outDir = Join-Path $repo 'third_party\cef-codecs'

function Step($text) { Write-Host "`n==> $text" -ForegroundColor Cyan }
function Fail($text) { Write-Host "`nERROR: $text" -ForegroundColor Red; exit 1 }

# ===== Chequeos =====
if (-not $SkipChecks) {
    Step 'Revisando requisitos'

    if ($Dir -match '\s') { Fail "La carpeta '$Dir' tiene espacios; Chromium no compila así. Usá algo como C:\cef." }

    $drive = (Split-Path $Dir -Qualifier).TrimEnd(':')
    $freeGB = [math]::Floor((Get-PSDrive $drive).Free / 1GB)
    $already = Test-Path (Join-Path $Dir 'chromium\src')
    if (-not $already -and $freeGB -lt $MinFreeGB) {
        Fail "Hay $freeGB GB libres en ${drive}: y hacen falta ~$MinFreeGB GB. Liberá espacio (o usá -Dir en otro disco)."
    }
    Write-Host "  Disco ${drive}: $freeGB GB libres"

    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { Fail 'No encuentro git. Instalalo: https://git-scm.com' }
    Write-Host "  $(git --version)"

    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $vs = if (Test-Path $vswhere) {
        & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    }
    if (-not $vs) { Fail 'Falta Visual Studio con "Desarrollo para el escritorio con C++".' }
    Write-Host "  Visual Studio: $vs"

    $debuggers = "${env:ProgramFiles(x86)}\Windows Kits\10\Debuggers\x64\cdb.exe"
    if (-not (Test-Path $debuggers)) {
        Fail ('Faltan las "Debugging Tools for Windows". Instalador de Visual Studio > Modificar > Componentes individuales > ' +
              'Windows SDK; o Configuración > Apps > Windows Software Development Kit > Modificar > marcar "Debugging Tools for Windows".')
    }
    Write-Host '  Debugging Tools for Windows: OK'

    $ram = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)
    if ($ram -lt 32) {
        Write-Host "  RAM: $ram GB. Va a andar, pero lento; un archivo de paginación de 32 GB o más evita que se corte al enlazar." -ForegroundColor Yellow
    }
}

# Python 3 (el lanzador "py" o "python").
# Se guarda la ruta completa del .exe: si no, "py" resolvería a la función Py de abajo (PowerShell no distingue
# mayúsculas) y se llamaría a sí misma hasta desbordar la pila.
$pyExe = Get-Command py -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$pythonExe = Get-Command python -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$python = if ($pyExe) { @($pyExe.Source, '-3') }
          elseif ($pythonExe) { @($pythonExe.Source) }
          else { Fail 'No encuentro Python 3. Instalalo: https://www.python.org (marcá "Add to PATH").' }
function Py { & $python[0] @($python | Select-Object -Skip 1) @args; if ($LASTEXITCODE -ne 0) { Fail "python $($args -join ' ') terminó con error $LASTEXITCODE" } }

# ===== Script oficial de CEF =====
Step 'Bajando automate-git.py (script oficial de CEF)'
New-Item -ItemType Directory -Force $Dir | Out-Null
$automate = Join-Path $Dir 'automate-git.py'
Invoke-WebRequest 'https://bitbucket.org/chromiumembedded/cef/raw/master/tools/automate/automate-git.py' -OutFile $automate -UseBasicParsing

# Algunas opciones dependen de la versión del script: solo se pasan si existen.
$help = (& $python[0] @($python | Select-Object -Skip 1) $automate --help) -join "`n"
$flags = @(
    "--download-dir=$Dir",
    "--depot-tools-dir=$Dir\depot_tools",
    "--branch=$CefBranch",
    "--checkout=$CefCommit",
    '--x64-build',
    '--no-debug-build'
)
foreach ($optional in '--no-chromium-history', '--minimal-distrib-only', '--no-distrib-archive', '--no-distrib-docs') {
    if ($help -match [regex]::Escape($optional)) { $flags += $optional }
}
if ($flags -notcontains '--minimal-distrib-only' -and $help -match '--minimal-distrib') { $flags += '--minimal-distrib' }

# ===== Opciones de compilación =====
# proprietary_codecs + ffmpeg_branding=Chrome: H.264/AAC/MP4, lo mismo que Google Chrome.
# symbol_level=0 y sin ThinLTO: mucho menos disco y RAM al enlazar (sin esto 16 GB no alcanzan).
$env:GN_DEFINES = @(
    'is_official_build=true',
    'proprietary_codecs=true',
    'ffmpeg_branding=Chrome',
    'symbol_level=0',
    'blink_symbol_level=0',
    'v8_symbol_level=0',
    'use_thin_lto=false',
    'chrome_pgo_phase=0'
) -join ' '
$env:DEPOT_TOOLS_WIN_TOOLCHAIN = '0'   # usa el Visual Studio instalado (el toolchain de Google es solo interno)
$env:GN_ARGUMENTS = '--ide=vs2022 --sln=cef --filters=//cef/*'

Step "Compilando CEF $CefBranch @ $CefCommit con codecs (esto tarda horas; se puede cortar y retomar)"
Write-Host "  GN_DEFINES = $env:GN_DEFINES"
Write-Host "  automate-git.py $($flags -join ' ')"
$started = Get-Date
Py $automate @flags
Write-Host ("  Terminó en {0:hh\:mm} h" -f ((Get-Date) - $started))

# ===== Copiar a third_party\cef-codecs =====
Step "Copiando binarios a $outDir"
$distrib = Get-ChildItem (Join-Path $Dir 'chromium\src\cef\binary_distrib') -Directory -Filter 'cef_binary_*windows64*' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $distrib) { Fail 'No encontré la distribución compilada en chromium\src\cef\binary_distrib.' }
Write-Host "  Desde $($distrib.FullName)"

if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Force $outDir | Out-Null
Get-ChildItem (Join-Path $distrib.FullName 'Release') -File |
    Where-Object { $_.Extension -in '.dll', '.bin', '.json' } |
    Copy-Item -Destination $outDir
Copy-Item (Join-Path $distrib.FullName 'Resources\*') -Destination $outDir -Recurse -Force

if (-not (Test-Path (Join-Path $outDir 'libcef.dll'))) { Fail 'No quedó libcef.dll en third_party\cef-codecs.' }
$version = (Get-Item (Join-Path $outDir 'libcef.dll')).VersionInfo.ProductVersion
Write-Host "  libcef.dll $version"

Step 'Listo'
Write-Host '  Compilá BeautyBrowser normalmente: va a usar este CEF (dice "Usando CEF con codecs" en la compilación).'
Write-Host "  Si querés recuperar espacio, podés borrar $Dir (unos 80-100 GB). Para otra versión de CEF hay que recompilar."
