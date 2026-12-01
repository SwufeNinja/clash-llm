@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo 正在启动 Clash 实时分流监控台 (http://127.0.0.1:17890/) ...
start "" http://127.0.0.1:17890/
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0server.ps1" -Port 17890
pause
