@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ==========================================================
echo   ZALO BOT HO TRO HSCBCCVC - http://localhost:5220
echo ==========================================================
echo Dang khoi dong Bot... (Dong cua so nay se tam dung Bot)
dotnet run --launch-profile http
pause
