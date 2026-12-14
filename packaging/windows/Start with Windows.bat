@echo off
rem Starts BlendFarm Server automatically in the background every time you log in to Windows.
rem No admin needed: it adds a shortcut to your Startup folder. Run it again to turn it off.
rem
rem Set the node up first (e.g. with "Connect to main PC.bat").
set "BF_SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s = [IO.File]::ReadAllText($env:BF_SELF); iex $s.Substring($s.LastIndexOf('#' + 'PS-START'))"
echo.
pause
exit /b

#PS-START
$dir = Split-Path -Parent $env:BF_SELF
$exe = Join-Path $dir 'LogicReinc.BlendFarm.Server.exe'
if (-not (Test-Path -LiteralPath $exe)) { Write-Host "LogicReinc.BlendFarm.Server.exe is not in this folder." -ForegroundColor Red; return }
$startup = [Environment]::GetFolderPath('Startup')
$link = Join-Path $startup 'BlendFarm Server.lnk'
$shell = New-Object -ComObject WScript.Shell

function Get-Running { @(Get-Process -Name 'LogicReinc.BlendFarm.Server' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -eq $exe) }) }

if (Test-Path -LiteralPath $link) {
    $target = $shell.CreateShortcut($link).TargetPath
    Write-Host "BlendFarm Server already starts with Windows ($target)." -ForegroundColor Green
    if ((Read-Host 'Turn that off? (y/n)') -match '^(y|yes)$') {
        Remove-Item -LiteralPath $link -Force
        Write-Host 'It no longer starts with Windows.'
        $running = Get-Running
        if ($running.Count -gt 0 -and (Read-Host 'It is running now. Stop it too? (y/n)') -match '^(y|yes)$') {
            $running | Stop-Process -Force
            Write-Host 'Stopped.'
        }
    }
    return
}

$settings = Join-Path $dir 'ServerSettings'
$connectTo = $null
if (Test-Path -LiteralPath $settings) { try { $connectTo = (Get-Content -Raw -LiteralPath $settings | ConvertFrom-Json).ConnectTo } catch {} }
if (-not $connectTo) {
    Write-Host 'Note: no main PC address is saved, so it will start in normal mode (needs a firewall rule).' -ForegroundColor Yellow
    Write-Host 'For PCs without admin rights, run "Connect to main PC.bat" once first.' -ForegroundColor Yellow
    if ((Read-Host 'Continue anyway? (y/n)') -notmatch '^(y|yes)$') { return }
}

# Minimized: the server hides itself straight away, so at most a blink in the taskbar
$s = $shell.CreateShortcut($link)
$s.TargetPath = $exe
$s.Arguments = '--background'
$s.WorkingDirectory = $dir
$s.WindowStyle = 7
$s.Description = 'BlendFarm render node (runs in the background)'
$s.Save()
Write-Host 'BlendFarm Server will now start in the background every time you log in.' -ForegroundColor Green
Write-Host "Shortcut: $link"

if ((Get-Running).Count -eq 0) {
    Start-Process -FilePath $exe -ArgumentList '--background' -WorkingDirectory $dir -WindowStyle Hidden
    Write-Host 'Started it in the background now as well.'
}
Write-Host 'Messages go to BlendFarmServer.log in this folder. Run "Run in background.bat" to stop it.'
