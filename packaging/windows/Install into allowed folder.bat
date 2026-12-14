@echo off
rem Installs this BlendFarm into the folder Windows Firewall already allows, so no admin password is needed.
rem
rem Double-click it from the folder you just unzipped the new BlendFarm into. It:
rem   1. finds the BlendFarm folder on this PC that already has a firewall "Allow" rule
rem      (for this network type, and no "Block" rule overriding it),
rem   2. moves the old program files there into Backup\<old version>_<date>,
rem   3. copies the new program files in.
rem Settings, nodes, history and downloaded Blender versions in that folder are kept.
rem It asks before changing anything.
set "BF_SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s = [IO.File]::ReadAllText($env:BF_SELF); iex $s.Substring($s.LastIndexOf('#' + 'PS-START'))"
echo.
pause
exit /b

#PS-START
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $env:BF_SELF
$exeNames = 'LogicReinc.BlendFarm.exe', 'LogicReinc.BlendFarm.Server.exe'
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())

function Full([string]$p) { try { [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($p)) } catch { $p } }

function Test-Writable([string]$dir) {
    try { $f = Join-Path $dir ('.write-test-' + [guid]::NewGuid().ToString('N')); [IO.File]::WriteAllText($f, ''); Remove-Item $f -Force; $true } catch { $false }
}

# Program files only (what a release zip contains), never settings or data
function Get-ProgramFiles([string]$dir) {
    $files = @(Get-ChildItem -LiteralPath $dir -File | Where-Object {
        $_.Extension -in '.exe', '.dll', '.pdb', '.bat', '.py', '.so' -or $_.Name -like '*.runtimeconfig.json'
    } | ForEach-Object { $_.Name })
    $img = Join-Path $dir 'Images'
    if (Test-Path -LiteralPath $img) {
        $files += Get-ChildItem -LiteralPath $img -File -Recurse | ForEach-Object { $_.FullName.Substring($dir.TrimEnd('\').Length + 1) }
    }
    @($files)
}

# Firewall rules store paths lower-case; get the folder's real name
function Get-RealPath([string]$path) {
    $full = Full $path
    $root = [IO.Path]::GetPathRoot($full)
    $real = $root.ToUpper()
    foreach ($part in $full.Substring($root.Length).Split('\', [StringSplitOptions]::RemoveEmptyEntries)) {
        $match = Get-ChildItem -LiteralPath $real -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq $part } | Select-Object -First 1
        $real = Join-Path $real $(if ($match) { $match.Name } else { $part })
    }
    $real
}

function Get-Version([string]$exe) {
    if (-not (Test-Path -LiteralPath $exe)) { return $null }
    $v = (Get-Item -LiteralPath $exe).VersionInfo
    "$($v.FileMajorPart).$($v.FileMinorPart).$($v.FileBuildPart)"
}

# Read the firewall (no admin needed)
$policy = New-Object -ComObject HNetCfg.FwPolicy2
$active = [int]$policy.CurrentProfileTypes
$rules = @($policy.Rules | Where-Object { $_.ApplicationName -and $_.ApplicationName -match 'blendfarm' -and $_.Direction -eq 1 -and $_.Enabled } | ForEach-Object {
    [pscustomobject]@{ Path = (Full $_.ApplicationName); Allow = ($_.Action -eq 1); Profiles = [int]$_.Profiles; Protocol = [int]$_.Protocol }
})

# Allowed = Allow rule (TCP or any) on an active network type, and no Block rule on an active network type
function Test-Allowed([string]$exe) {
    $allowed = 0
    foreach ($r in $rules | Where-Object { $_.Path -eq (Full $exe) }) {
        $p = if ($r.Profiles -eq 0x7FFFFFFF) { $active } else { $r.Profiles -band $active }
        if ($p -eq 0) { continue }
        if (-not $r.Allow) { return 0 }
        if ($r.Protocol -eq 6 -or $r.Protocol -eq 256) { $allowed = $allowed -bor $p }
    }
    $allowed
}

$didSomething = $false
foreach ($name in $exeNames) {
    $newExe = Join-Path $here $name
    if (-not (Test-Path -LiteralPath $newExe)) { continue }
    $label = if ($name -like '*Server*') { 'BlendFarm Server' } else { 'BlendFarm' }
    Write-Host ''
    Write-Host "== $label $(Get-Version $newExe) ==" -ForegroundColor Cyan

    if ((Test-Allowed $newExe) -ne 0) {
        Write-Host 'This folder is already allowed through the firewall. Nothing to do, just run it from here.' -ForegroundColor Green
        continue
    }

    $candidates = $rules | Where-Object { (Split-Path -Leaf $_.Path) -eq $name } | Select-Object -ExpandProperty Path -Unique | Where-Object {
        $dir = Split-Path -Parent $_
        ($_ -ne (Full $newExe)) -and -not $dir.StartsWith($temp, 'OrdinalIgnoreCase') -and (Test-Path -LiteralPath $dir) -and (Test-Writable $dir) -and ((Test-Allowed $_) -ne 0)
    } | ForEach-Object {
        [pscustomobject]@{
            Exe = $_; Dir = (Split-Path -Parent $_)
            All = ((Test-Allowed $_) -eq $active)
            Time = if (Test-Path -LiteralPath $_) { (Get-Item -LiteralPath $_).LastWriteTime } else { [datetime]::MinValue }
        }
    } | Sort-Object @{ e = 'All'; Descending = $true }, @{ e = 'Time'; Descending = $true }

    $target = @($candidates)[0]
    if (-not $target) {
        Write-Host 'No folder on this PC is allowed through the firewall for this program yet.' -ForegroundColor Yellow
        Write-Host 'Keep BlendFarm in this folder and have an admin double-click "Allow BlendFarm through Firewall.bat" here once.'
        continue
    }

    # Firewall stores paths lower-case; show the real folder name
    $targetDir = Get-RealPath $target.Dir
    $targetExe = Join-Path $targetDir $name
    $oldVersion = Get-Version $targetExe
    Write-Host "Allowed folder found: $targetDir"
    Write-Host "  It has: $(if ($oldVersion) { 'v' + $oldVersion } else { 'no BlendFarm exe (deleted), the rule is still there' })"
    if (-not $target.All) { Write-Host '  Note: its rule only covers some of your network types. If nodes cannot connect, run the firewall script once.' -ForegroundColor Yellow }

    $answer = Read-Host "Back up the old program files there and install $(Get-Version $newExe) into that folder? (y/n)"
    if ($answer -notmatch '^(y|yes)$') { Write-Host 'Skipped.'; continue }

    # It must not be running
    while (Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ((Full $_.Path) -eq (Full $targetExe)) }) {
        Read-Host "$label is running from that folder. Close it, then press Enter"
    }

    $stamp = Get-Date -Format 'yyyy-MM-dd_HH-mm'
    $backup = Join-Path $targetDir ("Backup\" + $(if ($oldVersion) { "v$oldVersion" } else { 'old' }) + "_$stamp")
    $oldFiles = Get-ProgramFiles $targetDir
    $newFiles = Get-ProgramFiles $here
    $moved = @()
    try {
        New-Item -ItemType Directory -Force -Path $backup | Out-Null
        foreach ($rel in $oldFiles) {
            $src = Join-Path $targetDir $rel
            $dst = Join-Path $backup $rel
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
            Move-Item -LiteralPath $src -Destination $dst -Force
            $moved += $rel
        }
        # Settings stay in place; keep a copy in the backup too
        foreach ($settings in 'ServerSettings', 'ClientSettings', 'settings.json') {
            $s = Join-Path $targetDir $settings
            if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination $backup -Force }
        }
        foreach ($rel in $newFiles) {
            $dst = Join-Path $targetDir $rel
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
            Copy-Item -LiteralPath (Join-Path $here $rel) -Destination $dst -Force
        }
    }
    catch {
        Write-Host "Failed: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host 'Putting the old files back...'
        foreach ($rel in $newFiles) { if ($rel -notin $moved) { Remove-Item -LiteralPath (Join-Path $targetDir $rel) -Force -ErrorAction SilentlyContinue } }
        foreach ($rel in $moved) { Move-Item -LiteralPath (Join-Path $backup $rel) -Destination (Join-Path $targetDir $rel) -Force -ErrorAction SilentlyContinue }
        continue
    }

    $didSomething = $true
    Write-Host "Installed $label $(Get-Version $targetExe) into $targetDir" -ForegroundColor Green
    Write-Host "Old program files: $backup"
    Write-Host "From now on, run it from that folder (and update it with the Updates button / Update BlendFarm Server.bat)."
    if ((Read-Host "Start $label from there now? (y/n)") -match '^(y|yes)$') {
        Start-Process -FilePath $targetExe -WorkingDirectory $targetDir -ArgumentList '--no-relocate'
    }
}

if (-not $didSomething) { Write-Host ''; Write-Host 'Nothing was changed.' }
