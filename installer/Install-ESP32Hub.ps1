[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path $env:ProgramFiles "ESP32 Hub Nexus"),
    [switch]$SkipLegacyMigration
)

$ErrorActionPreference = "Stop"
$principal = New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this installer from an Administrator PowerShell window."
}

$packageRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$appRoot = Join-Path $packageRoot "app"
$serviceSource = Join-Path $appRoot "Service"
$managerSource = Join-Path $appRoot "Manager"
$agentSource = Join-Path $appRoot "Agent"
foreach ($required in @(
    (Join-Path $serviceSource "ESP32HubService.exe"),
    (Join-Path $managerSource "ESP32HubManager.exe"),
    (Join-Path $agentSource "ESP32HubAgent.exe"))) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Release file is missing: $required. Run scripts\Build-Release.ps1 first."
    }
}

$dataRoot = Join-Path $env:ProgramData "ESP32Hub"
$statePath = Join-Path $dataRoot "installer-state.json"
New-Item -ItemType Directory -Path $dataRoot -Force | Out-Null
Start-Transcript -LiteralPath (Join-Path $dataRoot "installer-latest.log") -Force | Out-Null

function Stop-ServiceBounded {
    param(
        [Parameter(Mandatory)]
        [string]$Name,
        [int]$TimeoutSeconds = 8
    )

    $service = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction SilentlyContinue
    if ($null -eq $service -or $service.State -eq "Stopped") {
        return
    }

    Write-Host "Stopping $Name..."
    & sc.exe stop $Name | Out-Null
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        Start-Sleep -Milliseconds 250
        $service = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction SilentlyContinue
        if ($null -eq $service -or $service.State -eq "Stopped") {
            return
        }
    } while ([DateTime]::UtcNow -lt $deadline)

    $serviceProcessId = [int]$service.ProcessId
    if ($serviceProcessId -gt 0) {
        Write-Warning "$Name did not stop within $TimeoutSeconds seconds. Terminating its dedicated process $serviceProcessId."
        Stop-Process -Id $serviceProcessId -Force -ErrorAction Stop
        Start-Sleep -Milliseconds 700
    }

    $service = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction SilentlyContinue
    if ($null -ne $service -and $service.State -ne "Stopped") {
        throw "$Name is still $($service.State) after its stop timeout."
    }
}

function ConvertTo-ServiceDependencyArray {
    param([object]$Value)

    @(@($Value) |
        Where-Object {
            $_ -is [string] -and
            -not [string]::IsNullOrWhiteSpace([string]$_) -and
            $_ -ne "ESP32HubService"
        } |
        ForEach-Object { [string]$_ })
}

$rfidService = Get-Service -Name "RFIDLoginService" -ErrorAction SilentlyContinue
$rfidWasRunning = $null -ne $rfidService -and $rfidService.Status -eq "Running"
$rfidShouldRun = $null -ne $rfidService -and (
    $rfidWasRunning -or $rfidService.StartType -eq "Automatic")
$previousState = if (Test-Path -LiteralPath $statePath) {
    Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json
} else {
    $null
}
$originalRfidDependencies = @(if (
    $null -ne $previousState -and
    $null -ne $previousState.originalRfidDependencies) {
    ConvertTo-ServiceDependencyArray $previousState.originalRfidDependencies
} elseif ($null -ne $rfidService) {
    ConvertTo-ServiceDependencyArray @($rfidService.ServicesDependedOn.Name)
} else {
    [string[]]@()
})
$oldHub = Get-Service -Name "ESP32HubService_1" -ErrorAction SilentlyContinue
$oldHubStartType = if (
    $null -ne $previousState -and
    $null -ne $previousState.oldHubStartType) {
    [string]$previousState.oldHubStartType
} elseif ($null -ne $oldHub) {
    [string]$oldHub.StartType
} else {
    $null
}

$state = [ordered]@{
    installedAt = [DateTimeOffset]::Now
    installRoot = $InstallRoot
    rfidServicePresent = $null -ne $rfidService
    originalRfidDependencies = @($originalRfidDependencies)
    oldHubServicePresent = $null -ne $oldHub
    oldHubStartType = $oldHubStartType
}
$state | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $statePath -Encoding UTF8

if (-not $SkipLegacyMigration) {
    & (Join-Path $PSScriptRoot "Migrate-LegacyConfig.ps1")
}

New-Item -ItemType Directory -Path $InstallRoot -Force | Out-Null
Stop-Process -Name "ESP32HubManager" -Force -ErrorAction SilentlyContinue
Stop-Process -Name "ESP32HubAgent" -Force -ErrorAction SilentlyContinue

$newService = Get-Service -Name "ESP32HubService" -ErrorAction SilentlyContinue
if ($null -ne $newService) {
    if ($rfidWasRunning) {
        Stop-ServiceBounded -Name "RFIDLoginService"
    }
    Stop-ServiceBounded -Name "ESP32HubService"
}

foreach ($component in @("Service", "Manager", "Agent")) {
    $destination = Join-Path $InstallRoot $component
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Copy-Item -Path (Join-Path $appRoot "$component\*") -Destination $destination -Recurse -Force
}
Copy-Item -LiteralPath (Join-Path $packageRoot "firmware") -Destination (Join-Path $InstallRoot "firmware") -Recurse -Force
Copy-Item -LiteralPath (Join-Path $packageRoot "docs") -Destination (Join-Path $InstallRoot "docs") -Recurse -Force

$serviceExe = Join-Path $InstallRoot "Service\ESP32HubService.exe"
if ($null -eq $newService) {
    & sc.exe create "ESP32HubService" `
        binPath= "`"$serviceExe`"" `
        start= auto `
        obj= LocalSystem `
        DisplayName= "ESP32 Hub Nexus Service" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Windows could not create ESP32HubService." }
} else {
    & sc.exe config "ESP32HubService" `
        binPath= "`"$serviceExe`"" `
        start= auto `
        obj= LocalSystem `
        DisplayName= "ESP32 Hub Nexus Service" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Windows could not update ESP32HubService." }
}
& sc.exe description "ESP32HubService" "Hybrid USB, Wi-Fi and Bluetooth ESP32 gateway with legacy RFID login compatibility." | Out-Null
& sc.exe failure "ESP32HubService" reset= 86400 actions= restart/3000/restart/10000/restart/30000 | Out-Null
& sc.exe failureflag "ESP32HubService" 1 | Out-Null

if ($null -ne $oldHub) {
    Stop-Service -Name "ESP32HubService_1" -Force -ErrorAction SilentlyContinue
    Set-Service -Name "ESP32HubService_1" -StartupType Disabled
}

if ($null -ne $rfidService) {
    $dependencies = @(@($originalRfidDependencies) + @("ESP32HubService")) |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        Select-Object -Unique
    & sc.exe config "RFIDLoginService" depend= ($dependencies -join "/") | Out-Null
}

$agentExe = Join-Path $InstallRoot "Agent\ESP32HubAgent.exe"
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
New-Item -Path $runKey -Force | Out-Null
New-ItemProperty -Path $runKey -Name "ESP32HubAgent" -Value "`"$agentExe`"" -PropertyType String -Force | Out-Null

$managerExe = Join-Path $InstallRoot "Manager\ESP32HubManager.exe"
$desktop = [Environment]::GetFolderPath("Desktop")
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $desktop "ESP32 Hub Manager.lnk"))
$shortcut.TargetPath = $managerExe
$shortcut.WorkingDirectory = Split-Path -Parent $managerExe
$shortcut.Description = "ESP32 Hub Nexus Manager"
$shortcut.IconLocation = "$managerExe,0"
$shortcut.Save()

Start-Service -Name "ESP32HubService"
Start-Sleep -Seconds 2
$installed = Get-Service -Name "ESP32HubService"
if ($installed.Status -ne "Running") {
    throw "ESP32HubService was installed but did not remain running. Check $dataRoot\Logs."
}
if ($rfidShouldRun) {
    $rfidAfterInstall = Get-Service -Name "RFIDLoginService" -ErrorAction SilentlyContinue
    if ($null -ne $rfidAfterInstall -and $rfidAfterInstall.Status -ne "Running") {
        Start-Service -Name "RFIDLoginService"
    }
}

Start-Process -FilePath $agentExe -WindowStyle Hidden
Write-Host "ESP32 Hub Nexus installed successfully."
Write-Host "Service: $($installed.Status), Automatic, LocalSystem (available before sign-in)"
Write-Host "Manager: $managerExe"
Write-Host "Logs:    $dataRoot\Logs"
Write-Host ""
Write-Host "Installation complete. You may close this PowerShell window."
Stop-Transcript | Out-Null
