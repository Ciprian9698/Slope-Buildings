using Colossal.Mathematics;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace SlopeBuildings
{
    internal static class SlopeFootprint
    {
        // Meshes carrying Base generate the foundation. ObjectGeometryData can
        // include the whole lot; do not use its size as the excavation footprint.
        public static bool TryGet(EntityManager em, Entity prefab, out Bounds2 footprint)
        {
            footprint = new Bounds2(new float2(float.MaxValue), new float2(float.MinValue));
            if (!em.HasBuffer<SubMesh>(prefab)) return false;
            bool found = false;
            var meshes = em.GetBuffer<SubMesh>(prefab, true);
            for (int i = 0; i < meshes.Length; i++)
            {
                SubMesh mesh = meshes[i];
                if (!em.HasComponent<MeshData>(mesh.m_SubMesh)) continue;
                var data = em.GetComponentData<MeshData>(mesh.m_SubMesh);
                if ((data.m_State & (MeshFlags.Base | MeshFlags.Decal)) != MeshFlags.Base) continue;
                for (int corner = 0; corner < 8; corner++)
                {
                    float3 p = math.select(data.m_Bounds.min, data.m_Bounds.max,
                        new bool3((corner & 1) != 0, (corner & 2) != 0, (corner & 4) != 0));
                    p = mesh.m_Position + math.mul(mesh.m_Rotation, p);
                    footprint.min = math.min(footprint.min, p.xz);
                    footprint.max = math.max(footprint.max, p.xz);
                }
                found = true;
            }
            return found && math.all(math.isfinite(footprint.min)) && math.all(math.isfinite(footprint.max))
                && math.all(footprint.max - footprint.min > 1f);
        }
    }
}
