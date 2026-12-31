$ErrorActionPreference = 'Stop'
$slopeProject = Join-Path $PSScriptRoot 'SlopeBuildingsMod\SlopeBuildings.csproj'
$slopeOldRollForward = $env:DOTNET_ROLL_FORWARD
try {
    # The installed game postprocessor targets .NET 6; this machine has .NET 8.
    # Scope the supported runtime roll-forward setting to this build process.
    $env:DOTNET_ROLL_FORWARD = 'Major'
    & dotnet build $slopeProject -c Release -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Slope Buildings build failed ($LASTEXITCODE)." }
    # The game's imported Mod.targets runs postprocessing and DeployWIP only
    # after successful compilation. Do not add a separate manual DLL copy here.
}
finally {
    $env:DOTNET_ROLL_FORWARD = $slopeOldRollForward
}
