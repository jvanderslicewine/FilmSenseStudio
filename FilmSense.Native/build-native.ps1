<#
  Builds the FilmSense native library (FilmSense.Native: the SDK compiled to machine code with the C interface of
  include/filmsense.h) into sdk/bin/<platform>, with what it needs beside it:

    filmsense.dll        the library (machine code; no .NET needed on the user's computer)
    filmsense.lib        import library for C/C++ linking
    onnxruntime*.dll     the AI fit's network runtime
    layers/              the material library
    Assets/ML/           the AI fit's networks (encrypted: name.fse)

  INTERNAL: this folder (FilmSense.Native) holds the key the AI files are encrypted with. Ship only sdk/.

  Usage:  powershell -ExecutionPolicy Bypass -File FilmSense.Native\build-native.ps1 [-Platforms win-x64,win-x86,win-arm64] [-DevKeys]

  -DevKeys builds with FilmSenseLicenseKeys=dev (licensing spec §8.2): the library also trusts the internal development
  key, for local SDK testing only. check-sdk.ps1 refuses to ship such a build (marker FS-LICENSE-KEYS=dev).

  Needs the .NET 10 SDK and Visual Studio (or Build Tools) with "Desktop development with C++". Each platform needs
  that platform's MSVC build tools: win-x86 "MSVC x64/x86 build tools", win-arm64 "MSVC ARM64 build tools".
  macOS (osx-arm64, osx-x64): run build-native-mac.sh on a Mac.
#>
param([string[]]$Platforms = @('win-x64', 'win-x86', 'win-arm64'), [switch]$DevKeys)

$ErrorActionPreference = 'Stop'
$Platforms = $Platforms | ForEach-Object { $_ -split ',' } | Where-Object { $_ }   # -File passes 'a,b' as one string
$repo = (Resolve-Path "$PSScriptRoot\..").Path
$sdk = Join-Path $repo 'sdk'
$project = Join-Path $PSScriptRoot 'FilmSense.Native.csproj'
$protect = Join-Path $PSScriptRoot 'tools\protect\protect.csproj'

# Native AOT links with the MSVC linker, which it finds through vswhere
$installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
$env:PATH = "$installer;$env:PATH"
$vs = & "$installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio with "Desktop development with C++" was not found.' }
$msvc = Get-ChildItem "$vs\VC\Tools\MSVC" | Sort-Object Name | Select-Object -Last 1
$libExe = Join-Path $msvc.FullName 'bin\Hostx64\x64\lib.exe'

# the exports, from the header (one list for the .def file and the documentation)
$exports = Select-String -Path "$sdk\include\filmsense.h" -Pattern 'FS_CALL\s+(fs_\w+)\s*\(' |
    ForEach-Object { $_.Matches[0].Groups[1].Value }

$machines = @{ 'win-x64' = 'x64'; 'win-x86' = 'x86'; 'win-arm64' = 'arm64' }
# the license keys the library trusts (a Release build: production keys, unless -DevKeys)
$keys = if ($DevKeys) { 'dev' } else { 'production' }
if ($DevKeys) { Write-Warning 'DEV KEYS: this library also trusts the development license key; check-sdk.ps1 refuses to ship it.' }
$built = @()
foreach ($rid in $Platforms) {
    Write-Host "`n=== $rid ===" -ForegroundColor Cyan
    $tmp = Join-Path $env:TEMP "filmsense-native-$rid"
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
    dotnet publish $project -c Release -r $rid -o $tmp -nologo -v q "-p:FilmSenseLicenseKeys=$keys"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path "$tmp\filmsense.dll")) {
        Write-Warning "$rid was not built (is that platform's MSVC build tools component installed?)"
        continue
    }

    $out = Join-Path $sdk "bin\$rid"
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    New-Item -ItemType Directory -Force "$out\Assets\ML" | Out-Null
    Copy-Item "$tmp\filmsense.dll", "$tmp\onnxruntime*.dll" $out
    Copy-Item "$tmp\layers" $out -Recurse
    # the plain networks from the repository (the publish output holds the .NET SDK's copies, sealed with ITS key)
    $ml = Join-Path $repo 'FilmSenseStudio\Assets\ML'
    Copy-Item "$ml\fs8v2_*", "$ml\fs8_training_recipes.json" "$out\Assets\ML"
    # the AI files ship encrypted with the library's key (name.fse)
    dotnet run --project $protect -c Release -- "$out\Assets\ML"
    if ($LASTEXITCODE -ne 0) { throw "Protecting the AI files failed." }

    # import library (the exports are plain C names)
    $def = Join-Path $tmp 'filmsense.def'
    (@('LIBRARY filmsense', 'EXPORTS') + $exports) | Set-Content $def -Encoding ascii
    & $libExe /nologo "/def:$def" "/machine:$($machines[$rid])" "/out:$out\filmsense.lib" | Out-Null
    Remove-Item "$out\filmsense.exp" -ErrorAction SilentlyContinue

    $mb = [math]::Round((Get-Item "$out\filmsense.dll").Length / 1MB, 1)
    Write-Host "$rid -> $out (filmsense.dll $mb MB, $($exports.Count) functions, FS-LICENSE-KEYS=$keys)" -ForegroundColor Green
    $built += $rid
}
Write-Host "`nBuilt: $($built -join ', ')"
if ($built.Count -lt $Platforms.Count) { exit 1 }
