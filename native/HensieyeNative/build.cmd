@echo off
setlocal
rem 请先 call vcvars64.bat。obj 放到 %TEMP% 避免中文路径下 cl 异常。
set "PROJ=%~dp0"
set "STAGE=%TEMP%\hensieye_native_build"
set "OUT=%PROJ%..\..\HSQV0.0.6(Spark Kernel)（（26-11-2026）\native-bin"
set "RELEASE=%PROJ%..\..\HSQV0.0.6(Spark Kernel)（（26-11-2026）\bin\Release\net8.0-windows10.0.19041.0\win-x64"

if not exist "%OUT%" mkdir "%OUT%"
if not exist "%STAGE%" mkdir "%STAGE%"

where cl >nul 2>&1
if errorlevel 1 (
  echo [HensieyeNative] 未找到 cl.exe。请先 call vcvars64.bat
  exit /b 1
)

cl /nologo /LD /O2 /EHsc /utf-8 "%PROJ%HensieyeNative.cpp" /Fo"%STAGE%\\" /Fe"%STAGE%\HensieyeNative.dll"
if errorlevel 1 exit /b 1

copy /Y "%STAGE%\HensieyeNative.dll" "%OUT%\HensieyeNative.dll" >nul
if exist "%RELEASE%" copy /Y "%STAGE%\HensieyeNative.dll" "%RELEASE%\HensieyeNative.dll" >nul
echo [HensieyeNative] OK ^> %OUT%\HensieyeNative.dll
endlocal