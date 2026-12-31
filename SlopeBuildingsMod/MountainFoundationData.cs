using Colossal.Serialization.Entities;
using Unity.Entities;
using Unity.Mathematics;

namespace SlopeBuildings
{
    /// <summary>
    /// Persistent terrain-lot opt-out. Added to accepted manual previews,
    /// eligible new zoned buildings and their owned lots. Manual previews
    /// survive new-object application; zoning creates permanent entities directly.
    /// </summary>
    public struct SlopeBuildingTag : IComponentData, IEmptySerializable
    {
    }

    /// <summary>
    /// Tag added to buildings for which a coastal promenade has been created.
    /// Prevents repeated promenade regeneration at the same spot.
    /// </summary>
    public struct PromenadeSiteTag : IComponentData
    {
    }

    /// <summary>
    /// Foundation/support information computed while a mountain building was
    /// placed. Exposes the terrain heights around the footprint, the chosen
    /// base elevation, the required support depth on the downhill side and
    /// the uphill/downhill direction, so a future stone-foundation asset or
    /// procedural visual can be attached without recomputing anything.
    /// </summary>
    public struct MountainFoundationData : IComponentData
    {
        /// <summary>Lowest terrain sample under the footprint (metres).</summary>
        public float TerrainMinHeight;

        /// <summary>Highest terrain sample under the footprint (metres).</summary>
        public float TerrainMaxHeight;

        /// <summary>
        /// Actual upright building base elevation, as chosen by the object tool.
        /// </summary>
        public float BaseElevation;

        /// <summary>
        /// Maximum minus minimum terrain sample across the footprint.
        /// </summary>
        public float HeightDifference;

        /// <summary>
        /// Depth of visible foundation needed on the downhill side
        /// (metres): how far the lowest terrain sits below the base.
        /// </summary>
        public float RequiredSupportDepth;

        /// <summary>
        /// Horizontal unit direction (x,z) that points uphill under the
        /// footprint. Downhill is the negative of this vector.
        /// </summary>
        public float2 UphillDirection;

        /// <summary>
        /// Height difference divided by the horizontal span that produced it
        /// (dimensionless; 0.5 means "half a metre rise per metre").
        /// </summary>
        public float SlopeRatio;
    }
}
