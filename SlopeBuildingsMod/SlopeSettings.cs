namespace SlopeBuildings
{
    /// <summary>
    /// Centralized tuning values for the Slope Buildings mod.
    /// All distances are in metres, heights in metres.
    /// </summary>
    public static class SlopeSettings
    {
        // ------------------------------------------------------------------
        // MOUNTAIN PLACEMENT
        // ------------------------------------------------------------------

        /// <summary>
        /// Approximate vertical distance between two neighbouring contour
        /// lines on the CS2 terrain. The game does not expose its contour
        /// interval through the public API, so this is a documented
        /// approximation: 3 metres per contour interval.
        /// </summary>
        public const float ContourIntervalMeters = 3.0f;

        /// <summary>Maximum prepared footprint gradient (rise/run), not a placement rejection threshold.</summary>
        public const float MaximumPreparedGrade = 0.15f;

        /// <summary>
        /// Number of terrain samples per footprint edge (grid resolution).
        /// 3 means a 3x3 grid = 9 samples: centre, corners and edge midpoints.
        /// </summary>
        public const int TerrainSampleGrid = 3;

        /// <summary>
        /// Extra metres added around the prefab footprint when sampling
        /// terrain, so the ground just outside the walls is considered too.
        /// </summary>
        public const float FootprintMargin = 2.0f;

        /// <summary>
        /// Minimum footprint area (m^2). Smaller "buildings" (props, signs)
        /// are ignored by the mountain logic.
        /// </summary>
        public const float MinFootprintArea = 16.0f;

        // ------------------------------------------------------------------
        // COASTAL PROMENADE
        // ------------------------------------------------------------------

        /// <summary>
        /// A building counts as "coastal" when usable shoreline water is
        /// within this distance (metres) of the building centre.
        /// </summary>
        public const float ShoreDetectionRange = 12.0f;

        /// <summary>
        /// Width of the generated promenade terrace (metres).
        /// </summary>
        public const float PromenadeWidth = 6.0f;

        /// <summary>
        /// Gap kept between the water's edge and the inner promenade edge
        /// (metres). The promenade runs roughly parallel to the shoreline.
        /// </summary>
        public const float ShoreOffset = 3.0f;

        /// <summary>
        /// Spacing between shoreline sample points while tracing the coast
        /// (metres).
        /// </summary>
        public const float ShoreSampleSpacing = 6.0f;

        /// <summary>
        /// Maximum number of shoreline samples used to build one promenade.
        /// </summary>
        public const int MaxShoreSamples = 8;

        /// <summary>
        /// Maximum terrain rise the local infill is allowed to create under
        /// the promenade (metres). Deeper gaps are skipped, never bridged.
        /// </summary>
        public const float MaxAutofillHeight = 2.5f;

        /// <summary>
        /// Maximum brush footprint used for one infill patch (metres).
        /// Caps how wide a single terrain modification may be.
        /// </summary>
        public const float MaxAutofillWidth = 30.0f;

        /// <summary>
        /// Blend distance added around the infill brush so filled terrain
        /// fades into the natural coastline instead of forming a cliff.
        /// </summary>
        public const float TerrainBlendDistance = 8.0f;

        /// <summary>
        /// How many brush applications are used to converge one infill patch
        /// (spread over frames). Disassembly of TerrainSystem.ApplyToTerrain
        /// shows the engine internally caps the per-call height change at
        /// ~0.2 m for the Level brush (clamp(unscaledDeltaTime,0.05,1.0) *
        /// 0.002 * GetTerrainAdjustmentSpeed(Level)=2000), regardless of the
        /// Brush.m_Strength we pass. The fill target itself is hard-capped at
        /// MaxAutofillHeight = 2.5 m, so 20 steps (~4 m of movement capacity)
        /// is the strict safety limit needed to converge any legal patch;
        /// deeper segments are REJECTED before any brush is applied.
        /// </summary>
        public const int AutofillSteps = 20;

        /// <summary>
        /// Convergence gate (metres). A patch is considered finished once the
        /// remaining terrain deficit drops below this value. This is NOT a
        /// strength multiplier: the engine fixes the per-call movement at
        /// ~0.2 m, so this only decides when to stop calling ApplyBrush.
        /// </summary>
        public const float PerStepFillMeters = 0.2f;

        /// <summary>
        /// Minimum depth of water (metres) for a terrain cell to count as
        /// "usable shoreline water" (filters out puddles/wet sand).
        /// </summary>
        public const float MinWaterDepth = 0.15f;

        /// <summary>
        /// Minimum total promenade length (metres); shorter plans are
        /// discarded as "ridiculous tiny fragments".
        /// </summary>
        public const float MinPromenadeLength = 8.0f;

        /// <summary>
        /// Minimum clearance above the water surface kept for the promenade
        /// deck (metres).
        /// </summary>
        public const float MinDeckAboveWater = 0.4f;
    }
}

