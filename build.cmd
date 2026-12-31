@echo off
rem Builds AutoCountBridge.exe and AutoCountGateway.exe with the C# compiler included in Windows.
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo .NET Framework 4 compiler not found: %CSC%
  exit /b 1
)
"%CSC%" /nologo /optimize+ /warnaserror+ /out:AutoCountBridge.exe /r:System.Data.dll /r:System.ServiceProcess.dll /r:System.Web.Extensions.dll src\AutoCountBridge.cs
if errorlevel 1 exit /b 1
echo Built AutoCountBridge.exe
"%CSC%" /nologo /optimize+ /warnaserror+ /out:AutoCountGateway.exe /r:System.ServiceProcess.dll /r:System.Web.Extensions.dll src\Common.cs src\AutoCountGateway.cs
if errorlevel 1 exit /b 1
echo Built AutoCountGateway.exe
