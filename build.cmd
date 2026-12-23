@echo off
setlocal enabledelayedexpansion
rem ===========================================================================
rem  AutoZapret - build script
rem  .NET 9 / Windows x64.
rem  The only external dependency is the WebView2 SDK in lib\webview2.
rem ===========================================================================

set "ROOT=%~dp0"
set "OUT=%ROOT%bin"

echo.
echo  AutoZapret build
echo  ------------------------------------------------------------------

rem ---------------------------------------------------------------- checks
if not exist "%ROOT%AutoZapret.csproj" (
  echo [ERROR] AutoZapret.csproj not found. Run from the repo root.
  exit /b 1
)

rem A different installation may be running. Never stop applications by image name.
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\check-clean.ps1" -Quiet
if errorlevel 1 (
  echo [ERROR] Close the active build from this repository before rebuilding.
  exit /b 1
)

where dotnet >nul 2>&1
if errorlevel 1 (
  echo [ERROR] dotnet SDK not found in PATH.
  echo         Install .NET SDK 9 or newer: https://dotnet.microsoft.com/download
  exit /b 1
)

if not exist "%ROOT%lib\webview2\Microsoft.Web.WebView2.Core.dll" (
  echo [1/3] WebView2 SDK missing - fetching...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\fetch-webview2.ps1"
  if errorlevel 1 (
    echo [ERROR] WebView2 SDK could not be fetched.
    exit /b 1
  )
) else (
  echo [1/3] WebView2 SDK present
)

rem ---------------------------------------------------------------- build
echo [2/3] compiling...
pushd "%ROOT%"
dotnet build AutoZapret.csproj -c Release -v minimal --nologo
set "RC=%ERRORLEVEL%"
popd

if not "%RC%"=="0" (
  echo.
  echo [ERROR] build failed.
  echo         If you see CS0016: AutoZapret.exe is running - close it and retry.
  exit /b 1
)

rem ---------------------------------------------------------------- layout
echo [3/3] laying out engine...
if not exist "%OUT%\AutoZapret.exe" (
  echo [ERROR] %OUT%\AutoZapret.exe was not produced.
  exit /b 1
)
if not exist "%OUT%\WebView2Loader.dll" (
  echo [WARN] WebView2Loader.dll is missing next to the exe - the window will not start.
)

rem The engine must sit next to the exe: Paths.EngineDir = <exe dir>\engine.
rem robocopy /XO copies only newer files, so repeated builds stay fast.
if exist "%ROOT%engine\bin\winws.exe" (
  if not exist "%OUT%\engine" mkdir "%OUT%\engine"
  robocopy "%ROOT%engine" "%OUT%\engine" /E /XO /NJH /NJS /NDL /NFL /NP /R:1 /W:1 >nul 2>&1
  if errorlevel 8 (
    echo [WARN] engine copy failed - is winws.exe running? Close it and rebuild.
  ) else (
    echo       engine -^> %OUT%\engine
  )
) else (
  echo.
  echo [note] engine\ is not installed. The GUI will start, but bypass needs it:
  echo        powershell -ExecutionPolicy Bypass -File tools\fetch-engine.ps1
)

rem Assets: icon, strategies, fakes, diagnostics data.
rem Without them the app runs but is empty: no strategies, no fakes.
if exist "%ROOT%assets" (
  robocopy "%ROOT%assets" "%OUT%\assets" /E /XO /NJH /NJS /NDL /NFL /NP /R:1 /W:1 >nul 2>&1
  if errorlevel 8 (
    echo [WARN] assets copy failed
  ) else (
    echo       assets -^> %OUT%\assets
  )
)

echo.
echo  Done.
echo    exe      : %OUT%\AutoZapret.exe
echo    selftest : %OUT%\AutoZapret.exe --selftest
echo    run      : run.cmd
echo.
endlocal
exit /b 0
