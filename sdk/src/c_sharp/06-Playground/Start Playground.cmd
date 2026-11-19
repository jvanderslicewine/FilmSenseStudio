@echo off
rem FilmSense SDK Playground: builds and starts it, then opens it in your browser (http://localhost:5279).
cd /d "%~dp0"
dotnet run -c Release
pause
