@echo off
setlocal
set "ROOT=%~dp0.."
set "EXE=%ROOT%\ModLoader.Cli\bin\Release\net11.0\ModLoader.Cli.exe"
if not exist "%EXE%" dotnet build "%ROOT%\ModLoader.Cli\ModLoader.Cli.csproj" -c Release --nologo -v q >nul
if "%~1"=="" goto :default
"%EXE%" list %*
exit /b %ERRORLEVEL%
:default
if exist "%ROOT%\Downloads\mods.txt" (
  "%EXE%" list "%ROOT%\Downloads\mods.txt" --root "%ROOT%\Downloads"
) else (
  "%EXE%" list
)
exit /b %ERRORLEVEL%
