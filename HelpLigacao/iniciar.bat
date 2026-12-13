@echo off
REM Inicia o serviço de ligações do HELP. Usa o Node 22 da pasta node22 se existir.
cd /d "%~dp0"
set NODEEXE=node
for /d %%D in ("%~dp0node22\node-v22*") do set NODEEXE=%%D\node.exe
"%NODEEXE%" node_modules\tsx\dist\cli.mjs src\servico.ts
