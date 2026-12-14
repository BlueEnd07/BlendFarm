@echo off
rem Downloads the latest BlendFarm Server from GitHub into THIS folder and starts it.
rem No admin rights needed: the exe keeps its path, so the firewall keeps allowing it.
rem If it was running in the background, it is stopped first and restarted in the background.
cd /d "%~dp0"
set "BF_EXE=%~dp0LogicReinc.BlendFarm.Server.exe"
set "BF_BG="
for /f %%a in ('powershell -NoProfile -Command "$p = @(Get-Process -Name LogicReinc.BlendFarm.Server -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $env:BF_EXE }); if ($p.Count) { $p | Stop-Process -Force; 'yes' }"') do set "BF_BG=%%a"
if defined BF_BG (
    echo Stopped the background server for the update.
    "%BF_EXE%" --update --background
) else (
    "%BF_EXE%" --update
)
