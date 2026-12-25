@echo off
rem ============================================================================
rem  dev.cmd -- incremental development build for HensieyeQuant (Release)
rem
rem  Default : smart incremental build (skips XAML compiler when only C# changed)
rem  -Full   : force full build (regenerates XBF / XamlTypeInfo / PRI / manifest)
rem
rem  Keep this file ASCII-only.
rem ============================================================================
setlocal
chcp 65001 >nul
set "PYTHONUTF8=1"
set "PYTHONIOENCODING=utf-8"

python "%~dp0tools\dev_build.py" %*
if errorlevel 9009 (
    py -3 "%~dp0tools\dev_build.py" %*
)
exit /b %ERRORLEVEL%
