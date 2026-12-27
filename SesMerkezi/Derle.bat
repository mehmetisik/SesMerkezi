@echo off
setlocal
rem Ses Merkezi - derleme (Windows icindeki .NET Framework derleyicisi kullanilir)
cd /d "%~dp0"
title Ses Merkezi - Derleme

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo .NET Framework 4 derleyicisi bulunamadi.
  echo Windows Ozellikleri'nden ".NET Framework 4.8" acik olmali.
  pause
  exit /b 1
)
for %%F in (SesMerkezi.cs Mikrofon.cs Kopru.cs MikAktar.cs Klavye.cs Dosya.cs Ag.cs Yardim.cs Hakkinda.cs Yedek.cs SesKoprusu.ico) do (
  if not exist "%%F" (
    echo %%F bulunamadi. Zip icindeki tum dosyalari ayni klasore cikar.
    pause
    exit /b 1
  )
)

"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /win32icon:SesKoprusu.ico /resource:SesKoprusu.ico,SesKoprusu.ico /out:SesMerkezi.exe /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll SesMerkezi.cs Mikrofon.cs Kopru.cs MikAktar.cs Klavye.cs Dosya.cs Ag.cs Yardim.cs Hakkinda.cs Yedek.cs
if errorlevel 1 (
  echo.
  echo DERLEME BASARISIZ. Yukaridaki hata mesajini Claude ile paylas.
  pause
  exit /b 1
)

echo.
echo Tamam! SesMerkezi.exe olusturuldu.
echo Eski MicMuter.exe ve SesKoprusu.exe artik gerekmiyor.
pause
