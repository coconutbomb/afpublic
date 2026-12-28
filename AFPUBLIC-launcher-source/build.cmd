@echo off
rem Builds the launcher with the C# compiler that comes with Windows.
cd /d "%~dp0"
if not exist out mkdir out
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set O=/nologo /target:winexe /optimize+ /win32res:app.res /resource:icon-128.png,icon.png /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll
"%CSC%" %O% /out:out\AFPUBLIC.exe Launcher.cs
pause
