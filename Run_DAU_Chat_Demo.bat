@echo off
chcp 65001 >nul
setlocal EnableExtensions

set "ROOT=%~dp0"
set "SLN=%ROOT%DauChat.sln"
set "SERVER_EXE=%ROOT%DauChat.Server\bin\Debug\net10.0\DauChat.Server.exe"
set "CLIENT_EXE=%ROOT%DauChat.Client.UI\bin\Debug\net10.0-windows\DauChat.Client.UI.exe"
set "SANDBOX_EXE=%ROOT%DauChat.SandboxTest\bin\Debug\net10.0\DauChat.SandboxTest.exe"

title DAU Chat - Trinh khoi chay Demo (Team 5)

echo ============================================================
echo   DAU CHAT - TRINH KHOI CHAY DEMO TU DONG (TEAM 5)
echo ============================================================
echo.
echo [1/2] Dang bien dich Solution DauChat.sln...
dotnet build "%SLN%" --no-restore
if errorlevel 1 goto :build_restore
goto :menu

:build_restore
echo.
echo [!] Thu restore va build lai...
dotnet build "%SLN%"
if errorlevel 1 goto :build_fail

:menu
echo.
echo [2/2] Chon che do chay Demo:
echo   1. Chay Server + 1 Client (Man hinh Dang nhap) [Mac dinh]
echo   2. Chay Server + 4 Client song song (SysAdmin / Admin / Giang vien / Sinh vien)
echo   3. Chi chay 1 Client UI (Man hinh Dang nhap)
echo   4. Chay bo kiem thu DauChat.SandboxTest (--tv2, --tv4, --tv5)
echo   5. Chi chay DauChat.Server (Cong TCP 9050)
echo   0. Thoat
echo.
set "CHOICE="
set /p "CHOICE=Nhap lua chon (0-5, Enter = 1): "
if "%CHOICE%"=="" set "CHOICE=1"

if "%CHOICE%"=="0" exit /b 0
if "%CHOICE%"=="1" goto :opt1
if "%CHOICE%"=="2" goto :opt2
if "%CHOICE%"=="3" goto :opt3
if "%CHOICE%"=="4" goto :opt4
if "%CHOICE%"=="5" goto :opt5

echo Lua chon khong hop le: %CHOICE%
pause
exit /b 1

:opt1
echo Dang khoi dong DauChat.Server va Client UI...
start "DAU Chat Server (TCP 9050)" "%SERVER_EXE%"
timeout /t 2 /nobreak >nul
start "DAU Chat Client" "%CLIENT_EXE%" --reset-demo
goto :done

:opt2
echo Dang khoi dong Server va 4 Client (SysAdmin, Admin Nghiep vu, Giang vien, Sinh vien)...
start "DAU Chat Server (TCP 9050)" "%SERVER_EXE%"
timeout /t 2 /nobreak >nul
start "DAU Chat - SysAdmin (Server)" "%CLIENT_EXE%" --reset-demo --pos 20,30 --demo-user sysadmin
timeout /t 1 /nobreak >nul
start "DAU Chat - Admin Nghiep vu" "%CLIENT_EXE%" --pos 110,75 --demo-user admin
timeout /t 1 /nobreak >nul
start "DAU Chat - Giang vien" "%CLIENT_EXE%" --pos 200,120 --demo-user gv_demo01
timeout /t 1 /nobreak >nul
start "DAU Chat - Sinh vien" "%CLIENT_EXE%" --pos 290,165 --demo-user 2351220198
goto :done

:opt3
echo Dang khoi dong Client UI...
start "DAU Chat Client" "%CLIENT_EXE%" --reset-demo
goto :done

:opt4
echo Dang chay DauChat.SandboxTest...
"%SANDBOX_EXE%"
set "RC=%ERRORLEVEL%"
echo.
pause
exit /b %RC%

:opt5
echo Dang khoi dong DauChat.Server (Cong TCP 9050)...
"%SERVER_EXE%"
set "RC=%ERRORLEVEL%"
pause
exit /b %RC%

:build_fail
echo [LOI] Khong the build du an. Vui long kiem tra lai ma nguon.
pause
exit /b 1

:done
echo.
echo Da khoi chay thanh cong!
timeout /t 2 /nobreak >nul
exit /b 0
