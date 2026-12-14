@echo off
rem Starts this render node in "connect out" mode: it connects to the main PC (the one running
rem the BlendFarm app) instead of waiting for it. Connecting out needs no firewall rule, so this
rem PC needs NO admin rights. The node shows up in the main PC's node list by itself.
rem
rem The address is saved: next time you can also just start LogicReinc.BlendFarm.Server.exe.
cd /d "%~dp0"

set "SAVED="
if exist ServerSettings (
    for /f "usebackq delims=" %%a in (`powershell -NoProfile -Command "try { (Get-Content -Raw ServerSettings | ConvertFrom-Json).ConnectTo } catch {}"`) do set "SAVED=%%a"
)

echo Enter the address of the main PC (the PC with the BlendFarm app open).
echo It is shown in the app's activity log, for example 192.168.1.80
if defined SAVED echo Press Enter to keep %SAVED%
echo.

set /a TRIES=0
:ask
set "MAIN="
set /p "MAIN=Main PC address: "
if "%MAIN%"=="" (
    if defined SAVED goto start_saved
    set /a TRIES+=1
    if %TRIES% geq 5 (
        echo No address entered. Run this again when you know the main PC's address.
        pause
        goto :eof
    )
    echo Please enter an address.
    goto ask
)

"%~dp0LogicReinc.BlendFarm.Server.exe" --connect-to %MAIN%
goto :eof

:start_saved
"%~dp0LogicReinc.BlendFarm.Server.exe"
