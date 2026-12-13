@echo off
setlocal
set "FFONLINE_SELF=%~f0"
set "FFONLINE_DIR=%~dp0"
set "FFONLINE_ARGS=%*"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$c=[IO.File]::ReadAllText($env:FFONLINE_SELF);$m='#__'+'PS_START__';$i=$c.IndexOf($m);Invoke-Expression $c.Substring($i+$m.Length)"
set "ERR=%ERRORLEVEL%"
if "%FFONLINE_NOPAUSE%"=="" pause
exit /b %ERR%
#__PS_START__
$ErrorActionPreference = "Stop"

$Root    = $env:FFONLINE_DIR.TrimEnd('\')
$Csproj  = Join-Path $Root "FellowshipMod\FellowshipMod.csproj"
$OutDir  = Join-Path $Root "OpenFF\mods\FFOnline"
$DistDir = Join-Path $Root "dist"

Write-Host "=== FFOnline Build & Publish ===" -ForegroundColor Cyan

# 1. Compila la mod nella cartella OpenFF locale
& dotnet build $Csproj -c Debug -nologo -o $OutDir
if ($LASTEXITCODE -ne 0) {
    throw "Build fallita (exit code $LASTEXITCODE)."
}

# 2. Prepara pacchetto pulito in dist\FFOnline.zip (senza .pdb, senza OpenFF.Engine.*, e con fellowship.json neutro)
if (-not (Test-Path $DistDir)) { New-Item -ItemType Directory -Path $DistDir -Force | Out-Null }

$modJsonSrc = Join-Path $OutDir "mod.json"
$modObj = Get-Content $modJsonSrc -Raw -Encoding UTF8 | ConvertFrom-Json
$version = [string]$modObj.version

$stageDir = Join-Path $env:TEMP ("ffonline_dist_stage_" + [DateTimeOffset]::UtcNow.ToUnixTimeSeconds())
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

try {
    Copy-Item (Join-Path $OutDir "FFOnline.dll") (Join-Path $stageDir "FFOnline.dll") -Force
    Copy-Item $modJsonSrc (Join-Path $stageDir "mod.json") -Force

    # Default fellowship.json neutro (per non sovrascrivere eventuali nomi locali dei nuovi utenti)
    @"
{
  "port": 47474,
  "name": ""
}
"@ | Set-Content -Path (Join-Path $stageDir "fellowship.json") -Encoding UTF8

    foreach ($sub in @("assets", "menus", "scenes")) {
        $subSrc = Join-Path $OutDir $sub
        if (Test-Path $subSrc) {
            Copy-Item $subSrc (Join-Path $stageDir $sub) -Recurse -Force
        }
    }

    $zipPath = Join-Path $DistDir "FFOnline.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -Force
    Copy-Item $modJsonSrc (Join-Path $DistDir "mod.json") -Force
    Write-Host "Pacchetto aggiornato: dist\FFOnline.zip (v$version)" -ForegroundColor Green
} finally {
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue }
}

# 3. Commit e Push su GitHub
if (-not (Test-Path (Join-Path $Root ".git"))) {
    Write-Host "[!] Repository git non inizializzata in $Root." -ForegroundColor Yellow
    return
}

$ErrorActionPreference = "Continue"
& git -C $Root add -A
& git -C $Root diff --cached --quiet
$hasChanges = ($LASTEXITCODE -ne 0)

if ($hasChanges) {
    $msg = if (-not [string]::IsNullOrWhiteSpace($env:FFONLINE_ARGS)) { $env:FFONLINE_ARGS.Trim() } else { "Release FFOnline v$version" }
    & git -C $Root commit -m $msg
    if ($LASTEXITCODE -ne 0) { throw "git commit fallito." }
} else {
    Write-Host "Nessuna nuova modifica da committare." -ForegroundColor Gray
}

$remotes = @(& git -C $Root remote)
if ($remotes -contains "origin") {
    $origin = (& git -C $Root remote get-url origin) -join ""
    Write-Host "Push su $origin..." -ForegroundColor Cyan
    & git -C $Root push -u origin main
    if ($LASTEXITCODE -ne 0) { throw "git push fallito." }
    Write-Host "Pubblicazione completata! I tuoi amici riceveranno la v$version al prossimo avvio." -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "[!] Nessun remote 'origin' configurato." -ForegroundColor Yellow
    Write-Host "Crea una repository pubblica vuota su GitHub chiamata 'FFOnline-Mod' e poi esegui UNA VOLTA:" -ForegroundColor Yellow
    Write-Host "  git remote add origin https://github.com/Stramontante/FFOnline-Mod.git" -ForegroundColor White
    Write-Host "  git push -u origin main" -ForegroundColor White
}
$ErrorActionPreference = "Stop"
