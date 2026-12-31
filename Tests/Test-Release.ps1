# Run in a fresh Windows PowerShell process to test the postprocessed DLL directly.
param([string]$Directory = "$PSScriptRoot\..\SlopeBuildingsMod\bin\Release\net48")

$ErrorActionPreference = 'Stop'
$managed = [Environment]::GetEnvironmentVariable('CSII_MANAGEDPATH', 'User')
$null = [Reflection.Assembly]::LoadFrom("$managed\UnityEngine.CoreModule.dll")
$null = [Reflection.Assembly]::LoadFrom("$managed\Unity.Mathematics.dll")
$dll = (Resolve-Path -LiteralPath (Join-Path $Directory 'SlopeBuildings.dll')).Path
$asm = [Reflection.Assembly]::LoadFrom($dll)
if ($asm.Location -ne $dll) { throw 'Another SlopeBuildings assembly is already loaded.' }
[xml]$config = Get-Content -Raw "$PSScriptRoot\..\SlopeBuildingsMod\Properties\PublishConfiguration.xml"
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion
if ($version -ne $config.Publish.ModVersion.Value) { throw "Version mismatch for $version" }
if ([SlopeBuildings.SlopeSettings]::MaximumPreparedGrade -ne [single]0.15) { throw 'Grade limit changed.' }

# Four symmetric samples make the optimal constrained gradient analytically known.
# The nonzero anchor catches accidental use of coordinates relative to the origin.
$anchor = [Unity.Mathematics.float3]::new(72, 100, -32)
$cases = 0
foreach ($degree in 0..359) {
    $angle = $degree * [Math]::PI / 180
    $x = [Math]::Cos($angle)
    $z = [Math]::Sin($angle)
    foreach ($grade in 0, 0.05, 0.1499, 0.15, 0.1501, 0.30, 0.75, 1.5) {
        $dx = $x * $grade
        $dz = $z * $grade
        $samples = [Unity.Mathematics.float3[]]@(
            [Unity.Mathematics.float3]::new(88, 100 + 16 * $dx, -32)
            [Unity.Mathematics.float3]::new(56, 100 - 16 * $dx, -32)
            [Unity.Mathematics.float3]::new(72, 100 + 16 * $dz, -16)
            [Unity.Mathematics.float3]::new(72, 100 - 16 * $dz, -48)
        )
        $g = [Unity.Mathematics.float2]::new(0, 0)
        $ok = [SlopeBuildings.SlopeGradeMath]::FitAnchoredPlane($samples, $anchor, 0.15, [ref]$g)
        $expected = [Math]::Min([double]$grade, 0.15)
        $height = [SlopeBuildings.SlopeGradeMath]::PlaneHeight($anchor.xz, $anchor, $g)
        $cell = [SlopeBuildings.SlopeGradeMath]::CellGrade(0, 2*$dx, 3*$dz, 2*$dx + 3*$dz,
            [Unity.Mathematics.float2]::new(2, 3))
        if (!$ok -or $height -ne 100 -or
            !([Math]::Abs($g.x - $x * $expected) -lt 0.000002) -or
            !([Math]::Abs($g.y - $z * $expected) -lt 0.000002) -or
            !([Math]::Abs($cell - $grade) -lt 0.000002)) {
            throw "Plane or cell regression at $degree degrees, grade $grade"
        }
        $cases++
    }
}
"PASS $version - $cases plane and cell cases (360 directions, 8 grades)."

$terrain = [SlopeBuildings.FootprintAnalysis]::new()
$terrain.Valid = $true
$terrain.MinHeight = 100
$cases = 0
foreach ($difference in 0, 1, 8, 8.999, 9, 9.001, 10, 15, 30, 50, 100) {
    $terrain.MaxHeight = 100 + $difference
    $terrain.HeightDifference = $difference
    foreach ($spawn in 50, 100, 200) {
        $decision = [SlopeBuildings.ZonedSlopePolicy]::Evaluate($terrain, $spawn, 12)
        $reference = [single]0
        $ok = [SlopeBuildings.ZonedSlopePolicy]::TryReferenceElevation($terrain, $spawn, 0, $true, $false, [ref]$reference)
        if ($decision -ne [SlopeBuildings.ZonedSlopeDecision]::Protect -or !$ok -or $reference -ne $spawn) {
            throw "Zoning regression at height difference $difference, spawn $spawn"
        }
        $cases++
    }
}
"PASS $version - $cases zoning and frontage cases, including 8.999, 9 and 9.001 m."
