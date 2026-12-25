using System;
using System.Buffers.Binary;
using System.IO;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>A numbered game command. The registered server handler validates and executes it.</summary>
    public readonly struct ReplicationInput
    {
        private readonly byte[] payload;

        public ReplicationInput(ulong sequence, ushort commandId, ReadOnlyMemory<byte> payload)
        {
            if (sequence == 0)
                throw new ArgumentOutOfRangeException(nameof(sequence));
            if (payload.Length > ReplicationWire.MaximumCommandBytes)
                throw new ArgumentOutOfRangeException(nameof(payload));
            Sequence = sequence;
            CommandId = commandId;
            this.payload = payload.ToArray();
        }

        public ulong Sequence { get; }
        public ushort CommandId { get; }
        public ReadOnlyMemory<byte> Payload => payload;
    }

    /// <summary>Authoritative changes or a complete snapshot at a known input processing position.</summary>
    public sealed class StateFrame
    {
        private readonly byte[] payload;

        public StateFrame(ulong baseRevision, ulong revision, ulong processedThrough, bool isSnapshot, ReadOnlyMemory<byte> payload)
        {
            if (baseRevision > revision || (isSnapshot && baseRevision != 0))
                throw new ArgumentOutOfRangeException(nameof(baseRevision));
            if (payload.Length > ReplicationScope.MaximumPayloadBytes)
                throw new ArgumentOutOfRangeException(nameof(payload));
            BaseRevision = baseRevision;
            Revision = revision;
            ProcessedThrough = processedThrough;
            IsSnapshot = isSnapshot;
            this.payload = payload.ToArray();
        }

        public ulong BaseRevision { get; }
        public ulong Revision { get; }
        public ulong ProcessedThrough { get; }
        public bool IsSnapshot { get; }
        public ReadOnlyMemory<byte> Payload => payload;
    }

    /// <summary>A numbered batch of latest-value updates for a single session.</summary>
    /// <remarks>Each field is a complete value, so frames can be lost or received out of order.</remarks>
    public sealed class LatestFrame
    {
        public LatestFrame(ulong sequence, ReadOnlyMemory<byte> payload) : this(sequence, payload, copyPayload: true) { }

        private LatestFrame(ulong sequence, ReadOnlyMemory<byte> payload, bool copyPayload)
        {
            if (sequence == 0)
                throw new ArgumentOutOfRangeException(nameof(sequence));
            if (payload.Length > ReplicationScope.MaximumPayloadBytes)
                throw new ArgumentOutOfRangeException(nameof(payload));
            Sequence = sequence;
            Payload = copyPayload ? payload.ToArray() : payload;
        }

        internal static LatestFrame FromOwnedPayload(ulong sequence, byte[] payload)
            => new LatestFrame(sequence, payload ?? throw new ArgumentNullException(nameof(payload)), copyPayload: false);

        public ulong Sequence { get; }
        public ReadOnlyMemory<byte> Payload { get; }
    }

    /// <summary>Requests a snapshot of the scope bound to this session.</summary>
    public readonly struct ResyncRequest
    {
        public ResyncRequest(ulong knownRevision, ulong afterInputSequence)
        {
            KnownRevision = knownRevision;
            AfterInputSequence = afterInputSequence;
        }

        public ulong KnownRevision { get; }
        public ulong AfterInputSequence { get; }
    }

    /// <summary>Encodes one replication message per packet.</summary>
    /// <remarks>Commands, state frames and resync requests use reliable, ordered delivery. Latest frames support unreliable, unordered delivery.</remarks>
    public static class ReplicationWire
    {
        public const int MaximumCommandBytes = 64 * 1024;

        private const byte Version = 1;
        private const byte InputKind = 1;
        private const byte DeltaKind = 2;
        private const byte SnapshotKind = 3;
        private const byte ResyncKind = 4;
        private const byte LatestKind = 5;
        private const int InputHeader = 12;
        private const int StateHeader = 26;
        private const int ResyncHeader = 18;
        private const int LatestHeader = 10;

        public static byte[] Encode(ReplicationInput input)
        {
            if (input.Sequence == 0)
                throw new ArgumentException("An input must have a positive sequence.", nameof(input));
            var packet = Create(InputKind, InputHeader + input.Payload.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(2), input.Sequence);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(10), input.CommandId);
            input.Payload.Span.CopyTo(packet.AsSpan(InputHeader));
            return packet;
        }

        public static byte[] Encode(StateFrame frame)
        {
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            var packet = Create(frame.IsSnapshot ? SnapshotKind : DeltaKind, StateHeader + frame.Payload.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(2), frame.BaseRevision);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(10), frame.Revision);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(18), frame.ProcessedThrough);
            frame.Payload.Span.CopyTo(packet.AsSpan(StateHeader));
            return packet;
        }

        public static byte[] Encode(ResyncRequest request)
        {
            var packet = Create(ResyncKind, ResyncHeader);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(2), request.KnownRevision);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(10), request.AfterInputSequence);
            return packet;
        }

        public static byte[] Encode(LatestFrame frame)
        {
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            var packet = Create(LatestKind, LatestHeader + frame.Payload.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(2), frame.Sequence);
            frame.Payload.Span.CopyTo(packet.AsSpan(LatestHeader));
            return packet;
        }

        public static ReplicationInput DecodeInput(ReadOnlyMemory<byte> packet)
        {
            var bytes = Validate(packet, InputHeader, MaximumCommandBytes);
            if (bytes[1] != InputKind)
                throw new InvalidDataException("Expected a replication input.");
            var sequence = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(2));
            if (sequence == 0)
                throw new InvalidDataException("A replication input must have a positive sequence.");
            return new ReplicationInput(sequence, BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(10)), packet.Slice(InputHeader));
        }

        public static StateFrame DecodeState(ReadOnlyMemory<byte> packet)
        {
            var bytes = Validate(packet, StateHeader, ReplicationScope.MaximumPayloadBytes);
            var snapshot = bytes[1] == SnapshotKind;
            if (bytes[1] != DeltaKind && !snapshot)
                throw new InvalidDataException("Expected a replication state frame.");
            var baseRevision = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(2));
            var revision = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(10));
            if (baseRevision > revision || (snapshot && baseRevision != 0))
                throw new InvalidDataException("Invalid replication frame revisions.");
            return new StateFrame(baseRevision, revision, BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(18)),
                snapshot, packet.Slice(StateHeader));
        }

        public static ResyncRequest DecodeResync(ReadOnlyMemory<byte> packet)
        {
            var bytes = Validate(packet, ResyncHeader, 0);
            if (bytes[1] != ResyncKind)
                throw new InvalidDataException("Expected a replication resync request.");
            return new ResyncRequest(BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(2)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(10)));
        }

        public static LatestFrame DecodeLatest(ReadOnlyMemory<byte> packet)
        {
            var bytes = Validate(packet, LatestHeader, ReplicationScope.MaximumPayloadBytes);
            if (bytes[1] != LatestKind)
                throw new InvalidDataException("Expected a latest-value frame.");
            var sequence = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(2));
            if (sequence == 0)
                throw new InvalidDataException("A latest-value frame must have a positive sequence.");
            return new LatestFrame(sequence, packet.Slice(LatestHeader));
        }

        private static byte[] Create(byte kind, int size)
        {
            var packet = new byte[size];
            packet[0] = Version;
            packet[1] = kind;
            return packet;
        }

        private static ReadOnlySpan<byte> Validate(ReadOnlyMemory<byte> packet, int headerBytes, int maximumPayload)
        {
            var bytes = packet.Span;
            if (bytes.Length < headerBytes || bytes.Length - headerBytes > maximumPayload || bytes[0] != Version)
                throw new InvalidDataException("Invalid replication packet size or version.");
            return bytes;
        }
    }
}
