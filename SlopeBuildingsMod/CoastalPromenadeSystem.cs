using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace SlopeBuildings
{
    /// <summary>
    /// Creates a coastal promenade terrace for newly placed buildings that
    /// sit close to a usable shoreline.
    ///
    /// Behaviour:
    /// - Detection: usable water (depth &gt; MinWaterDepth) within
    ///   ShoreDetectionRange of the building, sampled on a 16-direction ring.
    /// - Shape: the promenade follows the traced shoreline points instead of
    ///   a world-axis rectangle, keeping ShoreOffset from the water edge.
    /// - Terrain autofill: small Level-brush patches (vanilla ApplyBrush
    ///   path) raise the ground under the promenade only; strips needing
    ///   more than MaxAutofillHeight of fill are skipped entirely.
    /// - The player connects the promenade to the road network manually;
    ///   this system NEVER generates road connections.
    /// - Only NEW buildings (Game.Common.Created) are processed; existing
    ///   buildings are never scanned, repositioned or re-terraformed.
    /// </summary>
    public sealed partial class CoastalPromenadeSystem : GameSystemBase
    {
        private TerrainSystem m_TerrainSystem;
        private WaterSystem m_WaterSystem;
        private PromenadeTerrainFill m_TerrainFill;

        private EntityQuery m_NewBuildingQuery;

        // Active fill job (one promenade at a time keeps work conservative).
        private PromenadeTerrainFill.FillPatch[] m_ActivePatches;
        private float m_ActiveLength;
        private float m_ActiveShoreDist;
        private float m_PlannedFill;
        private int m_StepsDone;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_TerrainSystem = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_WaterSystem = World.GetOrCreateSystemManaged<WaterSystem>();
            m_TerrainFill = new PromenadeTerrainFill();
            m_TerrainFill.Initialize(World);

            m_NewBuildingQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new ComponentType[]
                {
                    ComponentType.ReadOnly<Created>(),
                    ComponentType.ReadOnly<SlopeBuildingTag>(),
                    ComponentType.ReadOnly<Building>(),
                    ComponentType.ReadOnly<Game.Objects.Transform>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                },
                None = new ComponentType[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<PromenadeSiteTag>(),
                }
            });

            Mod.log.Info(
                "Coastal Promenade system created. " +
                $"Shore range: {SlopeSettings.ShoreDetectionRange}m, " +
                $"width: {SlopeSettings.PromenadeWidth}m, " +
                $"max autofill: {SlopeSettings.MaxAutofillHeight}m.");
        }

        protected override void OnUpdate()
        {
            // 1) Continue any in-flight terrain convergence first.
            if (m_ActivePatches != null)
            {
                bool stillWorking =
                    m_TerrainFill.ApplyStep(m_ActivePatches)
                    && ++m_StepsDone < SlopeSettings.AutofillSteps;

                if (!stillWorking)
                {
                    float moved;
                    float stillMissing =
                        m_TerrainFill.VerifyStep(m_ActivePatches, out moved);

                    // "Promenade created" is ONLY logged after a visible,
                    // effective terrain operation: measured rise > 2cm.
                    if (moved > 0.02f)
                    {
                        float eff = stillMissing > 0f
                            ? 1f - stillMissing
                                / math.max(m_PlannedFill, 0.01f)
                            : 1f;

                        Mod.log.Info(
                            "Promenade created: " +
                            $"length {m_ActiveLength:F1}m, measured fill " +
                            $"{moved:F2}m (planned {m_PlannedFill:F2}m, " +
                            $"effectiveness {eff:P0}), " +
                            $"shore distance {m_ActiveShoreDist:F1}m.");
                    }
                    else
                    {
                        Mod.log.Warn(
                            "Promenade terrain fill had no visible effect: " +
                            $"length {m_ActiveLength:F1}m, still missing " +
                            $"{stillMissing:F2}m after {m_StepsDone} steps. " +
                            "See 'Promenade fill sample' lines above for " +
                            "target/current/bounds diagnostics.");
                    }

                    m_ActivePatches = null;
                }

                return;
            }

            // 2) Look for newly created buildings.
            TerrainHeightData heightData = m_TerrainSystem.GetHeightData(false);
            if (!heightData.isCreated)
                return;

            NativeArray<Entity> newBuildings =
                m_NewBuildingQuery.ToEntityArray(Allocator.Temp);
            try
            {
                if (newBuildings.Length == 0)
                    return;

                // One per frame keeps the system conservative.
                Entity building = newBuildings[0];

                // Newly created buildings may already be deleted/recycled by
                // the time we read them; never throw on stale entities.
                try
                {
                    if (!EntityManager.Exists(building))
                        return;

                    if (EntityManager.HasComponent<Deleted>(building)
                        || EntityManager.HasComponent<Temp>(building)
                        || EntityManager.HasComponent<PromenadeSiteTag>(building))
                        return;

                    ProcessNewBuilding(building, heightData);
                }
                catch (System.InvalidOperationException)
                {
                }
                catch (System.ArgumentException)
                {
                }
            }
            finally
            {
                newBuildings.Dispose();
            }
        }

        /// <summary>
        /// Handles one newly placed building: tags it (prevents duplicate
        /// processing), stores mountain foundation data, and starts the
        /// promenade plan if a shoreline is close enough.
        /// </summary>
        private void ProcessNewBuilding(Entity building, TerrainHeightData heightData)
        {
            // Tag immediately via ECB: the Created entity may be a structural
            // entity this frame, so EntityManager structural changes can
            // throw "has no chunk". Never process a building twice, whatever
            // the outcome (prevents repeated promenade regeneration).
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            ecb.AddComponent<PromenadeSiteTag>(building);
            ecb.Playback(EntityManager);
            ecb.Dispose();

            Game.Objects.Transform transform =
                EntityManager.GetComponentData<Game.Objects.Transform>(building);
            PrefabRef prefabRef =
                EntityManager.GetComponentData<PrefabRef>(building);

            // --- Mountain foundation data (support architecture) ---
            float2 footprint = GetFootprint(prefabRef.m_Prefab);

            if (!EntityManager.HasComponent<MountainFoundationData>(building)
                && footprint.x * footprint.y >= SlopeSettings.MinFootprintArea)
            {
                FootprintAnalysis analysis = MountainTerrainAnalyzer.Analyze(
                    heightData,
                    transform.m_Position,
                    transform.m_Rotation,
                    footprint,
                    SlopeSettings.FootprintMargin,
                    SlopeSettings.TerrainSampleGrid);

                if (analysis.Valid)
                {
                    float downhillDrop =
                        math.max(0f, transform.m_Position.y - analysis.MinHeight);

                    // SetComponentData via ECB playback below; the data attach
                    // is deferred so it never races the building creation.
                    var dataEcb = new EntityCommandBuffer(Allocator.Temp);
                    dataEcb.AddComponent(building, new MountainFoundationData
                        {
                            TerrainMinHeight = analysis.MinHeight,
                            TerrainMaxHeight = analysis.MaxHeight,
                            BaseElevation = transform.m_Position.y,
                            HeightDifference = analysis.HeightDifference,
                            RequiredSupportDepth = downhillDrop,
                            UphillDirection = analysis.UphillDirection,
                            SlopeRatio = analysis.SlopeRatio,
                        });
                    dataEcb.Playback(EntityManager);
                    dataEcb.Dispose();
                }
            }

            // --- Promenade detection ---
            JobHandle deps;
            WaterSurfaceData<SurfaceWater> water =
                m_WaterSystem.GetSurfaceData(out deps);
            deps.Complete();

            ShorelineResult shore = ShorelineAnalyzer.Analyze(
                water,
                heightData,
                transform.m_Position,
                SlopeSettings.ShoreDetectionRange);

            if (!shore.IsCoastal || shore.ShorePoints == null
                || shore.ShorePoints.Length < 2)
                return;

            // Shore distance for the completion log (measured, not assumed).
            float shoreDist = 0f;
            {
                float2 bc = new float2(transform.m_Position.x, transform.m_Position.z);
                float best = float.MaxValue;

                for (int i = 0; i < shore.ShorePoints.Length; i++)
                {
                    float d = math.distance(bc, shore.ShorePoints[i]);
                    if (d < best)
                        best = d;
                }

                shoreDist = best;
            }

            PlanPromenade(water, heightData, shore.ShorePoints, shoreDist);
        }

        /// <summary>
        /// Turns the traced shoreline points into fill patches: computes the
        /// deck height per segment, skips segments needing excessive fill,
        /// and only starts if the total length is sensible.
        /// </summary>
        private void PlanPromenade(
            WaterSurfaceData<SurfaceWater> water,
            TerrainHeightData heightData,
            float2[] shorePoints,
            float shoreDist)
        {
            var patches =
                new System.Collections.Generic.List<PromenadeTerrainFill.FillPatch>(
                    shorePoints.Length);

            float totalLength = 0f;

            for (int i = 0; i < shorePoints.Length; i++)
            {
                float2 point = shorePoints[i];
                float3 probe = new float3(point.x, 0f, point.y);

                if (!MountainTerrainAnalyzer.TryGetTerrainHeight(
                        heightData, probe, out float terrainHere))
                    continue;

                // Water surface height at this spot (terrain + column depth).
                float waterSurface = terrainHere;
                if (ShorelineAnalyzer.TryGetWaterDepth(water, probe, out float depth)
                    && depth > 0f)
                    waterSurface = terrainHere + depth;

                // The deck must sit above the water but stay near natural
                // ground: never fill more than MaxAutofillHeight.
                float requiredFill =
                    math.max(0f, waterSurface + SlopeSettings.MinDeckAboveWater
                        - terrainHere);

                if (requiredFill > SlopeSettings.MaxAutofillHeight)
                    continue; // excessive filling: skip this segment

                float deckHeight = math.max(
                    terrainHere,
                    waterSurface + SlopeSettings.MinDeckAboveWater);

                patches.Add(new PromenadeTerrainFill.FillPatch
                {
                    Position = point,
                    DeckHeight = deckHeight,
                    StartHeight = terrainHere,
                    InitialDelta = requiredFill,
                    BrushSize = SlopeSettings.PromenadeWidth
                        + SlopeSettings.TerrainBlendDistance,
                    Diagnosed = false,
                });

                if (i > 0)
                {
                    float2 prev = shorePoints[i - 1];
                    totalLength += math.distance(prev, point);
                }
            }

            if (patches.Count < 2 || totalLength < SlopeSettings.MinPromenadeLength)
                return; // tiny disconnected fragment: do not generate

            if (!m_TerrainFill.TrySetup(EntityManager)
                || !m_TerrainFill.Available)
                return;

            m_ActivePatches = patches.ToArray();
            m_ActiveLength = totalLength;
            m_ActiveShoreDist = shoreDist;
            m_PlannedFill = 0f;

            foreach (PromenadeTerrainFill.FillPatch patch in m_ActivePatches)
                m_PlannedFill += patch.InitialDelta;

            m_StepsDone = 0;
        }

        /// <summary>
        /// Footprint (width, depth) in metres from the prefab geometry.
        /// </summary>
        private float2 GetFootprint(Entity prefabEntity)
        {
            if (prefabEntity == Entity.Null)
                return float2.zero;

            if (prefabEntity == Entity.Null
                || !EntityManager.HasComponent<ObjectGeometryData>(prefabEntity))
                return float2.zero;

            ObjectGeometryData geometry =
                EntityManager.GetComponentData<ObjectGeometryData>(prefabEntity);

            float2 size = new float2(
                geometry.m_Size.x,
                geometry.m_Size.z);

            if (math.all(size <= 0f))
                size = new float2(
                    geometry.m_Bounds.max.x - geometry.m_Bounds.min.x,
                    geometry.m_Bounds.max.z - geometry.m_Bounds.min.z);

            return math.max(size, new float2(0f, 0f));
        }
    }
}
