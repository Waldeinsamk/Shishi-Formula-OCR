@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem SPDX-License-Identifier: AGPL-3.0-only
rem Arguments are absolute SDK, output and x64 environment paths from build.py.
if "%~3"=="" exit /b 2
set "SDK=%~1"
set "OUT=%~2"
call "%~3" >nul || exit /b 1
rem Keep all linker intermediates outside the portable app folder.
for %%M in (Inference SecondInference) do (
    cl /nologo /std:c++17 /utf-8 /EHsc /O2 /MT /LD /DNOMINMAX /W4 ^
      /external:I"%SDK%" /external:W0 /Fo"%SDK%\%%M.obj" ^
      /Fe"%OUT%\%%M.dll" "native\%%M.cpp" ^
      /link /IMPLIB:"%SDK%\%%M.lib" /INCREMENTAL:NO "%SDK%\onnxruntime.lib" || exit /b 1
)
exit /b 0
