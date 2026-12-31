using Colossal.Mathematics;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace SlopeBuildings
{
    /// <summary>
    /// Removes only the terrain lot of accepted Slope Buildings instances and
    /// their owned building lots, before TerrainSystem builds its draw lists.
    /// Keeps Building, Transform, prefab data, roads and terrain brushes intact.
    /// </summary>
    public sealed partial class SlopeLotFlattenGuardSystem : GameSystemBase
    {
        private TerrainSystem m_TerrainSystem;
        private EntityQuery m_ProtectedLots;
        private EntityQuery m_ChangedOwnedLots;
        private EntityQuery m_NewProtectedBuildings;
        private float m_NextGuardLogTime;
        private float m_NextProtectionLogTime;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TerrainSystem = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_ProtectedLots = GetEntityQuery(ComponentType.ReadOnly<SlopeBuildingTag>(),
                ComponentType.ReadOnly<Lot>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>());
            m_ChangedOwnedLots = GetEntityQuery(new EntityQueryDesc
            {
                All = new ComponentType[]
                {
                    ComponentType.ReadOnly<Lot>(), ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>(),
                },
                Any = new ComponentType[]
                {
                    ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
                None = new ComponentType[] { ComponentType.ReadOnly<Deleted>() }
            });
            m_NewProtectedBuildings = GetEntityQuery(
                ComponentType.ReadOnly<SlopeBuildingTag>(),
                ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<Created>(),
                ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Deleted>());
            Mod.log.Info("Slope lot guard: instance-only; before TerrainSystem; no prefab changes.");
        }

        protected override void OnUpdate()
        {
            using (NativeArray<Entity> lots = m_ProtectedLots.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < lots.Length; i++)
                    RemoveTerrainLot(lots[i]);

            using (NativeArray<Entity> lots = m_ChangedOwnedLots.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < lots.Length; i++)
                {
                    Entity entity = lots[i];
                    if (!HasProtectedOwner(entity))
                        continue;
                    // Persist the opt-out for owned lots too, including reloads.
                    EntityManager.AddComponent<SlopeBuildingTag>(entity);
                    RemoveTerrainLot(entity);
                }
            }

            // Diagnostic only: confirms protection on a final manual or zoned
            // entity, and reports whether vanilla Lot is still present.
            using (NativeArray<Entity> buildings =
                m_NewProtectedBuildings.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < buildings.Length; i++)
                    LogProtectionState(buildings[i]);
            }
        }

        private bool HasProtectedOwner(Entity entity)
        {
            // Bound traversal so a malformed ownership cycle cannot hang a frame.
            for (int depth = 0; depth < 32 && EntityManager.HasComponent<Owner>(entity); depth++)
            {
                entity = EntityManager.GetComponentData<Owner>(entity).m_Owner;
                if (EntityManager.HasComponent<SlopeBuildingTag>(entity))
                    return true;
            }
            return false;
        }

        private void RemoveTerrainLot(Entity entity)
        {
            Transform transform = EntityManager.GetComponentData<Transform>(entity);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            EntityManager.RemoveComponent<Lot>(entity);
            LogGuardAction(entity, EntityManager.HasComponent<Temp>(entity));

            // TerrainSystem excludes Temp already: no permanent terrain cache
            // can contain this preview, so dragging must not trigger terrain work.
            if (EntityManager.HasComponent<Temp>(entity))
                return;

            // Removal makes the object disappear from m_BuildingsChanged too.
            // Explicitly invalidate its area so a cached lot cannot remain visible.
            if (EntityManager.HasComponent<ObjectGeometryData>(prefab))
            {
                ObjectGeometryData geometry = EntityManager.GetComponentData<ObjectGeometryData>(prefab);
                Bounds2 area = ObjectUtils.CalculateBounds(transform.m_Position, transform.m_Rotation, geometry).xz;
                area = MathUtils.Expand(area, new float2(ObjectUtils.GetTerrainSmoothingWidth(geometry)));
                m_TerrainSystem.OnAreaChanged(area);
            }
        }

        private void LogGuardAction(Entity entity, bool isTemp)
        {
            float now = UnityEngine.Time.unscaledTime;
            if (now < m_NextGuardLogTime)
                return;
            m_NextGuardLogTime = now + 10f;
            Mod.log.Info($"Slope lot guard removed Lot: entity={entity.Index}:{entity.Version}, temp={isTemp}.");
        }

        private void LogProtectionState(Entity entity)
        {
            float now = UnityEngine.Time.unscaledTime;
            if (now < m_NextProtectionLogTime)
                return;
            m_NextProtectionLogTime = now + 10f;
            Mod.log.Info($"Slope protection survived placement: entity={entity.Index}:{entity.Version}, " +
                $"tag=true, lot={EntityManager.HasComponent<Lot>(entity)}.");
        }
    }
}
