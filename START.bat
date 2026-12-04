@echo off
chcp 65001 >nul
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET 10 SDK is not installed. Open README_BG.md for instructions.
  pause
  exit /b 1
)
echo Starting Aurora Hotel. Please wait for: Now listening on http://localhost:5080
echo Then open http://localhost:5080 in your browser.
dotnet run --project AuroraHotel\AuroraHotel.csproj --launch-profile AuroraHotel
pause
