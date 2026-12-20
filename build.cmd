@echo off
rem Builds SCPSL Auto-Tune on Windows with the .NET 10 SDK.
rem Optional: set SL_REFERENCES=<dedicated server>\SCPSL_Data\Managed to compile the plugin against a real server install.
setlocal
cd /d "%~dp0"
dotnet build SLAutoTune.slnx -c Release || goto :fail
dotnet run --project tests\SLAutoTune.Tests -c Release --no-build || goto :fail
dotnet publish src\SLAutoTune\SLAutoTune.csproj -c Release -o artifacts\publish || goto :fail
copy /y artifacts\plugin\SLAutoTuneBench.dll artifacts\publish\ >nul
echo.
echo Built artifacts\publish\scpsl-auto-tune.exe
exit /b 0
:fail
echo Build failed.
exit /b 1
