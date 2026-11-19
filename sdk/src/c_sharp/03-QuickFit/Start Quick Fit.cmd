@echo off
rem FilmSense SDK example 3: Quick fit. Fits the sample in ..\data (or a .fs file dropped on this), prints the results.
cd /d "%~dp0"
if "%~1"=="" (dotnet run -c Release) else (dotnet run -c Release -- "%~1")
pause
