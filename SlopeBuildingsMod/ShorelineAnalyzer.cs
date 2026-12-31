using Game.Simulation;
using Unity.Mathematics;

namespace SlopeBuildings
{
    /// <summary>
    /// Result of shoreline detection around a building.
    /// </summary>
    public struct ShorelineResult
    {
        public bool IsCoastal;
        public float NearestWaterDistance;

        /// <summary>Unit direction (x,z) from the building towards the water.</summary>
        public float2 TowardsWater;

        /// <summary>
        /// Positions on the water's edge (where depth crosses the usable
        /// threshold), traced along the local shoreline.
        /// </summary>
        public float2[] ShorePoints;
    }

    /// <summary>
    /// Detects usable shoreline water near a position and traces the local
    /// shoreline so the promenade can follow the coast instead of forming a
    /// world-axis rectangle.
    /// </summary>
    public static class ShorelineAnalyzer
    {
        /// <summary>
        /// Water column depth (metres) at a world position from the water
        /// surface data. Sampling math mirrors the terrain converter
        /// (WaterSurfaceData uses the same resolution/scale/offset layout).
        /// </summary>
        public static bool TryGetWaterDepth(
            WaterSurfaceData<SurfaceWater> data,
            float3 worldPos,
            out float depth)
        {
            depth = 0f;

            if (!data.isCreated || !data.hasDepths || data.depths.Length == 0)
                return false;

            float3 cellPos = (worldPos + data.offset) * data.scale;

            int2 cell = (int2)math.floor(cellPos.xz);
            cell = math.clamp(cell, new int2(0, 0), data.resolution.xz - 1);

            int index = cell.y * data.resolution.x + cell.x;

            if (index < 0 || index >= data.depths.Length)
                return false;

            depth = data.depths[index].m_Depth;
            return true;
        }

        /// <summary>
        /// Determines whether the position is within range of usable
        /// shoreline water and, if so, traces the local shoreline.
        /// </summary>
        public static ShorelineResult Analyze(
            WaterSurfaceData<SurfaceWater> water,
            TerrainHeightData terrain,
            float3 position,
            float detectionRange)
        {
            ShorelineResult result = default;
            result.IsCoastal = false;
            result.ShorePoints = null;

            // 16-direction ring search around the building.
            const int Directions = 16;
            float2 towardsWater = float2.zero;
            float nearest = float.MaxValue;
            bool anyWater = false;

            for (int i = 0; i < Directions; i++)
            {
                float angle = i * (math.PI * 2f) / Directions;
                float2 dir = new float2(math.cos(angle), math.sin(angle));

                // Walk outwards along this direction, remembering where the
                // water becomes usable.
                for (float dist = 2f; dist <= detectionRange; dist += 2f)
                {
                    float3 probe = new float3(
                        position.x + dir.x * dist,
                        position.y,
                        position.z + dir.y * dist);

                    if (TryGetWaterDepth(water, probe, out float depth)
                        && depth >= SlopeSettings.MinWaterDepth)
                    {
                        anyWater = true;
                        towardsWater += dir;
                        nearest = math.min(nearest, dist);
                        break;
                    }
                }
            }

            if (!anyWater)
                return result;

            result.IsCoastal = true;
            result.NearestWaterDistance = nearest;
            result.TowardsWater = math.normalizesafe(towardsWater);

            result.ShorePoints = TraceShoreline(
                water, terrain, position, result.TowardsWater, detectionRange);

            return result;
        }

        /// <summary>
        /// Finds where terrain meets usable water near the position, then
        /// walks along the coastline (both directions) collecting edge
        /// points. Only smooth, close-by segments are kept, so the promenade
        /// follows the shore instead of zigzagging.
        /// </summary>
        private static float2[] TraceShoreline(
            WaterSurfaceData<SurfaceWater> water,
            TerrainHeightData terrain,
            float3 position,
            float2 towardsWater,
            float detectionRange)
        {
            // Anchor the strip on the true water edge, then nudge inland by
            // half the shore offset + half the width so the terrace strip
            // sits beside the water instead of in it.
            float2 anchor = new float2(position.x, position.z)
                + towardsWater * math.max(2f, detectionRange * 0.5f);
            anchor = FindWaterEdge(water, anchor, towardsWater);

            anchor -= towardsWater
                * (SlopeSettings.ShoreOffset * 0.5f + SlopeSettings.PromenadeWidth * 0.5f);

            // 2) The shoreline runs perpendicular to the towards-water axis.
            float2 along = new float2(-towardsWater.y, towardsWater.x);

            // 3) Walk both ways from the anchor, keeping edge points in
            // shoreline order (negative side reversed, then anchor, then
            // positive side) so the strip never zigzags across itself.
            var negativeSide = new System.Collections.Generic.List<float2>(8);
            var positiveSide = new System.Collections.Generic.List<float2>(8);

            for (int side = -1; side <= 1; side += 2)
            {
                var bucket = side < 0 ? negativeSide : positiveSide;
                float2 last = anchor;

                for (int step = 1; step <= SlopeSettings.MaxShoreSamples / 2; step++)
                {
                    float2 basePoint = anchor
                        + along * (side * step * SlopeSettings.ShoreSampleSpacing);

                    // Nudge the point onto the actual water edge.
                    float2 edge = FindWaterEdge(water, basePoint, towardsWater);

                    // Reject far outliers so the strip never zigzags wildly.
                    if (math.distance(edge, last)
                        > SlopeSettings.ShoreSampleSpacing * 2.5f)
                        break;

                    bucket.Add(edge);
                    last = edge;
                }
            }

            negativeSide.Reverse();

            var points = new System.Collections.Generic.List<float2>(
                negativeSide.Count + 1 + positiveSide.Count);
            points.AddRange(negativeSide);
            points.Add(anchor);
            points.AddRange(positiveSide);

            return points.ToArray();
        }

        /// <summary>
        /// From a point near the shore, walks along the towards-water axis
        /// and returns a position just above the water edge.
        /// </summary>
        private static float2 FindWaterEdge(
            WaterSurfaceData<SurfaceWater> water,
            float2 start,
            float2 towardsWater)
        {
            const float MaxWalk = 12f;

            float2 fallback = start;

            for (float t = 0f; t <= MaxWalk; t += 1.5f)
            {
                float3 probe = new float3(
                    start.x + towardsWater.x * t,
                    0f,
                    start.y + towardsWater.y * t);

                if (TryGetWaterDepth(water, probe, out float depth)
                    && depth >= SlopeSettings.MinWaterDepth)
                {
                    // Sit just above the water line: step back by the shore
                    // offset from the first wet cell.
                    float back = math.max(0f, t - SlopeSettings.ShoreOffset);
                    return start + towardsWater * back;
                }

                fallback = new float2(probe.x, probe.z);
            }

            // No water along this walk (e.g. the anchor ray overshot past the
            // water band on a shallow shore): stay at the far end rather than
            // snapping all the way back to the start on dry land.
            return fallback;
        }
    }
}
