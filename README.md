# Slope Buildings

**Cities: Skylines II · Version 1.0.0 · Windows**

[Install Slope Buildings on Paradox Mods](https://mods.paradoxplaza.com/mods/174982/Windows)

Slope Buildings reduces the amount of terrain the game flattens around new buildings. On a hillside, a house can sit near the road while its back yard continues down the slope. The mod works automatically as you zone land and place buildings.

## How it works

- **Terrain under the building.** The mod uses the foundation footprint to decide where to adjust the ground. On steep sites it targets a grade of at most 15% (1.5 m of rise per 10 m of horizontal distance) and blends the adjustment into the yard.
- **Street access.** Eligible zoned buildings keep the elevation chosen by the game at the street frontage. The mod avoids terrain edits that would overlap nearby roads, buildings or protected access nodes.
- **Building orientation.** Compatible zoned buildings can tilt visually with the slope. Manually placed buildings and services keep their original orientation so extensions stay aligned.
- **Terrain restoration.** The mod records the original terrain samples. When a building is moved or removed, it can restore them if the affected area still matches the mod's last edit. Later landscaping takes priority.
- **Shorelines.** Near suitable water, the mod can prepare a narrow terrace for a promenade. You connect it to the road network yourself.

## Playing on slopes

Subscribe on Paradox Mods, enable the mod in your active playset and restart the game. Version 1.0.0 was tested with **Cities: Skylines II 1.7.0f1**. It requires no additional mods or DLC.

Start with a new city or a copy of a save. Try a short row of 2 × 2 lots along a hillside road. Compare the front and back of each lot after construction, then check whether pedestrians and vehicles can reach the buildings.

### Known limitations

- Large differences in elevation across a lot can trigger **No Car Access** or **No Pedestrian Access** warnings. Check actual traffic before dismissing a warning. Smaller lots or a gentler grade near the entrance can help.
- The 15% target is not guaranteed. Narrow yards, irregular terrain, missing foundation geometry and nearby infrastructure can leave too little room for a safe adjustment.
- Building meshes and foundations do not stretch to meet the ground. On steep sites you may see gaps or clipping. Some service upgrades can still fail placement checks.
- The mod cannot recover terrain flattened before it started recording changes. It does not retrofit every existing building.
- Game updates and other mods that change terrain, zoning or placement may affect compatibility.

## Building from source

Use Windows PowerShell from the repository root. You need a local installation of Cities: Skylines II, the game's **Modding Toolchain**, the .NET 8 SDK and the .NET Framework 4.8 targeting pack. The mod targets .NET Framework 4.8. The offline test runner targets .NET 8.

Install or repair the toolchain under **Options → Modding** in the game. Let Unity finish preparing its packages, then reopen PowerShell. The project imports `Mod.props` and `Mod.targets` from the toolchain and resolves game and Unity assemblies locally. This repository does not redistribute those files.

### Build without changing the installed mod

Use a dedicated staging directory. The toolchain recreates its `SlopeBuildings` subdirectory on each successful build.

```powershell
$stage = Join-Path $PWD 'artifacts'
$previous = $env:DOTNET_ROLL_FORWARD
try {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    dotnet build .\SlopeBuildingsMod\SlopeBuildings.csproj -c Release "-p:LocalModsPath=$stage"
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
}
finally {
    $env:DOTNET_ROLL_FORWARD = $previous
}
```

The postprocessed files should appear in `artifacts\SlopeBuildings`. If MSBuild cannot find the imports or Unity reports missing code generators, check the toolchain installation and the Unity package cache before retrying.

### Run the tests

```powershell
dotnet run --project .\Tests\SlopeBuildings.Tests.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'Offline tests failed.' }
.\Tests\Test-Release.ps1 -Directory .\artifacts\SlopeBuildings
```

The first command checks terrain sampling, zoning rules and geometry. The PowerShell script checks the version and calculations in the postprocessed DLL. Run it in a fresh Windows PowerShell session after rebuilding. Rendering, routing, upgrades and save/reload behavior still need in-game testing.

### Deploy a local development build

Close the game and disable the Paradox Mods copy in your test playset. Back up any existing local build first. Running `.\Build.ps1` builds Release and **replaces the local SlopeBuildings folder** through the game's deployment target. It does not publish to Paradox Mods.

## Repository layout

| Path | Contents |
| --- | --- |
| [SlopeBuildingsMod](SlopeBuildingsMod/) | Game systems, terrain calculations and C# project |
| [Mod.cs](SlopeBuildingsMod/Mod.cs) | Entry point and system registration |
| [SlopeSettings.cs](SlopeBuildingsMod/SlopeSettings.cs) | Terrain, foundation and shoreline parameters |
| [Tests](Tests/) | Offline checks and Release verification |
| [Build.ps1](Build.ps1) | Local build and deployment script |

The public copy of `PublishConfiguration.xml` contains release metadata for version checks. Upload profiles, promotional images and compiled binaries are excluded.

## Reporting issues

[Open an issue](https://github.com/Ciprian9698/Slope-Buildings/issues) with the game and mod versions, lot dimensions, road position relative to the slope and steps to reproduce the problem. Include a screenshot and a short, redacted log excerpt if possible.
