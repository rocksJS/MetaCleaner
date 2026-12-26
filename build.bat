@echo off
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo csc.exe not found
  exit /b 1
)
"%CSC%" /nologo /target:winexe /codepage:65001 /optimize+ /out:MetaCleaner.exe /reference:System.Windows.Forms.dll /reference:System.Drawing.dll MetaCleaner.cs
if errorlevel 1 exit /b 1
echo Built MetaCleaner.exe
