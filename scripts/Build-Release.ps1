[CmdletBinding()]
param(
    [string]$Runtime = "win-x64",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $projectRoot "artifacts"))
$publishRoot = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot "publish"))
$packageRoot = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot "ESP32Hub-Nexus"))

foreach ($path in @($artifactsRoot, $publishRoot, $packageRoot)) {
    if (-not $path.StartsWith($projectRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to use an artifact path outside the project: $path"
    }
}

if (Test-Path -LiteralPath $artifactsRoot) {
    Remove-Item -LiteralPath $artifactsRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null
New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null

if (-not $SkipTests) {
    dotnet test (Join-Path $projectRoot "tests\ESP32Hub.Protocol.Tests\ESP32Hub.Protocol.Tests.csproj") `
        -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Protocol tests failed." }
}

$projects = [ordered]@{
    Service = "src\ESP32Hub.Service\ESP32Hub.Service.csproj"
    Manager = "src\ESP32Hub.Manager\ESP32Hub.Manager.csproj"
    Agent   = "src\ESP32Hub.Agent\ESP32Hub.Agent.csproj"
}

foreach ($entry in $projects.GetEnumerator()) {
    $destination = Join-Path $publishRoot $entry.Key
    dotnet publish (Join-Path $projectRoot $entry.Value) `
        -c Release -r $Runtime --self-contained true `
        -p:PublishSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $destination --nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($entry.Key)." }
}

Copy-Item -LiteralPath $publishRoot -Destination (Join-Path $packageRoot "app") -Recurse

$firmwareSource = Join-Path $projectRoot "firmware\ESP32Hub"
$firmwareDestination = Join-Path $packageRoot "firmware\ESP32Hub"
New-Item -ItemType Directory -Path $firmwareDestination -Force | Out-Null
foreach ($sourceItem in @("ESP32Hub.ino", "platformio.ini", "README.md", "include", "src")) {
    Copy-Item -LiteralPath (Join-Path $firmwareSource $sourceItem) `
        -Destination $firmwareDestination -Recurse -Force
}

$firmwareBuild = Join-Path $firmwareSource ".pio\build\esp32dev"
$prebuiltDestination = Join-Path $firmwareDestination "prebuilt"
if (Test-Path -LiteralPath (Join-Path $firmwareBuild "firmware.bin")) {
    New-Item -ItemType Directory -Path $prebuiltDestination -Force | Out-Null
    foreach ($binaryName in @("bootloader.bin", "partitions.bin", "firmware.bin")) {
        $binaryPath = Join-Path $firmwareBuild $binaryName
        if (Test-Path -LiteralPath $binaryPath) {
            Copy-Item -LiteralPath $binaryPath -Destination $prebuiltDestination -Force
        }
    }
    @"
These binaries were produced by a verified ESP32 Dev Module Huge APP build.
The Arduino IDE or PlatformIO source is included for normal installation so
all required boot and partition offsets are selected automatically.
"@ | Set-Content -LiteralPath (Join-Path $prebuiltDestination "README.txt") -Encoding UTF8
}

Copy-Item -LiteralPath (Join-Path $projectRoot "docs") -Destination (Join-Path $packageRoot "docs") -Recurse
Copy-Item -LiteralPath (Join-Path $projectRoot "installer") -Destination (Join-Path $packageRoot "installer") -Recurse
Copy-Item -LiteralPath (Join-Path $projectRoot "README.md") -Destination $packageRoot
foreach ($helper in @("Start-ESP32Hub-All.bat", "Stop-ESP32Hub-All.bat")) {
    $helperPath = Join-Path $projectRoot $helper
    if (Test-Path -LiteralPath $helperPath) {
        Copy-Item -LiteralPath $helperPath -Destination $packageRoot -Force
    }
}

$hashes = Get-ChildItem -LiteralPath $packageRoot -File -Recurse |
    Sort-Object FullName |
    ForEach-Object {
        [pscustomobject]@{
            Path = $_.FullName.Substring($packageRoot.Length + 1)
            Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    }
$hashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $packageRoot "SHA256SUMS.json") -Encoding UTF8

$zipPath = Join-Path $artifactsRoot "ESP32Hub-Nexus-1.0.7-win-x64.zip"
Compress-Archive -LiteralPath $packageRoot -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "Release package: $packageRoot"
Write-Host "Portable ZIP:    $zipPath"
