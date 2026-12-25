@echo off
setlocal
cd /d "%~dp0"
dotnet build "%~dp0tests\AudioLoadTest\AudioLoadTest.csproj" -c Release -o "%~dp0build\LoadTest" --nologo
if errorlevel 1 goto :fail
"%~dp0build\LoadTest\LanGroupCall.AudioLoadTest.exe" %*
if errorlevel 1 goto :fail
echo.
echo Xong. Kết quả chi tiết của các lần chạy: docs\LOADTEST-RUN.txt
pause
exit /b 0
:fail
echo.
pause
exit /b 1
