@echo off
setlocal
set "ROOT=%~dp0.."
set "EXE=%ROOT%\ModLoader.Cli\bin\Release\net11.0\ModLoader.Cli.exe"
if not exist "%EXE%" dotnet build "%ROOT%\ModLoader.Cli\ModLoader.Cli.csproj" -c Release --nologo -v q >nul
"%EXE%" collection %*
exit /b %ERRORLEVEL%
