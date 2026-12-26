@echo off
setlocal EnableExtensions
title ESP32 Hub Nexus - Start all

:: Services need Administrator rights. Re-launch this file elevated when needed.
net session >nul 2>&1
if not "%errorlevel%"=="0" (
  echo Requesting Administrator permission...
  powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)

set "APP_ROOT=%ProgramFiles%\ESP32 Hub Nexus"
set "SERVICE_EXE=%APP_ROOT%\Service\ESP32HubService.exe"
set "AGENT_EXE=%APP_ROOT%\Agent\ESP32HubAgent.exe"
set "MANAGER_EXE=%APP_ROOT%\Manager\ESP32HubManager.exe"

if not exist "%SERVICE_EXE%" (
  echo.
  echo ESP32 Hub Nexus is not installed at:
  echo %APP_ROOT%
  echo Run installer\Install-ESP32Hub.cmd from the release package first.
  pause
  exit /b 1
)

echo Starting ESP32 Hub Nexus Service...
sc start ESP32HubService >nul 2>&1

echo Starting RFID Login Service...
sc start RFIDLoginService >nul 2>&1

if exist "%AGENT_EXE%" (
  tasklist /FI "IMAGENAME eq ESP32HubAgent.exe" /NH | find /I "ESP32HubAgent.exe" >nul || start "ESP32 Hub Agent" "%AGENT_EXE%"
)

if exist "%MANAGER_EXE%" (
  tasklist /FI "IMAGENAME eq ESP32HubManager.exe" /NH | find /I "ESP32HubManager.exe" >nul || start "ESP32 Hub Manager" "%MANAGER_EXE%"
)

timeout /t 4 /nobreak >nul
echo.
sc query ESP32HubService | findstr /I "STATE"
echo.
echo Hub, RFID bridge, Agent, and Manager start request completed.
echo Close Arduino Serial Monitor before connecting to the ESP32 on COM3.
pause
