@echo off
rem FilmSense SDK example 1: Analysis. Builds (first time ~30 s) and starts it.
cd /d "%~dp0"
dotnet run -f net10.0-desktop -c Release
