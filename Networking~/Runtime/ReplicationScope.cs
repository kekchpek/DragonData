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
    public sealed partial class ReplicationScope
    {
        public const int MaximumPayloadBytes = 4 * 1024 * 1024;
        private const int MaximumDecodedBytes = 4 * MaximumPayloadBytes;

        private readonly DragonDataEnvironment environment;
        private readonly Dictionary<ushort, Field> fields = new Dictionary<ushort, Field>();
        private readonly HashSet<(string Container, string Key, Type Type, bool IsList)> registrations =
            new HashSet<(string, string, Type, bool)>();
        private Dictionary<ushort, LatestField> latestFields;
        private List<(ushort Id, Field Field)> authoritativeLists;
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
        /// On the server, edit the list directly, in a DragonData batch or through a replication patch.</remarks>
        public BindableList<T> RegisterAuthoritativeList<T>(ushort id, string containerName, string key,
            ReplicationCodec<T> codec, int maxElements = 65536) where T : unmanaged
            => RegisterList(id, containerName, key, codec, maxElements, authoritative: true);

        /// <summary>Registers a server-owned string list with built-in UTF-8 encoding and incremental updates.</summary>
        /// <remarks>Register this list on both peers. The client protects it from local writes.
        /// On the server, edit the list directly, in a DragonData batch or through a replication patch.</remarks>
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
            (authoritativeLists ??= new List<(ushort, Field)>()).Add((id, field));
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
            if (authoritative)
                (authoritativeLists ??= new List<(ushort, Field)>()).Add((id, field));
            return handle;
        }

        /// <summary>Creates a group of conditional writes for this scope.</summary>
        public ReplicationPatch CreatePatch() => new ReplicationPatch(this);

        internal bool HasAuthoritativeLists => authoritativeLists != null;

        internal void SealClient()
        {
            if (HasAuthoritativeLists && environment.HasActiveBatch)
                throw new InvalidOperationException("Close the active DragonData batch before starting an authoritative list client.");
            EnsureUnsealed();
            sealedScope = true;
            if (HasAuthoritativeLists)
                foreach (var entry in authoritativeLists)
                    entry.Field.ProtectClientWrites();
        }

        internal bool RejectPrediction(ReplicationPatch patch)
        {
            if (!HasAuthoritativeLists)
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
            var state = new Dictionary<ushort, object>(fields.Count - (authoritativeLists?.Count ?? 0));
            foreach (var field in fields)
            {
                var value = field.Value.Capture();
                if (!field.Value.IsAuthoritativeList)
                    state.Add(field.Key, value);
            }
            if (HasAuthoritativeLists)
                foreach (var entry in authoritativeLists)
                    entry.Field.StartJournal();
            sealedScope = true;
            return state;
        }

        internal Dictionary<ushort, object> CaptureDeltas()
        {
            if (!HasAuthoritativeLists)
                return null;

            Dictionary<ushort, object> updates = null;
            foreach (var entry in authoritativeLists)
            {
                var delta = entry.Field.CaptureDelta();
                if (delta != null)
                    (updates ??= new Dictionary<ushort, object>()).Add(entry.Id, delta);
            }
            return updates;
        }

        internal Dictionary<ushort, object> CaptureSnapshot(Dictionary<ushort, object> state,
            out Dictionary<ushort, object> updates, out bool hasListChanges)
        {
            updates = null;
            hasListChanges = false;
            if (!HasAuthoritativeLists)
                return state;

            var snapshot = new Dictionary<ushort, object>(state);
            updates = new Dictionary<ushort, object>(authoritativeLists.Count);
            foreach (var entry in authoritativeLists)
            {
                hasListChanges |= entry.Field.HasPendingDelta;
                snapshot.Add(entry.Id, entry.Field.CaptureForSnapshot(out var captured));
                updates.Add(entry.Id, captured);
            }
            return snapshot;
        }

        internal void ConsumeDeltas(IReadOnlyDictionary<ushort, object> updates)
        {
            if (updates != null)
                foreach (var entry in updates)
                    GetField(entry.Key).ConsumeDelta(entry.Value);
        }

        internal void Apply(IReadOnlyDictionary<ushort, object> values, Action onApplied,
            IReadOnlyDictionary<ushort, object> listOperations = null)
        {
            using var batch = environment.BeginBatch();
            foreach (var value in values)
            {
                var field = GetField(value.Key);
                if (listOperations != null && listOperations.TryGetValue(value.Key, out var changes))
                    field.StageDelta(batch, changes);
                else
                    field.Stage(batch, value.Value);
            }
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

        internal bool ServerValueEquals(ushort id, IReadOnlyDictionary<ushort, object> state, object expected)
        {
            var field = GetField(id);
            if (field.IsAuthoritativeList)
                return field.CurrentEquals(expected);
            return state.TryGetValue(id, out var current) && (ReferenceEquals(current, expected) || field.Equal(current, expected));
        }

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
            IReadOnlyDictionary<ushort, object> journal = null)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(values.Count + (journal?.Count ?? 0));
            var remainingBytes = MaximumDecodedBytes;
            foreach (var value in values)
            {
                var field = GetField(value.Key, latest);
                field.Charge(ref remainingBytes, value.Value);
                writer.Write(value.Key);
                field.Write(writer, value.Value);
                if (stream.Length > MaximumPayloadBytes)
                    throw new InvalidDataException("Replication payload exceeds the configured limit.");
            }
            if (journal != null)
            {
                foreach (var update in journal)
                {
                    writer.Write(update.Key);
                    GetField(update.Key).WriteJournalDelta(writer, update.Value, ref remainingBytes);
                    if (stream.Length > MaximumPayloadBytes)
                        throw new InvalidDataException("Replication payload exceeds the configured limit.");
                }
            }
            return stream.ToArray();
        }

        internal Dictionary<ushort, object> Decode(ReadOnlyMemory<byte> payload, bool requireSnapshot, bool latest = false,
            IReadOnlyDictionary<ushort, object> baseline = null, Dictionary<ushort, object> listOperations = null)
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
                if (!requireSnapshot && field.IsAuthoritativeList)
                {
                    state.Add(id, field.ReadDelta(reader, baseline[id], ref remainingBytes, out var changes));
                    if (changes != null)
                        listOperations?.Add(id, changes);
                }
                else
                {
                    state.Add(id, field.Read(reader, ref remainingBytes));
                }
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
            internal virtual bool HasPendingDelta => false;
            internal virtual void ProtectClientWrites() { }
            internal virtual void StartJournal() => throw new NotSupportedException();
            internal virtual object CaptureDelta() => throw new NotSupportedException();
            internal virtual object CaptureForSnapshot(out object pendingDelta) => throw new NotSupportedException();
            internal virtual void ConsumeDelta(object delta) => throw new NotSupportedException();
            internal abstract object Capture();
            internal abstract bool Equal(object left, object right);
            internal virtual bool CurrentEquals(object value) => Equal(Capture(), value);
            internal abstract void Stage(DragonDataBatch batch, object value);
            internal virtual void StageDelta(DragonDataBatch batch, object changes) => throw new NotSupportedException();
            internal abstract long MeasurePayload(object value);
            internal abstract void Write(BinaryWriter writer, object value);
            internal abstract object Read(BinaryReader reader, ref int remainingBytes);
            internal virtual void WriteJournalDelta(BinaryWriter writer, object delta, ref int remainingBytes)
                => throw new NotSupportedException();
            internal virtual object ReadDelta(BinaryReader reader, object previous, ref int remainingBytes, out object changes)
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
    }
}
