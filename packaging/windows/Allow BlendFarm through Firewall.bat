@echo off
rem Run once per computer, from the folder you keep BlendFarm in.
rem
rem 1. Removes every old BlendFarm firewall rule. Windows makes one per folder BlendFarm was
rem    ever started from, and the "Block" ones (from a cancelled prompt) override any "Allow".
rem 2. Allows the BlendFarm exes in THIS folder, plus the BlendFarm ports for any folder.
rem
rem After this, update with the "Updates" button in BlendFarm or "Update BlendFarm Server.bat".
rem Updates install into this same folder, so the exe keeps its path and Windows never asks again.

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Asking for admin rights to set up the firewall rules...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

set "BF_DIR=%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$dir = $env:BF_DIR.TrimEnd('\');" ^
  "$tcp = 15000; $udp = 16342;" ^
  "$settings = Join-Path $dir 'ServerSettings';" ^
  "if (Test-Path $settings) { try { $s = Get-Content $settings -Raw | ConvertFrom-Json; if ($s.Port) { $tcp = $s.Port }; if ($s.BroadcastPort -gt 0) { $udp = $s.BroadcastPort } } catch {} }" ^
  "$old = @(Get-NetFirewallApplicationFilter | Where-Object { $_.Program -match '\\logicreinc\.blendfarm(\.server)?\.exe$' } | Get-NetFirewallRule) + @(Get-NetFirewallRule -DisplayName 'BlendFarm*' -ErrorAction SilentlyContinue);" ^
  "$old = @($old | Sort-Object Name -Unique);" ^
  "Write-Host ('Removing ' + $old.Count + ' old BlendFarm firewall rules...');" ^
  "if ($old.Count) { $old | Remove-NetFirewallRule };" ^
  "foreach ($exe in 'LogicReinc.BlendFarm.exe','LogicReinc.BlendFarm.Server.exe') {" ^
  "  $path = Join-Path $dir $exe;" ^
  "  if (Test-Path $path) {" ^
  "    New-NetFirewallRule -DisplayName ('BlendFarm - ' + $exe) -Direction Inbound -Action Allow -Program $path -Profile Any | Out-Null;" ^
  "    Write-Host ('Allowed ' + $path);" ^
  "  }" ^
  "}" ^
  "New-NetFirewallRule -DisplayName 'BlendFarm Server port' -Direction Inbound -Action Allow -Protocol TCP -LocalPort $tcp -Profile Any | Out-Null;" ^
  "New-NetFirewallRule -DisplayName 'BlendFarm Discovery port' -Direction Inbound -Action Allow -Protocol UDP -LocalPort $udp -Profile Any | Out-Null;" ^
  "New-NetFirewallRule -DisplayName 'BlendFarm nodes connecting in' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 15001 -Profile Any | Out-Null;" ^
  "Write-Host ('Allowed TCP ' + $tcp + ', TCP 15001 (nodes connecting in) and UDP ' + $udp + ' for BlendFarm.')"

echo.
echo Done. Keep BlendFarm in this folder and use the Updates button to update it.
pause
