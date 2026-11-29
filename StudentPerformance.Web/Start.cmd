@echo off
cd /d "%~dp0"
echo Open http://localhost:5180 in your browser when the server starts.
dotnet run --no-launch-profile --urls http://localhost:5180
if errorlevel 1 pause