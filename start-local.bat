@echo off
setlocal
set "DOTNET_ROOT=D:\Codex\toolchains\dotnet10"
cd /d "%~dp0BlazorServer"
"%DOTNET_ROOT%\dotnet.exe" "bin\Release\net10.0-windows10.0.19041.0\BlazorServer.dll" --urls http://127.0.0.1:5000
pause
