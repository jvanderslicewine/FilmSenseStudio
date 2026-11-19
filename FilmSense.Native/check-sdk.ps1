<#
  Release check of the shipped SDK folder (sdk/). Fails (exit code 1) when anything that must not ship is there:
    - an AI file that is not encrypted (anything but *.fse in an Assets/ML folder, any *.onnx, the plain recipe file)
    - build or run leftovers of the examples (bin, obj, out, output, build, .vs, __pycache__ under sdk/src)
    - in the .NET packages (sdk/bin/dotnet): plain AI files, no compile-time ref/ folder (FilmSense.Sdk), an engine
      that grants its internals to anything but FilmSense.Sdk, XML documentation of internal members
    - license keys (licensing spec §8.2, build step 6), in sdk/bin/*/filmsense.dll (libfilmsense.dylib, .so) and in the
      .NET package's engine (FilmSense.Core.dll): the development key or the marker FS-LICENSE-KEYS=dev; and the
      enforcement gate, which every SDK build must pass because the SDK always needs a license: the production marker
      FS-LICENSE-KEYS=production trusting fs-2026-1 and fs-2027-1. fslicense trust and fslicense selfcheck then run against
      the Release licensing engine (FILMSENSE_HOME in a temporary folder, network calls off).
    The production keys are added at launch step L1 (FilmSense.Core/Licensing/LicenseTrust.Production.cs). Until then
    this check FAILS ON EVERY SDK BUILD, BY DESIGN: an SDK can't ship before the production public keys are in it.

  INTERNAL. Usage: powershell -ExecutionPolicy Bypass -File FilmSense.Native\check-sdk.ps1
#>
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..").Path
$sdk = Join-Path $repo 'sdk'
$problems = New-Object System.Collections.Generic.List[string]

# 1. AI files: only encrypted ones
Get-ChildItem $sdk -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($sdk.Length + 1)
    if ($rel -match '[\\/]Assets[\\/]ML[\\/]' -and $_.Extension -ne '.fse') { $problems.Add("plain AI file: sdk\$rel") }
    elseif ($_.Extension -eq '.onnx' -or $_.Name -eq 'fs8_training_recipes.json') { $problems.Add("plain AI file: sdk\$rel") }
}

# 2. example build and run leftovers
$src = Join-Path $sdk 'src'
if (Test-Path $src) {
    Get-ChildItem $src -Recurse -Directory -Force |
        Where-Object { @('bin', 'obj', 'out', 'output', 'build', '.vs', '__pycache__') -contains $_.Name } |
        ForEach-Object { $problems.Add("build leftover: sdk\" + $_.FullName.Substring($sdk.Length + 1)) }
}

# 3. the .NET packages
$tool = Join-Path $PSScriptRoot 'tools\xmldoc\xmldoc.csproj'
$packages = Join-Path $sdk 'bin\dotnet'
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($pkg in @(Get-ChildItem $packages -Filter '*.nupkg' -ErrorAction SilentlyContinue)) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($pkg.FullName)
    try {
        $names = @($zip.Entries | ForEach-Object { $_.FullName })
        foreach ($n in $names) {
            if ($n -match '/Assets/ML/' -and $n -notmatch '\.fse$') { $problems.Add("$($pkg.Name): plain AI file $n") }
            if ($n -match '\.onnx$') { $problems.Add("$($pkg.Name): plain AI file $n") }
        }
        if ($pkg.Name -like 'FilmSense.Sdk.[0-9]*') {
            $ref = @($names | Where-Object { $_ -like 'ref/*' -and $_ -like '*.dll' })
            if ($ref.Count -ne 1 -or $ref[0] -notlike '*/FilmSense.Sdk.dll') { $problems.Add("$($pkg.Name): ref/ must hold FilmSense.Sdk.dll only (has: $($ref -join ', '))") }
            $core = $zip.Entries | Where-Object { $_.FullName -like 'lib/*/FilmSense.Core.dll' } | Select-Object -First 1
            if ($core -eq $null) { $problems.Add("$($pkg.Name): no engine (lib/*/FilmSense.Core.dll)") }
            else {
                $tmp = Join-Path $env:TEMP "fs-check-core-$PID.dll"
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($core, $tmp, $true)
                $friends = @(dotnet run --project $tool -c Release -- --friends $tmp)
                $toolExit = $LASTEXITCODE
                Remove-Item $tmp -Force
                if ($toolExit -ne 0) { $problems.Add("$($pkg.Name): could not read the engine's friend list (tool exit $toolExit)") }
                foreach ($f in $friends) { if ($f -ne 'FilmSense.Sdk') { $problems.Add("$($pkg.Name): the engine grants its internals to '$f'") } }
            }
        }
        # the UI package passes the SDK package's content (material library, AI files) on to the programs using it
        if ($pkg.Name -like 'FilmSense.Sdk.Ui.*') {
            $spec = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
            $reader = New-Object System.IO.StreamReader($spec.Open()); $nuspec = $reader.ReadToEnd(); $reader.Close()
            if ($nuspec -notmatch 'id="FilmSense.Sdk"[^>]*include="All"') {
                $problems.Add("$($pkg.Name): its FilmSense.Sdk dependency does not pass content on (programs would get no material library or AI files)")
            }
        }
        # XML docs: public API only (the build strips the rest; these names are internal)
        foreach ($e in @($zip.Entries | Where-Object { $_.FullName -like '*.xml' -and $_.FullName -like '*/FilmSense.*' })) {
            $reader = New-Object System.IO.StreamReader($e.Open())
            $text = $reader.ReadToEnd()
            $reader.Close()
            foreach ($word in 'ManagedAssetKey', 'AssetProtection', 'Licensing.Guard', 'Fs8V2', 'FinishForSdk', 'LicensingProcess', 'LicenseStatusReport') {
                if ($text.Contains($word)) { $problems.Add("$($pkg.Name): $($e.FullName) documents internal '$word'") }
            }
        }
    }
    finally { $zip.Dispose() }
}

# 4. a program built on the SDK package compiles against FilmSense.Sdk only and gets the material library and the
#    encrypted AI files next to it
$sdkPkg = Get-ChildItem $packages -Filter 'FilmSense.Sdk.[0-9]*.nupkg' -ErrorAction SilentlyContinue | Select-Object -First 1
if ($sdkPkg) {
    $ver = $sdkPkg.BaseName.Substring('FilmSense.Sdk.'.Length)
    $smoke = Join-Path $env:TEMP "fs-sdk-smoke-$PID"
    New-Item -ItemType Directory -Force $smoke | Out-Null
    $feed = $packages.Replace('\', '/')
    # the packages just built keep their version number: the copies NuGet cached from an earlier build go first
    foreach ($id in 'filmsense.sdk', 'filmsense.sdk.ui') {
        $cached = Join-Path $env:USERPROFILE ".nuget\packages\$id\$ver"
        if (Test-Path $cached) { Remove-Item $cached -Recurse -Force }
    }
    Set-Content (Join-Path $smoke 'nuget.config') -Encoding utf8 -Value @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources><clear /><add key="sdk" value="$feed" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
</configuration>
"@
    Set-Content (Join-Path $smoke 'smoke.csproj') -Encoding utf8 -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><PackageReference Include="FilmSense.Sdk" Version="$ver" /></ItemGroup>
</Project>
"@
    Set-Content (Join-Path $smoke 'Program.cs') -Encoding utf8 -Value 'Console.WriteLine(FilmSense.Sdk.AiFitting.AutoSubstrate);'
    Push-Location $smoke
    dotnet build -c Release -nologo -v q -o out | Out-Null
    $built = $LASTEXITCODE
    Set-Content (Join-Path $smoke 'Program.cs') -Encoding utf8 -Value 'var x = typeof(FilmSenseStudio.Optimization.Optimize);'
    dotnet build -c Release -nologo -v q -o out2 2>&1 | Out-Null
    $engineVisible = ($LASTEXITCODE -eq 0)
    Pop-Location
    if ($built -ne 0) { $problems.Add("smoke: a program using $($sdkPkg.Name) does not build") }
    else {
        if (-not (Test-Path (Join-Path $smoke 'out\layers'))) { $problems.Add("smoke: no material library (layers) next to a program using the package") }
        $ml = @(Get-ChildItem (Join-Path $smoke 'out\Assets\ML') -File -ErrorAction SilentlyContinue)
        if ($ml.Count -eq 0) { $problems.Add("smoke: no AI files next to a program using the package") }
        foreach ($f in $ml) { if ($f.Extension -ne '.fse') { $problems.Add("smoke: plain AI file next to a program: $($f.Name)") } }
    }
    if ($engineVisible) { $problems.Add("smoke: a program can compile against the engine (FilmSenseStudio.*): ref/ is not in effect") }
    Remove-Item $smoke -Recurse -Force -ErrorAction SilentlyContinue
}

# 5. license keys (licensing spec §8.2): no development key anywhere, and the enforcement gate on every shipped binary.
#    Strings are looked for as the compilers store them: UTF-16 (.NET string literals and constants, also in Native AOT
#    code) and UTF-8.
$launchKids = @('fs-2026-1', 'fs-2027-1')
$devSource = Join-Path $repo 'FilmSense.Core\Licensing\LicenseTrust.Dev.cs'
$devKey = if (Test-Path $devSource) { [regex]::Match((Get-Content -Raw $devSource), '"(MFkw[A-Za-z0-9+/=]{40,})"').Groups[1].Value } else { '' }
$latin1 = [System.Text.Encoding]::GetEncoding(28591)
function Test-LicenseKeys([string]$file, [string]$name, [switch]$DevKeyOnly) {
    $hay = $latin1.GetString([System.IO.File]::ReadAllBytes($file))
    $has = {
        param([string]$text)
        foreach ($enc in [System.Text.Encoding]::Unicode, [System.Text.Encoding]::UTF8) {
            if ($hay.IndexOf($latin1.GetString($enc.GetBytes($text)), [System.StringComparison]::Ordinal) -ge 0) { return $true }
        }
        return $false
    }
    if ((& $has 'FS-LICENSE-KEYS=dev') -or ($devKey -and (& $has $devKey))) {
        $problems.Add("${name}: built with the development license key (FS-LICENSE-KEYS=dev); rebuild it without -DevKeys")
    }
    if ($DevKeyOnly) { return }
    $production = & $has 'FS-LICENSE-KEYS=production'
    $missing = @($launchKids | Where-Object { -not (& $has $_) })
    if (-not $production -or $missing.Count -gt 0) {
        $what = @()
        if (-not $production) { $what += 'no FS-LICENSE-KEYS=production marker' }
        if ($missing.Count -gt 0) { $what += 'no production key ' + ($missing -join ', ') }
        $problems.Add("enforcement gate: ${name} isn't a production build trusting fs-2026-1 and fs-2027-1 ($($what -join '; ')); the SDK always needs a license, and the production keys come at launch step L1")
    }
}
$binaries = @(Get-ChildItem (Join-Path $sdk 'bin') -Recurse -File -Include 'filmsense.dll', 'libfilmsense.dylib', 'libfilmsense.so' -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notlike '*\dotnet\*' })
foreach ($b in $binaries) { Test-LicenseKeys $b.FullName ('sdk\' + $b.FullName.Substring($sdk.Length + 1)) }
# (a file-system -Filter has no [0-9]: the names are matched with -like)
foreach ($pkg in @(Get-ChildItem $packages -Filter '*.nupkg' -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'FilmSense.Sdk.[0-9]*' })) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($pkg.FullName)
    try {
        # the engine carries the trust (marker, production keys); no other assembly of the package may hold the development key
        foreach ($dll in @($zip.Entries | Where-Object { $_.FullName -like 'lib/*.dll' -or $_.FullName -like 'ref/*.dll' })) {
            $tmp = Join-Path $env:TEMP "fs-check-keys-$PID.dll"
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($dll, $tmp, $true)
            try { Test-LicenseKeys $tmp "$($pkg.Name): $($dll.FullName)" -DevKeyOnly:($dll.FullName -notlike 'lib/*/FilmSense.Core.dll') }
            finally { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
        }
    }
    finally { $zip.Dispose() }
}

# 6. fslicense trust and fslicense selfcheck against the Release licensing engine (the same sources and keys as a Release
#    SDK): the production marker, fs-2026-1 and fs-2027-1 (a corrupted key string stops trust from starting), every check
#    passing. They run with FILMSENSE_HOME in a temporary folder and network calls off.
$licenseTool = Join-Path $repo 'tools\FilmSense.LicenseTool\FilmSense.LicenseTool.csproj'
$licenseHome = Join-Path $env:TEMP "fs-check-license-$PID"
New-Item -ItemType Directory -Force $licenseHome | Out-Null
$savedEnv = @{}
foreach ($n in 'FILMSENSE_HOME', 'FILMSENSE_LICENSE_OFFLINE', 'FILMSENSE_LICENSE_SERVER', 'FILMSENSE_LICENSE') { $savedEnv[$n] = [Environment]::GetEnvironmentVariable($n) }
# a tool that writes to stderr (a crash, a corrupted key string) must become a finding, not stop this script
$savedPreference = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    $env:FILMSENSE_HOME = $licenseHome
    $env:FILMSENSE_LICENSE_OFFLINE = '1'
    Remove-Item Env:FILMSENSE_LICENSE_SERVER -ErrorAction SilentlyContinue
    Remove-Item Env:FILMSENSE_LICENSE -ErrorAction SilentlyContinue
    # built first, quietly, so its output is only what it prints
    $buildOut = @(dotnet build $licenseTool -c Release -nologo -v q 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -ne 0) { $problems.Add("fslicense (Release) doesn't build: " + (($buildOut | Where-Object { $_ -match 'error' } | Select-Object -First 3) -join ' ')) }
    $trust = @(dotnet run --project $licenseTool -c Release --no-build -- trust 2>&1 | ForEach-Object { "$_" })
    $trustExit = $LASTEXITCODE
    if ($trustExit -ne 0) { $problems.Add("fslicense trust (Release) failed, exit ${trustExit}: " + (($trust | Select-Object -Last 3) -join ' ')) }
    else {
        $marker = $trust | Where-Object { $_ -match '^FS-LICENSE-KEYS=' } | Select-Object -First 1
        if ($marker -ne 'FS-LICENSE-KEYS=production') { $problems.Add("fslicense trust (Release): the marker is '$marker', not FS-LICENSE-KEYS=production") }
        $untrusted = @($launchKids | Where-Object { $kid = $_; -not ($trust | Where-Object { $_ -like "${kid}: *" }) })
        if ($untrusted.Count -gt 0) { $problems.Add("enforcement gate: fslicense trust (Release) trusts no production key " + ($untrusted -join ', ') + " (LicenseTrust.Production.cs is empty until launch step L1)") }
        Write-Host ("fslicense trust (Release): " + ($trust -join ' | '))
    }
    $null = dotnet run --project $licenseTool -c Release --no-build -- selfcheck
    $selfcheckExit = $LASTEXITCODE
    if ($selfcheckExit -ne 0) { $problems.Add("fslicense selfcheck (Release) failed, exit ${selfcheckExit}") }
    else { Write-Host "fslicense selfcheck (Release): passed" }
}
finally {
    $ErrorActionPreference = $savedPreference
    foreach ($n in $savedEnv.Keys) { [Environment]::SetEnvironmentVariable($n, $savedEnv[$n]) }
    Remove-Item $licenseHome -Recurse -Force -ErrorAction SilentlyContinue
}

if ($problems.Count -gt 0) {
    Write-Host "SDK release check FAILED:" -ForegroundColor Red
    $problems | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    exit 1
}
Write-Host "SDK release check passed." -ForegroundColor Green
exit 0
