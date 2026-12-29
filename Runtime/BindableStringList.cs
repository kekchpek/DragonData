using System;
using System.IO;

namespace Kekchpek.DragonData
{
    /// <summary>An observable list of persistable strings, including null and empty strings.</summary>
    /// <remarks>Use the list on one thread. Use the owning environment's write batch to group edits.</remarks>
    public sealed class BindableStringList : BindableListBase<string>
    {
        private const byte FormatVersion = 2;
        private const int InitialStreamingCapacity = 1024;

        public BindableStringList() : this(0) { }

        public BindableStringList(int capacity) : base(capacity) { }

        /// <summary>Copies the supplied strings into a new list.</summary>
        public BindableStringList(string[] initialBuffer) : base(initialBuffer) { }

        private protected override TypeMetadata Metadata => null;

        private protected override void WriteHeader(BinaryWriter writer) => writer.Write(FormatVersion);

        private protected override void ReadHeader(BinaryReader reader)
        {
            if (reader.ReadByte() != FormatVersion)
                throw new InvalidDataException("Unsupported DragonData BindableStringList version.");
        }

        private protected override void WriteData(BinaryWriter writer)
        {
            writer.Write(Count);
            foreach (var item in GetReadOnlySpan())
                StringListEncoding.Write(writer, item);
        }

        private protected override string[] ReadData(BinaryReader reader)
        {
            var count = reader.ReadInt32();
            var stream = reader.BaseStream;
            var seekable = stream.CanSeek;
            if (count < 0 || (seekable && (long)count * sizeof(int) > stream.Length - stream.Position))
                throw new InvalidDataException("Invalid DragonData BindableStringList element count.");

            var initialCount = seekable ? count : Math.Min(count, InitialStreamingCapacity);
            var incoming = initialCount == 0 ? Array.Empty<string>() : new string[initialCount];
            for (var index = 0; index < count; index++)
            {
                if (index == incoming.Length)
                    Array.Resize(ref incoming, (int)Math.Min(count, (long)incoming.Length * 2));
                incoming[index] = StringListEncoding.Read(reader);
            }
            return incoming;
        }
    }
}
