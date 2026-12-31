using Game.Simulation;
using Unity.Mathematics;

namespace SlopeBuildings
{
    /// <summary>
    /// Result of sampling the terrain under a building footprint.
    /// </summary>
    public struct FootprintAnalysis
    {
        public bool Valid;
        public float MinHeight;
        public float MaxHeight;
        public float CenterHeight;

        /// <summary>Median of all samples: the stable reference elevation.</summary>
        public float ReferenceHeight;

        public float HeightDifference;
        public float2 UphillDirection;
        public float SlopeRatio;
        public int SampleCount;
        public float SpanMeters;

        /// <summary>Raw per-sample heights in row-major grid order.</summary>
        public float[] Samples;
    }

    /// <summary>
    /// Samples the terrain height map under a building footprint.
    ///
    /// The sampling math is taken from the real game code
    /// (Game.Simulation.TerrainUtils.ToHeightmapSpace / ToWorldSpace,
    /// verified by disassembling Game.dll 1.6.0):
    ///   heightmapPos = (worldPos + data.offset) * data.scale
    ///   worldHeight  = rawHeight / data.scale.y - data.offset.y
    ///   index        = cellY * data.resolution.x + cellX
    /// </summary>
    public static class MountainTerrainAnalyzer
    {
        /// <summary>
        /// Bilinearly interpolated terrain height at a world position.
        /// Returns false when the height data is not ready.
        /// </summary>
        public static bool TryGetTerrainHeight(
            TerrainHeightData data,
            float3 worldPos,
            out float height)
        {
            height = 0f;

            if (!data.isCreated || data.heights.Length == 0
                || math.any(data.resolution.xz < 2) || !math.all(math.isfinite(worldPos))
                || !math.all(math.isfinite(data.scale)) || math.any(data.scale <= 0f))
                return false;

            float3 heightmapPos = (worldPos + data.offset) * data.scale;

            float2 pos = math.clamp(heightmapPos.xz, float2.zero, (float2)(data.resolution.xz - 1));
            int2 cell = (int2)math.floor(pos);
            int2 next = math.min(cell + 1, data.resolution.xz - 1);
            float2 fraction = pos - cell;

            int index = cell.y * data.resolution.x + cell.x;

            int last = next.y * data.resolution.x + next.x;
            if (index < 0 || last >= data.heights.Length)
                return false;

            float front = math.lerp((float)data.heights[index],
                (float)data.heights[cell.y * data.resolution.x + next.x], fraction.x);
            float back = math.lerp((float)data.heights[next.y * data.resolution.x + cell.x],
                (float)data.heights[last], fraction.x);
            height = math.lerp(front, back, fraction.y) / data.scale.y - data.offset.y;
            return math.isfinite(height);
        }

        /// <summary>
        /// Samples the terrain under a rotated rectangular footprint using a
        /// grid of at least 3x3 points (centre, corners, edge midpoints) so
        /// slopes are not missed by centre-only sampling.
        /// </summary>
        /// <param name="data">Terrain height data from TerrainSystem.</param>
        /// <param name="center">World position of the footprint centre.</param>
        /// <param name="rotation">Building rotation.</param>
        /// <param name="sizeXZ">Prefab footprint size (x = width, z = depth).</param>
        /// <param name="margin">Extra metres sampled beyond the footprint.</param>
        /// <param name="gridResolution">Samples per edge (minimum 3).</param>
        public static FootprintAnalysis Analyze(
            TerrainHeightData data,
            float3 center,
            quaternion rotation,
            float2 sizeXZ,
            float margin,
            int gridResolution)
        {
            FootprintAnalysis result = default;
            result.Valid = false;

            if (!math.all(math.isfinite(sizeXZ)) || math.any(sizeXZ <= 0f)
                || !math.all(math.isfinite(rotation.value)) || math.lengthsq(rotation.value) < 1e-8f
                || !math.isfinite(margin) || margin < 0f)
                return result;

            rotation = math.normalize(rotation);

            if (gridResolution < 3)
                gridResolution = 3;

            int grid = gridResolution;
            int sampleCount = grid * grid;

            float[] heights = new float[sampleCount];
            float2[] offsets = new float2[sampleCount];

            float halfW = sizeXZ.x * 0.5f + margin;
            float halfD = sizeXZ.y * 0.5f + margin;
            float2 axisX = math.mul(rotation, new float3(1f, 0f, 0f)).xz;
            float2 axisZ = math.mul(rotation, new float3(0f, 0f, 1f)).xz;
            result.SpanMeters = math.max(halfW, halfD) * 2f;

            int validSamples = 0;

            for (int gz = 0; gz < grid; gz++)
            {
                for (int gx = 0; gx < grid; gx++)
                {
                    float fx = (gx / (float)(grid - 1)) * 2f - 1f;
                    float fz = (gz / (float)(grid - 1)) * 2f - 1f;

                    // Rotate the sample grid itself, not its enclosing AABB:
                    // an AABB samples unrelated ground outside rotated lots.
                    float2 offset = axisX * (fx * halfW) + axisZ * (fz * halfD);
                    float3 samplePos = new float3(
                        center.x + offset.x,
                        center.y,
                        center.z + offset.y);

                    int idx = gz * grid + gx;
                    offsets[idx] = offset;

                    if (TryGetTerrainHeight(data, samplePos, out float h))
                    {
                        heights[idx] = h;
                        validSamples++;
                    }
                    else
                    {
                        heights[idx] = float.MinValue;
                    }
                }
            }

            if (validSamples != sampleCount)
                return result;

            FinishAnalysis(data, center, ref result, heights, offsets, grid);
            return result;
        }

        /// <summary>
        /// Computes min/max, median and uphill gradient after all samples
        /// have succeeded. Missing samples never silently reduce the slope.
        /// </summary>
        private static void FinishAnalysis(
            TerrainHeightData data,
            float3 center,
            ref FootprintAnalysis result,
            float[] heights,
            float2[] offsets,
            int grid)
        {
            int sampleCount = heights.Length;

            float min = float.MaxValue;
            float max = float.MinValue;

            for (int i = 0; i < sampleCount; i++)
            {
                if (heights[i] < min)
                    min = heights[i];

                if (heights[i] > max)
                    max = heights[i];
            }

            result.Samples = heights;

            // Median of the samples = stable reference elevation. Using the
            // median instead of the minimum avoids lowering the whole
            // building just because part of its footprint is downhill.
            float[] sorted = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
                sorted[i] = heights[i];

            System.Array.Sort(sorted);
            float median = (sampleCount % 2 == 0)
                ? (sorted[sampleCount / 2 - 1] + sorted[sampleCount / 2]) * 0.5f
                : sorted[sampleCount / 2];

            float2 gradient = ComputeGradient(heights, offsets, grid);

            result.Valid = true;
            result.MinHeight = min;
            result.MaxHeight = max;
            result.HeightDifference = max - min;
            result.ReferenceHeight = median;
            result.SlopeRatio = result.HeightDifference / math.max(result.SpanMeters, 1f);

            if (TryGetTerrainHeight(data, center, out float centerHeight))
                result.CenterHeight = centerHeight;
            else
                result.CenterHeight = median;

            if (math.length(gradient) > 1e-5f)
            {
                result.UphillDirection = math.normalizesafe(gradient);
            }

            result.SampleCount = sampleCount;
        }

        /// <summary>
        /// Average slope gradient dh/dx, dh/dz over the sample grid,
        /// pointing towards higher terrain.
        /// </summary>
        private static float2 ComputeGradient(
            float[] heights,
            float2[] offsets,
            int grid)
        {
            float sumX = 0f;
            float sumZ = 0f;
            int pairs = 0;

            for (int gz = 0; gz < grid; gz++)
            {
                for (int gx = 0; gx < grid; gx++)
                {
                    int idx = gz * grid + gx;

                    if (gx + 1 < grid)
                    {
                        int right = gz * grid + gx + 1;
                        float2 delta = offsets[right] - offsets[idx];
                        if (math.lengthsq(delta) > 1e-8f)
                        {
                            float2 gradient = delta * ((heights[right] - heights[idx]) / math.lengthsq(delta));
                            sumX += gradient.x;
                            sumZ += gradient.y;
                            pairs++;
                        }
                    }

                    if (gz + 1 < grid)
                    {
                        int up = (gz + 1) * grid + gx;
                        float2 delta = offsets[up] - offsets[idx];
                        if (math.lengthsq(delta) > 1e-8f)
                        {
                            float2 gradient = delta * ((heights[up] - heights[idx]) / math.lengthsq(delta));
                            sumX += gradient.x;
                            sumZ += gradient.y;
                            pairs++;
                        }
                    }
                }
            }

            if (pairs == 0)
                return float2.zero;

            return new float2(sumX, sumZ);
        }

        /// <summary>
        /// Yaw angle (radians) of a quaternion, measured around the Y axis.
        /// </summary>
        public static float GetYaw(quaternion rotation)
        {
            float3 forward = math.mul(rotation, new float3(1f, 0f, 0f));
            return math.atan2(forward.z, forward.x);
        }
    }
}
