# Builds the release zips into Deploy\Release.
#   .\build-release.ps1 -Version 2.0.0
#
# Windows zips are "portable": the files sit at the top of the zip, with no subfolder.
# Unzip one over the previous version's folder and the exe keeps the same path, so
# Windows Firewall keeps the "Allow" it already has and doesn't ask for admin again.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string[]]$Runtimes = @("win-x64", "linux-x64")
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$out = Join-Path $root "Deploy\Release"
$tar = Join-Path $env:SystemRoot "System32\tar.exe"   # Windows bsdtar writes .zip with -a
New-Item -ItemType Directory -Force $out | Out-Null

$apps = @(
    @{ Project = "LogicReinc.BlendFarm";        Name = "BlendFarm" },
    @{ Project = "LogicReinc.BlendFarm.Server"; Name = "BlendFarm-Server" }
)

# The Blender add-on: the blendfarm folder inside the zip, so Blender installs it as an extension (4.2+) or a legacy add-on
$addonZip = Join-Path $out "BlendFarm-Blender-Addon-v$Version.zip"
if (Test-Path $addonZip) { Remove-Item -Force $addonZip }
& $tar -a -c -f $addonZip --exclude=__pycache__ -C (Join-Path $root "BlenderAddon") blendfarm
if ($LASTEXITCODE -ne 0) { throw "zip failed for $addonZip" }
Write-Host "Built $addonZip"

foreach ($rid in $Runtimes) {
    foreach ($app in $apps) {
        $stage = Join-Path $root "Deploy\_Stage\$($app.Name)-$rid"
        if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }

        dotnet publish (Join-Path $root $app.Project) -c Release -r $rid `
            -p:PublishSingleFile=true --self-contained true -o $stage
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($app.Project) $rid" }

        Get-ChildItem $stage -Filter *.pdb | Remove-Item -Force
        if ($rid -like "win-*") {
            # One-time firewall setup for this folder; updates then install in place and keep the rule
            Copy-Item (Join-Path $root "packaging\windows\Allow BlendFarm through Firewall.bat") $stage
            # No-admin alternative: install into the folder the firewall already allows
            Copy-Item (Join-Path $root "packaging\windows\Install into allowed folder.bat") $stage
            if ($app.Name -eq "BlendFarm-Server") {
                Copy-Item (Join-Path $root "packaging\windows\Update BlendFarm Server.bat") $stage
                # No-admin mode: the node connects out to the main PC
                Copy-Item (Join-Path $root "packaging\windows\Connect to main PC.bat") $stage
                # Hidden server and autostart at login (no admin)
                Copy-Item (Join-Path $root "packaging\windows\Run in background.bat") $stage
                Copy-Item (Join-Path $root "packaging\windows\Start with Windows.bat") $stage
            }
        }

        if ($rid -like "win-*") {
            # Portable: files at the top of the zip
            $zip = Join-Path $out "$($app.Name)-v$Version-$rid-portable.zip"
            if (Test-Path $zip) { Remove-Item -Force $zip }
            & $tar -a -c -f $zip -C $stage (Get-ChildItem $stage).Name
        }
        else {
            # Linux keeps one folder, so `unzip` doesn't spill into the current directory
            $folder = "$($app.Name)-v$Version-$rid"
            $parent = Split-Path $stage
            $named = Join-Path $parent $folder
            if (Test-Path $named) { Remove-Item -Recurse -Force $named }
            Rename-Item $stage $folder
            $zip = Join-Path $out "$folder.zip"
            if (Test-Path $zip) { Remove-Item -Force $zip }
            & $tar -a -c -f $zip -C $parent $folder
        }
        if ($LASTEXITCODE -ne 0) { throw "zip failed for $zip" }
        Write-Host "Built $zip"
    }
}
