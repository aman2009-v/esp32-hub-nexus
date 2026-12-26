[CmdletBinding()]
param(
    [string]$LegacyConfig = (Join-Path $env:ProgramData "ESP32Hub\hub_config.json"),
    [string]$NewServiceConfig = (Join-Path $env:ProgramData "ESP32Hub\hub_service_v2.json"),
    [string]$AutomationConfig = (Join-Path $env:LocalAppData "ESP32Hub\automations.json"),
    [switch]$Force
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $LegacyConfig)) {
    Write-Host "No legacy configuration found at $LegacyConfig"
    return
}

$legacy = Get-Content -Raw -LiteralPath $LegacyConfig | ConvertFrom-Json
$backupRoot = Join-Path (Split-Path -Parent $NewServiceConfig) "Migration"
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
Copy-Item -LiteralPath $LegacyConfig -Destination (Join-Path $backupRoot "hub_config-$stamp.json") -Force

$activeProfile = if ($legacy.active_profile) { [string]$legacy.active_profile } else { "Main" }
$profileProperty = $legacy.profiles.PSObject.Properties |
    Where-Object { $_.Name -ieq $activeProfile } |
    Select-Object -First 1
$legacyDevices = if ($null -ne $profileProperty) { @($profileProperty.Value) } else { @() }

$typeMap = @{
    POT = "Potentiometer"
    POTENTIOMETER = "Potentiometer"
    BUTTON = "Button"
    LED = "Led"
    RGB_LED = "RgbLed"
    BUZZER = "Buzzer"
    DIGITAL_IN = "DigitalInput"
    DIGITAL_OUT = "DigitalOutput"
    RC522 = "Rc522"
    PIR = "Pir"
    IR_SENSOR = "IrSensor"
    LDR = "Ldr"
}

$devices = @()
foreach ($item in $legacyDevices) {
    if ($null -eq $item) { continue }
    $legacyType = ([string]$item.type).ToUpperInvariant()
    $type = if ($typeMap.ContainsKey($legacyType)) { $typeMap[$legacyType] } else { "DigitalInput" }
    $pins = @($item.pins) | ForEach-Object { [int]$_ } | Where-Object { $_ -ge 0 }
    $name = [string]$item.name
    if ([string]::IsNullOrWhiteSpace($name)) { continue }
    $devices += [ordered]@{
        id = if ($item.id) { [string]$item.id } else { "legacy-" + [guid]::NewGuid().ToString("N") }
        name = $name
        type = $type
        pins = $pins
        enabled = if ($null -ne $item.enabled) { [bool]$item.enabled } else { $true }
        settings = [ordered]@{}
    }
}

if ($Force -or -not (Test-Path -LiteralPath $NewServiceConfig)) {
    $serviceConfig = [ordered]@{
        schemaVersion = 2
        transportPriority = @("Usb", "Wifi", "Bluetooth")
        usb = [ordered]@{ enabled = $true; port = "AUTO"; baudRate = 115200 }
        wifi = [ordered]@{ enabled = $true; host = "esp32-hub.local"; port = 5052; connectTimeoutMs = 2500 }
        bluetooth = [ordered]@{ enabled = $true; port = ""; baudRate = 115200 }
        legacyPort = 5050
        controlPipeName = "ESP32Hub.Control.v2"
        reconnectDelayMs = 1500
        handshakeTimeoutMs = 2500
        logRetentionDays = 21
        logFileSizeMb = 10
        cachedDevices = $devices
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $NewServiceConfig) -Force | Out-Null
    $serviceConfig | ConvertTo-Json -Depth 12 |
        Set-Content -LiteralPath $NewServiceConfig -Encoding UTF8
    Write-Host "Migrated service configuration and $($devices.Count) cached device(s)."
} else {
    Write-Host "Kept existing v2 service configuration."
}

if (($Force -or -not (Test-Path -LiteralPath $AutomationConfig)) -and $legacy.automations) {
    $rules = @()
    foreach ($item in @($legacy.automations)) {
        $actions = @()
        foreach ($action in @($item.actions)) {
            $actions += [ordered]@{
                kind = [string]$action.kind
                target = [string]$action.target
                value = [string]$action.value
                repeat = if ($action.repeat) { [int]$action.repeat } else { 1 }
            }
        }
        $rules += [ordered]@{
            id = if ($item.id) { [string]$item.id } else { "legacy-rule-" + [guid]::NewGuid().ToString("N") }
            name = [string]$item.name
            enabled = if ($null -ne $item.enabled) { [bool]$item.enabled } else { $true }
            profile = $activeProfile
            trigger = [string]$item.trigger
            device = [string]$item.device
            match = [string]$item.match
            cooldownMs = if ($item.cooldown_ms) { [int]$item.cooldown_ms } else { 750 }
            actions = $actions
        }
    }
    $automation = [ordered]@{
        schemaVersion = 2
        activeProfile = $activeProfile
        profiles = @($legacy.profiles.PSObject.Properties.Name)
        rules = $rules
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $AutomationConfig) -Force | Out-Null
    $automation | ConvertTo-Json -Depth 12 |
        Set-Content -LiteralPath $AutomationConfig -Encoding UTF8
    Write-Host "Migrated $($rules.Count) automation rule(s)."
}
