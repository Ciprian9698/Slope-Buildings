using Game;

namespace SlopeBuildings
{
    /// <summary>Services at most three readbacks, after TerrainRenderSystem in PreCulling.</summary>
    public sealed partial class ZonedTerrainPostAuditSystem : GameSystemBase
    {
        private ZonedTerrainAuditSystem m_Audit;
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Audit = World.GetOrCreateSystemManaged<ZonedTerrainAuditSystem>();
        }
        protected override void OnUpdate() => m_Audit.AfterTerrain();
    }
}
