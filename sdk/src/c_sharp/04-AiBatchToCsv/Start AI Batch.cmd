@echo off
rem FilmSense SDK example 4: AI fit every measurement in ..\data (or a folder dropped on this) into results.csv (it says where).
cd /d "%~dp0"
if "%~1"=="" (dotnet run -c Release) else (dotnet run -c Release -- "%~1")
pause
