using System.Collections.Generic;
using System.Text;
using Colossal.Mathematics;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace SlopeBuildings
{
    // Read-only diagnostics for real failing instances, including old saves and
    // late redevelopment. No notification deletion or connectivity fabrication.
    public sealed partial class SlopeLifecycleDiagnostics : GameSystemBase
    {
        private EntityQuery m_Roots, m_Nodes, m_Config, m_Icons;
        private readonly HashSet<Entity> m_Reported = new HashSet<Entity>();
        private float m_Next;
        private int m_ErrorReports;
        private PrefabSystem m_Prefabs;
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Roots = GetEntityQuery(ComponentType.ReadOnly<SlopeBuildingTag>(), ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<IconElement>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Game.Objects.UnderConstruction>());
            m_Nodes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.LocalConnect>(), ComponentType.ReadOnly<Game.Net.Node>(),
                ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            m_Config = GetEntityQuery(ComponentType.ReadOnly<TrafficConfigurationData>());
            m_Icons = GetEntityQuery(ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Target>(), ComponentType.ReadOnly<PrefabRef>());
        }
        protected override void OnUpdate()
        {
            if (UnityEngine.Time.unscaledTime < m_Next) return;
            m_Next = UnityEngine.Time.unscaledTime + 10f;
            if (!m_Config.IsEmptyIgnoreFilter && m_Reported.Count < 8)
            {
                using (var configs = m_Config.ToComponentDataArray<TrafficConfigurationData>(Allocator.Temp))
                using (var roots = m_Roots.ToEntityArray(Allocator.Temp))
                    foreach (Entity root in roots)
                    {
                        if (m_Reported.Contains(root)) continue;
                        bool car = false, ped = false;
                        foreach (var item in EntityManager.GetBuffer<IconElement>(root))
                        {
                            if (!EntityManager.HasComponent<PrefabRef>(item.m_Icon)) continue;
                            Entity prefab = EntityManager.GetComponentData<PrefabRef>(item.m_Icon).m_Prefab;
                            car |= prefab == configs[0].m_CarConnectionNotification;
                            ped |= prefab == configs[0].m_PedestrianConnectionNotification;
                        }
                        if (!car && !ped) continue;
                        Report(root, car, ped);
                        m_Reported.Add(root);
                        break;
                    }
            }
            if (m_ErrorReports >= 8) return;
            using (var icons = m_Icons.ToEntityArray(Allocator.Temp))
                foreach (Entity icon in icons)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab;
                    if (!EntityManager.HasComponent<ToolErrorData>(prefab)) continue;
                    Entity target = EntityManager.GetComponentData<Target>(icon).m_Target;
                    Entity root = ProtectedRoot(target);
                    if (root == Entity.Null) continue;
                    var error = EntityManager.GetComponentData<ToolErrorData>(prefab).m_Error;
                    Mod.log.Info($"Slope placement validation: target={target.Index}:{target.Version}, protectedRoot={root.Index}:{root.Version}, " +
                        $"error={error}, iconPrefab={m_Prefabs.GetPrefabName(prefab)}, frame={UnityEngine.Time.frameCount}; vanilla validation retained.");
                    m_ErrorReports++;
                    break;
                }
        }
        private Entity ProtectedRoot(Entity entity)
        {
            for (int depth = 0; depth < 32 && EntityManager.Exists(entity); depth++)
            {
                if (EntityManager.HasComponent<SlopeBuildingTag>(entity)) return entity;
                if (EntityManager.HasComponent<Temp>(entity))
                {
                    Entity original = EntityManager.GetComponentData<Temp>(entity).m_Original;
                    if (EntityManager.HasComponent<SlopeBuildingTag>(original)) return original;
                }
                if (!EntityManager.HasComponent<Owner>(entity)) break;
                entity = EntityManager.GetComponentData<Owner>(entity).m_Owner;
            }
            return Entity.Null;
        }
        private void Report(Entity root, bool car, bool ped)
        {
            Entity road = EntityManager.GetComponentData<Building>(root).m_RoadEdge;
            var text = new StringBuilder();
            int count = 0;
            if (EntityManager.HasComponent<Game.Net.Curve>(road))
            {
                var curve = EntityManager.GetComponentData<Game.Net.Curve>(road).m_Bezier;
                using (var nodes = m_Nodes.ToEntityArray(Allocator.Temp))
                    foreach (Entity node in nodes)
                    {
                        if (ProtectedRoot(node) != root) continue;
                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(node).m_Prefab;
                        if (!EntityManager.HasComponent<LocalConnectData>(prefab)) continue;
                        var position = EntityManager.GetComponentData<Game.Net.Node>(node).m_Position;
                        float horizontal = MathUtils.Distance(curve.xz, position.xz, out float t);
                        float dy = MathUtils.Position(curve, t).y - position.y;
                        var range = EntityManager.GetComponentData<LocalConnectData>(prefab).m_HeightRange;
                        bool connected = false;
                        if (EntityManager.HasBuffer<Game.Net.ConnectedNode>(road))
                            foreach (var link in EntityManager.GetBuffer<Game.Net.ConnectedNode>(road)) connected |= link.m_Node == node;
                        text.Append($" node={node.Index}:{node.Version}/{m_Prefabs.GetPrefabName(prefab)}, y={position.y:F2}, roadDeltaY={dy:F2}, " +
                            $"allowed={range.min:F2}..{range.max:F2}, heightOK={MathUtils.Intersect(range, dy)}, horizontal={horizontal:F2}, frontRoadLink={connected};");
                        if (++count == 6) break;
                    }
            }
            Mod.log.Info($"Slope persistent access failure: root={root.Index}:{root.Version}, car={car}, pedestrian={ped}, " +
                $"road={road.Index}:{road.Version}, frame={UnityEngine.Time.frameCount}, phase=ModificationEnd;{text}");
        }
    }
}

