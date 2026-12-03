@echo off
setlocal
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d "%~dp0"

cl /nologo /EHsc /O2 /utf-8 /DUNICODE /D_UNICODE NativeMenuInjector.cpp /link /OUT:NativeMenuInjector.exe
if errorlevel 1 goto fail

echo.
echo build ok: NativeMenuInjector.exe
exit /b 0

:fail
echo build failed
exit /b 1
