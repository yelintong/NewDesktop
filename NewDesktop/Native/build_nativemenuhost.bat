@echo off
setlocal
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d "%~dp0"

cl /nologo /EHsc /O2 /std:c++17 /utf-8 /DUNICODE /D_UNICODE /LD NativeMenuHost.cpp /link /OUT:NativeMenuHost.dll ole32.lib oleaut32.lib shell32.lib shlwapi.lib uiautomationcore.lib dwmapi.lib uuid.lib user32.lib
if errorlevel 1 goto fail

echo.
echo build ok: NativeMenuHost.dll
exit /b 0

:fail
echo build failed
exit /b 1
