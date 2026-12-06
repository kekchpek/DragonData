using System;
using System.IO;
using UnityEngine.Scripting;

namespace Kekchpek.DragonData
{
    internal interface ISaveableObjectSubcontainer { }

    internal sealed class SaveableObjectSubcontainer<T> : Subcontainer<T>, ISaveableObjectSubcontainer
    {
        private const int NullRecord = -1;
        private const int MinimumRecordSize = 1 + sizeof(int);

        [Preserve]
        public SaveableObjectSubcontainer() { }

        internal override void Write(BinaryWriter writer)
        {
            writer.Write(Count);
            if (Count == 0)
                return;

            using var payload = new MemoryStream();
            var values = Values;
            foreach (var pair in Indexes)
            {
                var name = pair.Key;
                var value = values[pair.Value];
                writer.Write(name);
                if (value is null)
                {
                    writer.Write(NullRecord);
                    continue;
                }

                if (value.GetType() != typeof(T))
                    throw new InvalidOperationException($"DragonData entry '{name}' must contain an instance of '{typeof(T)}' to be saved.");

                payload.SetLength(0);
                using (var objectWriter = new BinaryWriter(payload, TextEncoding, leaveOpen: true))
                    ((ISaveableObject)value).Save(objectWriter);

                var length = (int)payload.Length;
                writer.Write(length);
                writer.Write(payload.GetBuffer(), 0, length);
            }
        }

        internal override void Read(BinaryReader reader)
        {
            var stream = reader.BaseStream;
            var count = reader.ReadInt32();
            if (count < 0 || count * (long)MinimumRecordSize > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid DragonData object count.");

            for (var index = 0; index < count; index++)
            {
                var name = reader.ReadString();
                if (TryGetValue(name, out _))
                    throw new InvalidDataException($"Repeated DragonData object key: '{name}'.");

                var length = reader.ReadInt32();
                var remainingRecords = count - index - 1;
                var available = stream.Length - stream.Position - remainingRecords * (long)MinimumRecordSize;
                if (length < NullRecord || Math.Max(0, length) > available)
                    throw new InvalidDataException($"Invalid DragonData object length for '{name}'.");

                T value = default;
                if (length != NullRecord)
                {
                    value = Activator.CreateInstance<T>();
                    using var payload = new ObjectPayloadStream(stream, length);
                    using var objectReader = new BinaryReader(payload, TextEncoding, leaveOpen: true);
                    ((ISaveableObject)value).Load(objectReader);
                    if (payload.Position != payload.Length)
                        throw new InvalidDataException($"DragonData object '{name}' did not consume its saved data.");
                }

                EnsureValue(name, in value);
            }
        }
    }

    internal sealed class ObjectPayloadStream : Stream
    {
        private readonly long start;
        private Stream source;

        internal ObjectPayloadStream(Stream source, int length)
        {
            this.source = source;
            start = source.Position;
            Length = length;
        }

        private Stream Source => source ?? throw new ObjectDisposedException(nameof(ObjectPayloadStream));
        public override bool CanRead => source != null;
        public override bool CanSeek => source != null;
        public override bool CanWrite => false;
        public override long Length { get; }

        public override long Position
        {
            get => Source.Position - start;
            set
            {
                if (value < 0 || value > Length)
                    throw new ArgumentOutOfRangeException(nameof(value));
                Source.Position = start + value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var requested = buffer.AsSpan(offset, count);
            return Source.Read(buffer, offset, (int)Math.Min(requested.Length, Length - Position));
        }

        public override int Read(Span<byte> buffer)
            => Source.Read(buffer.Slice(0, (int)Math.Min(buffer.Length, Length - Position)));

        public override int ReadByte() => Position < Length ? Source.ReadByte() : -1;

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(Position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return Position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                source = null;
            base.Dispose(disposing);
        }
    }
}
