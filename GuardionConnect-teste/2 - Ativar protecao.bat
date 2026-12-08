@echo off
cd /d "%~dp0"
"%~dp0SysGuard.exe" --setup
echo.
echo Codigo: %ERRORLEVEL%
pause
