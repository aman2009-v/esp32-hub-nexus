@echo off
setlocal EnableExtensions
title ESP32 Hub Nexus - Stop all

:: Services need Administrator rights. Re-launch this file elevated when needed.
net session >nul 2>&1
if not "%errorlevel%"=="0" (
  echo Requesting Administrator permission...
  powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)

echo This closes Hub Manager and Agent, then stops the Hub and RFID Login services.
echo RFID Windows sign-in will not work while these services are stopped.
echo Stopping in 2 seconds. Close this window now to cancel.
timeout /t 2 /nobreak >nul

taskkill /IM ESP32HubManager.exe /T /F >nul 2>&1
taskkill /IM ESP32HubAgent.exe /T /F >nul 2>&1

echo Stopping RFID Login Service...
call :StopAndWait RFIDLoginService

echo Stopping ESP32 Hub Nexus Service...
call :StopAndWait ESP32HubService

echo.
sc query ESP32HubService | findstr /I "STATE"
echo.
sc query ESP32HubService | findstr /I "STOPPED" >nul
if errorlevel 1 (
  echo Hub service is still running. Run this file again as Administrator.
) else (
  echo Stop completed. Use Start-ESP32Hub-All.bat to start everything again.
)
pause
exit /b

:StopAndWait
set "SERVICE_NAME=%~1"
sc stop "%SERVICE_NAME%" >nul 2>&1
for /L %%I in (1,1,20) do (
  sc query "%SERVICE_NAME%" | findstr /I "STOPPED" >nul && exit /b 0
  timeout /t 1 /nobreak >nul
)
echo %SERVICE_NAME% did not stop within 20 seconds.
for /f "tokens=3" %%P in ('sc queryex "%SERVICE_NAME%" ^| findstr /R /C:"PID.*:"') do (
  if not "%%P"=="0" (
    echo Terminating the stuck %SERVICE_NAME% process %%P...
    taskkill /PID %%P /T /F >nul 2>&1
    timeout /t 2 /nobreak >nul
  )
)
sc query "%SERVICE_NAME%" | findstr /I "STOPPED" >nul
if errorlevel 1 (
  echo %SERVICE_NAME% could not be stopped.
  exit /b 1
)
exit /b 0
