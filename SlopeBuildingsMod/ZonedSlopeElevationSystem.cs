using Game;
using Game.Common;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace SlopeBuildings
{
    /// <summary>
    /// Records terrain before zoned generation. The legacy system name is kept,
    /// but elevation is anchored at vanilla's road-front spawn position.
    /// No root or owned definition is translated.
    /// </summary>
    public sealed partial class ZonedSlopeElevationSystem : GameSystemBase
    {
        private EntityQuery m_Definitions;
        private ZonedSlopeProtectionSystem m_Protection;
        private TerrainSystem m_Terrain;
        private bool m_Logged;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Protection = World.GetOrCreateSystemManaged<ZonedSlopeProtectionSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            // Deleted marks disposable ZoneSpawn definitions, not cancellation.
            m_Definitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.ReadOnly<ObjectDefinition>(), ComponentType.ReadOnly<Updated>(),
                ComponentType.Exclude<OwnerDefinition>());
        }

        protected override void OnUpdate()
        {
            m_Protection.ResetPlans();
            if (m_Definitions.IsEmptyIgnoreFilter) return;
            var heights = m_Terrain.GetHeightData(true);
            using (var roots = m_Definitions.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < roots.Length; i++)
                {
                    var creation = EntityManager.GetComponentData<CreationDefinition>(roots[i]);
                    const CreationFlags flags = CreationFlags.Permanent | CreationFlags.Construction;
                    if ((creation.m_Flags & flags) != flags || creation.m_Original != Entity.Null
                        || creation.m_Owner != Entity.Null || creation.m_Attached != Entity.Null)
                        continue;
                    var definition = EntityManager.GetComponentData<ObjectDefinition>(roots[i]);
                    if (!m_Protection.PlanElevation(creation.m_Prefab, definition, heights, out float y))
                        continue;
                    if (!m_Logged)
                    {
                        Mod.log.Info($"Slope zoning frontage: definition={roots[i].Index}:{roots[i].Version}, " +
                            $"prefab={creation.m_Prefab.Index}:{creation.m_Prefab.Version}, " +
                            $"spawnY={definition.m_Position.y:F2}, referenceY={y:F2}; " +
                            "root/owned definitions unchanged before generation; no terrain-max lift.");
                        m_Logged = true;
                    }
                }
            }
        }
    }
}
