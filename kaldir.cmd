@echo off
net session >nul 2>&1
if errorlevel 1 (
  set "SELF=%~f0"
  powershell -NoProfile -Command "Start-Process -FilePath $env:SELF -Verb RunAs"
  exit /b
)
taskkill /im ExcaliburKontrol.exe /f >nul 2>&1
if exist "%ProgramFiles%\ExcaliburKontrol\ExcaliburKontrol.exe" start /wait "" "%ProgramFiles%\ExcaliburKontrol\ExcaliburKontrol.exe" --planlari-geri-al
schtasks /delete /f /tn ExcaliburKontrol >nul 2>&1
reg delete HKCU\Software\ExcaliburKontrol /f >nul 2>&1
del "%ProgramData%\Microsoft\Windows\Start Menu\Programs\Excalibur Kontrol.lnk" >nul 2>&1
echo Kaldirildi. Mac kayitlari Belgeler\ExcaliburKontrol klasorunde duruyor.
timeout /t 4 >nul
cd /d "%TEMP%"
(goto) 2>nul & rmdir /s /q "%ProgramFiles%\ExcaliburKontrol"
