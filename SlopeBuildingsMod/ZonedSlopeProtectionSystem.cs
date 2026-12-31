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
using ZoneAreaType = Game.Zones.AreaType;

namespace SlopeBuildings
{
    /// <summary>
    /// ZoneSpawnSystem emits Permanent | Construction definitions, consumed by
    /// GenerateObjectsSystem at Modification1. ModificationBarrier1 creates the
    /// final entity with Created, Building, Lot and UnderConstruction, without
    /// Temp. Run before the lot guard and TerrainSystem at ModificationEnd.
    /// </summary>
    public sealed partial class ZonedSlopeProtectionSystem : GameSystemBase
    {
        private TerrainSystem m_TerrainSystem;
        private PrefabSystem m_PrefabSystem;
        private EntityQuery m_NewBuildings;
        private int m_ProtectedCount;
        private int m_VanillaCount;
        private float m_NextLogTime;
        private string m_LastDecision;
        private readonly System.Collections.Generic.Dictionary<OwnerDefinition, MountainFoundationData> m_Plans =
            new System.Collections.Generic.Dictionary<OwnerDefinition, MountainFoundationData>();

        internal void ResetPlans() => m_Plans.Clear();

        internal bool PlanElevation(Entity prefab, ObjectDefinition definition, TerrainHeightData heights,
            out float referenceY)
        {
            referenceY = definition.m_Position.y;
            if (!TryGetZonedFootprint(prefab, out float2 footprint, out float height))
                return false;
            ObjectGeometryData geometry = EntityManager.GetComponentData<ObjectGeometryData>(prefab);
            // Zone spawning uses upright yaw. Do not reinterpret unusual prefabs.
            if (math.distance(math.mul(definition.m_Rotation, math.up()), math.up()) > 0.001f)
                return false;
            float offset = EntityManager.HasComponent<PlaceableObjectData>(prefab)
                ? EntityManager.GetComponentData<PlaceableObjectData>(prefab).m_PlacementOffset.y : 0f;
            var analysis = MountainTerrainAnalyzer.Analyze(heights, definition.m_Position,
                definition.m_Rotation, footprint, SlopeSettings.FootprintMargin, SlopeSettings.TerrainSampleGrid);
            // Preserve vanilla height-limit rejection: do not undo a deliberately
            // lowered spawn due to zoning's maximum permitted roof height.
            var front = BuildingUtils.CalculateFrontPosition(
                new Transform(definition.m_Position, definition.m_Rotation),
                EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize.y);
            if (!MountainTerrainAnalyzer.TryGetTerrainHeight(heights, front, out float frontHeight)
                || definition.m_Position.y < frontHeight + offset - 0.1f)
                return false;
            if (!ZonedSlopePolicy.TryReferenceElevation(analysis, definition.m_Position.y, offset,
                (geometry.m_Flags & GeometryFlags.HasBase) != 0,
                (geometry.m_Flags & GeometryFlags.Standing) != 0, out referenceY)
                || ZonedSlopePolicy.Evaluate(analysis, referenceY, height) != ZonedSlopeDecision.Protect)
                return false;
            var position = definition.m_Position;
            position.y = referenceY;
            m_Plans[new OwnerDefinition { m_Prefab = prefab, m_Position = position,
                m_Rotation = definition.m_Rotation }] = new MountainFoundationData
            {
                TerrainMinHeight = analysis.MinHeight, TerrainMaxHeight = analysis.MaxHeight,
                BaseElevation = referenceY, HeightDifference = analysis.HeightDifference,
                RequiredSupportDepth = math.max(0f, referenceY - analysis.MinHeight),
                UphillDirection = analysis.UphillDirection, SlopeRatio = analysis.SlopeRatio,
            };
            return true;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TerrainSystem = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_NewBuildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new ComponentType[]
                {
                    ComponentType.ReadOnly<Created>(),
                    ComponentType.ReadOnly<Building>(),
                    ComponentType.ReadOnly<Lot>(),
                    ComponentType.ReadOnly<UnderConstruction>(),
                    ComponentType.ReadOnly<Transform>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                },
                None = new ComponentType[]
                {
                    ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<Attached>(),
                    ComponentType.ReadOnly<SlopeBuildingTag>(),
                }
            });
            Mod.log.Info("Slope zoning: new permanent R/C/I construction; no height-difference limit; " +
                "terrain protection independent of elevation plan; before lot guard and TerrainSystem.");
        }

        protected override void OnUpdate()
        {
            if (!m_NewBuildings.IsEmptyIgnoreFilter)
            {
                // Read the latest terrain, before this batch's lots have ever
                // reached TerrainSystem. No tool or preview state is required.
                TerrainHeightData heights = m_TerrainSystem.GetHeightData(true);
                using (NativeArray<Entity> buildings = m_NewBuildings.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < buildings.Length; i++)
                    {
                        Entity entity = buildings[i];
                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                        if (!TryGetZonedFootprint(prefab, out float2 footprint, out float buildingHeight))
                            continue;

                        Transform transform = EntityManager.GetComponentData<Transform>(entity);
                        FootprintAnalysis analysis = MountainTerrainAnalyzer.Analyze(
                            heights, transform.m_Position, transform.m_Rotation, footprint,
                            SlopeSettings.FootprintMargin, SlopeSettings.TerrainSampleGrid);
                        ZonedSlopeDecision decision = ZonedSlopePolicy.Evaluate(
                            analysis, transform.m_Position.y, buildingHeight);
                        var key = new OwnerDefinition { m_Prefab = prefab,
                            m_Position = transform.m_Position, m_Rotation = transform.m_Rotation };
                        bool planned = m_Plans.TryGetValue(key, out MountainFoundationData plannedFoundation);
                        if (planned)
                            decision = ZonedSlopeDecision.Protect;
                        if (decision == ZonedSlopeDecision.Protect)
                        {
                            // No matching elevation plan (e.g. Standing/no HasBase or
                            // zoning's roof-height constraint) must NOT restore Lot
                            // flattening. Retain that transform and protect its terrain.
                            if (!planned)
                                plannedFoundation = new MountainFoundationData
                                {
                                    TerrainMinHeight = analysis.MinHeight,
                                    TerrainMaxHeight = analysis.MaxHeight,
                                    BaseElevation = transform.m_Position.y,
                                    HeightDifference = analysis.HeightDifference,
                                    RequiredSupportDepth = math.max(0f, transform.m_Position.y - analysis.MinHeight),
                                    UphillDirection = analysis.UphillDirection,
                                    SlopeRatio = analysis.SlopeRatio,
                                };
                            EntityManager.AddComponent<SlopeBuildingTag>(entity);
                            EntityManager.AddComponentData(entity, plannedFoundation);
                            m_ProtectedCount++;
                        }
                        else
                        {
                            // Invalid terrain/geometry only; never a steepness fallback.
                            m_VanillaCount++;
                        }

                        m_LastDecision = $"{m_PrefabSystem.GetPrefabName(prefab)} " +
                            $"entity={entity.Index}:{entity.Version}, decision={decision}, " +
                            $"elevationPlanned={planned}, " +
                            $"difference={analysis.HeightDifference:F2} m, " +
                            $"lot={footprint.x:F0}x{footprint.y:F0} m, " +
                            $"terrainMin/Max={analysis.MinHeight:F2}/{analysis.MaxHeight:F2}, " +
                            $"base={transform.m_Position.y:F2}, positionXZ={transform.m_Position.x:F1}/{transform.m_Position.z:F1}, " +
                            $"rootLotBeforeGuard={EntityManager.HasComponent<Lot>(entity)}";
                    }
                }
            }

            float now = UnityEngine.Time.unscaledTime;
            if (m_ProtectedCount + m_VanillaCount == 0 || now < m_NextLogTime)
                return;
            Mod.log.Info($"Slope zoning: protected={m_ProtectedCount}, vanilla={m_VanillaCount}; " +
                $"last={m_LastDecision}.");
            m_ProtectedCount = m_VanillaCount = 0;
            m_NextLogTime = now + 10f;
        }

        private bool TryGetZonedFootprint(Entity prefab, out float2 footprint, out float buildingHeight)
        {
            footprint = float2.zero;
            buildingHeight = 0f;
            if (!EntityManager.HasComponent<SpawnableBuildingData>(prefab)
                || !EntityManager.HasComponent<BuildingData>(prefab)
                || !EntityManager.HasComponent<ObjectGeometryData>(prefab)
                || EntityManager.HasComponent<SignatureBuildingData>(prefab)
                || EntityManager.HasComponent<BuildingExtensionData>(prefab))
                return false;

            Entity zone = EntityManager.GetComponentData<SpawnableBuildingData>(prefab).m_ZonePrefab;
            if (!EntityManager.HasComponent<ZoneData>(zone))
                return false;
            ZoneAreaType area = EntityManager.GetComponentData<ZoneData>(zone).m_AreaType;
            if (area != ZoneAreaType.Residential && area != ZoneAreaType.Commercial
                && area != ZoneAreaType.Industrial)
                return false;

            if (EntityManager.HasComponent<PlaceableObjectData>(prefab))
            {
                PlacementFlags flags = EntityManager.GetComponentData<PlaceableObjectData>(prefab).m_Flags;
                if ((flags & (PlacementFlags.Shoreline | PlacementFlags.Floating
                    | PlacementFlags.Hovering | PlacementFlags.Underwater | PlacementFlags.Attached)) != 0)
                    return false;
            }

            // As in TerrainSystem, each zone cell spans 8 m. Use the whole lot,
            // not the smaller visible mesh. Preserve the vanilla transform.
            footprint = new float2(EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize) * 8f;
            buildingHeight = EntityManager.GetComponentData<ObjectGeometryData>(prefab).m_Size.y;
            return math.all(footprint > 0f)
                && footprint.x * footprint.y >= SlopeSettings.MinFootprintArea;
        }
    }
}
