# build.ps1 — сборка overlay_x64.dll / overlay_x86.dll и nl_inject_x64.exe / nl_inject_x86.exe
# через vcvars* (MSVC, VS 18 Community). Запуск: powershell -File build.ps1
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$vcDir = "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build"
$out = "$root\out"
New-Item -ItemType Directory -Force $out | Out-Null

function Build-Arch([string]$arch) {
    $vcvars = if ($arch -eq "x64") { "$vcDir\vcvars64.bat" } else { "$vcDir\vcvars32.bat" }
    $hde = if ($arch -eq "x64") { "hde64.c" } else { "hde32.c" }
    $rcArch = if ($arch -eq "x64") { "/d OVL_ARCH_X64" } else { "" }
    $linkSec = if ($arch -eq "x64") {
        "/DYNAMICBASE /HIGHENTROPYVA /NXCOMPAT /GUARD:CF"
    } else {
        "/DYNAMICBASE /NXCOMPAT /GUARD:CF /SAFESEH"
    }
    $objDir = "$out\$arch"
    New-Item -ItemType Directory -Force $objDir | Out-Null

    $bat = @"
@echo off
call "$vcvars" >nul
cd /d "$root"
cl /nologo /O2 /GS /guard:cf /sdl /utf-8 /EHsc /MT /c overlay.cpp /Fo"$objDir\overlay.obj" /I minhook\include /I minhook\src || exit /b 1
cl /nologo /O2 /GS /guard:cf /sdl /utf-8 /MT /c minhook\src\hook.c /Fo"$objDir\hook.obj" /I minhook\include /I minhook\src || exit /b 1
cl /nologo /O2 /GS /guard:cf /sdl /utf-8 /MT /c minhook\src\buffer.c /Fo"$objDir\buffer.obj" /I minhook\include /I minhook\src || exit /b 1
cl /nologo /O2 /GS /guard:cf /sdl /utf-8 /MT /c minhook\src\trampoline.c /Fo"$objDir\trampoline.obj" /I minhook\include /I minhook\src || exit /b 1
cl /nologo /O2 /GS /guard:cf /sdl /utf-8 /MT /c minhook\src\hde\$hde /Fo"$objDir\hde.obj" /I minhook\include /I minhook\src || exit /b 1
rc /nologo $rcArch /fo "$objDir\overlay.res" overlay.rc || exit /b 1
link /nologo /DLL $linkSec /OUT:"$out\overlay_$arch.dll" "$objDir\overlay.obj" "$objDir\hook.obj" "$objDir\buffer.obj" "$objDir\trampoline.obj" "$objDir\hde.obj" "$objDir\overlay.res" d3d11.lib dxgi.lib d3dcompiler.lib gdiplus.lib opengl32.lib shlwapi.lib psapi.lib || exit /b 1
cl /nologo /O2 /GS /guard:cf /sdl /utf-8 /EHsc /MT /c inject.cpp /Fo"$objDir\inject.obj" || exit /b 1
rc /nologo $rcArch /fo "$objDir\inject.res" inject.rc || exit /b 1
link /nologo /MANIFEST:NO $linkSec /OUT:"$out\nl_inject_$arch.exe" "$objDir\inject.obj" "$objDir\inject.res" kernel32.lib || exit /b 1
"@
    $batFile = "$out\build_$arch.bat"
    Set-Content -Path $batFile -Value $bat -Encoding ASCII
    & cmd /c "`"$batFile`""
    if ($LASTEXITCODE -ne 0) {
        Write-Output "=== $arch FAILED ==="
        throw "build $arch failed"
    }
    Write-Output "=== $arch OK ==="
}

Build-Arch "x64"
Build-Arch "x86"
Get-ChildItem $out -File | Where-Object {$_.Name -match 'overlay_.*dll|nl_inject'} | Select-Object Name,Length
