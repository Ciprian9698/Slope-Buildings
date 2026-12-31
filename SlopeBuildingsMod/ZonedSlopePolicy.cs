using Unity.Mathematics;

namespace SlopeBuildings
{
    public enum ZonedSlopeDecision
    {
        Protect,
        InvalidTerrain,
        InvalidGeometry,
    }

    /// <summary>
    /// Automatic growth is never cancelled. Finite terrain/geometry opt out of
    /// lot flattening regardless of steepness or foundation positioning support.
    /// </summary>
    public static class ZonedSlopePolicy
    {
        // ZoneSpawnSystem already includes the prefab placement offset and
        // road-front terrain in spawnY. Raising it to the lot maximum also lifts
        // owned access networks outside LocalConnectData.m_HeightRange.
        public static bool TryReferenceElevation(FootprintAnalysis terrain, float spawnY,
            float placementOffset, bool hasBase, bool standing, out float referenceY)
        {
            referenceY = spawnY;
            if (!IsValidTerrain(terrain) || !hasBase || standing || !math.isfinite(spawnY)
                || !math.isfinite(placementOffset))
                return false;
            // Keep the frontage anchor, even when the back of the lot is higher.
            // Terrain protection remains independent of this placement decision.
            if (!math.isfinite(spawnY - terrain.MinHeight))
                return false;
            return true;
        }

        public static ZonedSlopeDecision Evaluate(
            FootprintAnalysis terrain, float baseElevation, float buildingHeight)
        {
            if (!IsValidTerrain(terrain))
                return ZonedSlopeDecision.InvalidTerrain;

            // A visually difficult foundation must not re-enable mountain cutting.
            // Position planning is separate; only malformed geometry opts out.
            if (!math.isfinite(baseElevation) || !math.isfinite(buildingHeight)
                || buildingHeight <= 0f || !math.isfinite(baseElevation - terrain.MinHeight))
                return ZonedSlopeDecision.InvalidGeometry;

            return ZonedSlopeDecision.Protect;
        }

        private static bool IsValidTerrain(FootprintAnalysis terrain) =>
            terrain.Valid && math.isfinite(terrain.MinHeight) && math.isfinite(terrain.MaxHeight)
            && math.isfinite(terrain.HeightDifference) && terrain.HeightDifference >= 0f
            && terrain.MaxHeight >= terrain.MinHeight
            && math.isfinite(terrain.MaxHeight - terrain.MinHeight);
    }
}
