@echo off
rem Builds AutoCountReports.exe against the AutoCount installed on this machine.
rem If AutoCount is not found, give its folder:  build-reports.cmd "D:\AutoCount\Accounting 2.2"
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "AC=%~1"
if defined AC goto check
echo Looking for AutoCount...
for /f "delims=" %%F in ('dir /s /b "%ProgramFiles%\AutoCount.MainEntry.dll" 2^>nul') do set "AC=%%~dpF"
if defined AC goto check
for /f "delims=" %%F in ('dir /s /b "%ProgramFiles(x86)%\AutoCount.MainEntry.dll" 2^>nul') do set "AC=%%~dpF"
:check
if not exist "%AC%\AutoCount.MainEntry.dll" (
  echo AutoCount.MainEntry.dll was not found. Run this again with AutoCount's folder in quotes.
  exit /b 1
)
echo Using AutoCount in %AC%
pushd "%AC%"
"%CSC%" /nologo /optimize+ /out:"%~dp0AutoCountReports.exe" /r:System.Data.dll /r:System.ServiceProcess.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:AutoCount.dll /r:AutoCount.UI.dll /r:AutoCount.Accounting.dll /r:AutoCount.Accounting.UI.dll /r:AutoCount.MainEntry.dll "%~dp0src\Common.cs" "%~dp0src\ReportEngine.cs" "%~dp0src\AutoCountReports.cs"
set RESULT=%ERRORLEVEL%
popd
if not "%RESULT%"=="0" exit /b 1
>autocount-folder.txt echo %AC%
echo Built AutoCountReports.exe
