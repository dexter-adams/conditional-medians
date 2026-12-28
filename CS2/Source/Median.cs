using Colossal.Serialization.Entities;
using Unity.Entities;

namespace ConditionalMedians2
{
    // Saved on the junction entity, whose identity is remapped by the game's serializer.
    public struct MedianPlacement : IComponentData, ISerializable
    {
        public Entity FirstRoad;
        public Entity SecondRoad;

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(FirstRoad);
            writer.Write(SecondRoad);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out FirstRoad);
            reader.Read(out SecondRoad);
        }
    }

    public struct ClosedMedian : IComponentData, ISerializable
    {
        public Entity FirstRoad;
        public Entity SecondRoad;

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(FirstRoad);
            writer.Write(SecondRoad);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out FirstRoad);
            reader.Read(out SecondRoad);
        }
    }
}
