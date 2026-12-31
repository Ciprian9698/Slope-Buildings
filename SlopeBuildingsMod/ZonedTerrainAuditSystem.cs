using System.Text;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Colossal.Mathematics;
using Game.Simulation;

namespace SlopeBuildings
{
    /// <summary>
    /// Read-only diagnostic for ONE protected zoned root per session. Runs
    /// after the guard, before TerrainSystem collects its terrain draw inputs.
    /// Reports candidates, not proof that a GPU draw occurred or was suppressed.
    /// </summary>
    public sealed partial class ZonedTerrainAuditSystem : GameSystemBase
    {
        private EntityQuery m_NewProtected;
        private EntityQuery m_Owned;
        private Entity m_Root;
        private bool m_Selected;
        private bool m_DelayedSnapshot;
        private bool m_CompletedSnapshot;
        private float m_FollowupTime;
        private PrefabSystem m_Prefabs;
        private EntityQuery m_SpatialSources;
        private TerrainSystem m_Terrain;
        private FootprintAnalysis m_BeforeTerrain;
        private bool m_PostPending;
        private string m_Stage;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_SpatialSources = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabRef>() },
                Any = new[] { ComponentType.ReadOnly<Lot>(), ComponentType.ReadOnly<Pillar>(),
                    ComponentType.ReadOnly<AssetStamp>(), ComponentType.ReadOnly<Game.Areas.Terrain>(),
                    ComponentType.ReadOnly<Game.Areas.Clip>(), ComponentType.ReadOnly<Game.Net.EdgeGeometry>(),
                    ComponentType.ReadOnly<Game.Net.NodeGeometry>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            m_NewProtected = GetEntityQuery(ComponentType.ReadOnly<Created>(),
                ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<UnderConstruction>(),
                ComponentType.ReadOnly<SlopeBuildingTag>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Owner>(), ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Deleted>());
            m_Owned = GetEntityQuery(ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Deleted>());
            Mod.log.Info("Slope zoning audit: waiting for one protected zoned building; " +
                "read-only, after guard/before TerrainSystem, maximum three snapshots.");
        }

        protected override void OnUpdate()
        {
            if (!m_Selected)
            {
                using (NativeArray<Entity> roots = m_NewProtected.ToEntityArray(Allocator.Temp))
                    for (int i = 0; i < roots.Length; i++)
                    {
                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(roots[i]).m_Prefab;
                        if (!EntityManager.HasComponent<SpawnableBuildingData>(prefab))
                            continue;
                        m_Root = roots[i];
                        m_Selected = true;
                        m_FollowupTime = UnityEngine.Time.unscaledTime + 10f;
                        Snapshot("spawned->protected->after-guard");
                        break;
                    }
                return;
            }

            if (m_CompletedSnapshot || !EntityManager.Exists(m_Root)
                || EntityManager.HasComponent<Deleted>(m_Root))
                return;
            if (!EntityManager.HasComponent<UnderConstruction>(m_Root))
            {
                Snapshot("construction-completed->after-guard");
                m_CompletedSnapshot = true;
            }
            else if (!m_DelayedSnapshot && UnityEngine.Time.unscaledTime >= m_FollowupTime)
            {
                Snapshot("construction+10s->after-guard");
                m_DelayedSnapshot = true;
            }
        }

        private void Snapshot(string stage)
        {
            if (!EntityManager.Exists(m_Root) || !EntityManager.HasComponent<PrefabRef>(m_Root)
                || !EntityManager.HasComponent<Game.Objects.Transform>(m_Root)) return;
            int owned = 0, surfaces = 0, heightCandidates = 0, clips = 0;
            var details = new StringBuilder();
            Inspect(m_Root, ref surfaces, ref heightCandidates, ref clips, details);
            using (NativeArray<Entity> entities = m_Owned.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++)
                    if (BelongsToRoot(entities[i]))
                    {
                        owned++;
                        Inspect(entities[i], ref surfaces, ref heightCandidates, ref clips, details);
                    }
            Mod.log.Info($"Slope zoning audit: root={m_Root.Index}:{m_Root.Version}, {stage}; " +
                $"frame={UnityEngine.Time.frameCount}, phase=ModificationEnd/beforeTerrain, " +
                $"Y={EntityManager.GetComponentData<Game.Objects.Transform>(m_Root).m_Position.y:F2}, " +
                $"tag={EntityManager.HasComponent<SlopeBuildingTag>(m_Root)}, " +
                $"rootLot={EntityManager.HasComponent<Lot>(m_Root)}, owned={owned}, " +
                $"surfaces={surfaces}, remainingHeightCandidates={heightCandidates}, clips={clips}; " +
                $"candidates(first 6)={details}. These are ECS inputs, not GPU verification.");
            SpatialSnapshot();
            AccessSnapshot();
            m_BeforeTerrain = SampleRoot();
            m_PostPending = true;
            m_Stage = stage;
        }

        private FootprintAnalysis SampleRoot()
        {
            if (!EntityManager.Exists(m_Root) || !EntityManager.HasComponent<Game.Objects.Transform>(m_Root)
                || !EntityManager.HasComponent<PrefabRef>(m_Root)) return default;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(m_Root).m_Prefab;
            if (!EntityManager.HasComponent<BuildingData>(prefab)) return default;
            var transform = EntityManager.GetComponentData<Game.Objects.Transform>(m_Root);
            return MountainTerrainAnalyzer.Analyze(m_Terrain.GetHeightData(true), transform.m_Position,
                transform.m_Rotation, new float2(EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize) * 8f,
                SlopeSettings.FootprintMargin, SlopeSettings.TerrainSampleGrid);
        }

        private void AccessSnapshot()
        {
            if (!EntityManager.HasComponent<Building>(m_Root)) return;
            Entity road = EntityManager.GetComponentData<Building>(m_Root).m_RoadEdge;
            bool hasRoadCurve = EntityManager.HasComponent<Game.Net.Curve>(road);
            var details = new StringBuilder();
            int localNodes = 0, linkedNodes = 0, heightMisses = 0;
            int spawnPoints = 0, linkedSpawnPoints = 0, printed = 0;
            using (var entities = m_Owned.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity entity = entities[i];
                    if (!BelongsToRoot(entity)) continue;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    if (EntityManager.HasComponent<Game.Objects.SpawnLocation>(entity))
                    {
                        var spawn = EntityManager.GetComponentData<Game.Objects.SpawnLocation>(entity);
                        spawnPoints++;
                        if (spawn.m_ConnectedLane1 != Entity.Null || spawn.m_ConnectedLane2 != Entity.Null)
                            linkedSpawnPoints++;
                    }
                    if (!EntityManager.HasComponent<Game.Net.LocalConnect>(entity)
                        || !EntityManager.HasComponent<Game.Net.Node>(entity)
                        || !EntityManager.HasComponent<LocalConnectData>(prefab)) continue;
                    localNodes++;
                    bool linked = false;
                    if (EntityManager.HasBuffer<Game.Net.ConnectedNode>(road))
                    {
                        var nodes = EntityManager.GetBuffer<Game.Net.ConnectedNode>(road);
                        for (int n = 0; n < nodes.Length; n++)
                            linked |= nodes[n].m_Node == entity;
                    }
                    if (linked) linkedNodes++;
                    if (!hasRoadCurve) continue;
                    var position = EntityManager.GetComponentData<Game.Net.Node>(entity).m_Position;
                    var curve = EntityManager.GetComponentData<Game.Net.Curve>(road).m_Bezier;
                    float horizontal = MathUtils.Distance(curve.xz, position.xz, out float t);
                    float dy = MathUtils.Position(curve, t).y - position.y;
                    var range = EntityManager.GetComponentData<LocalConnectData>(prefab).m_HeightRange;
                    bool heightOK = MathUtils.Intersect(range, dy);
                    if (!heightOK) heightMisses++;
                    if (printed++ < 6)
                        details.Append($" node={entity.Index}:{entity.Version}/{m_Prefabs.GetPrefabName(prefab)}" +
                            $" y={position.y:F2} roadMinusNodeY={dy:F2} allowed=[{range.min:F2},{range.max:F2}]" +
                            $" horizontalToCenter={horizontal:F2} heightOK={heightOK} linkedToFrontRoad={linked};");
                }
            Mod.log.Info($"Slope access audit: root={m_Root.Index}:{m_Root.Version}, " +
                $"frame={UnityEngine.Time.frameCount}, phase=ModificationEnd/afterAccess, " +
                $"road={road.Index}:{road.Version}, roadCurve={hasRoadCurve}, " +
                $"localNodes={localNodes}, linkedToFrontRoad={linkedNodes}, heightMisses={heightMisses}, " +
                $"spawnPointsWithLane={linkedSpawnPoints}/{spawnPoints};{details} " +
                "Front-road candidates only; a lane reference alone does not prove full path connectivity.");
        }

        internal void AfterTerrain()
        {
            if (!m_PostPending) return;
            m_PostPending = false;
            // Called after TerrainRenderSystem submits the heightmap writes.
            // Waiting an older request can enqueue the current one via
            // UpdateGPUReadback(m_UpdateOutOfDate); SampleRoot waits that too.
            // This occurs at most three times, never on every rendered frame.
            m_Terrain.GetHeightData(true);
            FootprintAnalysis after = SampleRoot();
            float maxDelta = 0f;
            bool valid = m_BeforeTerrain.Valid && after.Valid && m_BeforeTerrain.SampleCount == after.SampleCount;
            if (valid)
                for (int i = 0; i < after.SampleCount; i++)
                    maxDelta = math.max(maxDelta, math.abs(after.Samples[i] - m_BeforeTerrain.Samples[i]));
            Mod.log.Info($"Slope terrain readback: root={m_Root.Index}:{m_Root.Version}, {m_Stage}, " +
                $"frame={UnityEngine.Time.frameCount}, phase=PreCulling/afterTerrainRender; valid={valid}, " +
                $"before={m_BeforeTerrain.MinHeight:F2}..{m_BeforeTerrain.MaxHeight:F2}, " +
                $"after={after.MinHeight:F2}..{after.MaxHeight:F2}, maxSampleDelta={maxDelta:F3} m. " +
                "Base-LOD footprint samples after submission; zero delta does not verify finer LODs or surrounding terrain.");
        }

        private void SpatialSnapshot()
        {
            var transform = EntityManager.GetComponentData<Game.Objects.Transform>(m_Root);
            Entity rootPrefab = EntityManager.GetComponentData<PrefabRef>(m_Root).m_Prefab;
            if (!EntityManager.HasComponent<ObjectGeometryData>(rootPrefab)) return;
            Bounds2 rootBounds = ObjectUtils.CalculateBounds(transform.m_Position, transform.m_Rotation,
                EntityManager.GetComponentData<ObjectGeometryData>(rootPrefab)).xz;
            // Include smoothing and neighbors: spatial proximity is NOT ownership
            // and is never used to authorize suppression.
            rootBounds = MathUtils.Expand(rootBounds, new float2(32f));
            int count = 0;
            var output = new StringBuilder();
            using (var sources = m_SpatialSources.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < sources.Length; i++)
                {
                    Entity entity = sources[i];
                    if (!EntityManager.Exists(entity)) continue;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    Bounds2 bounds;
                    if (EntityManager.HasComponent<Game.Net.EdgeGeometry>(entity))
                        bounds = EntityManager.GetComponentData<Game.Net.EdgeGeometry>(entity).m_Bounds.xz;
                    else if (EntityManager.HasComponent<Game.Net.NodeGeometry>(entity))
                        bounds = EntityManager.GetComponentData<Game.Net.NodeGeometry>(entity).m_Bounds.xz;
                    else if (EntityManager.HasComponent<Game.Areas.Geometry>(entity))
                        bounds = EntityManager.GetComponentData<Game.Areas.Geometry>(entity).m_Bounds.xz;
                    else if (EntityManager.HasComponent<Game.Objects.Transform>(entity)
                        && EntityManager.HasComponent<ObjectGeometryData>(prefab))
                    {
                        var t = EntityManager.GetComponentData<Game.Objects.Transform>(entity);
                        bounds = ObjectUtils.CalculateBounds(t.m_Position, t.m_Rotation,
                            EntityManager.GetComponentData<ObjectGeometryData>(prefab)).xz;
                    }
                    else continue;
                    if (math.any(bounds.max < rootBounds.min) || math.any(bounds.min > rootBounds.max)) continue;
                    int surfaces = 0, heights = 0, clips = 0;
                    var detail = new StringBuilder();
                    Inspect(entity, ref surfaces, ref heights, ref clips, detail);
                    if (heights + clips == 0) continue;
                    count++;
                    if (count <= 8)
                        output.Append($"{detail} protected={EntityManager.HasComponent<SlopeBuildingTag>(entity)} " +
                            $"ownedByRoot={BelongsToRoot(entity)}, bounds={bounds.min}/{bounds.max}; ");
                }
            Mod.log.Info($"Slope spatial audit: root={m_Root.Index}:{m_Root.Version}, " +
                $"frame={UnityEngine.Time.frameCount}, beforeTerrain; nearbyCandidates={count}, " +
                $"first8={output}. Includes unrelated neighbors; no suppression performed.");
        }

        private bool BelongsToRoot(Entity entity)
        {
            for (int depth = 0; depth < 32 && EntityManager.HasComponent<Owner>(entity); depth++)
            {
                entity = EntityManager.GetComponentData<Owner>(entity).m_Owner;
                if (entity == m_Root)
                    return true;
            }
            return false;
        }

        private void Inspect(Entity entity, ref int surfaces, ref int heights, ref int clips,
            StringBuilder details)
        {
            if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<PrefabRef>(entity)) return;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            string sources = "";
            if (EntityManager.HasComponent<Game.Areas.Surface>(entity))
                surfaces++;
            // Mirrors TerrainSystem.m_BuildingGroup, not just Building/Lot.
            if (EntityManager.HasComponent<Game.Objects.Object>(entity)
                && (EntityManager.HasComponent<Lot>(entity)
                    || EntityManager.HasComponent<Pillar>(entity)
                    || EntityManager.HasComponent<AssetStamp>(entity)))
                sources += "Object(Lot/Pillar/AssetStamp) ";
            bool clip = EntityManager.HasComponent<Game.Areas.Clip>(entity);
            if (clip)
                clips++;
            // CullAreasJob skips Clip chunks and requires TerrainAreaData.
            if (!clip && EntityManager.HasComponent<Game.Areas.Terrain>(entity)
                && EntityManager.HasComponent<TerrainAreaData>(prefab))
                sources += "TerrainArea ";
            bool net = (EntityManager.HasComponent<Game.Net.Composition>(entity)
                    && EntityManager.HasComponent<Game.Net.EdgeGeometry>(entity))
                || (EntityManager.HasComponent<Game.Net.Orphan>(entity)
                    && EntityManager.HasComponent<Game.Net.NodeGeometry>(entity));
            if (net && EntityManager.HasComponent<NetGeometryData>(prefab))
            {
                Game.Net.GeometryFlags flags = EntityManager.GetComponentData<NetGeometryData>(prefab).m_Flags;
                if ((flags & Game.Net.GeometryFlags.FlattenTerrain) != 0)
                    sources += "FlattenNet ";
                if ((flags & Game.Net.GeometryFlags.ClipTerrain) != 0)
                {
                    clips++;
                    clip = true;
                }
            }
            if (sources.Length != 0)
                heights++;
            if ((sources.Length != 0 || clip) && heights + clips <= 6)
                details.Append($"[{entity.Index}:{entity.Version} {m_Prefabs.GetPrefabName(prefab)} " +
                    $"{sources}clip={clip}]");
        }
    }
}
