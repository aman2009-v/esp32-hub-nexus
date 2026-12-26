[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$dataRoot = Join-Path $projectRoot ("artifacts\integration-" + (Get-Date -Format "yyyyMMddHHmmssfff"))
New-Item -ItemType Directory -Path $dataRoot -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "hub_service_v2.json") -Destination $dataRoot

$simulator = $null
$service = $null
try {
    $simulatorExe = Join-Path $projectRoot "tests\ESP32Hub.Simulator\bin\Release\net10.0-windows10.0.19041.0\ESP32HubSimulator.exe"
    $serviceExe = Join-Path $projectRoot "src\ESP32Hub.Service\bin\Release\net10.0-windows10.0.19041.0\win-x64\ESP32HubService.exe"
    $simulator = Start-Process -FilePath $simulatorExe -WindowStyle Hidden -PassThru
    Start-Sleep -Milliseconds 500

    $start = [Diagnostics.ProcessStartInfo]::new($serviceExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.Environment["ESP32HUB_DATA_DIR"] = $dataRoot
    $service = [Diagnostics.Process]::Start($start)
    Start-Sleep -Seconds 3
    if ($service.HasExited) {
        throw "Service exited early with code $($service.ExitCode)."
    }

    $clientExe = Join-Path $projectRoot "tests\ESP32Hub.IntegrationClient\bin\Release\net10.0-windows10.0.19041.0\ESP32HubIntegrationClient.exe"
    $env:ESP32HUB_TEST_PIPE = "ESP32Hub.Control.IntegrationTest"
    $env:ESP32HUB_TEST_LEGACY_PORT = "15050"
    & $clientExe
    if ($LASTEXITCODE -ne 0) {
        throw "Integration client failed with exit code $LASTEXITCODE."
    }
    Write-Host "Isolated data directory: $dataRoot"
}
finally {
    Remove-Item Env:ESP32HUB_TEST_PIPE -ErrorAction SilentlyContinue
    Remove-Item Env:ESP32HUB_TEST_LEGACY_PORT -ErrorAction SilentlyContinue
    if ($null -ne $service -and -not $service.HasExited) {
        $service.Kill()
        $null = $service.WaitForExit(3000)
    }
    if ($null -ne $simulator -and -not $simulator.HasExited) {
        $simulator.Kill()
        $null = $simulator.WaitForExit(3000)
    }
}
