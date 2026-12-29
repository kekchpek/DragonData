using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Defines the binary representation of one replicated value.</summary>
    /// <remarks>Use matching codecs between peers. A reader must read exactly the bytes its writer produced.</remarks>
    public sealed class ReplicationCodec<T> where T : unmanaged
    {
        internal readonly Action<BinaryWriter, T> Write;
        internal readonly Func<BinaryReader, T> Read;

        public ReplicationCodec(Action<BinaryWriter, T> write, Func<BinaryReader, T> read)
        {
            Write = write ?? throw new ArgumentNullException(nameof(write));
            Read = read ?? throw new ArgumentNullException(nameof(read));
        }
    }

    /// <summary>Maps stable network IDs to values and lists in one DragonData environment.</summary>
    /// <remarks>Register matching IDs, field types and codecs on both peers before starting a session.</remarks>
    public sealed class ReplicationScope
    {
        public const int MaximumPayloadBytes = 4 * 1024 * 1024;
        private const int MaximumDecodedBytes = 4 * MaximumPayloadBytes;

        private readonly DragonDataEnvironment environment;
        private readonly Dictionary<ushort, Field> fields = new Dictionary<ushort, Field>();
        private readonly HashSet<(string Container, string Key, Type Type, bool IsList)> registrations =
            new HashSet<(string, string, Type, bool)>();
        private Dictionary<ushort, LatestField> latestFields;
        private bool hasAuthoritativeLists;
        private bool sealedScope;

        public ReplicationScope(DragonDataEnvironment environment)
            => this.environment = environment ?? throw new ArgumentNullException(nameof(environment));

        /// <summary>Registers a scalar and returns its handle in this scope's environment.</summary>
        public Mutable<T> RegisterValue<T>(ushort id, string containerName, string key,
            ReplicationCodec<T> codec, T defaultValue = default) where T : unmanaged
        {
            var address = CheckRegistration(id, containerName, key, codec, isList: false);
            var handle = environment.GetValue(containerName, key, defaultValue);
            fields.Add(id, new ValueField<T>(handle, codec));
            registrations.Add(address);
            return handle;
        }

        /// <summary>Registers a client-written value for latest-value frames and returns its local handle.</summary>
        /// <remarks>Register only fields that the session's client may write. The server skips values rejected
        /// by the optional validator. Write to the handle on the client to publish a new value.</remarks>
        public Mutable<T> RegisterLatestValue<T>(ushort id, string containerName, string key,
            ReplicationCodec<T> codec, T defaultValue = default, Predicate<T> validator = null) where T : unmanaged
        {
            var address = CheckRegistration(id, containerName, key, codec, isList: false);
            var handle = environment.GetValue(containerName, key, defaultValue);
            var field = new LatestField(new ValueField<T>(handle, codec),
                validator == null ? null : value => validator((T)value));
            (latestFields ??= new Dictionary<ushort, LatestField>()).Add(id, field);
            registrations.Add(address);
            return handle;
        }

        /// <summary>Registers a list whose committed contents are replicated as a whole.</summary>
        public BindableList<T> RegisterList<T>(ushort id, string containerName, string key,
            ReplicationCodec<T> codec, int maxElements = 65536) where T : unmanaged
            => RegisterList(id, containerName, key, codec, maxElements, authoritative: false);

        /// <summary>Registers a server-owned list that uses incremental updates between snapshots.</summary>
        /// <remarks>Register the same mode on both peers. Creating a client protects this list from local writes.
        /// On the server, update it through a replication patch.</remarks>
        public BindableList<T> RegisterAuthoritativeList<T>(ushort id, string containerName, string key,
            ReplicationCodec<T> codec, int maxElements = 65536) where T : unmanaged
            => RegisterList(id, containerName, key, codec, maxElements, authoritative: true);

        /// <summary>Registers a server-owned string list with built-in UTF-8 encoding and incremental updates.</summary>
        /// <remarks>Register this list on both peers. The client protects it from local writes.
        /// Update the server list through <see cref="ReplicationPatch.SetStringList"/>.</remarks>
        public BindableStringList RegisterAuthoritativeStringList(ushort id, string containerName, string key,
            int maxElements = 65536)
        {
            if (maxElements < 0 || (long)maxElements * IntPtr.Size > MaximumDecodedBytes)
                throw new ArgumentOutOfRangeException(nameof(maxElements));
            EnsureUnsealed();
            var address = CheckAddress(id, containerName, key, typeof(string), isList: true);
            var handle = environment.GetStringList(containerName, key);
            var field = new StringListField(handle, maxElements);
            field.CheckLength(handle.Count);
            fields.Add(id, field);
            registrations.Add(address);
            hasAuthoritativeLists = true;
            return handle;
        }

        private BindableList<T> RegisterList<T>(ushort id, string containerName, string key,
            ReplicationCodec<T> codec, int maxElements, bool authoritative) where T : unmanaged
        {
            if (maxElements < 0 || !FitsDecodedBudget<T>(maxElements))
                throw new ArgumentOutOfRangeException(nameof(maxElements));
            var address = CheckRegistration(id, containerName, key, codec, isList: true);
            var handle = environment.GetList<T>(containerName, key);
            var field = new UnmanagedListField<T>(handle, codec, maxElements, authoritative);
            field.CheckLength(handle.Count);
            fields.Add(id, field);
            registrations.Add(address);
            hasAuthoritativeLists |= authoritative;
            return handle;
        }

        /// <summary>Creates a group of conditional writes for this scope.</summary>
        public ReplicationPatch CreatePatch() => new ReplicationPatch(this);

        internal void SealClient()
        {
            if (hasAuthoritativeLists && environment.HasActiveBatch)
                throw new InvalidOperationException("Close the active DragonData batch before starting an authoritative list client.");
            EnsureUnsealed();
            sealedScope = true;
            if (hasAuthoritativeLists)
                foreach (var field in fields.Values)
                    field.ProtectClientWrites();
        }

        internal bool RejectPrediction(ReplicationPatch patch)
        {
            if (!hasAuthoritativeLists)
                return false;
            foreach (var id in patch.Writes.Keys)
            {
                if (!GetField(id).IsAuthoritativeList)
                    continue;
                Debug.LogError("DragonData cannot change a server-authoritative list on the client.");
                return true;
            }
            return false;
        }

        internal Dictionary<ushort, object> CaptureServerState()
        {
            EnsureUnsealed();
            var state = new Dictionary<ushort, object>(fields.Count);
            foreach (var field in fields)
                state.Add(field.Key, field.Value.Capture());
            sealedScope = true;
            return state;
        }

        internal void Apply(IReadOnlyDictionary<ushort, object> values, Action onApplied)
        {
            using var batch = environment.BeginBatch();
            foreach (var value in values)
                GetField(value.Key).Stage(batch, value.Value);
            batch.Commit(onApplied);
        }

        internal LatestFrame CaptureLatest(ulong sequence, bool refresh)
        {
            if (latestFields == null)
                return null;

            Dictionary<ushort, object> values = null;
            foreach (var pair in latestFields)
            {
                var field = pair.Value;
                if (!refresh && field.LastSent != null && field.Value.CurrentEquals(field.LastSent))
                    continue;

                (values ??= new Dictionary<ushort, object>()).Add(pair.Key, field.Value.Capture());
            }
            if (values == null)
                return null;

            var frame = LatestFrame.FromOwnedPayload(sequence, Encode(values, latest: true));
            foreach (var pair in values)
                latestFields[pair.Key].LastSent = pair.Value;
            return frame;
        }

        internal bool ApplyLatest(LatestFrame frame, Action onApplied)
        {
            Dictionary<ushort, object> values;
            try
            {
                values = Decode(frame.Payload, requireSnapshot: false, latest: true);
            }
            catch (EndOfStreamException error)
            {
                throw new InvalidDataException("A latest-value frame ended before all fields were read.", error);
            }

            List<(LatestField Field, object Value)> accepted = null;
            foreach (var pair in values)
            {
                var field = latestFields[pair.Key];
                if (frame.Sequence <= field.ReceivedThrough || (field.Validator != null && !field.Validator(pair.Value)))
                    continue;

                (accepted ??= new List<(LatestField, object)>()).Add((field, pair.Value));
            }
            if (accepted == null)
                return false;

            using var batch = environment.BeginBatch();
            foreach (var entry in accepted)
                entry.Field.Value.Stage(batch, entry.Value);
            batch.Commit(() =>
            {
                foreach (var entry in accepted)
                    entry.Field.ReceivedThrough = frame.Sequence;
                onApplied();
            });
            return true;
        }

        internal bool Equal(ushort id, object left, object right)
            => ReferenceEquals(left, right) || GetField(id).Equal(left, right);

        internal bool IsScalar(ushort id) => !GetField(id).IsList;

        internal long MeasurePayload(IReadOnlyDictionary<ushort, object> values)
        {
            long bytes = 0;
            foreach (var value in values)
                bytes += GetField(value.Key).MeasurePayload(value.Value);
            return bytes;
        }

        internal void CheckValueType<T>(ushort id) where T : unmanaged
        {
            if (GetField(id) is not ValueField<T>)
                throw new ArgumentException($"Replicated field {id} is not a value of type '{typeof(T)}'.", nameof(id));
        }

        internal T[] CopyList<T>(ushort id, ReadOnlySpan<T> items)
        {
            if (GetField(id) is not ListField<T> list)
                throw new ArgumentException($"Replicated field {id} is not a list of type '{typeof(T)}'.", nameof(id));
            return list.Copy(items);
        }

        internal byte[] Encode(IReadOnlyDictionary<ushort, object> values, bool latest = false,
            IReadOnlyDictionary<ushort, object> baseline = null)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(values.Count);
            var remainingBytes = MaximumDecodedBytes;
            foreach (var value in values)
            {
                var field = GetField(value.Key, latest);
                field.Charge(ref remainingBytes, value.Value);
                writer.Write(value.Key);
                if (field.IsAuthoritativeList && baseline != null)
                    field.WriteDelta(writer, baseline[value.Key], value.Value);
                else
                    field.Write(writer, value.Value);
                if (stream.Length > MaximumPayloadBytes)
                    throw new InvalidDataException("Replication payload exceeds the configured limit.");
            }
            return stream.ToArray();
        }

        internal Dictionary<ushort, object> Decode(ReadOnlyMemory<byte> payload, bool requireSnapshot, bool latest = false,
            IReadOnlyDictionary<ushort, object> baseline = null)
        {
            if (payload.Length < sizeof(int) || payload.Length > MaximumPayloadBytes)
                throw new InvalidDataException("Invalid replication payload length.");
            if (!MemoryMarshal.TryGetArray(payload, out var segment))
                segment = new ArraySegment<byte>(payload.ToArray());

            using var stream = new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false);
            using var reader = new BinaryReader(stream);
            var count = reader.ReadInt32();
            var fieldCount = latest ? latestFields?.Count ?? 0 : fields.Count;
            if (count < 0 || count > fieldCount || (requireSnapshot && count != fieldCount))
                throw new InvalidDataException("Invalid replicated field count.");

            var state = new Dictionary<ushort, object>(count);
            var remainingBytes = MaximumDecodedBytes;
            for (var index = 0; index < count; index++)
            {
                var id = reader.ReadUInt16();
                var field = FindField(id, latest);
                if (field == null || state.ContainsKey(id))
                    throw new InvalidDataException($"Unknown or repeated replicated field {id}.");
                var value = !requireSnapshot && field.IsAuthoritativeList
                    ? field.ReadDelta(reader, baseline[id], ref remainingBytes)
                    : field.Read(reader, ref remainingBytes);
                state.Add(id, value);
            }
            if (stream.Position != stream.Length)
                throw new InvalidDataException("Replication payload contains trailing bytes.");
            return state;
        }

        private (string, string, Type, bool) CheckRegistration<T>(ushort id, string containerName, string key,
            ReplicationCodec<T> codec, bool isList) where T : unmanaged
        {
            EnsureUnsealed();
            if (codec == null)
                throw new ArgumentNullException(nameof(codec));
            return CheckAddress(id, containerName, key, typeof(T), isList);
        }

        private void EnsureUnsealed()
        {
            if (sealedScope)
                throw new InvalidOperationException("The replication scope already belongs to a session.");
        }

        private (string, string, Type, bool) CheckAddress(ushort id, string containerName, string key,
            Type type, bool isList)
        {
            if (containerName == null)
                throw new ArgumentNullException(nameof(containerName));
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (fields.ContainsKey(id) || latestFields?.ContainsKey(id) == true)
                throw new ArgumentException($"Replicated field {id} is already registered.", nameof(id));
            var address = (containerName, key, type, isList);
            if (registrations.Contains(address))
                throw new ArgumentException("This DragonData entry is already registered.", nameof(key));
            return address;
        }

        private Field GetField(ushort id, bool latest = false)
            => FindField(id, latest) ?? throw new ArgumentException($"Replicated field {id} has not been registered.", nameof(id));

        private Field FindField(ushort id, bool latest)
        {
            if (latest)
                return latestFields != null && latestFields.TryGetValue(id, out var entry) ? entry.Value : null;

            fields.TryGetValue(id, out var field);
            return field;
        }

        private static bool FitsDecodedBudget<T>(int length) where T : unmanaged
            => (long)length * ElementSize<T>.Bytes <= MaximumDecodedBytes;

        private static void ChargeBytes<T>(int length, ref int remaining) where T : unmanaged
            => ChargeBytes((long)length * ElementSize<T>.Bytes, ref remaining);

        private static void ChargeBytes(long bytes, ref int remaining)
        {
            if (bytes > remaining)
                throw new InvalidDataException("Decoded replication payload exceeds the configured limit.");
            remaining -= (int)bytes;
        }

        private static class ElementSize<T> where T : unmanaged
        {
            internal static readonly int Bytes = Measure();

            private static int Measure()
            {
                T value = default;
                return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)).Length;
            }
        }

        private abstract class Field
        {
            internal abstract bool IsList { get; }
            internal virtual bool IsAuthoritativeList => false;
            internal virtual void ProtectClientWrites() { }
            internal abstract object Capture();
            internal abstract bool Equal(object left, object right);
            internal virtual bool CurrentEquals(object value) => Equal(Capture(), value);
            internal abstract void Stage(DragonDataBatch batch, object value);
            internal abstract long MeasurePayload(object value);
            internal abstract void Write(BinaryWriter writer, object value);
            internal abstract object Read(BinaryReader reader, ref int remainingBytes);
            internal virtual void WriteDelta(BinaryWriter writer, object previous, object value)
                => throw new NotSupportedException();
            internal virtual object ReadDelta(BinaryReader reader, object previous, ref int remainingBytes)
                => throw new NotSupportedException();

            internal void Charge(ref int remainingBytes, object value)
                => ChargeBytes(MeasurePayload(value), ref remainingBytes);
        }

        private sealed class LatestField
        {
            internal readonly Field Value;
            internal readonly Predicate<object> Validator;
            internal object LastSent;
            internal ulong ReceivedThrough;

            internal LatestField(Field value, Predicate<object> validator)
            {
                Value = value;
                Validator = validator;
            }
        }

        private sealed class ValueField<T> : Field where T : unmanaged
        {
            private readonly Mutable<T> handle;
            private readonly ReplicationCodec<T> codec;

            internal ValueField(Mutable<T> handle, ReplicationCodec<T> codec)
            {
                this.handle = handle;
                this.codec = codec;
            }

            internal override bool IsList => false;
            internal override object Capture() => handle.Value;
            internal override bool Equal(object left, object right) => EqualityComparer<T>.Default.Equals((T)left, (T)right);
            internal override bool CurrentEquals(object value) => EqualityComparer<T>.Default.Equals(handle.Value, (T)value);

            internal override void Stage(DragonDataBatch batch, object value)
                => batch.Set(handle, (T)value);

            internal override long MeasurePayload(object value) => ElementSize<T>.Bytes;
            internal override void Write(BinaryWriter writer, object value) => codec.Write(writer, (T)value);

            internal override object Read(BinaryReader reader, ref int remainingBytes)
            {
                ChargeBytes<T>(1, ref remainingBytes);
                return codec.Read(reader);
            }
        }

        private abstract class ListField<T> : Field
        {
            private readonly BindableListBase<T> handle;
            private readonly int maxElements;
            private readonly bool authoritative;
            private readonly int slotSize;
            private readonly int deltaMarker;
            private readonly int? snapshotMarker;
            private bool protectedClient;

            protected ListField(BindableListBase<T> handle, int maxElements, bool authoritative, int slotSize,
                int deltaMarker, int? snapshotMarker = null)
            {
                this.handle = handle;
                this.maxElements = maxElements;
                this.authoritative = authoritative;
                this.slotSize = slotSize;
                this.deltaMarker = deltaMarker;
                this.snapshotMarker = snapshotMarker;
            }

            internal override bool IsList => true;
            internal override bool IsAuthoritativeList => authoritative;

            internal override void ProtectClientWrites()
            {
                if (!authoritative)
                    return;
                handle.ProtectFromLocalWrites();
                protectedClient = true;
            }

            internal override object Capture()
                => Copy(handle.GetReadOnlySpan());

            internal T[] Copy(ReadOnlySpan<T> items)
            {
                CheckLength(items.Length);
                ValidateElements(items);
                return items.ToArray();
            }

            internal override bool Equal(object left, object right)
            {
                var previous = (T[])left;
                var next = (T[])right;
                if (previous.Length != next.Length)
                    return false;
                var comparer = EqualityComparer<T>.Default;
                for (var index = 0; index < previous.Length; index++)
                    if (!comparer.Equals(previous[index], next[index]))
                        return false;
                return true;
            }

            internal override void Stage(DragonDataBatch batch, object value)
            {
                var items = (T[])value;
                if (!authoritative)
                {
                    if (!handle.ContentEquals(items))
                        batch.EditList(handle, replicated: false).TakeCopyFrom(items);
                    return;
                }

                var (index, removed, inserted) = FindSplice(handle.GetReadOnlySpan(), items);
                if (removed == 0 && inserted == 0)
                    return;
                var edit = batch.EditList(handle, replicated: protectedClient);
                var replaced = Math.Min(removed, inserted);
                if (replaced != 0)
                    edit.SetRange(index, items.AsSpan(index, replaced));
                if (removed > replaced)
                    edit.RemoveRange(index + replaced, removed - replaced);
                if (inserted > replaced)
                    edit.InsertRange(index + replaced, items.AsSpan(index + replaced, inserted - replaced));
            }

            internal override long MeasurePayload(object value)
            {
                var items = (T[])value;
                return (long)items.Length * slotSize + MeasureElements(items);
            }

            internal override void Write(BinaryWriter writer, object value)
            {
                var items = (T[])value;
                if (snapshotMarker.HasValue)
                    writer.Write(snapshotMarker.Value);
                writer.Write(items.Length);
                WriteElements(writer, items);
            }

            internal override object Read(BinaryReader reader, ref int remainingBytes)
            {
                if (snapshotMarker.HasValue && reader.ReadInt32() != snapshotMarker.Value)
                    throw new InvalidDataException("Invalid replicated list snapshot kind.");
                var count = reader.ReadInt32();
                if (count < 0 || count > maxElements)
                    throw new InvalidDataException("Replicated list exceeds its element limit.");
                ChargeBytes((long)count * slotSize, ref remainingBytes);
                var items = count == 0 ? Array.Empty<T>() : new T[count];
                ReadElements(reader, items, ref remainingBytes);
                return items;
            }

            internal override void WriteDelta(BinaryWriter writer, object previous, object value)
            {
                var items = (T[])value;
                var (index, removed, inserted) = FindSplice((T[])previous, items);
                writer.Write(deltaMarker);
                writer.Write(index);
                writer.Write(removed);
                writer.Write(inserted);
                WriteElements(writer, items.AsSpan(index, inserted));
            }

            internal override object ReadDelta(BinaryReader reader, object previous, ref int remainingBytes)
            {
                var baseline = (T[])previous;
                if (reader.ReadInt32() != deltaMarker)
                    throw new InvalidDataException("Invalid server-authoritative list update kind.");
                var index = reader.ReadInt32();
                var removed = reader.ReadInt32();
                var inserted = reader.ReadInt32();
                var length = (long)baseline.Length - removed + inserted;
                if (index < 0 || index > baseline.Length || removed < 0 || removed > baseline.Length - index ||
                    inserted < 0 || length > maxElements || (removed == 0 && inserted == 0))
                    throw new InvalidDataException("Invalid server-authoritative list update range.");

                var count = (int)length;
                var prefix = baseline.AsSpan(0, index);
                var suffix = baseline.AsSpan(index + removed);
                ChargeBytes((long)count * slotSize + MeasureElements(prefix) + MeasureElements(suffix), ref remainingBytes);
                var result = count == 0 ? Array.Empty<T>() : new T[count];
                prefix.CopyTo(result);
                ReadElements(reader, result.AsSpan(index, inserted), ref remainingBytes);
                suffix.CopyTo(result.AsSpan(index + inserted));
                return result;
            }

            private static (int Index, int Removed, int Inserted) FindSplice(ReadOnlySpan<T> previous, ReadOnlySpan<T> next)
            {
                var comparer = EqualityComparer<T>.Default;
                var sharedLength = Math.Min(previous.Length, next.Length);
                var start = 0;
                while (start < sharedLength && comparer.Equals(previous[start], next[start]))
                    start++;

                var previousEnd = previous.Length;
                var nextEnd = next.Length;
                while (previousEnd > start && nextEnd > start && comparer.Equals(previous[previousEnd - 1], next[nextEnd - 1]))
                {
                    previousEnd--;
                    nextEnd--;
                }
                return (start, previousEnd - start, nextEnd - start);
            }

            internal void CheckLength(int count)
            {
                if (count > maxElements)
                    throw new ArgumentOutOfRangeException(nameof(count), "Replicated list exceeds its element limit.");
            }

            protected virtual void ValidateElements(ReadOnlySpan<T> items) { }
            protected virtual long MeasureElements(ReadOnlySpan<T> items) => 0;
            protected abstract void ReadElements(BinaryReader reader, Span<T> items, ref int remainingBytes);
            protected abstract void WriteElements(BinaryWriter writer, ReadOnlySpan<T> items);
        }

        private sealed class UnmanagedListField<T> : ListField<T> where T : unmanaged
        {
            private readonly ReplicationCodec<T> codec;

            internal UnmanagedListField(BindableList<T> handle, ReplicationCodec<T> codec, int maxElements, bool authoritative)
                : base(handle, maxElements, authoritative, ElementSize<T>.Bytes, deltaMarker: -1)
                => this.codec = codec;

            protected override void ReadElements(BinaryReader reader, Span<T> items, ref int remainingBytes)
            {
                for (var index = 0; index < items.Length; index++)
                    items[index] = codec.Read(reader);
            }

            protected override void WriteElements(BinaryWriter writer, ReadOnlySpan<T> items)
            {
                foreach (var value in items)
                    codec.Write(writer, value);
            }
        }

        private sealed class StringListField : ListField<string>
        {
            internal StringListField(BindableStringList handle, int maxElements)
                : base(handle, maxElements, authoritative: true, slotSize: IntPtr.Size, deltaMarker: -3, snapshotMarker: -2) { }

            protected override void ValidateElements(ReadOnlySpan<string> items)
            {
                var remainingBytes = MaximumDecodedBytes;
                ChargeBytes((long)items.Length * IntPtr.Size, ref remainingBytes);
                foreach (var value in items)
                {
                    StringListEncoding.Validate(value);
                    ChargeBytes(StringListEncoding.GetDecodedSize(value), ref remainingBytes);
                }
            }

            protected override long MeasureElements(ReadOnlySpan<string> items)
            {
                long bytes = 0;
                foreach (var value in items)
                    bytes += StringListEncoding.GetDecodedSize(value);
                return bytes;
            }

            protected override void ReadElements(BinaryReader reader, Span<string> items, ref int remainingBytes)
            {
                for (var index = 0; index < items.Length; index++)
                    items[index] = StringListEncoding.Read(reader, ref remainingBytes);
            }

            protected override void WriteElements(BinaryWriter writer, ReadOnlySpan<string> items)
            {
                foreach (var value in items)
                    StringListEncoding.Write(writer, value);
            }
        }
    }
}
