using System;
using Game.Simulation;
using SlopeBuildings;
using Unity.Mathematics;

// Only the height-buffer storage is substituted for offline execution.
// The production sampler/analyser source and the game's math assembly are used.
namespace Game.Simulation
{
    public struct TerrainHeightData
    {
        public ushort[] heights;
        public int3 resolution;
        public float3 scale;
        public float3 offset;
        public bool isCreated => heights != null;
    }
}

internal static class Program
{
    private static int s_Checks;

    private static void Main()
    {
        TerrainHeightData plane = Terrain((x, z) => 100f + x * 0.25f);
        FootprintAnalysis flat = Analyze(Terrain((x, z) => 100f), new float2(32f, 16f));
        Check(flat.Valid && flat.HeightDifference == 0f, "flat terrain");
        Check(flat.SampleCount == 9, "configured 3x3 grid");

        FootprintAnalysis below = Analyze(plane, new float2(32f, 16f));
        Check(below.Valid && below.HeightDifference == 8f, "8 m terrain measured");
        FootprintAnalysis boundary = Analyze(plane, new float2(32f, 16f), margin: 2f);
        Near(boundary.HeightDifference, 9f, "margin expands sampled terrain to 9 m");
        FootprintAnalysis above = Analyze(plane, new float2(40f, 16f));
        Check(above.Valid && above.HeightDifference == 10f, "10 m terrain remains valid");

        FootprintAnalysis rotated = Analyze(plane, new float2(40f, 16f), quaternion.RotateY(math.PI * 0.5f));
        Near(rotated.HeightDifference, 4f, "90 degree rotation changes sampled height range");

        // This peak lies inside the world AABB but outside the rotated rectangle.
        TerrainHeightData isolatedPeak = Terrain((x, z) => x <= -16 && z <= -16 ? 130f : 100f);
        FootprintAnalysis diagonal = Analyze(isolatedPeak, new float2(32f, 16f), quaternion.RotateY(math.PI * 0.25f));
        Near(diagonal.HeightDifference, 0f, "45 degree lot excludes AABB corner peak");

        FootprintAnalysis slope = Analyze(Terrain((x, z) => 100f + 0.25f * x + 0.5f * z),
            new float2(32f, 16f), quaternion.RotateY(math.PI * 0.25f));
        Check(math.dot(slope.UphillDirection, math.normalize(new float2(0.25f, 0.5f))) > 0.999f,
            "rotated grid reports world-space uphill direction");

        Check(MountainTerrainAnalyzer.TryGetTerrainHeight(plane, new float3(0.5f, 0f, 0.5f), out float height), "fractional height available");
        Near(height, 100.125f, "bilinear height interpolation");
        Check(!Analyze(default, new float2(32f)).Valid, "unavailable terrain is invalid");
        TerrainHeightData truncated = plane;
        truncated.heights = new ushort[1];
        Check(!Analyze(truncated, new float2(32f)).Valid, "truncated terrain is invalid");
        Check(!Analyze(plane, new float2(0f, 32f)).Valid, "zero footprint rejected");
        Check(!MountainTerrainAnalyzer.TryGetTerrainHeight(plane, new float3(float.NaN), out _), "nonfinite position rejected");

        FootprintAnalysis bump = Analyze(Terrain((x, z) => x == 0 && z == 0 ? 112f : 100f), new float2(32f));
        Check(bump.HeightDifference == 12f && bump.SlopeRatio > 0f, "centre peak detected despite cancelling gradient");
        Check(MountainTerrainAnalyzer.Analyze(plane, float3.zero, quaternion.identity,
            new float2(32f), 0f, 5).SampleCount == 25, "alternative configured grid");
        Check(ZonedSlopePolicy.Evaluate(flat, 100f, 12f) == ZonedSlopeDecision.Protect,
            "flat zoned terrain is protected from later vanilla flattening");
        // Height ranges are test inputs, never acceptance thresholds. A high
        // centre avoids ushort underflow in the synthetic extreme-slope map.
        foreach (float difference in new[] { 8f, 9f, 10f, 15f, 30f, 50f, 100f })
        {
            FootprintAnalysis extreme = Analyze(Terrain((x, z) => 1000f + x * difference / 32f),
                new float2(32f, 16f));
            Check(extreme.Valid, $"{difference} m terrain analysis remains valid");
            Near(extreme.HeightDifference, difference, $"{difference} m range measured");
            Check(ZonedSlopePolicy.Evaluate(extreme, 1000f, 12f) == ZonedSlopeDecision.Protect,
                $"{difference} m slope protects terrain instead of falling back to flattening");
            Check(ZonedSlopePolicy.TryReferenceElevation(extreme, 1000f, 0f, true, false, out float reference),
                $"{difference} m slope can use the prefab foundation");
            Near(reference, 1000f, $"{difference} m terrain preserves the access frontage elevation");
        }
        Check(ZonedSlopePolicy.Evaluate(below, 250f, 12f) == ZonedSlopeDecision.Protect,
            "raised base does not disable terrain protection");
        Check(ZonedSlopePolicy.Evaluate(below, 0f, 12f) == ZonedSlopeDecision.Protect,
            "buried base does not disable terrain protection");
        Check(ZonedSlopePolicy.Evaluate(below, 100f, float.NaN) == ZonedSlopeDecision.InvalidGeometry,
            "nonfinite building height rejected");
        Check(ZonedSlopePolicy.Evaluate(below, 100f, 0f) == ZonedSlopeDecision.InvalidGeometry,
            "zero building height rejected");
        Check(ZonedSlopePolicy.Evaluate(below, 100f, -1f) == ZonedSlopeDecision.InvalidGeometry,
            "negative building height rejected");
        Check(ZonedSlopePolicy.Evaluate(below, float.PositiveInfinity, 12f) == ZonedSlopeDecision.InvalidGeometry,
            "nonfinite base elevation rejected");
        Check(ZonedSlopePolicy.Evaluate(rotated, 100f, 12f) == ZonedSlopeDecision.Protect,
            "rotated valid terrain is protected");
        Check(ZonedSlopePolicy.TryReferenceElevation(below, 96.5f, 0f, true, false, out float uphillY),
            "road-front spawn can use procedural base elevation");
        Near(uphillY, 96.5f, "uphill terrain does not lift the frontage or its owned networks");
        Check(ZonedSlopePolicy.TryReferenceElevation(below, 250f, 0f, true, false, out float raisedY)
            && raisedY == 250f, "existing raised spawn is not lowered");
        Check(!ZonedSlopePolicy.TryReferenceElevation(below, 100f, 0f, false, false, out _),
            "no procedural foundation is not repositioned");
        Check(!ZonedSlopePolicy.TryReferenceElevation(below, 100f, 0f, true, true, out _),
            "standing legs are not repositioned by the base policy");
        Check(ZonedSlopePolicy.TryReferenceElevation(below, 100f, 50f, true, false, out float positiveOffsetY)
            && positiveOffsetY == 100f,
            "prefab offset already included in spawn elevation is not added twice");
        Check(ZonedSlopePolicy.TryReferenceElevation(below, 100f, -1f, true, false, out float negativeOffsetY)
            && negativeOffsetY == 100f, "negative prefab offset is not applied twice");
        Check(!ZonedSlopePolicy.TryReferenceElevation(below, float.NaN, 0f, true, false, out _),
            "nonfinite spawn cannot be repositioned");
        Check(!ZonedSlopePolicy.TryReferenceElevation(below, 100f, float.PositiveInfinity, true, false, out _),
            "nonfinite prefab placement offset rejected");

        CheckInvalidTerrain(default, "missing terrain");
        FootprintAnalysis invalid = below;
        invalid.MinHeight = float.NaN;
        CheckInvalidTerrain(invalid, "nonfinite minimum");
        invalid = below;
        invalid.MaxHeight = float.PositiveInfinity;
        CheckInvalidTerrain(invalid, "nonfinite maximum");
        invalid = below;
        invalid.HeightDifference = float.NaN;
        CheckInvalidTerrain(invalid, "nonfinite height difference");
        invalid = below;
        invalid.HeightDifference = -1f;
        CheckInvalidTerrain(invalid, "negative height difference");
        invalid = below;
        invalid.MinHeight = below.MaxHeight + 1f;
        CheckInvalidTerrain(invalid, "inverted terrain extrema");
        FootprintAnalysis overflow = new FootprintAnalysis
        {
            Valid = true, MinHeight = float.MaxValue / 2f,
            MaxHeight = float.MaxValue, HeightDifference = float.MaxValue / 2f,
        };
        Check(ZonedSlopePolicy.TryReferenceElevation(overflow, 100f, float.MaxValue, true, false, out float unchangedY) && unchangedY == 100f,
            "extreme offset cannot trigger arithmetic overflow because frontage is retained");
        VisualChecks();
        GradeChecks();
        Console.WriteLine($"PASS: {s_Checks} terrain-analysis/zoning-policy/visual-geometry/grade15 checks. Unity ECS/gameplay/graphics require in-game testing.");
    }

    private static void GradeChecks()
    {
        foreach (float percent in new[] { 0f, 5f, 10f, 14.9f, 15f, 15.1f, 20f, 30f, 40f })
            foreach (float2 direction in new[] { new float2(0, 1), new float2(0, -1), new float2(1, 0), math.normalize(new float2(1, 1)) })
            {
                float2 g = direction * (percent / 100f);
                float3 anchor = new float3(0, 100, 20);
                var samples = new float3[81];
                for (int z = 0; z < 9; z++)
                    for (int x = 0; x < 9; x++)
                    {
                        float2 p = new float2(x - 4, z - 4) * 2f;
                        samples[z * 9 + x] = new float3(p.x, SlopeGradeMath.PlaneHeight(p, anchor, g), p.y);
                    }
                float cell = SlopeGradeMath.CellGrade(100, 100 + g.x * 2, 100 + g.y * 2,
                    100 + (g.x + g.y) * 2, new float2(2));
                Near(cell, percent / 100f, "grade is percentage, including diagonal");
                Check(SlopeGradeMath.FitAnchoredPlane(samples, anchor, .15f, out float2 fitted), "anchored constrained fit");
                Check(math.length(fitted) <= .150001f, "plane gradient obeys 15 percent");
                if (percent <= 15f) Check(math.distance(g, fitted) < .00001f, "already legal planes unchanged");
                else
                {
                    Check(math.length(fitted) > .14999f, "steep planes correct toward 15%, not 0%");
                    Check(math.dot(fitted, g) > 0f, "slope direction retained");
                }
                Near(SlopeGradeMath.PlaneHeight(anchor.xz, anchor, fitted), anchor.y, "frontage anchor fixed");
                double best = 0;
                foreach (var sample in samples) best += math.pow(SlopeGradeMath.PlaneHeight(sample.xz, anchor, fitted) - sample.y, 2);
                for (int angle = 0; angle < 36; angle++)
                {
                    float2 candidate = new float2(math.cos(angle * math.PI / 18), math.sin(angle * math.PI / 18)) * .15f;
                    double cost = 0;
                    foreach (var sample in samples) cost += math.pow(SlopeGradeMath.PlaneHeight(sample.xz, anchor, candidate) - sample.y, 2);
                    Check(best <= cost + .003, "constrained fit minimizes squared earthworks among feasible planes");
                }
            }
        float2 lo = new float2(-5, -7), hi = new float2(5, 7), yardLo = new float2(-30), yardHi = new float2(30);
        Check(SlopeGradeMath.Weight(float2.zero, lo, hi, yardLo, yardHi) == 1, "small house full footprint correction");
        foreach (float2 p in new[] { new float2(30, 0), new float2(-30, 0), new float2(0, 30), new float2(0, -30), new float2(31, 31) })
            Check(SlopeGradeMath.Weight(p, lo, hi, yardLo, yardHi) == 0, "yard boundary/outside exactly original");
        float previous = 1;
        for (int x = 5; x <= 30; x++)
        {
            float weight = SlopeGradeMath.Weight(new float2(x, 0), lo, hi, yardLo, yardHi);
            Check(weight <= previous + 1e-6f && weight >= 0, "yard transition monotone without overshoot");
            previous = weight;
        }
        Check(SlopeGradeMath.Weight(new float2(29.99f, 0), lo, hi, yardLo, yardHi) < .00001f, "transition approaches zero smoothly");
        Check(SlopeGradeMath.CellGrade(0, 0, 0, 5, new float2(2)) > 2, "local corner spike detected despite low mean");
        Check(SlopeGradeMath.CellGrade(0, .24f, .24f, .48f, new float2(2)) > .15f, "two legal axis slopes can violate diagonal");
        Check(!SlopeGradeMath.FitAnchoredPlane(new[] { new float3(float.NaN), float3.zero, math.up() }, float3.zero, .15f, out _), "nonfinite grade input rejected");
        Check(!SlopeGradeMath.FitAnchoredPlane(new float3[9], float3.zero, .15f, out _), "degenerate grade input rejected");
        // R16 quantization: reserve its full gradient error before writing.
        float2 spacing = new float2(3.5f);
        float quantum = 4096f / 65535f;
        float safe = .15f - math.length(quantum / spacing) - .00001f;
        for (int angle = 0; angle < 72; angle++)
        {
            float2 g = new float2(math.cos(angle * math.PI / 36), math.sin(angle * math.PI / 36)) * safe;
            for (int z = 0; z < 4; z++)
                for (int x = 0; x < 4; x++)
                {
                    float baseHeight = 100 + math.dot(g, new float2(x, z) * spacing);
                    float a = math.round(baseHeight / quantum) * quantum;
                    float b = math.round((baseHeight + g.x * spacing.x) / quantum) * quantum;
                    float c = math.round((baseHeight + g.y * spacing.y) / quantum) * quantum;
                    float d = math.round((baseHeight + math.dot(g, spacing)) / quantum) * quantum;
                    Check(SlopeGradeMath.CellGrade(a, b, c, d, spacing) <= .150001f, "encoded heightmap remains <=15% in every direction");
                }
        }
    }

    private static void VisualChecks()
    {
        var samples = new float3[25];
        for (int z = 0; z < 5; z++)
            for (int x = 0; x < 5; x++)
            {
                float px = (x - 2) * 8f, pz = (z - 2) * 8f;
                samples[z * 5 + x] = new float3(px, 100f + 0.25f * pz, pz);
            }
        Check(SlopeVisualMath.FitPlane(samples, out float2 gradient), "plane fit available");
        Near(gradient.x, 0f, "plane X gradient");
        Near(gradient.y, 0.25f, "plane Z gradient");
        var outliers = (float3[])samples.Clone();
        outliers[24].y += 50f;
        Check(SlopeVisualMath.FitPlane(outliers, out float2 robust)
            && math.distance(robust, gradient) < 0.04f, "robust plane resists isolated corner spike");
        Check(!SlopeVisualMath.FitPlane(new float3[25], out _), "degenerate plane rejected");
        outliers[0].y = float.NaN;
        Check(!SlopeVisualMath.FitPlane(outliers, out _), "nonfinite plane rejected");
        float limit = math.acos(0.9f);
        foreach (float yawAngle in new[] { 0f, 0.7f, 2.4f })
        {
            quaternion yaw = quaternion.RotateY(yawAngle);
            quaternion rotation = SlopeVisualMath.Rotation(yaw, gradient, limit);
            float2 heading = math.normalizesafe(math.mul(rotation, new float3(0f, 0f, 1f)).xz);
            float2 originalHeading = math.normalizesafe(math.mul(yaw, new float3(0f, 0f, 1f)).xz);
            Check(math.distance(heading, originalHeading) < 0.0001f, "visual yaw heading preserved");
            float3 position = new float3(0f, 104f, 0f);
            float3 localPivot = new float3(1f, 0.2f, 16f);
            float3 pivot = position + math.mul(yaw, localPivot);
            float3 visualPosition = SlopeVisualMath.PivotPosition(position, yaw, rotation, pivot);
            Check(math.distance(visualPosition + math.mul(rotation, localPivot), pivot) < 0.0001f,
                "actual doorway pivot remains fixed for rotated lots");
        }
        foreach (float sign in new[] { -1f, 1f })
            foreach (float range in new[] { 8f, 15f, 30f, 60f })
            {
                for (int i = 0; i < samples.Length; i++)
                    samples[i].y = 100f + sign * range / 32f * samples[i].z;
                Check(SlopeVisualMath.FitPlane(samples, out gradient), "large-relief plane fits");
                float3 position = new float3(0f, 100f + sign * range * 0.5f, 0f);
                float3 pivot = position + new float3(0f, 0f, 16f);
                quaternion rotation = SlopeVisualMath.Rotation(quaternion.identity, gradient, limit);
                float3 visualPosition = SlopeVisualMath.PivotPosition(position, quaternion.identity, rotation, pivot);
                Check(math.mul(rotation, math.up()).y >= 0.89999f, "extreme slopes retain 90 percent projection");
                Check(SlopeVisualMath.MaxResidual(samples, visualPosition, rotation)
                    < SlopeVisualMath.MaxResidual(samples, position, quaternion.identity),
                    "tilt reduces foundation/burial error with uphill or downhill road");
            }
        foreach (float2 size in new[] { new float2(16f, 24f), new float2(32f, 48f), new float2(64f, 64f) })
            foreach (float2 direction in new[] { new float2(1f, 0f), new float2(0f, 1f), math.normalize(new float2(1f, 1f)) })
                foreach (float sign in new[] { -1f, 1f })
                    foreach (float range in new[] { 15f, 30f, 50f })
                    {
                        float2 expected = direction * (sign * range / math.dot(direction, size));
                        for (int z = 0; z < 5; z++)
                            for (int x = 0; x < 5; x++)
                            {
                                float2 p = new float2(x / 4f - 0.5f, z / 4f - 0.5f) * size;
                                samples[z * 5 + x] = new float3(p.x, 1000f + math.dot(expected, p), p.y);
                            }
                        Check(SlopeVisualMath.FitPlane(samples, out gradient)
                            && math.distance(gradient, expected) < 0.0001f,
                            "lateral/depth/diagonal plane fits on small/large footprints");
                        float3 position = new float3(0f, 1000f + expected.y * size.y * 0.5f, 0f);
                        float3 pivot = position + new float3(0f, 0f, size.y * 0.5f);
                        quaternion rotation = SlopeVisualMath.Rotation(quaternion.identity, gradient, limit);
                        float3 visualPosition = SlopeVisualMath.PivotPosition(position, quaternion.identity, rotation, pivot);
                        Check(SlopeVisualMath.MaxResidual(samples, visualPosition, rotation)
                            < SlopeVisualMath.MaxResidual(samples, position, quaternion.identity),
                            "15/30/50m lateral and diagonal relief improves without raising the entrance");
                        Check(math.distance(visualPosition + math.mul(rotation, new float3(0f, 0f, size.y * 0.5f)), pivot) < 0.0002f,
                            "front anchor stable in both terrain directions");
                    }
    }

    private static void CheckInvalidTerrain(FootprintAnalysis terrain, string description)
    {
        Check(ZonedSlopePolicy.Evaluate(terrain, 100f, 12f) == ZonedSlopeDecision.InvalidTerrain,
            description + " cannot protect automatic construction");
        Check(!ZonedSlopePolicy.TryReferenceElevation(terrain, 100f, 0f, true, false, out _),
            description + " cannot move a spawn definition");
    }

    private static FootprintAnalysis Analyze(TerrainHeightData terrain, float2 size,
        quaternion? rotation = null, float margin = 0f) =>
        MountainTerrainAnalyzer.Analyze(terrain, float3.zero, rotation ?? quaternion.identity,
            size, margin, SlopeSettings.TerrainSampleGrid);

    private static TerrainHeightData Terrain(Func<int, int, float> height)
    {
        const int size = 129;
        var data = new TerrainHeightData
        {
            heights = new ushort[size * size], resolution = new int3(size, 65536, size),
            scale = new float3(1f, 16f, 1f), offset = new float3(64f, 0f, 64f),
        };
        for (int z = 0; z < size; z++)
            for (int x = 0; x < size; x++)
                data.heights[z * size + x] = (ushort)Math.Round(height(x - 64, z - 64) * data.scale.y);
        return data;
    }

    private static void Near(float actual, float expected, string message) =>
        Check(math.abs(actual - expected) < 0.002f, $"{message}: {actual} vs {expected}");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
        s_Checks++;
    }
}



