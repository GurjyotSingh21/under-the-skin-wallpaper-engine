# Builds underTheSkin and installs it for the current user only. No admin rights needed.
#   powershell -ExecutionPolicy Bypass -File install.ps1            # build + install
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall # remove app and shortcuts
param([switch]$Uninstall)

$ErrorActionPreference = 'Stop'
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\underTheSkin'
$desktop = [Environment]::GetFolderPath('Desktop') # follows a OneDrive-redirected Desktop
$startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$shortcuts = @((Join-Path $startMenu 'underTheSkin.lnk'), (Join-Path $desktop 'underTheSkin.lnk'))
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

# Files are locked while it runs.
Get-Process underTheSkin -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

# Leftovers from when the app was called Underlay.
Remove-Item (Join-Path $env:LOCALAPPDATA 'Programs\Underlay') -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $startMenu 'Underlay.lnk'), (Join-Path $desktop 'Underlay.lnk') -Force -ErrorAction SilentlyContinue

if ($Uninstall) {
    Remove-Item $installDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $shortcuts -Force -ErrorAction SilentlyContinue
    Write-Host "underTheSkin removed. Your library is still in $env:LOCALAPPDATA\underTheSkin (delete it to wipe everything)."
    return
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
& $dotnet publish (Join-Path $PSScriptRoot 'UnderTheSkin.csproj') -c Release -o $installDir
if ($LASTEXITCODE -ne 0) { throw "Build failed (exit code $LASTEXITCODE)." }

$exe = Join-Path $installDir 'underTheSkin.exe'
$shell = New-Object -ComObject WScript.Shell
foreach ($shortcut in $shortcuts) {
    $link = $shell.CreateShortcut($shortcut)
    $link.TargetPath = $exe
    $link.WorkingDirectory = $installDir
    $link.IconLocation = "$exe,0"
    $link.Description = 'Live wallpapers behind your desktop icons'
    $link.Save()
}

Write-Host "Installed to $installDir with Start menu and Desktop shortcuts. Launch it from either shortcut."
