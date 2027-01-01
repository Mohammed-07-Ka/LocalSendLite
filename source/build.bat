@echo off
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "WPF=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF"
if not exist "%CSC%" (
    echo ERROR: .NET Framework 4.x compiler not found at "%CSC%".
    exit /b 1
)
set "OUT=%~dp0..\LocalSendLite.exe"
"%CSC%" /nologo /target:winexe /optimize+ /warn:3 /out:"%OUT%" ^
  /r:System.Windows.Forms.dll ^
  /r:System.Drawing.dll ^
  /r:System.Web.Extensions.dll ^
  /r:System.Xaml.dll ^
  /r:"%WPF%\WindowsBase.dll" ^
  /r:"%WPF%\PresentationCore.dll" ^
  /r:"%WPF%\PresentationFramework.dll" ^
  /r:"%WPF%\WindowsFormsIntegration.dll" ^
  /win32icon:"%~dp0..\localsend.ico" ^
  "%~dp0LocalSendLite.cs"
if errorlevel 1 exit /b 1
echo Built "%OUT%" successfully.
