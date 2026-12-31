using System.Reflection;
using Colossal.Serialization.Entities;
using Colossal.Mathematics;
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

namespace SlopeBuildings
{
    // Normally exists only between two Modification2 systems. Serialize the
    // ownership marker defensively so interrupted saves can release our pin.
    public struct SlopeAccessHeightPin : IComponentData, IEmptySerializable { }

    public sealed partial class SlopeAccessHeightGuard : GameSystemBase
    {
        private GroundHeightSystem m_Ground;
        private EntityQuery m_Nodes, m_Pins;
        // Read-only inspection of the exact installed GroundHeightSystem fields.
        // There is no public ready-areas accessor. No private data is modified.
        private static readonly FieldInfo Ready = typeof(GroundHeightSystem).GetField("m_ReadyUpdates", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo Work = typeof(GroundHeightSystem).GetField("m_UpdateDeps", BindingFlags.Instance | BindingFlags.NonPublic);
        private float m_NextLog;
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Ground = World.GetOrCreateSystemManaged<GroundHeightSystem>();
            m_Nodes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.LocalConnect>(), ComponentType.ReadOnly<Game.Net.Node>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Owner>(), ComponentType.Exclude<Game.Net.Elevation>(),
                ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            m_Pins = GetEntityQuery(ComponentType.ReadOnly<SlopeAccessHeightPin>());
            if (Ready == null || Work == null) Mod.log.Warn("Slope access height guard unavailable: GroundHeightSystem layout changed.");
        }
        protected override void OnUpdate()
        {
            ReleasePins(); // also releases any pin restored by an interrupted save
            if (Ready == null || Work == null) return;
            ((JobHandle)Work.GetValue(m_Ground)).Complete();
            var areas = (NativeList<Bounds2>)Ready.GetValue(m_Ground);
            if (!areas.IsCreated || areas.Length == 0) return;
            int count = 0;
            using (var nodes = m_Nodes.ToEntityArray(Allocator.Temp))
                foreach (Entity node in nodes)
                {
                    float3 position = EntityManager.GetComponentData<Game.Net.Node>(node).m_Position;
                    bool relevant = false;
                    for (int i = 0; i < areas.Length; i++)
                        relevant |= math.all(position.xz >= areas[i].min - 16f) && math.all(position.xz <= areas[i].max + 16f);
                    if (!relevant) continue;
                    Entity root = Root(node);
                    if (root == Entity.Null) continue;
                    Entity rootPrefab = EntityManager.GetComponentData<PrefabRef>(root).m_Prefab;
                    if (!EntityManager.HasComponent<SpawnableBuildingData>(rootPrefab)) continue;
                    Entity road = EntityManager.GetComponentData<Building>(root).m_RoadEdge;
                    if (!EntityManager.HasBuffer<Game.Net.ConnectedNode>(road) || !EntityManager.HasComponent<Game.Net.Curve>(road)) continue;
                    bool linked = false;
                    foreach (var connection in EntityManager.GetBuffer<Game.Net.ConnectedNode>(road)) linked |= connection.m_Node == node;
                    if (!linked) continue;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(node).m_Prefab;
                    if (!EntityManager.HasComponent<LocalConnectData>(prefab)) continue;
                    var curve = EntityManager.GetComponentData<Game.Net.Curve>(road).m_Bezier;
                    MathUtils.Distance(curve.xz, position.xz, out float t);
                    float delta = MathUtils.Position(curve, t).y - position.y;
                    if (!MathUtils.Intersect(EntityManager.GetComponentData<LocalConnectData>(prefab).m_HeightRange, delta)) continue;
                    // GroundHeightSystem checks component PRESENCE to preserve
                    // this node and the endpoints of incident curves. Remove it
                    // immediately afterward, before NodeAlign/LaneSystem see it.
                    EntityManager.AddComponent<SlopeAccessHeightPin>(node);
                    EntityManager.AddComponentData(node, new Game.Net.Elevation(float2.zero));
                    count++;
                }
            if (count != 0 && UnityEngine.Time.unscaledTime >= m_NextLog)
            {
                Mod.log.Info($"Slope access height guard: preserved={count} already-connected zoned nodes during GroundHeightSystem; no node moved.");
                m_NextLog = UnityEngine.Time.unscaledTime + 30f;
            }
        }
        private Entity Root(Entity entity)
        {
            for (int i = 0; i < 32 && EntityManager.HasComponent<Owner>(entity); i++)
            {
                entity = EntityManager.GetComponentData<Owner>(entity).m_Owner;
                if (EntityManager.HasComponent<Building>(entity) && EntityManager.HasComponent<SlopeBuildingTag>(entity)
                    && EntityManager.HasComponent<PrefabRef>(entity) && !EntityManager.HasComponent<Owner>(entity)) return entity;
            }
            return Entity.Null;
        }
        public void ReleasePins()
        {
            // Structural change completes GroundHeightSystem's scheduled jobs
            // before removing the temporary component. Its terrain batch is done.
            using (var pins = m_Pins.ToEntityArray(Allocator.Temp))
                foreach (Entity node in pins)
                {
                    EntityManager.RemoveComponent<Game.Net.Elevation>(node);
                    EntityManager.RemoveComponent<SlopeAccessHeightPin>(node);
                }
        }
    }
    public sealed partial class SlopeAccessHeightRelease : GameSystemBase
    {
        private SlopeAccessHeightGuard m_Guard;
        protected override void OnCreate()
        { base.OnCreate(); m_Guard = World.GetOrCreateSystemManaged<SlopeAccessHeightGuard>(); }
        protected override void OnUpdate() => m_Guard.ReleasePins();
    }
}

