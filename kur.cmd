@echo off
setlocal
title Excalibur Kontrol kurulumu
net session >nul 2>&1
if errorlevel 1 (
  set "SELF=%~f0"
  powershell -NoProfile -Command "Start-Process -FilePath $env:SELF -Verb RunAs"
  exit /b
)
set "SRC=%~dp0"
set "DST=%ProgramFiles%\ExcaliburKontrol"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%SRC%ExcaliburKontrol.cs" (
  echo Once zip dosyasini bir klasore cikar, sonra kur.cmd dosyasini calistir.
  pause & exit /b 1
)
if not exist "%CSC%" ( echo .NET Framework 4 bulunamadi. & pause & exit /b 1 )
taskkill /im ExcaliburKontrol.exe /f >nul 2>&1
if not exist "%DST%" mkdir "%DST%"
"%CSC%" /nologo /codepage:65001 /optimize+ /target:winexe /platform:x64 /win32manifest:"%SRC%app.manifest" /out:"%DST%\ExcaliburKontrol.exe" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll "%SRC%ExcaliburKontrol.cs"
if errorlevel 1 ( echo. & echo Derleme basarisiz. Bu ekranin goruntusunu Claude'a gonder. & pause & exit /b 1 )
copy /y "%SRC%ExcaliburKontrol.cs" "%DST%\" >nul
copy /y "%SRC%kaldir.cmd" "%DST%\" >nul
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('CommonPrograms')+'\Excalibur Kontrol.lnk');$s.TargetPath=$env:ProgramFiles+'\ExcaliburKontrol\ExcaliburKontrol.exe';$s.Save()"
echo Kuruldu. Baslat menusunde "Excalibur Kontrol" adiyla bulabilirsin.
start "" "%DST%\ExcaliburKontrol.exe"
timeout /t 4 >nul
