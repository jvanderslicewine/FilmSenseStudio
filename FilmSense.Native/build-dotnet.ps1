<#
  Builds the FilmSense SDK's .NET packages into sdk/bin/dotnet:
    FilmSense.Sdk.<version>.nupkg      the SDK with its engine (FilmSense.Core), the material library, the AI files
                                       (encrypted with the package's own key) and the AI-tool guide
    FilmSense.Sdk.Ui.<version>.nupkg   the ready-made controls (model builder, "Powered by Film Sense" badge)
  The engine is packed without the app's and the CLI's friend grants (FsSdkPackage=true), the compile-time API is
  FilmSense.Sdk alone (ref/), and the XML documentation keeps to the public API. The release check runs last.

  INTERNAL. Usage: powershell -ExecutionPolicy Bypass -File FilmSense.Native\build-dotnet.ps1
#>
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..").Path
$out = Join-Path $repo 'sdk\bin\dotnet'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null

foreach ($p in 'FilmSense.Sdk\FilmSense.Sdk.csproj', 'FilmSense.Sdk.Ui\FilmSense.Sdk.Ui.csproj') {
    Write-Host "Packing $p" -ForegroundColor Cyan
    # ContinuousIntegrationBuild: deterministic, with source paths mapped (no build-machine paths in the DLLs)
    dotnet pack (Join-Path $repo $p) -c Release -o $out -p:FsSdkPackage=true -p:ContinuousIntegrationBuild=true -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Packing $p failed." }
}
Get-ChildItem $out -Filter '*.nupkg' | ForEach-Object { Write-Host ("  {0} ({1:0.0} MB)" -f $_.Name, ($_.Length / 1MB)) }

& (Join-Path $PSScriptRoot 'check-sdk.ps1')
exit $LASTEXITCODE
