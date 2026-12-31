using Game;
using Game.Buildings;
using Game.Common;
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
    /// Identifies the selected building preview and protects valid terrain
    /// at any sampled height difference. Runs after preview generation/validation
    /// and again before the object tool can apply the preview.
    /// </summary>
    public sealed partial class MountainPlacementSystem : GameSystemBase
    {
        private TerrainSystem m_TerrainSystem;
        private ToolSystem m_ToolSystem;
        private PrefabSystem m_PrefabSystem;
        private EntityQuery m_PreviewQuery;
        private Entity m_BlockerEntity;
        private Entity m_LastPrefab;
        private bool m_LastBlocked;
        private bool m_HasVerdict;
        private float m_LastLogTime;
        private float m_LastDiagnosticTime;
        private string m_LastDiagnosticState;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TerrainSystem = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_PreviewQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new ComponentType[]
                {
                    ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<Transform>(),
                },
                None = new ComponentType[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                }
            });
            Mod.log.Info("Mountain placement: no height-difference limit; " +
                $"grid {SlopeSettings.TerrainSampleGrid}x{SlopeSettings.TerrainSampleGrid}.");
        }

        protected override void OnUpdate()
        {
            if (!(m_ToolSystem.activeTool is ObjectToolSystem tool))
            {
                ReleaseBlock();
                m_HasVerdict = false;
                m_LastDiagnosticState = null;
                return;
            }

            Entity selectedPrefab = Entity.Null;
            if (tool.prefab != null)
                m_PrefabSystem.TryGetEntity(tool.prefab, out selectedPrefab);

            using (NativeArray<Entity> previews = m_PreviewQuery.ToEntityArray(Allocator.Temp))
                AnalyzePreviews(previews, selectedPrefab, tool.actualMode);
        }

        private void AnalyzePreviews(
            NativeArray<Entity> previews,
            Entity selectedPrefab,
            ObjectToolSystem.Mode toolMode)
        {
            Entity target = Entity.Null;
            Entity targetPrefab = Entity.Null;
            int targetScore = int.MinValue;
            int createCount = 0;
            int buildingCount = 0;
            int selectedCount = 0;
            bool ambiguous = false;

            for (int i = 0; i < previews.Length; i++)
            {
                Entity entity = previews[i];
                try
                {
                    if (!EntityManager.Exists(entity)
                        || !EntityManager.HasComponent<Temp>(entity)
                        || !EntityManager.HasComponent<PrefabRef>(entity)
                        || !EntityManager.HasComponent<Transform>(entity))
                        continue;

                    Temp temp = EntityManager.GetComponentData<Temp>(entity);
                    if ((temp.m_Flags & TempFlags.Create) == 0
                        || (temp.m_Flags & (TempFlags.Delete | TempFlags.Cancel
                            | TempFlags.Hidden | TempFlags.SubDetail | TempFlags.Upgrade)) != 0)
                        continue;
                    createCount++;

                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    // These two components identify an actual building instance.
                    // Guides, decals, nets and definition entities do not satisfy both.
                    if (!EntityManager.HasComponent<Building>(entity)
                        || prefab == Entity.Null
                        || !EntityManager.HasComponent<BuildingData>(prefab)
                        || !TryGetFootprint(prefab, out _))
                        continue;
                    buildingCount++;

                    bool selected = prefab == selectedPrefab;
                    bool selectedVariation = !selected
                        && IsPlaceholderVariation(selectedPrefab, prefab);
                    if (selected || selectedVariation)
                        selectedCount++;

                    // Exact selected prefab is strongest; a vanilla placeholder
                    // variation is next. An unowned building remains a safe
                    // fallback when a tool exposes no selected prefab entity.
                    int score = selected ? 100 : (selectedVariation ? 80 : 0);
                    if (!EntityManager.HasComponent<Owner>(entity))
                        score += 20;
                    if (temp.m_Original == Entity.Null)
                        score += 10;

                    if (score > targetScore)
                    {
                        target = entity;
                        targetPrefab = prefab;
                        targetScore = score;
                        ambiguous = false;
                    }
                    else if (score == targetScore)
                    {
                        ambiguous = true;
                    }
                }
                catch (System.InvalidOperationException) { }
                catch (System.ArgumentException) { }
            }

            if (target == Entity.Null || ambiguous)
            {
                ReleaseBlock();
                m_HasVerdict = false;
                LogDiagnostic(
                    target == Entity.Null ? "no-building-preview" : "ambiguous-building-preview",
                    $"mode={toolMode}, selected={EntityLabel(selectedPrefab)}, temps={previews.Length}, " +
                    $"create={createCount}, buildings={buildingCount}, selectedMatches={selectedCount}");
                return;
            }

            m_LastDiagnosticState = null;
            Transform transform = EntityManager.GetComponentData<Transform>(target);
            if (!TryGetFootprint(targetPrefab, out float2 footprint))
                return;
            FootprintAnalysis analysis = MountainTerrainAnalyzer.Analyze(
                m_TerrainSystem.GetHeightData(), transform.m_Position, transform.m_Rotation,
                footprint, SlopeSettings.FootprintMargin, SlopeSettings.TerrainSampleGrid);

            // Nine samples are cheap. Re-evaluate even without translation:
            // rotation, prefab changes, terrain edits and recycled temps matter.
            // Invalid input still blocks our placement path; steepness does not.
            bool blocked = !analysis.Valid;
            if (blocked)
            {
                BlockPlacement();
                EntityManager.RemoveComponent<SlopeBuildingTag>(target);
                EntityManager.RemoveComponent<MountainFoundationData>(target);
            }
            else
            {
                ReleaseBlock();
                if (!EntityManager.HasComponent<SlopeBuildingTag>(target))
                    EntityManager.AddComponent<SlopeBuildingTag>(target);
                var foundation = new MountainFoundationData
                {
                    TerrainMinHeight = analysis.MinHeight,
                    TerrainMaxHeight = analysis.MaxHeight,
                    BaseElevation = transform.m_Position.y,
                    HeightDifference = analysis.HeightDifference,
                    RequiredSupportDepth = math.max(0f, transform.m_Position.y - analysis.MinHeight),
                    UphillDirection = analysis.UphillDirection,
                    SlopeRatio = analysis.SlopeRatio,
                };
                if (EntityManager.HasComponent<MountainFoundationData>(target))
                    EntityManager.SetComponentData(target, foundation);
                else
                    EntityManager.AddComponentData(target, foundation);
            }

            float now = UnityEngine.Time.unscaledTime;
            if ((!m_HasVerdict || targetPrefab != m_LastPrefab || blocked != m_LastBlocked)
                && now - m_LastLogTime >= 0.5f)
            {
                Mod.log.Info($"Slope preview: {m_PrefabSystem.GetPrefabName(targetPrefab)}, " +
                    $"lot {footprint.x:F1}x{footprint.y:F1} m, " +
                    $"difference {analysis.HeightDifference:F2} m, valid={analysis.Valid}, blocked={blocked}, " +
                    $"entity={target.Index}:{target.Version}, flags={EntityManager.GetComponentData<Temp>(target).m_Flags}.");
                m_LastLogTime = now;
                m_LastPrefab = targetPrefab;
                m_LastBlocked = blocked;
                m_HasVerdict = true;
            }
        }

        private bool TryGetFootprint(Entity prefab, out float2 footprint)
        {
            footprint = float2.zero;
            if (!EntityManager.HasComponent<BuildingData>(prefab)
                || !EntityManager.HasComponent<ObjectGeometryData>(prefab))
                return false;

            // TerrainSystem.CullBuildingLotsJob uses m_LotSize * 4 as half
            // extents. The full lot (8 m cells) is the affected footprint.
            footprint = new float2(EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize) * 8f;
            return math.all(footprint > 0f)
                && footprint.x * footprint.y >= SlopeSettings.MinFootprintArea;
        }

        private bool IsPlaceholderVariation(Entity selectedPrefab, Entity candidatePrefab)
        {
            if (selectedPrefab == Entity.Null
                || !EntityManager.HasBuffer<PlaceholderObjectElement>(selectedPrefab))
                return false;

            DynamicBuffer<PlaceholderObjectElement> variations =
                EntityManager.GetBuffer<PlaceholderObjectElement>(selectedPrefab, true);
            for (int i = 0; i < variations.Length; i++)
                if (variations[i].m_Object == candidatePrefab)
                    return true;
            return false;
        }

        private void LogDiagnostic(string state, string details)
        {
            float now = UnityEngine.Time.unscaledTime;
            if (state == m_LastDiagnosticState && now - m_LastDiagnosticTime < 10f)
                return;
            m_LastDiagnosticState = state;
            m_LastDiagnosticTime = now;
            Mod.log.Info($"Slope diagnostic: {state}; {details}.");
        }

        private string EntityLabel(Entity entity)
        {
            if (entity == Entity.Null)
                return "null";
            try
            {
                return m_PrefabSystem.GetPrefabName(entity)
                    + $"({entity.Index}:{entity.Version})";
            }
            catch
            {
                return $"{entity.Index}:{entity.Version}";
            }
        }

        private void BlockPlacement()
        {
            // Keep the actual entity returned by CreateEntity. Never scan the
            // global Error query, which also contains vanilla collision errors.
            if (!EntityManager.Exists(m_BlockerEntity))
                m_BlockerEntity = EntityManager.CreateEntity(typeof(SlopePlacementBlocker), typeof(Error));
            else if (!EntityManager.HasComponent<Error>(m_BlockerEntity))
                EntityManager.AddComponent<Error>(m_BlockerEntity);
        }

        private void ReleaseBlock()
        {
            if (EntityManager.Exists(m_BlockerEntity))
                EntityManager.DestroyEntity(m_BlockerEntity);
            m_BlockerEntity = Entity.Null;
        }

        public void ReleasePlacementBlock() => ReleaseBlock();

        protected override void OnDestroy()
        {
            ReleaseBlock();
            base.OnDestroy();
        }
    }

    // Session-only: never serialize a placement blocker into a city save.
    public struct SlopePlacementBlocker : IComponentData { }
}
