<#
.SYNOPSIS
    Installiert / aktualisiert TrafficTrace sauber in %LocalAppData%\TrafficTrace,
    sodass die dauerhaft laufende Instanz vollständig vom Entwicklungsordner getrennt ist.
#>
param(
    [string]$TargetDir = (Join-Path $env:LOCALAPPDATA "TrafficTrace"),
    [switch]$StartAfterPublish
)

$ErrorActionPreference = "Stop"
$projectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $projectDir "TrafficTrace.csproj"

Write-Host "Stoppe eventuell laufende TrafficTrace-Instanz..." -ForegroundColor Cyan
$ProgressPreference = "SilentlyContinue"
try {
    Invoke-RestMethod -Method Post -Uri "http://localhost:5180/api/shutdown" -Headers @{ "X-TrafficTrace" = "1" } -TimeoutSec 2 | Out-Null
    Start-Sleep -Milliseconds 900
} catch {}

Get-Process -Name TrafficTrace -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

Write-Host "Aktualisiere Release-Build im Projektordner..." -ForegroundColor Cyan
dotnet build $csproj -c Release --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build fehlgeschlagen (ExitCode $LASTEXITCODE)."
}

Write-Host "Veröffentliche Release-Build nach $TargetDir ..." -ForegroundColor Cyan
dotnet publish $csproj -c Release -o $TargetDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish fehlgeschlagen (ExitCode $LASTEXITCODE)."
}

# Auf 64-Bit-Windows (x64) die ungenutzten TraceEvent-Architekturordner entfernen (~7,6 MB Ersparnis)
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::X64) {
    Remove-Item -LiteralPath (Join-Path $TargetDir "arm64"), (Join-Path $TargetDir "x86") -Recurse -Force -ErrorAction SilentlyContinue
}

# Bestehende Live-Datenbank übernehmen, falls im Zielordner keine existiert oder die Projekt-DB (inkl. WAL) neuer ist
function Get-SqliteLastWriteUtc([string]$dbPath) {
    $latest = [DateTime]::MinValue
    foreach ($suffix in @("", "-wal")) {
        $f = $dbPath + $suffix
        if (Test-Path $f) {
            $t = (Get-Item $f).LastWriteTimeUtc
            if ($t -gt $latest) { $latest = $t }
        }
    }
    return $latest
}

$srcDb = Join-Path $projectDir "storage\traffic.db"
$dstStorage = Join-Path $TargetDir "storage"
$dstDb = Join-Path $dstStorage "traffic.db"
if (Test-Path $srcDb) {
    $shouldCopyDb = -not (Test-Path $dstDb)
    if (-not $shouldCopyDb) {
        $srcTime = Get-SqliteLastWriteUtc $srcDb
        $dstTime = Get-SqliteLastWriteUtc $dstDb
        if ($srcTime -gt $dstTime) {
            $shouldCopyDb = $true
            Copy-Item $dstDb ($dstDb + ".bak") -Force -ErrorAction SilentlyContinue
        }
    }

    if ($shouldCopyDb) {
        New-Item -ItemType Directory -Force -Path $dstStorage | Out-Null
        foreach ($suffix in @("", "-wal", "-shm")) {
            $srcFile = $srcDb + $suffix
            $dstFile = $dstDb + $suffix
            if (Test-Path $srcFile) {
                Copy-Item $srcFile $dstFile -Force
            } elseif (Test-Path $dstFile) {
                Remove-Item $dstFile -Force -ErrorAction SilentlyContinue
            }
        }
        Write-Host "Aktuelle Live-Datenbank nach $dstStorage übernommen." -ForegroundColor Green
    }
}

$exePath = Join-Path $TargetDir "TrafficTrace.exe"

# Falls Autostart bereits aktiv ist, Task-Pfad auf die neue Installation aktualisieren
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
$null = schtasks.exe /Query /TN "TrafficTrace" 2>&1
$hasAutostart = ($LASTEXITCODE -eq 0)
$ErrorActionPreference = $prevEap

if ($hasAutostart) {
    & $exePath --enable-autostart
    if ($LASTEXITCODE -eq 0) {
        Write-Host "Windows-Autostart auf $exePath aktualisiert." -ForegroundColor Green
    }
}

Write-Host "Fertig! Installiert unter: $exePath" -ForegroundColor Green

if ($StartAfterPublish) {
    Start-Process -FilePath $exePath -WorkingDirectory $TargetDir
    Write-Host "TrafficTrace wurde gestartet (siehe Windows-Ausklappleiste)." -ForegroundColor Green
}
