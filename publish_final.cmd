@echo off
rem Release publish + dist\HensieyeQuant-<Version>-GeminiShell
setlocal
chcp 65001 >nul
set "PYTHONUTF8=1"
python "%~dp0tools\publish_final.py" %*
if errorlevel 9009 py -3 "%~dp0tools\publish_final.py" %*
exit /b %ERRORLEVEL%