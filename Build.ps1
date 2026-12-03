param([switch]$Verify)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnetExe = if ($dotnetCommand) { $dotnetCommand.Source } else { Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
if (-not (Test-Path -LiteralPath $dotnetExe)) { throw '.NET 10 SDK is required to build this project.' }
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.build\dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
Push-Location $projectRoot
try {
    & $dotnetExe restore RaqiDesignLibrary.sln --configfile NuGet.Config
    if ($LASTEXITCODE -ne 0) { throw 'Restore failed.' }
    & $dotnetExe build RaqiDesignLibrary.sln -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    if ($Verify) {
        & $dotnetExe run --project tests/RaqiDesignLibrary.Checks -c Release --no-build --no-restore
        if ($LASTEXITCODE -ne 0) { throw 'Verification failed.' }
        & $dotnetExe run --project tests/RaqiDesignLibrary.PreviewChecks -c Release --no-build --no-restore
        if ($LASTEXITCODE -ne 0) { throw 'Preview verification failed.' }
    }
    & $dotnetExe publish src/RaqiDesignLibrary.App -c Release --no-build --no-restore --self-contained false -o artifacts/RaqiDesignLibrary-0.4.15
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    & $dotnetExe publish src/RaqiDesignLibrary.CorelWorker -c Release --no-restore --self-contained false -o artifacts/RaqiDesignLibrary-0.4.15/CorelWorker
    if ($LASTEXITCODE -ne 0) { throw 'Worker publish failed.' }
    Write-Output (Join-Path $projectRoot 'artifacts\RaqiDesignLibrary-0.4.15\RaqiDesignLibrary.exe')
}
finally { Pop-Location }














