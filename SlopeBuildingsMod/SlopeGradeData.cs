using Colossal.Serialization.Entities;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace SlopeBuildings
{
    // Persisted on each processed root: no repeated excavation after reload.
    public struct SlopeGradeChecked : IComponentData, ISerializable
    {
        public Entity Prefab;
        public Transform Transform;
        public int Status; // 0 no correction, 1 applied, 2 geometrically unavailable
        public void Serialize<TWriter>(TWriter w) where TWriter : IWriter
        { w.Write(Prefab); Transform.Serialize(w); w.Write(Status); }
        public void Deserialize<TReader>(TReader r) where TReader : IReader
        { r.Read(out Prefab); Transform.Deserialize(r); r.Read(out Status); }
    }

    // Independent journal survives demolition of its building. Restore only
    // pixels still equal to our own written value; never overwrite later edits.
    public struct SlopeGradeJournal : IComponentData, ISerializable
    {
        public Entity Root;
        public Entity Prefab;
        public Transform Transform;
        public int4 Rectangle;
        public int2 Resolution;
        public float2 ScaleOffset;
        public float4 WorldArea;
        public void Serialize<TWriter>(TWriter w) where TWriter : IWriter
        {
            w.Write(Root); w.Write(Prefab); Transform.Serialize(w); w.Write(Rectangle);
            w.Write(Resolution); w.Write(ScaleOffset); w.Write(WorldArea);
        }
        public void Deserialize<TReader>(TReader r) where TReader : IReader
        {
            r.Read(out Root); r.Read(out Prefab); Transform.Deserialize(r); r.Read(out Rectangle);
            r.Read(out Resolution); r.Read(out ScaleOffset); r.Read(out WorldArea);
        }
    }
    [InternalBufferCapacity(0)]
    public struct SlopeGradePixel : IBufferElementData, ISerializable
    {
        public int Index;
        public int Before;
        public int After;
        public void Serialize<TWriter>(TWriter w) where TWriter : IWriter
        { w.Write(Index); w.Write(Before); w.Write(After); }
        public void Deserialize<TReader>(TReader r) where TReader : IReader
        { r.Read(out Index); r.Read(out Before); r.Read(out After); }
    }
}
