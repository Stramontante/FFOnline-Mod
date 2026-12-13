@echo off
setlocal
set "FFONLINE_SELF=%~f0"
set "FFONLINE_DIR=%~dp0"
set "FFONLINE_ARGS=%*"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$c=[IO.File]::ReadAllText($env:FFONLINE_SELF);$m='#__'+'PS_START__';$i=$c.IndexOf($m);Invoke-Expression $c.Substring($i+$m.Length)"
set "ERR=%ERRORLEVEL%"
if %ERR% neq 0 if "%FFONLINE_NOPAUSE%"=="" pause
exit /b %ERR%
#__PS_START__
$ErrorActionPreference = "Stop"

# --- Configurazione GitHub (modifica qui se cambi repo o branch) ---
$Repo   = "Stramontante/FFOnline-Mod"
$Branch = "main"
# ------------------------------------------------------------------

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$SelfDir = $env:FFONLINE_DIR.TrimEnd('\')
$ConfigPath = Join-Path $SelfDir "ffonline_launcher.json"

Write-Host "=== FFOnline Co-op Launcher ===" -ForegroundColor Cyan

# Carica percorsi salvati se presenti
$cfg = $null
if (Test-Path $ConfigPath) {
    try { $cfg = Get-Content $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $cfg = $null }
}

# 1. Trova la cartella di OpenFF (dove sta OpenFF.exe)
$openFFDir = $null
$openFFCandidates = @()
if ($cfg -and $cfg.openFFDir) { $openFFCandidates += [string]$cfg.openFFDir }
$openFFCandidates += @(
    $SelfDir,
    (Join-Path $SelfDir "OpenFF"),
    (Join-Path (Split-Path $SelfDir -Parent) "OpenFF")
)
foreach ($c in $openFFCandidates) {
    if ($c -and (Test-Path (Join-Path $c "OpenFF.exe"))) { $openFFDir = $c; break }
}
while (-not $openFFDir) {
    $ans = Read-Host "Inserisci il percorso della cartella di OpenFF (dove si trova OpenFF.exe)"
    $ans = $ans.Trim().Trim('"')
    if ($ans -and (Test-Path (Join-Path $ans "OpenFF.exe"))) {
        $openFFDir = $ans
    } else {
        Write-Host "OpenFF.exe non trovato in quel percorso. Riprova." -ForegroundColor Yellow
    }
}

# 2. Trova la cartella del gioco base (Final Fantasy III (3D Remake))
$gameDir = $null
$parentOfOpenFF = Split-Path $openFFDir -Parent
$gameCandidates = @()
if ($cfg -and $cfg.gameDir) { $gameCandidates += [string]$cfg.gameDir }
$gameCandidates += @(
    (Join-Path $SelfDir "Final Fantasy III (3D Remake)"),
    (Join-Path $parentOfOpenFF "Final Fantasy III (3D Remake)"),
    "C:\Program Files (x86)\Steam\steamapps\common\Final Fantasy III",
    "C:\Program Files\Steam\steamapps\common\Final Fantasy III"
)
foreach ($c in $gameCandidates) {
    if ($c -and (Test-Path $c) -and (Test-Path (Join-Path $c "FF3_Win32.exe"))) { $gameDir = $c; break }
}
if (-not $gameDir) {
    foreach ($c in $gameCandidates) {
        if ($c -and (Test-Path $c)) { $gameDir = $c; break }
    }
}
while (-not $gameDir) {
    $ans = Read-Host "Inserisci il percorso della cartella di Final Fantasy III (3D Remake)"
    $ans = $ans.Trim().Trim('"')
    if ($ans -and (Test-Path $ans)) {
        $gameDir = $ans
    } else {
        Write-Host "Cartella non trovata. Riprova." -ForegroundColor Yellow
    }
}

# Salva i percorsi trovati per i prossimi avvii
$needSaveCfg = (-not $cfg) -or ($cfg.openFFDir -ne $openFFDir) -or ($cfg.gameDir -ne $gameDir)
if ($needSaveCfg) {
    @{ openFFDir = $openFFDir; gameDir = $gameDir } | ConvertTo-Json | Set-Content -Path $ConfigPath -Encoding UTF8
}

$ModsDir = Join-Path $openFFDir "mods"
$ModDir  = Join-Path $ModsDir "FFOnline"
$LocalModJsonPath = Join-Path $ModDir "mod.json"
$LocalDllPath     = Join-Path $ModDir "FFOnline.dll"

$localVersion = $null
$hasLocalMod = (Test-Path $LocalDllPath) -and (Test-Path $LocalModJsonPath)
if ($hasLocalMod) {
    try {
        $localObj = Get-Content $LocalModJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $localVersion = [string]$localObj.version
    } catch { $localVersion = $null }
}

# 3. Controlla aggiornamenti su GitHub
$ts = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$remoteJsonUrl = "https://raw.githubusercontent.com/$Repo/$Branch/dist/mod.json?t=$ts"
$remoteZipUrl  = "https://raw.githubusercontent.com/$Repo/$Branch/dist/FFOnline.zip?t=$ts"

try {
    $localDisplay = if ($localVersion) { "v$localVersion" } else { "nessuna" }
    Write-Host "Controllo aggiornamenti FFOnline (versione locale: $localDisplay)..." -ForegroundColor Gray
    $resp = Invoke-WebRequest -Uri $remoteJsonUrl -UseBasicParsing -TimeoutSec 5 -Headers @{ "Cache-Control" = "no-cache" }
    $remoteObj = $resp.Content | ConvertFrom-Json
    $remoteVersion = [string]$remoteObj.version

    if (-not $hasLocalMod -or $localVersion -ne $remoteVersion) {
        Write-Host "Aggiornamento disponibile: $localDisplay -> v$remoteVersion. Scaricamento..." -ForegroundColor Green
        $zipTmp = Join-Path $env:TEMP ("ffonline_" + $ts + ".zip")
        $stageTmp = Join-Path $env:TEMP ("ffonline_extract_" + $ts)
        try {
            Invoke-WebRequest -Uri $remoteZipUrl -OutFile $zipTmp -UseBasicParsing -TimeoutSec 30 -Headers @{ "Cache-Control" = "no-cache" }
            if (Test-Path $stageTmp) { Remove-Item $stageTmp -Recurse -Force }
            Expand-Archive -Path $zipTmp -DestinationPath $stageTmp -Force

            if (-not (Test-Path $ModDir)) { New-Item -ItemType Directory -Path $ModDir -Force | Out-Null }
            $hadConfig = Test-Path (Join-Path $ModDir "fellowship.json")

            $files = Get-ChildItem -Path $stageTmp -Recurse -File
            foreach ($f in $files) {
                $rel = $f.FullName.Substring($stageTmp.Length).TrimStart('\', '/')
                if ($hadConfig -and $rel -ieq "fellowship.json") {
                    continue
                }
                $dest = Join-Path $ModDir $rel
                $destParent = Split-Path $dest -Parent
                if (-not (Test-Path $destParent)) { New-Item -ItemType Directory -Path $destParent -Force | Out-Null }
                Copy-Item -Path $f.FullName -Destination $dest -Force
            }
            Write-Host "FFOnline aggiornata alla v$remoteVersion!" -ForegroundColor Green
        } finally {
            if (Test-Path $zipTmp) { Remove-Item $zipTmp -Force -ErrorAction SilentlyContinue }
            if (Test-Path $stageTmp) { Remove-Item $stageTmp -Recurse -Force -ErrorAction SilentlyContinue }
        }
    } else {
        Write-Host "FFOnline e' gia' aggiornata (v$localVersion)." -ForegroundColor Green
    }
} catch {
    Write-Host "[!] Impossibile contattare GitHub ($($_.Exception.Message))." -ForegroundColor Yellow
    if ($hasLocalMod) {
        Write-Host "Avvio la versione locale installata (v$localVersion)." -ForegroundColor Yellow
    } else {
        throw "Mod FFOnline non installata localmente e download da GitHub fallito."
    }
}

# 4. Assicura che FFOnline sia attiva in mods\loadorder.json
if (-not (Test-Path $ModsDir)) { New-Item -ItemType Directory -Path $ModsDir -Force | Out-Null }
$loadOrderPath = Join-Path $ModsDir "loadorder.json"
$modsList = @()
if (Test-Path $loadOrderPath) {
    try {
        $lo = Get-Content $loadOrderPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($lo.mods) { $modsList = @($lo.mods) }
    } catch { $modsList = @() }
}
$found = $false
foreach ($m in $modsList) {
    if ($m.name -eq "FFOnline") {
        $m.enabled = $true
        $found = $true
    }
}
if (-not $found) {
    $modsList += [PSCustomObject]@{ name = "FFOnline"; enabled = $true }
    @{ mods = @($modsList) } | ConvertTo-Json -Depth 5 | Set-Content -Path $loadOrderPath -Encoding UTF8
} elseif ($modsList.Count -gt 0) {
    @{ mods = @($modsList) } | ConvertTo-Json -Depth 5 | Set-Content -Path $loadOrderPath -Encoding UTF8
}

# 5. Avvia OpenFF
$exe = Join-Path $openFFDir "OpenFF.exe"
$argStr = "--content=`"$gameDir`""
if (-not [string]::IsNullOrWhiteSpace($env:FFONLINE_ARGS)) {
    $argStr += " " + $env:FFONLINE_ARGS
}
Write-Host "Avvio OpenFF..." -ForegroundColor Cyan
Start-Process -FilePath $exe -WorkingDirectory $openFFDir -ArgumentList $argStr
