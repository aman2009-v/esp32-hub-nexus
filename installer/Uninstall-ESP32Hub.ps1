[CmdletBinding()]
param(
    [switch]$PurgeConfiguration
)

$ErrorActionPreference = "Stop"
$principal = New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this uninstaller from an Administrator PowerShell window."
}

$dataRoot = Join-Path $env:ProgramData "ESP32Hub"
$statePath = Join-Path $dataRoot "installer-state.json"
$state = if (Test-Path -LiteralPath $statePath) {
    Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json
} else {
    $null
}
$installRoot = if ($state.installRoot) {
    [System.IO.Path]::GetFullPath([string]$state.installRoot)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $env:ProgramFiles "ESP32 Hub Nexus"))
}
if (-not $installRoot.StartsWith(
        [System.IO.Path]::GetFullPath($env:ProgramFiles),
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to remove an install folder outside Program Files: $installRoot"
}

Stop-Process -Name "ESP32HubAgent" -Force -ErrorAction SilentlyContinue
Stop-Process -Name "ESP32HubManager" -Force -ErrorAction SilentlyContinue
Stop-Service -Name "ESP32HubService" -Force -ErrorAction SilentlyContinue
if (Get-Service -Name "ESP32HubService" -ErrorAction SilentlyContinue) {
    & sc.exe delete "ESP32HubService" | Out-Null
}

if ($state.rfidServicePresent -and (Get-Service -Name "RFIDLoginService" -ErrorAction SilentlyContinue)) {
    $dependencies = @($state.originalRfidDependencies)
    & sc.exe config "RFIDLoginService" depend= ($dependencies -join "/") | Out-Null
}
if ($state.oldHubServicePresent -and (Get-Service -Name "ESP32HubService_1" -ErrorAction SilentlyContinue)) {
    if ($state.oldHubStartType -eq "Automatic") {
        Set-Service -Name "ESP32HubService_1" -StartupType Automatic
    } elseif ($state.oldHubStartType -eq "Manual") {
        Set-Service -Name "ESP32HubService_1" -StartupType Manual
    }
}

Remove-ItemProperty `
    -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" `
    -Name "ESP32HubAgent" `
    -ErrorAction SilentlyContinue
$shortcut = Join-Path ([Environment]::GetFolderPath("Desktop")) "ESP32 Hub Manager.lnk"
Remove-Item -LiteralPath $shortcut -Force -ErrorAction SilentlyContinue

if (Test-Path -LiteralPath $installRoot) {
    Remove-Item -LiteralPath $installRoot -Recurse -Force
}
if ($PurgeConfiguration -and (Test-Path -LiteralPath $dataRoot)) {
    Remove-Item -LiteralPath $dataRoot -Recurse -Force
}

Write-Host "ESP32 Hub Nexus was removed."
if (-not $PurgeConfiguration) {
    Write-Host "Configuration and logs were preserved at $dataRoot"
}
