@echo off
setlocal
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
if not exist "%FW%\csc.exe" (
  echo Could not find the .NET Framework 4 compiler.
  pause
  exit /b 1
)
taskkill /im ComeAndStreamIt.exe /f >nul 2>&1
if not errorlevel 1 timeout /t 1 /nobreak >nul
"%FW%\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 /win32icon:app.ico /resource:app.ico,app.ico /out:ComeAndStreamIt.exe /lib:"%FW%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:Microsoft.CSharp.dll /r:System.Core.dll /r:System.Device.dll ComeAndStreamIt.cs Browse.cs MapWindow.cs Launch.cs > build.log 2>&1
set RC=%errorlevel%
type build.log
if not "%RC%"=="0" (
  echo.
  echo BUILD FAILED - the messages above are also saved in build.log
  pause
  exit /b 1
)
echo.
echo Built ComeAndStreamIt.exe - launching it now.
start "" ComeAndStreamIt.exe
