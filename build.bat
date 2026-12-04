@echo off
setlocal

set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319
set SRC=src
set OUT=StealAnEggMacro_v2.exe

echo.
echo  =========================================================
echo   Steal An Egg -- Adaptive Macro  ^|  Building x64...
echo  =========================================================
echo.

"%CSC%" ^
  /target:winexe ^
  /optimize+ ^
  /nologo ^
  /unsafe ^
  /warn:4 ^
  /platform:x64 ^
  /win32manifest:"%SRC%\app.manifest" ^
  /reference:"%FW%\System.dll" ^
  /reference:"%FW%\System.Core.dll" ^
  /reference:"%FW%\System.Drawing.dll" ^
  /reference:"%FW%\System.Windows.Forms.dll" ^
  /reference:"%FW%\System.Runtime.Serialization.dll" ^
  /reference:"%FW%\System.Xml.dll" ^
  /out:"%OUT%" ^
  "%SRC%\Native.cs" ^
  "%SRC%\MacroData.cs" ^
  "%SRC%\ScreenScanner.cs" ^
  "%SRC%\MacroRecorder.cs" ^
  "%SRC%\MacroPlayer.cs" ^
  "%SRC%\MainForm.cs" ^
  "%SRC%\SelfTest.cs" ^
  "%SRC%\Program.cs"

if %ERRORLEVEL% == 0 (
    echo.
    echo  [OK] Build successful: %OUT%
    echo.
    exit /b 0
) else (
    echo.
    echo  [ERROR] Build FAILED. See errors above.
    echo.
    exit /b 1
)
