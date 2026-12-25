@echo off
rem Mo TCP 47700 (signaling/chat) va UDP 47701 (audio) cho LanGroupCall.
rem Chay file nay voi quyen Administrator (chuot phai -> Run as administrator).

net session >nul 2>&1
if errorlevel 1 (
  echo [LOI] Can quyen Administrator. Chuot phai file -^> Run as administrator.
  pause
  exit /b 1
)

netsh advfirewall firewall delete rule name="LanGroupCall TCP" >nul 2>&1
netsh advfirewall firewall delete rule name="LanGroupCall UDP" >nul 2>&1
netsh advfirewall firewall add rule name="LanGroupCall TCP" dir=in action=allow protocol=TCP localport=47700
if errorlevel 1 goto :fail
netsh advfirewall firewall add rule name="LanGroupCall UDP" dir=in action=allow protocol=UDP localport=47701
if errorlevel 1 goto :fail
echo Da mo TCP 47700 va UDP 47701 cho LanGroupCall.
pause
exit /b 0

:fail
echo [LOI] Them rule that bai. Kiem tra Windows Firewall service.
pause
exit /b 1
