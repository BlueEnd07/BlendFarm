@echo off
rem Runs BlendFarm Server in the background: no window, nothing in the taskbar.
rem Run it again to stop it. Messages go to BlendFarmServer.log in this folder.
rem
rem Set the node up first (e.g. with "Connect to main PC.bat"): the background
rem server uses the saved settings.
set "BF_SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s = [IO.File]::ReadAllText($env:BF_SELF); iex $s.Substring($s.LastIndexOf('#' + 'PS-START'))"
echo.
pause
exit /b

#PS-START
$dir = Split-Path -Parent $env:BF_SELF
$exe = Join-Path $dir 'LogicReinc.BlendFarm.Server.exe'
$log = Join-Path $dir 'BlendFarmServer.log'
if (-not (Test-Path -LiteralPath $exe)) { Write-Host "LogicReinc.BlendFarm.Server.exe is not in this folder." -ForegroundColor Red; return }

function Get-Running { @(Get-Process -Name 'LogicReinc.BlendFarm.Server' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -eq $exe) }) }

$running = Get-Running
if ($running.Count -gt 0) {
    Write-Host "BlendFarm Server is running in the background (started $($running[0].StartTime))." -ForegroundColor Green
    if ((Read-Host 'Stop it? (y/n)') -match '^(y|yes)$') {
        $running | Stop-Process -Force
        Write-Host 'Stopped.'
    }
    return
}

$settings = Join-Path $dir 'ServerSettings'
$connectTo = $null
if (Test-Path -LiteralPath $settings) { try { $connectTo = (Get-Content -Raw -LiteralPath $settings | ConvertFrom-Json).ConnectTo } catch {} }
if (-not $connectTo) {
    Write-Host 'Note: no main PC address is saved, so it starts in normal mode (needs a firewall rule).' -ForegroundColor Yellow
    Write-Host 'For PCs without admin rights, run "Connect to main PC.bat" once first, close it, then run this again.' -ForegroundColor Yellow
}

Start-Process -FilePath $exe -ArgumentList '--background' -WorkingDirectory $dir -WindowStyle Hidden
Start-Sleep -Seconds 4
if ((Get-Running).Count -gt 0) {
    Write-Host 'BlendFarm Server is now running in the background.' -ForegroundColor Green
    if ($connectTo) { Write-Host "It connects to the main PC at $connectTo." }
    Write-Host "Messages: $log"
    Write-Host 'Run this file again to stop it.'
} else {
    Write-Host 'It did not keep running. Last lines of the log:' -ForegroundColor Red
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 8 }
}
