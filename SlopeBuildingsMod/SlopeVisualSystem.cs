using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;
using SpawnLocation = Game.Objects.SpawnLocation;

namespace SlopeBuildings
{
    public struct SlopeVisualOwned : IComponentData, IEmptySerializable { }

    // Derived render state, deliberately not serialized. Rebuilt from the saved
    // SlopeBuildingTag + vanilla Transform after load and prefab changes.
    public struct SlopeVisualState : IComponentData
    {
        public Entity Root;
        public Entity Prefab;
        public Transform Simulation;
        public Transform Visual;
        public bool Construction;
        public bool Applied;
    }

    public sealed partial class SlopeVisualPreparationSystem : GameSystemBase
    {
        private EntityQuery m_Roots;
        private EntityQuery m_ChangedChildren;
        private readonly HashSet<Entity> m_DirtyRoots = new HashSet<Entity>();
        private TerrainSystem m_Terrain;
        private Game.Objects.SearchSystem m_Search;
        private int m_Logs;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_Search = World.GetOrCreateSystemManaged<Game.Objects.SearchSystem>();
            m_Roots = GetEntityQuery(ComponentType.ReadOnly<SlopeBuildingTag>(),
                ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Transform>(), ComponentType.Exclude<Owner>(),
                ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Destroyed>());
            m_ChangedChildren = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>() },
                Any = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });
            Mod.log.Info("Slope visual: zoned mesh footprint, tilt <= atan(15%); service/manual models retain vanilla orientation.");
        }

        protected override void OnUpdate()
        {
            if (m_Roots.IsEmptyIgnoreFilter) return;
            m_DirtyRoots.Clear();
            using (var changed = m_ChangedChildren.ToEntityArray(Allocator.Temp))
                foreach (Entity child in changed)
                {
                    Entity ancestor = child;
                    for (int depth = 0; depth < 32 && EntityManager.HasComponent<Owner>(ancestor); depth++)
                    {
                        ancestor = EntityManager.GetComponentData<Owner>(ancestor).m_Owner;
                        if (!EntityManager.HasComponent<SlopeVisualState>(ancestor)) continue;
                        m_DirtyRoots.Add(EntityManager.GetComponentData<SlopeVisualState>(ancestor).Root);
                        break;
                    }
                }
            TerrainHeightData heights = default;
            bool sampled = false;
            using (var roots = m_Roots.ToEntityArray(Allocator.Temp))
                foreach (Entity root in roots)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(root).m_Prefab;
                    Transform transform = EntityManager.GetComponentData<Transform>(root);
                    bool construction = EntityManager.HasComponent<UnderConstruction>(root);
                    bool cached = EntityManager.HasComponent<SlopeVisualState>(root);
                    var state = cached ? EntityManager.GetComponentData<SlopeVisualState>(root) : default;
                    // Never take over an interpolated transform owned by vanilla/another mod.
                    if (!cached && EntityManager.HasComponent<InterpolatedTransform>(root)
                        && !EntityManager.HasComponent<SlopeVisualOwned>(root)) continue;
                    bool changedRoot = !cached || state.Prefab != prefab || !state.Simulation.Equals(transform)
                        || state.Construction != construction || EntityManager.HasComponent<Updated>(root)
                        || m_DirtyRoots.Contains(root);
                    // Static visuals need no per-frame terrain fit or owned-tree traversal.
                    if (!changedRoot) continue;
                    if (changedRoot)
                    {
                        if (!sampled) { heights = m_Terrain.GetHeightData(true); sampled = true; }
                        bool previouslyApplied = state.Applied || EntityManager.HasComponent<SlopeVisualOwned>(root);
                        bool hadInterpolation = EntityManager.HasComponent<InterpolatedTransform>(root);
                        state = CreateState(root, prefab, transform, construction, heights);
                        if (!cached) EntityManager.AddComponentData(root, state);
                        else EntityManager.SetComponentData(root, state);
                        if (state.Applied)
                        {
                            EntityManager.AddComponent<SlopeVisualOwned>(root);
                            if (!EntityManager.HasComponent<InterpolatedTransform>(root))
                                EntityManager.AddComponentData(root, new InterpolatedTransform(state.Visual));
                            else EntityManager.SetComponentData(root, new InterpolatedTransform(state.Visual));
                        }
                        else if (previouslyApplied)
                        {
                            EntityManager.RemoveComponent<InterpolatedTransform>(root);
                            EntityManager.RemoveComponent<SlopeVisualOwned>(root);
                        }
                        if (previouslyApplied != state.Applied || (state.Applied && !hadInterpolation))
                        {
                            // RequiredBatchesSystem must allocate the moving render variant.
                            EntityManager.AddComponent<Updated>(root);
                            EntityManager.AddComponent<BatchesUpdated>(root);
                        }
                    }
                    if (state.Applied) ExpandRenderBounds(root, prefab, state.Visual);
                    UpdateMountedChildren(root, state, 0);
                }
        }

        private void UpdateMountedChildren(Entity owner, SlopeVisualState rootState, int depth)
        {
            if (depth > 8 || !EntityManager.HasBuffer<Game.Objects.SubObject>(owner)) return;
            var buffer = EntityManager.GetBuffer<Game.Objects.SubObject>(owner);
            // Structural component additions below invalidate DynamicBuffer handles.
            var children = new Entity[buffer.Length];
            for (int i = 0; i < children.Length; i++) children[i] = buffer[i].m_SubObject;
            foreach (Entity child in children)
            {
                if (!EntityManager.Exists(child) || EntityManager.HasComponent<Deleted>(child)
                    || !EntityManager.HasComponent<Transform>(child)
                    || !EntityManager.HasComponent<PrefabRef>(child)) continue;
                bool relative = EntityManager.HasComponent<Relative>(child);
                bool mounted = EntityManager.HasComponent<LocalTransformCache>(child)
                    && EntityManager.GetComponentData<LocalTransformCache>(child).m_ParentMesh >= 0;
                bool ours = EntityManager.HasComponent<SlopeVisualState>(child);
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(child).m_Prefab;
                if ((relative || mounted || ours) && EntityManager.HasComponent<ObjectGeometryData>(prefab)
                    && !EntityManager.HasComponent<SpawnLocation>(child))
                {
                    Transform simulation = EntityManager.GetComponentData<Transform>(child);
                    quaternion delta = math.mul(rootState.Visual.m_Rotation, math.inverse(rootState.Simulation.m_Rotation));
                    var visual = new Transform(rootState.Visual.m_Position
                        + math.mul(delta, simulation.m_Position - rootState.Simulation.m_Position),
                        math.mul(delta, simulation.m_Rotation));
                    if (rootState.Applied) ExpandRenderBounds(child, prefab, visual);
                    // Native Relative objects already consume their parent's render
                    // matrix (including animated bones). Do not take ownership of it.
                    if (!relative && (ours || EntityManager.HasComponent<SlopeVisualOwned>(child)
                        || !EntityManager.HasComponent<InterpolatedTransform>(child)))
                    {
                        bool wasApplied = EntityManager.HasComponent<SlopeVisualOwned>(child);
                        var childState = new SlopeVisualState { Root = rootState.Root, Prefab = prefab, Simulation = simulation,
                            Visual = visual, Applied = rootState.Applied };
                        if (!ours) EntityManager.AddComponentData(child, childState);
                        else EntityManager.SetComponentData(child, childState);
                        if (rootState.Applied)
                        {
                            EntityManager.AddComponent<SlopeVisualOwned>(child);
                            if (!EntityManager.HasComponent<InterpolatedTransform>(child))
                                EntityManager.AddComponentData(child, new InterpolatedTransform(visual));
                            else EntityManager.SetComponentData(child, new InterpolatedTransform(visual));
                        }
                        else if (wasApplied)
                        {
                            EntityManager.RemoveComponent<InterpolatedTransform>(child);
                            EntityManager.RemoveComponent<SlopeVisualOwned>(child);
                        }
                        if (wasApplied != rootState.Applied)
                        {
                            EntityManager.AddComponent<Updated>(child);
                            EntityManager.AddComponent<BatchesUpdated>(child);
                        }
                    }
                }
                UpdateMountedChildren(child, rootState, depth + 1);
            }
        }

        public void ReleaseVisuals()
        {
            using (var query = GetEntityQuery(ComponentType.ReadOnly<SlopeVisualState>()))
            using (var entities = query.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in entities)
                {
                    if (EntityManager.HasComponent<SlopeVisualOwned>(entity))
                        EntityManager.RemoveComponent<InterpolatedTransform>(entity);
                    EntityManager.RemoveComponent<SlopeVisualOwned>(entity);
                    EntityManager.RemoveComponent<SlopeVisualState>(entity);
                    if (!EntityManager.HasComponent<Deleted>(entity))
                    {
                        EntityManager.AddComponent<Updated>(entity);
                        EntityManager.AddComponent<BatchesUpdated>(entity);
                    }
                }
        }

        private SlopeVisualState CreateState(Entity root, Entity prefab, Transform simulation,
            bool construction, TerrainHeightData heights)
        {
            var state = new SlopeVisualState { Root = root, Prefab = prefab, Simulation = simulation,
                Visual = simulation, Construction = construction };
            if (!EntityManager.HasComponent<SpawnableBuildingData>(prefab)
                || !EntityManager.HasComponent<BuildingData>(prefab)
                || !EntityManager.HasComponent<ObjectGeometryData>(prefab)
                || !EntityManager.HasBuffer<SubMesh>(prefab)
                || (EntityManager.HasBuffer<Skeleton>(root) && EntityManager.GetBuffer<Skeleton>(root).Length != 0)
                || math.distance(math.mul(simulation.m_Rotation, math.up()), math.up()) > 0.001f)
                return state;
            float2 size = new float2(EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize) * 8f;
            if (!math.all(math.isfinite(size)) || math.any(size <= 0f)) return state;
            var geometry = EntityManager.GetComponentData<ObjectGeometryData>(prefab);
            if ((geometry.m_Flags & (GeometryFlags.Standing | GeometryFlags.HasBase)) != GeometryFlags.HasBase)
                return state;

            // Service/manual assets retain matching visual and placement geometry.
            // Fit the actual base meshes; yard slope must not tilt a small house.
            if (!SlopeFootprint.TryGet(EntityManager, prefab, out Bounds2 footprint)) return state;
            var samples = new float3[25];
            for (int z = 0; z < 5; z++)
                for (int x = 0; x < 5; x++)
                {
                    float3 p = simulation.m_Position + math.mul(simulation.m_Rotation,
                        new float3(math.lerp(footprint.min.x, footprint.max.x, x / 4f), 0f,
                            math.lerp(footprint.min.y, footprint.max.y, z / 4f)));
                    if (!MountainTerrainAnalyzer.TryGetTerrainHeight(heights, p, out float h)) return state;
                    p.y = h; samples[z * 5 + x] = p;
                }
            if (!SlopeVisualMath.FitPlane(samples, out float2 gradient)) return state;
            float3 front = simulation.m_Position + math.mul(simulation.m_Rotation, new float3(0f, 0f, size.y * 0.5f));
            var entrances = new List<float3>();
            CollectEntrances(root, entrances, 0);
            float3 pivot = front;
            float bestDistance = float.MaxValue;
            foreach (float3 entrance in entrances)
            {
                float distance = math.lengthsq(entrance - front);
                if (distance < bestDistance) { pivot = entrance; bestDistance = distance; }
            }
            // At most atan(15%) visually; also keep the roof's
            // lateral displacement within a quarter of the narrow lot dimension.
            float limit = math.min(math.atan(SlopeGradeMath.MaximumGrade), math.asin(math.min(1f,
                math.cmin(size) * 0.25f / math.max(geometry.m_Size.y, 1f))));
            float before = SlopeVisualMath.MaxResidual(samples, simulation.m_Position, simulation.m_Rotation);
            float after = before;
            float drift = 0f;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                quaternion rotation = SlopeVisualMath.Rotation(simulation.m_Rotation, gradient, limit);
                float3 position = SlopeVisualMath.PivotPosition(simulation.m_Position, simulation.m_Rotation, rotation, pivot);
                drift = 0f;
                foreach (float3 entrance in entrances)
                {
                    float3 local = math.mul(math.inverse(simulation.m_Rotation), entrance - simulation.m_Position);
                    drift = math.max(drift, math.distance(position + math.mul(rotation, local), entrance));
                }
                after = SlopeVisualMath.MaxResidual(samples, position, rotation);
                // The primary doorway is invariant. Other access markers may not
                // drift visually by more than half a metre; their simulation never moves.
                if (drift <= 0.5f && after + 0.05f < before)
                {
                    state.Visual = new Transform(position, rotation);
                    state.Applied = true;
                    break;
                }
                gradient *= 0.5f;
                limit *= 0.5f;
            }
            if (m_Logs < 3 && before > 0.1f)
            {
                m_Logs++;
                float degrees = math.degrees(math.acos(math.clamp(math.mul(state.Visual.m_Rotation, math.up()).y, -1f, 1f)));
                Mod.log.Info($"Slope visual fit: root={root.Index}:{root.Version}, applied={state.Applied}, " +
                    $"tilt={degrees:F2} deg, maxPlaneResidual={before:F2}->{after:F2} m, " +
                    $"accessMarkers={entrances.Count}, secondaryVisualDrift={drift:F2} m; simulation unchanged.");
            }
            return state;
        }

        private void CollectEntrances(Entity owner, List<float3> positions, int depth)
        {
            if (depth > 8 || !EntityManager.HasBuffer<Game.Objects.SubObject>(owner)) return;
            var children = EntityManager.GetBuffer<Game.Objects.SubObject>(owner);
            for (int i = 0; i < children.Length; i++)
            {
                Entity child = children[i].m_SubObject;
                if (!EntityManager.Exists(child) || EntityManager.HasComponent<Deleted>(child)) continue;
                if (EntityManager.HasComponent<SpawnLocation>(child) && EntityManager.HasComponent<Transform>(child)
                    && EntityManager.HasComponent<PrefabRef>(child))
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(child).m_Prefab;
                    if (EntityManager.HasComponent<SpawnLocationData>(prefab))
                    {
                        var spawn = EntityManager.GetComponentData<SpawnLocationData>(prefab);
                        if (spawn.m_ActivityMask.m_Mask == 0
                            && (spawn.m_ConnectionType == RouteConnectionType.Pedestrian
                                || spawn.m_ConnectionType == RouteConnectionType.Road))
                            positions.Add(EntityManager.GetComponentData<Transform>(child).m_Position);
                    }
                }
                CollectEntrances(child, positions, depth + 1);
            }
        }

        private void ExpandRenderBounds(Entity entity, Entity prefab, Transform visual)
        {
            if (!EntityManager.HasComponent<CullingInfo>(entity)) return;
            Bounds3 visualBounds = ObjectUtils.CalculateBounds(visual.m_Position, visual.m_Rotation,
                EntityManager.GetComponentData<ObjectGeometryData>(prefab));
            var culling = EntityManager.GetComponentData<CullingInfo>(entity);
            culling.m_Bounds |= visualBounds;
            culling.m_Radius = math.max(culling.m_Radius, math.length(MathUtils.Extents(culling.m_Bounds)));
            EntityManager.SetComponentData(entity, culling);
            // Retain the original masks/collision geometry. Only the broad-phase
            // envelope grows, so camera culling cannot discard the tilted roof.
            bool isStatic = EntityManager.HasComponent<Static>(entity);
            Unity.Jobs.JobHandle dependencies;
            var tree = isStatic ? m_Search.GetStaticSearchTree(false, out dependencies)
                : m_Search.GetMovingSearchTree(false, out dependencies);
            dependencies.Complete();
            if (tree.TryGet(entity, out var bounds))
            {
                bounds.m_Bounds |= culling.m_Bounds;
                tree.Update(entity, bounds);
            }
            if (isStatic) m_Search.AddStaticSearchTreeWriter(default);
            else m_Search.AddMovingSearchTreeWriter(default);
        }
    }

    public sealed partial class SlopeVisualRenderSystem : GameSystemBase
    {
        private EntityQuery m_Visuals;
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Visuals = GetEntityQuery(ComponentType.ReadOnly<SlopeVisualState>(),
                ComponentType.ReadWrite<InterpolatedTransform>(), ComponentType.Exclude<Deleted>());
        }
        protected override void OnUpdate()
        {
            // ObjectInterpolateSystem can reset render state. Restore our matrix
            // after it and before RelativeObjectSystem consumes parent matrices.
            using (var entities = m_Visuals.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in entities)
                {
                    var state = EntityManager.GetComponentData<SlopeVisualState>(entity);
                    if (state.Applied && !EntityManager.HasComponent<Destroyed>(state.Root)
                        && !EntityManager.HasComponent<Deleted>(state.Root))
                        EntityManager.SetComponentData(entity, new InterpolatedTransform(state.Visual));
                }
        }
    }
}


