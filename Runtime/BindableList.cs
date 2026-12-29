using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine.Scripting;

namespace Kekchpek.DragonData
{
    /// <summary>An observable, array-backed list of persistable unmanaged values.</summary>
    /// <remarks>Use the list on one thread. Use the owning environment's write batch to group edits.</remarks>
    public sealed class BindableList<T> : BindableListBase<T> where T : unmanaged
    {
        private const int IoChunkSize = 64 * 1024;
        private const byte FormatVersion = 1;

        [Preserve]
        public BindableList() : this(0) { }

        public BindableList(int capacity) : base(capacity) { }

        /// <summary>Copies the supplied values into a new list.</summary>
        public BindableList(T[] initialBuffer) : base(initialBuffer) { }

        private protected override TypeMetadata Metadata => TypeMetadata.For<T>();

        private protected override void WriteHeader(BinaryWriter writer)
        {
            var metadata = TypeMetadata.For<T>();
            writer.Write(FormatVersion);
            writer.Write(BitConverter.IsLittleEndian);
            metadata.Write(writer);
        }

        private protected override void ReadHeader(BinaryReader reader)
        {
            if (reader.ReadByte() != FormatVersion)
                throw new InvalidDataException("Unsupported DragonData BindableList version.");
            if (reader.ReadByte() != (BitConverter.IsLittleEndian ? 1 : 0))
                throw new InvalidDataException("The BindableList byte order differs from this platform.");
            if (!TypeMetadata.For<T>().Matches(TypeMetadata.Read(reader)))
                throw new InvalidDataException($"Saved metadata does not match BindableList element type '{typeof(T).FullName}'.");
        }

        // Compare persisted bytes without invoking user equality code during a container update.
        private protected override bool PersistedContentEquals(ReadOnlySpan<T> other)
            => MemoryMarshal.AsBytes(GetReadOnlySpan()).SequenceEqual(MemoryMarshal.AsBytes(other));

        private protected override void WriteData(BinaryWriter writer)
        {
            var bytes = MemoryMarshal.AsBytes(GetReadOnlySpan());
            writer.Write(Count);
            while (!bytes.IsEmpty)
            {
                var length = Math.Min(IoChunkSize, bytes.Length);
                writer.Write(bytes.Slice(0, length));
                bytes = bytes.Slice(length);
            }
        }

        private protected override T[] ReadData(BinaryReader reader)
        {
            var count = reader.ReadInt32();
            var stream = reader.BaseStream;
            var elementSize = TypeMetadata.For<T>().Size;
            var bytes = (long)count * elementSize;
            var seekable = stream.CanSeek;
            if (count < 0 || bytes > int.MaxValue || (seekable && bytes > stream.Length - stream.Position))
                throw new InvalidDataException("Invalid DragonData BindableList element count.");

            // Grow with the data on streams where the declared count cannot be checked against the length.
            var initialCount = seekable ? count : Math.Min(count, Math.Max(1, IoChunkSize / elementSize));
            var incoming = initialCount == 0 ? Array.Empty<T>() : new T[initialCount];
            var position = 0;
            while (position < count)
            {
                ReadItems(stream, incoming.AsSpan(position));
                position = incoming.Length;
                if (position < count)
                    Array.Resize(ref incoming, (int)Math.Min(count, (long)position * 2));
            }
            return incoming;
        }

        private static void ReadItems(Stream stream, Span<T> items)
        {
            var bytes = MemoryMarshal.AsBytes(items);
            while (!bytes.IsEmpty)
            {
                var read = stream.Read(bytes.Slice(0, Math.Min(IoChunkSize, bytes.Length)));
                if (read == 0)
                    throw new EndOfStreamException("Incomplete DragonData BindableList elements.");
                bytes = bytes.Slice(read);
            }
        }
    }
}
