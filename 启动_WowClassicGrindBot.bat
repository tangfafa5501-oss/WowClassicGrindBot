@echo off
setlocal
taskkill /f /im BlazorServer.exe >nul 2>&1
set "DOTNET_ROOT=D:\Codex\toolchains\dotnet10"
set "PATH=%DOTNET_ROOT%;%PATH%"
cd /d "E:\World of Warcraft\wowclassicgrindbot\BlazorServer\bin\Release\net10.0-windows10.0.19041.0"
start "" "http://127.0.0.1:5000"
:loop
BlazorServer.exe --urls http://127.0.0.1:5000
echo [Launcher] BlazorServer exited, restarting in 2s (Ctrl+C to stop)...
timeout /t 2 /nobreak >nul
goto loop
