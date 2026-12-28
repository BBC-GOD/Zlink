@echo off
setlocal
title Zlink build
cd /d "%~dp0"

echo.
echo  Zlink build
echo  ---------------

where dotnet >nul 2>nul
if errorlevel 1 (
  echo  .NET 8 SDK was not found.
  echo  Install it from https://dotnet.microsoft.com/download/dotnet/8.0 and run this file again.
  goto :fail
)

echo  [1/3] Getting scrcpy and adb...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0get-scrcpy.ps1" -Out "%~dp0scrcpy" -From "%~dp0publish\scrcpy"
if errorlevel 1 goto :noscrcpy

if not exist "vcam\UnityCaptureFilter64.dll" powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0get-vcam.ps1" -Out "%~dp0vcam"
if not exist "vcam\UnityCaptureFilter64.dll" echo  Camera driver not downloaded: the webcam preview will work, but other apps will not see it.

echo  [2/3] Building the app...
rem A running Zlink, adb or scrcpy from the last build locks its files, so stop those first.
set "ZL_PUB=%~dp0publish\"
powershell -NoProfile -Command "Get-Process Zlink,adb,scrcpy -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($env:ZL_PUB, 'OrdinalIgnoreCase') } | Stop-Process -Force"
if exist publish rmdir /s /q publish
if exist "publish\Zlink.exe" (
  echo  The old publish folder is in use. Close Zlink and run this file again.
  goto :fail
)
dotnet publish Zlink.csproj -c Release -r win-x64 --self-contained true -p:DebugType=none -p:DebugSymbols=false -o publish
if errorlevel 1 goto :fail

echo  [3/3] Adding scrcpy to the build...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0get-scrcpy.ps1" -Out "%~dp0publish\scrcpy" -From "%~dp0scrcpy"
if errorlevel 1 goto :noscrcpy
if exist "vcam" xcopy "vcam" "publish\vcam\" /E /I /Y /Q >nul

echo.
echo  Done. Run publish\Zlink.exe
start "" explorer "%~dp0publish"
pause
exit /b 0

:noscrcpy
echo.
echo  scrcpy is missing, so the build is not complete.
echo  Check your internet connection and run this file again, or download the win64 zip from
echo  https://github.com/Genymobile/scrcpy/releases and put it, still zipped, next to this file.

:fail
echo.
echo  Build stopped.
pause
exit /b 1
