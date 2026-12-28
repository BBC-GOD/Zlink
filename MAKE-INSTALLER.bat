@echo off
setlocal
title Zlink installer builder
cd /d "%~dp0"

echo.
echo  Zlink installer builder
echo  ---------------------------
echo  Produces ONE file, Zlink-Setup.exe, that you can share.
echo.

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo  The .NET Framework compiler that ships with Windows was not found.
  goto :fail
)

rem This file only packs what BUILD-WINDOWS.bat has already built. It never builds the app.
if not exist "publish\Zlink.exe" (
  echo  The app is not built yet. Run BUILD-WINDOWS.bat first, then run this file again.
  goto :fail
)

echo  [1/3] Checking scrcpy and adb...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0get-scrcpy.ps1" -Out "%~dp0publish\scrcpy" -From "%~dp0scrcpy"
if errorlevel 1 (
  echo  scrcpy is missing, so no installer was made.
  goto :fail
)

echo  [2/3] Packing the files...
if exist "installer\build" rmdir /s /q "installer\build"
mkdir "installer\build"
if exist "publish\Uninstall.exe" del /f /q "publish\Uninstall.exe"

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ ^
  /win32icon:Assets\icon.ico /win32manifest:installer\setup.manifest ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
  /out:publish\Uninstall.exe installer\Setup.cs
if errorlevel 1 goto :fail

powershell -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::CreateFromDirectory('%~dp0publish', '%~dp0installer\build\payload.zip', [IO.Compression.CompressionLevel]::Optimal, $false)"
if not exist "installer\build\payload.zip" goto :fail

echo  [3/3] Building Zlink-Setup.exe...
if exist Zlink-Setup.exe del /f /q Zlink-Setup.exe
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ ^
  /win32icon:Assets\icon.ico /win32manifest:installer\setup.manifest ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
  /resource:installer\build\payload.zip,payload.zip ^
  /out:Zlink-Setup.exe installer\Setup.cs
if errorlevel 1 goto :fail

rmdir /s /q "installer\build"

echo.
echo  Done. Share this one file:  Zlink-Setup.exe
start "" explorer /select,"%~dp0Zlink-Setup.exe"
pause
exit /b 0

:fail
echo.
echo  Build stopped.
pause
exit /b 1
