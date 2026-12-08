@echo off
cd /d "%~dp0"
rem Abre como administrador: sem isso, com uma janela de administrador em foco, o Windows nao
rem entrega o mouse ao Connect e ele nao consegue passar para o outro PC.
net session >nul 2>&1
if errorlevel 1 (
  echo Pedindo permissao de administrador para o Guardion Connect...
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
echo Abrindo o Guardion Connect...
"%~dp0SysGuard.exe" --connect-agent
echo.
echo A janela fechou. Codigo: %ERRORLEVEL%
pause
