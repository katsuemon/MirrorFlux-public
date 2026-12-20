if (-not $env:DOTNET_CLI_HOME) { $env:DOTNET_CLI_HOME = Join-Path $env:LOCALAPPDATA 'MirrorFlux\.dotnet' }
if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $env:DOTNET_CLI_HOME '.nuget\packages' }
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_NOLOGO = '1'

# Prefer the SDK in DOTNET_ROOT over the one found on PATH.
$dotnet = 'dotnet'
if ($env:DOTNET_ROOT -and (Test-Path -LiteralPath (Join-Path $env:DOTNET_ROOT 'dotnet.exe'))) { $dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe' }
& $dotnet $args
exit $LASTEXITCODE
