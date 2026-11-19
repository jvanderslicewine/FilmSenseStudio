@echo off
rem FilmSense SDK example 5: Simulation. Writes simulated .fs files (into an output folder; it says where).
cd /d "%~dp0"
dotnet run -c Release
pause
