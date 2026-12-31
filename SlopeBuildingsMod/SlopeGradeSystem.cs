using System;
using System.Collections.Generic;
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
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Transform = Game.Objects.Transform;

namespace SlopeBuildings
{
    /// <summary>
    /// Bounded edits of the public base heightmap, with original pixel journal.
    /// No global prefab changes, shaders, terrain replacement or Level brush.
    /// </summary>
    public sealed partial class SlopeGradeSystem : GameSystemBase
    {
        private TerrainSystem m_Terrain;
        private WaterSystem m_Water;
        private EntityQuery m_Roots, m_Journals, m_Roads, m_Buildings, m_Access;
        private float m_NextWork, m_NextLog;
        private Entity m_Refresh;
        private int m_RenderLogs;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_Water = World.GetOrCreateSystemManaged<WaterSystem>();
            m_Roots = GetEntityQuery(ComponentType.ReadOnly<SlopeBuildingTag>(), ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Owner>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Destroyed>());
            m_Journals = GetEntityQuery(ComponentType.ReadOnly<SlopeGradeJournal>(), ComponentType.ReadOnly<SlopeGradePixel>());
            m_Roads = GetEntityQuery(ComponentType.ReadOnly<Game.Net.Road>(), ComponentType.ReadOnly<Game.Net.Curve>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            m_Buildings = GetEntityQuery(ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            m_Access = GetEntityQuery(ComponentType.ReadOnly<Game.Net.LocalConnect>(), ComponentType.ReadOnly<Game.Net.Node>(),
                ComponentType.ReadOnly<Owner>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            Mod.log.Info("Slope grade 15%: mesh footprint; bounded yard transition; persistent pixel journal; frontage unchanged.");
        }

        protected override void OnUpdate()
        {
            if (UnityEngine.Time.unscaledTime < m_NextWork) return;
            m_NextWork = UnityEngine.Time.unscaledTime + .25f;
            if (EntityManager.Exists(m_Refresh))
            {
                // After TerrainRenderSystem has rendered the changed cascade,
                // refresh the render-only plane, never the simulation transform.
                VerifyRenderedTerrain(m_Refresh);
                EntityManager.AddComponent<Updated>(m_Refresh);
                m_Refresh = Entity.Null;
            }
            if (!(m_Terrain.heightmap is RenderTexture map) || !map.IsCreated()
                || map.graphicsFormat != GraphicsFormat.R16_UNorm || !SystemInfo.supportsAsyncGPUReadback
                || (SystemInfo.copyTextureSupport & CopyTextureSupport.TextureToRT) == 0) return;
            if (RestoreRetiredSite(map)) return;
            using (var roots = m_Roots.ToEntityArray(Allocator.Temp))
                foreach (Entity root in roots)
                {
                    var transform = EntityManager.GetComponentData<Transform>(root);
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(root).m_Prefab;
                    if (EntityManager.HasComponent<SlopeGradeChecked>(root))
                    {
                        var previous = EntityManager.GetComponentData<SlopeGradeChecked>(root);
                        if (previous.Prefab == prefab && previous.Transform.Equals(transform)) continue;
                    }
                    int status = Prepare(root, prefab, transform, map, out string reason);
                    if (status < 0) return; // unavailable GPU data: retry without modifying anything
                    var marker = new SlopeGradeChecked { Prefab = prefab, Transform = transform, Status = status };
                    if (EntityManager.HasComponent<SlopeGradeChecked>(root)) EntityManager.SetComponentData(root, marker);
                    else EntityManager.AddComponentData(root, marker);
                    if (UnityEngine.Time.unscaledTime >= m_NextLog)
                    {
                        Mod.log.Info($"Slope grade: root={root.Index}:{root.Version}, prefab={prefab.Index}:{prefab.Version}, " +
                            $"status={status}, {reason}; physical transform/access unchanged.");
                        m_NextLog = UnityEngine.Time.unscaledTime + 10f;
                    }
                    return; // at most one site/GPU read per work interval
                }
        }

        private int Prepare(Entity root, Entity prefab, Transform transform, RenderTexture map, out string reason)
        {
            reason = "unsupported building geometry";
            if (!EntityManager.HasComponent<BuildingData>(prefab) || !SlopeFootprint.TryGet(EntityManager, prefab, out Bounds2 mesh)
                || math.distance(math.mul(transform.m_Rotation, math.up()), math.up()) > .001f) return 2;
            if (EntityManager.HasComponent<PlaceableObjectData>(prefab)
                && (EntityManager.GetComponentData<PlaceableObjectData>(prefab).m_Flags &
                    (PlacementFlags.Shoreline | PlacementFlags.Floating | PlacementFlags.Hovering | PlacementFlags.Underwater | PlacementFlags.Attached)) != 0)
                return 2;
            float2 lot = new float2(EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize) * 4f;
            float2 step = m_Terrain.playableArea / new float2(map.width, map.height);
            float2 guard = math.abs(math.mul(math.inverse(transform.m_Rotation), new float3(step.x, 0f, 0f)).xz)
                + math.abs(math.mul(math.inverse(transform.m_Rotation), new float3(0f, 0f, step.y)).xz);
            Bounds2 inner = new Bounds2(mesh.min - guard, mesh.max + guard);
            Bounds2 outer = new Bounds2(-lot + guard, lot - guard);
            if (math.any(inner.min <= outer.min) || math.any(inner.max >= outer.max))
            { reason = "insufficient yard clearance for continuous terrain transition"; return 2; }
            Bounds2 world = WorldBounds(transform, new Bounds2(-lot, lot));
            int2 min = (int2)math.floor((world.min - m_Terrain.playableOffset) / step) - 1;
            int2 max = (int2)math.ceil((world.max - m_Terrain.playableOffset) / step) + 1;
            int2 size = max - min + 1;
            if (math.any(min < 0) || max.x >= map.width || max.y >= map.height || size.x * size.y > 65536)
            { reason = "heightmap boundary or work-size limit"; return 2; }
            var rect = new int4(min, size);
            using (var sites = m_Journals.ToComponentDataArray<SlopeGradeJournal>(Allocator.Temp))
                foreach (var site in sites)
                    if (site.Root != root && MathUtils.Intersect(world, new Bounds2(site.WorldArea.xy, site.WorldArea.zw)))
                    { reason = "overlapping prepared yard; preserving existing terrain"; return 2; }
            ushort[] original = Read(map, rect);
            if (original == null) { reason = "GPU read unavailable"; return -1; }
            float2 origin = m_Terrain.playableOffset + (new float2(min) + .5f) * step;
            var heights = new float[original.Length];
            var local = new float2[original.Length];
            var samples = new List<float3>();
            float quantum = m_Terrain.heightScaleOffset.x / 65535f;
            quaternion inverse = math.inverse(transform.m_Rotation);
            for (int z = 0; z < size.y; z++)
                for (int x = 0; x < size.x; x++)
                {
                    int i = z * size.x + x;
                    float2 p = origin + new float2(x, z) * step;
                    heights[i] = original[i] * quantum + m_Terrain.heightScaleOffset.y;
                    local[i] = math.mul(inverse, new float3(p.x, transform.m_Position.y, p.y) - transform.m_Position).xz;
                    if (Inside(local[i], mesh)) samples.Add(new float3(p.x, heights[i], p.y));
                }
            float before = MaximumGrade(heights, local, size, step, mesh);
            if (before <= SlopeGradeMath.MaximumGrade + 1e-6f)
            { reason = $"unchanged, maximum local grade={before:P2}"; return 0; }
            float3 anchor = transform.m_Position + math.mul(transform.m_Rotation, new float3(0f, 0f, lot.y));
            // Try 15% first; reduce only if R16 rounding makes an actual cell
            // exceed the limit. The last candidate reserves the full rounding
            // bound. No unconditional precision-related reduction of legal slopes.
            float safeLimit = SlopeGradeMath.MaximumGrade - math.length(quantum / step) - .00001f;
            float2 gradient = default;
            var target = (ushort[])original.Clone();
            var afterHeights = (float[])heights.Clone();
            var edits = new List<SlopeGradePixel>();
            float after = float.MaxValue;
            var sampleArray = samples.ToArray();
            for (int candidate = 0; candidate <= 32; candidate++)
            {
                float limit = math.lerp(SlopeGradeMath.MaximumGrade, safeLimit, candidate / 32f);
                if (!SlopeGradeMath.FitAnchoredPlane(sampleArray, anchor, limit, out gradient))
                { reason = "insufficient footprint samples or heightmap precision"; return 2; }
                if (math.length(gradient) < .001f)
                { reason = "nonplanar site would require a flat plane; no automatic leveling"; return 2; }
                edits.Clear();
                for (int z = 0; z < size.y; z++)
                    for (int x = 0; x < size.x; x++)
                    {
                        int i = z * size.x + x;
                        float weight = SlopeGradeMath.Weight(local[i], inner.min, inner.max, outer.min, outer.max);
                        if (weight <= 0f) continue;
                        float2 p = origin + new float2(x, z) * step;
                        float h = math.lerp(heights[i], SlopeGradeMath.PlaneHeight(p, anchor, gradient), weight);
                        float raw = (h - m_Terrain.heightScaleOffset.y) / quantum;
                        if (!math.isfinite(raw) || raw < 0f || raw > 65535f)
                        { reason = "target exceeds representable terrain height"; return 2; }
                        target[i] = (ushort)math.round(raw);
                        afterHeights[i] = target[i] * quantum + m_Terrain.heightScaleOffset.y;
                        if (target[i] != original[i]) edits.Add(new SlopeGradePixel { Index = i, Before = original[i], After = target[i] });
                    }
                after = MaximumGrade(afterHeights, local, size, step, mesh);
                if (after <= SlopeGradeMath.MaximumGrade + 1e-6f) break;
            }
            if (after > SlopeGradeMath.MaximumGrade + 1e-6f)
            { reason = $"quantized footprint fails 15% check ({after:P2})"; return 2; }
            // A narrow yard must not become a new retaining cliff. Reject the
            // whole edit, rather than silently flattening or cutting its edge.
            for (int z = 0; z < size.y - 1; z++)
                for (int x = 0; x < size.x - 1; x++)
                {
                    int i = z * size.x + x;
                    float a = Grade(afterHeights, i, size.x, step);
                    float b = Grade(heights, i, size.x, step);
                    if (a > math.max(1f, b + .02f))
                    { reason = "transition would create a new slope above 100%"; return 2; }
                }
            if (!ClearOfInfrastructure(root, origin, step, size.x, edits, out reason)) return 2;
            Entity journal = EntityManager.CreateEntity();
            EntityManager.AddComponentData(journal, new SlopeGradeJournal { Root = root, Prefab = prefab, Transform = transform,
                Rectangle = rect, Resolution = new int2(map.width, map.height), ScaleOffset = m_Terrain.heightScaleOffset,
                WorldArea = new float4(world.min, world.max) });
            var pixels = EntityManager.AddBuffer<SlopeGradePixel>(journal);
            foreach (var edit in edits) pixels.Add(edit);
            Write(map, rect, target, world);
            m_Refresh = root;
            reason = $"applied pixels={edits.Count}, maxFootprintGrade={before:P2}->{after:P2}, plane={math.length(gradient):P2}";
            return 1;
        }

        private bool ClearOfInfrastructure(Entity root, float2 origin, float2 step, int width,
            List<SlopeGradePixel> edits, out string reason)
        {
            reason = "";
            var points = new List<float2>(edits.Count);
            foreach (var edit in edits) points.Add(origin + new float2(edit.Index % width, edit.Index / width) * step);
            Bounds2 editBounds = new Bounds2(new float2(float.MaxValue), new float2(float.MinValue));
            foreach (float2 p in points) { editBounds.min = math.min(editBounds.min, p); editBounds.max = math.max(editBounds.max, p); }
            float margin = math.length(step);
            using (var roads = m_Roads.ToEntityArray(Allocator.Temp))
                foreach (Entity road in roads)
                {
                    var curve = EntityManager.GetComponentData<Game.Net.Curve>(road).m_Bezier;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                    if (!EntityManager.HasComponent<NetGeometryData>(prefab)) continue;
                    float clearance = EntityManager.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth * .5f + margin;
                    Bounds2 bounds = MathUtils.Expand(MathUtils.Bounds(curve).xz, new float2(clearance));
                    if (!MathUtils.Intersect(bounds, editBounds)) continue;
                    foreach (float2 p in points)
                        if (Inside(p, bounds) && MathUtils.Distance(curve.xz, p, out _) < clearance)
                        { reason = "correction intersects road clearance"; return false; }
                }
            using (var buildings = m_Buildings.ToEntityArray(Allocator.Temp))
                foreach (Entity other in buildings)
                {
                    if (other == root || OwnedBy(other, root)) continue;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(other).m_Prefab;
                    if (!EntityManager.HasComponent<ObjectGeometryData>(prefab)) continue;
                    var t = EntityManager.GetComponentData<Transform>(other);
                    Bounds2 bounds = MathUtils.Expand(ObjectUtils.CalculateBounds(t.m_Position, t.m_Rotation,
                        EntityManager.GetComponentData<ObjectGeometryData>(prefab)).xz, new float2(margin));
                    if (!MathUtils.Intersect(bounds, editBounds)) continue;
                    foreach (float2 p in points)
                        if (Inside(p, bounds)) { reason = "correction intersects another building"; return false; }
                }
            using (var nodes = m_Access.ToEntityArray(Allocator.Temp))
                foreach (Entity node in nodes)
                {
                    if (!OwnedBy(node, root)) continue;
                    float2 access = EntityManager.GetComponentData<Game.Net.Node>(node).m_Position.xz;
                    foreach (float2 p in points)
                        if (math.distance(p, access) < margin * 2f)
                        { reason = "correction would change a road-connection node's terrain"; return false; }
                }
            return true;
        }

        private bool OwnedBy(Entity entity, Entity root)
        {
            for (int i = 0; i < 32 && EntityManager.HasComponent<Owner>(entity); i++)
            {
                entity = EntityManager.GetComponentData<Owner>(entity).m_Owner;
                if (entity == root) return true;
            }
            return false;
        }

        private bool RestoreRetiredSite(RenderTexture map)
        {
            using (var entities = m_Journals.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in entities)
                {
                    var site = EntityManager.GetComponentData<SlopeGradeJournal>(entity);
                    bool current = EntityManager.Exists(site.Root) && !EntityManager.HasComponent<Deleted>(site.Root)
                        && EntityManager.HasComponent<PrefabRef>(site.Root) && EntityManager.HasComponent<Transform>(site.Root)
                        && EntityManager.GetComponentData<PrefabRef>(site.Root).m_Prefab == site.Prefab
                        && EntityManager.GetComponentData<Transform>(site.Root).Equals(site.Transform);
                    if (current) continue;
                    if (site.Resolution.x != map.width || site.Resolution.y != map.height
                        || !site.ScaleOffset.Equals(m_Terrain.heightScaleOffset))
                    { EntityManager.DestroyEntity(entity); return true; }
                    ushort[] values = Read(map, site.Rectangle);
                    if (values == null) return true;
                    bool unchanged = true;
                    var pixels = EntityManager.GetBuffer<SlopeGradePixel>(entity);
                    foreach (var pixel in pixels)
                        if (pixel.Index < 0 || pixel.Index >= values.Length || values[pixel.Index] != pixel.After)
                        { unchanged = false; break; }
                    // A later terrain edit invalidates the whole restoration;
                    // restoring only scattered pixels could create new cliffs.
                    if (unchanged)
                    {
                        foreach (var pixel in pixels) values[pixel.Index] = (ushort)pixel.Before;
                        Write(map, site.Rectangle, values, new Bounds2(site.WorldArea.xy, site.WorldArea.zw));
                    }
                    if (EntityManager.Exists(site.Root)) EntityManager.RemoveComponent<SlopeGradeChecked>(site.Root);
                    EntityManager.DestroyEntity(entity);
                    return true;
                }
            return false;
        }

        private void VerifyRenderedTerrain(Entity root)
        {
            if (m_RenderLogs >= 8) return;
            if (!EntityManager.HasComponent<PrefabRef>(root) || !EntityManager.HasComponent<Transform>(root)) return;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(root).m_Prefab;
            if (!SlopeFootprint.TryGet(EntityManager, prefab, out Bounds2 mesh)) return;
            m_Terrain.GetHeightData(true); // drain an older pending read, then obtain the current one
            var data = m_Terrain.GetHeightData(true);
            var transform = EntityManager.GetComponentData<Transform>(root);
            var inverse = math.inverse(transform.m_Rotation);
            using (var journals = m_Journals.ToComponentDataArray<SlopeGradeJournal>(Allocator.Temp))
                foreach (var site in journals)
                {
                    if (site.Root != root) continue;
                    int2 size = site.Rectangle.zw;
                    float2 step = m_Terrain.playableArea / new float2(site.Resolution);
                    float2 origin = m_Terrain.playableOffset + (new float2(site.Rectangle.xy) + .5f) * step;
                    var h = new float[size.x * size.y];
                    var local = new float2[h.Length];
                    for (int z = 0; z < size.y; z++)
                        for (int x = 0; x < size.x; x++)
                        {
                            int i = z * size.x + x;
                            float2 p = origin + new float2(x, z) * step;
                            float3 world = new float3(p.x, transform.m_Position.y, p.y);
                            if (!MountainTerrainAnalyzer.TryGetTerrainHeight(data, world, out h[i])) return;
                            local[i] = math.mul(inverse, world - transform.m_Position).xz;
                        }
                    float grade = MaximumGrade(h, local, size, step, mesh);
                    m_RenderLogs++;
                    Mod.log.Info($"Slope grade rendered readback: root={root.Index}:{root.Version}, frame={UnityEngine.Time.frameCount}, " +
                        $"maxFootprintGrade={grade:P2}, within15={grade <= .150001f}; previous TerrainRender submission, base-LOD only.");
                    return;
                }
        }

        private static ushort[] Read(RenderTexture map, int4 rect)
        {
            var read = AsyncGPUReadback.Request(map, 0, rect.x, rect.z, rect.y, rect.w, 0, 1);
            read.WaitForCompletion();
            if (read.hasError) return null;
            var data = read.GetData<ushort>();
            if (data.Length != rect.z * rect.w) return null;
            return data.ToArray();
        }

        private void Write(RenderTexture map, int4 rect, ushort[] values, Bounds2 area)
        {
            var patch = new Texture2D(rect.z, rect.w, TextureFormat.R16, false, true);
            try
            {
                patch.SetPixelData(values, 0);
                patch.Apply(false, false);
                m_Water.TerrainWillChangeFromBrush(area);
                Graphics.CopyTexture(patch, 0, 0, 0, 0, rect.z, rect.w, map, 0, 0, rect.x, rect.y);
                // Same public invalidation consumers as ApplyBrush. OnAreaChanged
                // queues GroundHeightSystem and the cascade rebuild. RenderCascades
                // records m_LastWrite and triggers fresh CPU/GPU readback afterward.
                m_Terrain.OnAreaChanged(area);
                m_Terrain.UpdateMinMax(default, area);
            }
            finally { UnityEngine.Object.Destroy(patch); }
        }

        private static bool Inside(float2 p, Bounds2 b) => math.all(p >= b.min) && math.all(p <= b.max);
        private static Bounds2 WorldBounds(Transform t, Bounds2 b)
        {
            Bounds2 result = new Bounds2(new float2(float.MaxValue), new float2(float.MinValue));
            for (int i = 0; i < 4; i++)
            {
                float2 p = math.select(b.min, b.max, new bool2((i & 1) != 0, (i & 2) != 0));
                p = (t.m_Position + math.mul(t.m_Rotation, new float3(p.x, 0f, p.y))).xz;
                result.min = math.min(result.min, p); result.max = math.max(result.max, p);
            }
            return result;
        }
        private static float Grade(float[] h, int i, int width, float2 step) =>
            SlopeGradeMath.CellGrade(h[i], h[i + 1], h[i + width], h[i + width + 1], step);
        private static float MaximumGrade(float[] h, float2[] local, int2 size, float2 step, Bounds2 mesh)
        {
            float maximum = 0f;
            for (int z = 0; z < size.y - 1; z++)
                for (int x = 0; x < size.x - 1; x++)
                {
                    int i = z * size.x + x;
                    float2 min = math.min(math.min(local[i], local[i + 1]), math.min(local[i + size.x], local[i + size.x + 1]));
                    float2 max = math.max(math.max(local[i], local[i + 1]), math.max(local[i + size.x], local[i + size.x + 1]));
                    if (MathUtils.Intersect(new Bounds2(min, max), mesh)) maximum = math.max(maximum, Grade(h, i, size.x, step));
                }
            return maximum;
        }
    }
}




