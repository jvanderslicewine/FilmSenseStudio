@echo off
rem Builds the C++ examples with Visual Studio's compiler (MSVC) into out\<platform>, next to a copy of the
rem FilmSense library (bin\<platform>) and the sample data, ready to run.
rem   build.cmd            64-bit (win-x64)
rem   build.cmd x86        32-bit (win-x86)
rem   build.cmd arm64      ARM (win-arm64)
rem Needs Visual Studio or Build Tools with "Desktop development with C++". On a Mac: CMake (CMakeLists.txt).
setlocal
set ARCH=%1
if "%ARCH%"=="" set ARCH=x64
set RID=win-%ARCH%
set HERE=%~dp0
set SDK=%HERE%..\..
set OUT=%HERE%out\%RID%

if not exist "%SDK%\bin\%RID%\filmsense.dll" (
  echo The FilmSense library for %RID% is not in %SDK%\bin\%RID%.
  exit /b 1
)

set "PATH=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer;%PATH%"
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath`) do set VS=%%i
if "%VS%"=="" (
  echo Visual Studio with "Desktop development with C++" was not found.
  exit /b 1
)
set HOSTARCH=%ARCH%
if /i "%ARCH%"=="x64" set HOSTARCH=amd64
if /i "%ARCH%"=="x86" set HOSTARCH=amd64_x86
if /i "%ARCH%"=="arm64" set HOSTARCH=amd64_arm64
call "%VS%\VC\Auxiliary\Build\vcvarsall.bat" %HOSTARCH% >nul || exit /b 1

if not exist "%OUT%" mkdir "%OUT%"
pushd "%OUT%"
for %%p in (01-Analysis\analysis 02-Measurement\measurement 03-QuickFit\quickfit 04-AiBatchToCsv\aibatch 05-Simulation\simulation) do (
  cl /nologo /std:c++17 /EHsc /O2 /W3 /utf-8 /I"%SDK%\include" "%HERE%%%p.cpp" /Fe:"%%~nxp.exe" /link "%SDK%\bin\%RID%\filmsense.lib" >nul
  if errorlevel 1 (
    echo Failed: %%p
    cl /nologo /std:c++17 /EHsc /O2 /W3 /utf-8 /I"%SDK%\include" "%HERE%%%p.cpp" /Fe:"%%~nxp.exe" /link "%SDK%\bin\%RID%\filmsense.lib"
    popd
    exit /b 1
  )
  echo Built %%~nxp.exe
)
del *.obj 2>nul
popd

rem the library and what it needs (layers, AI models, network runtime), and the sample data
rem (the folders are mirrored: nothing an older build left behind stays)
robocopy "%SDK%\bin\%RID%" "%OUT%" /NFL /NDL /NJH /NJS /NP /XF *.lib >nul
for %%d in (Assets layers) do robocopy "%SDK%\bin\%RID%\%%d" "%OUT%\%%d" /MIR /NFL /NDL /NJH /NJS /NP >nul
robocopy "%SDK%\src\data" "%OUT%\data" /MIR /NFL /NDL /NJH /NJS /NP >nul
echo.
echo Ready in %OUT%   (for example:  cd /d "%OUT%" ^&^& analysis.exe)
exit /b 0
