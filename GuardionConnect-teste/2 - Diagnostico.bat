@echo off
cd /d "%~dp0"
echo Rodando o diagnostico...
echo.
"%~dp0SysGuard.exe" --connect-doctor --no-open
echo.
echo O relatorio tambem foi salvo em %%TEMP%%
pause
