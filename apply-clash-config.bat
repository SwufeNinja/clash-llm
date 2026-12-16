@echo off
chcp 65001 >nul
echo ======================================================
echo   Clash Verge 零硬编码分流规则一键部署 / 修复脚本
echo   - 自动备份原 Script.js 并写入零硬编码版本
echo   - AI / Google 自动走美国优先故障转移（防锁死）
echo   - 自动清理冲突的旧单订阅硬编码脚本并重启 Clash Verge
echo ======================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0apply-clash-config.ps1" -RestartClash
echo.
pause
