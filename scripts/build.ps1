$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $projectRoot
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.work\dotnet'
$env:NUGET_PACKAGES = Join-Path $projectRoot '.work\nuget'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet build src/CodexPet.csproj -c Release -o output/CodexPet --configfile NuGet.Config --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Output 'Ready: output\CodexPet\CodexPet.exe'
