$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$dotnetExe = Join-Path $projectRoot '.dotnet\dotnet.exe'
$cliRoot = Join-Path $projectRoot '.cli-home'
$appDataRoot = Join-Path $cliRoot 'AppData\Roaming'

& (Join-Path $PSScriptRoot 'build.ps1')

$env:DOTNET_CLI_HOME = $cliRoot
$env:APPDATA = $appDataRoot
$env:NUGET_PACKAGES = Join-Path $cliRoot 'packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

Push-Location $projectRoot
try {
    & $dotnetExe run --project '.\tests\GachaOps.Core.Tests\GachaOps.Core.Tests.csproj' --no-build
    if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE." }
    & $dotnetExe run --file '.\scripts\test-close-history.cs'
    if ($LASTEXITCODE -ne 0) { throw "Closing history tests failed with exit code $LASTEXITCODE." }
    & $dotnetExe run --file '.\scripts\test-schedule-settings.cs'
    if ($LASTEXITCODE -ne 0) { throw "Schedule settings tests failed with exit code $LASTEXITCODE." }
    & $dotnetExe run --file '.\scripts\test-page-scroll.cs'
    if ($LASTEXITCODE -ne 0) { throw "Page scroll tests failed with exit code $LASTEXITCODE." }
    & (Join-Path $PSScriptRoot 'test-scheduled-start.ps1')
}
finally {
    Pop-Location
}
