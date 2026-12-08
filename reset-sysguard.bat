@echo off
title Reset do SysGuard
echo ==================================================
echo  FECHE o app antes de continuar.
echo  Este script precisa rodar como ADMINISTRADOR.
echo  Se nao abriu como admin: feche, clique com o botao
echo  direito neste arquivo e escolha
echo  "Executar como administrador".
echo ==================================================
echo.

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo [AVISO] Sem permissao de administrador. Vai falhar ao apagar.
    echo.
)

echo Parando e removendo os servicos...
sc stop SysGuardSvc >nul 2>&1
sc delete SysGuardSvc >nul 2>&1
sc stop SysGuardWatchdogSvc >nul 2>&1
sc delete SysGuardWatchdogSvc >nul 2>&1

echo Removendo o inicio automatico antigo...
reg delete "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" /v SysGuard /f >nul 2>&1

echo Apagando a pasta de estado...
rd /s /q "C:\ProgramData\SysGuard" >nul 2>&1
if exist "C:\ProgramData\SysGuard" (
    echo [FALHOU] A pasta continua ali. Rode como administrador.
) else (
    echo [OK] Pasta apagada.
)

echo.
echo ==================================================
echo  Agora abra o app e clique em "Ativar protecao".
echo  Ele vai pedir uma senha NOVA.
echo ==================================================
pause
