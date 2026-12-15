param(
    [string]$InstallDir = "$env:LOCALAPPDATA\Programs\OpenInzone",
    [switch]$Autostart
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$stage = Join-Path $root 'publish-stage'

Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Write-Host "Publishing OpenInzone Tray, Daemon, and CLI..."
dotnet publish "$root\src\OpenInzone.Tray\OpenInzone.Tray.csproj" -c Release -r win-x64 --self-contained true -p:Version=1.2.1 -o $stage -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet publish "$root\src\OpenInzone.Daemon\OpenInzone.Daemon.csproj" -c Release -r win-x64 --self-contained true -p:Version=1.2.1 -o $stage -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet publish "$root\src\OpenInzone.Cli\OpenInzone.Cli.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:Version=1.2.1 -o "$stage\cli" -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item "$stage\cli\inzone.exe" "$stage\inzone.exe" -Force
Remove-Item -Recurse -Force "$stage\cli"

Stop-Process -Name inzonetray, inzoned -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item "$stage\*" $InstallDir -Recurse -Force
Remove-Item -Recurse -Force $stage

if ($Autostart) {
    Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'OpenInzone' -Value "`"$InstallDir\inzonetray.exe`""
    Write-Host "Autostart enabled in HKCU Run."
}

Write-Host "Installed OpenInzone to $InstallDir"
Write-Host "Launch with: $InstallDir\inzonetray.exe"
