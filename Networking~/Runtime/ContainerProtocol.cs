using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Kekchpek.DragonData.Networking
{
    internal static class ContainerProtocol
    {
        private const byte Version = 1;
        internal const int MaximumContainers = 64;
        private const int MaximumNameBytes = 512;
        private static readonly UTF8Encoding Text = new UTF8Encoding(false, true);

        internal enum Kind : byte { Subscribe = 1, State, Command, Rejected }

        internal static HashSet<string> ValidateNames(DragonDataEnvironment environment, string[] containers)
        {
            if (containers == null)
                throw new ArgumentNullException(nameof(containers));
            if (containers.Length == 0 || containers.Length > MaximumContainers)
                throw new ArgumentException($"Select between 1 and {MaximumContainers} containers.", nameof(containers));

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in containers)
            {
                environment.GetContainerRevision(name);
                if (Text.GetByteCount(name) > MaximumNameBytes || !names.Add(name))
                    throw new ArgumentException("Container names must be distinct and fit in the subscription packet.", nameof(containers));
            }
            return names;
        }

        internal static byte[] Subscribe(HashSet<string> containers)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Text);
            WriteHeader(writer, Kind.Subscribe);
            writer.Write((ushort)containers.Count);
            foreach (var name in containers)
                WriteName(writer, name);
            return stream.ToArray();
        }

        internal static HashSet<string> ReadSubscription(byte[] packet)
        {
            using var reader = Open(packet, Kind.Subscribe);
            var count = ReadCount(reader);
            if (count == 0)
                throw new InvalidDataException("A subscription must select at least one container.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < count; index++)
                if (!names.Add(ReadName(reader)))
                    throw new InvalidDataException("Repeated container in subscription.");
            RequireEnd(reader);
            return names;
        }

        internal static byte[] State(ulong processedThrough, IReadOnlyDictionary<string, byte[]> snapshots)
        {
            var size = 2L + sizeof(ulong) + sizeof(ushort);
            foreach (var pair in snapshots)
                size += sizeof(ushort) + Text.GetByteCount(pair.Key) + sizeof(int) + (long)pair.Value.Length;
            if (size > ContainerTcpPeer.MaximumFrameBytes)
                throw new InvalidDataException("The selected container snapshots exceed the TCP frame limit.");

            var packet = new byte[(int)size];
            using var stream = new MemoryStream(packet, writable: true);
            using var writer = new BinaryWriter(stream, Text);
            WriteHeader(writer, Kind.State);
            writer.Write(processedThrough);
            writer.Write((ushort)snapshots.Count);
            foreach (var pair in snapshots)
            {
                WriteName(writer, pair.Key);
                writer.Write(pair.Value.Length);
                writer.Write(pair.Value);
            }
            return packet;
        }

        internal static Dictionary<string, byte[]> ReadState(byte[] packet, HashSet<string> selected,
            bool initial, out ulong processedThrough)
        {
            using var reader = Open(packet, Kind.State);
            processedThrough = reader.ReadUInt64();
            var count = ReadCount(reader);
            if (count > selected.Count || (initial && count != selected.Count))
                throw new InvalidDataException("The snapshot does not match the requested containers.");

            var snapshots = new Dictionary<string, byte[]>(count, StringComparer.Ordinal);
            for (var index = 0; index < count; index++)
            {
                var name = ReadName(reader);
                if (!selected.Contains(name) || snapshots.ContainsKey(name))
                    throw new InvalidDataException("An unexpected container appeared in a snapshot.");
                var length = reader.ReadInt32();
                if (length <= 0 || length > DragonDataEnvironment.MaximumContainerSnapshotBytes ||
                    length > reader.BaseStream.Length - reader.BaseStream.Position)
                    throw new InvalidDataException("Invalid container snapshot size.");
                snapshots.Add(name, reader.ReadBytes(length));
            }
            RequireEnd(reader);
            return snapshots;
        }

        internal static byte[] Command(ReplicationInput input)
        {
            var payload = ReplicationWire.Encode(input);
            var packet = new byte[payload.Length + 2];
            packet[0] = Version;
            packet[1] = (byte)Kind.Command;
            payload.CopyTo(packet, 2);
            return packet;
        }

        internal static ReplicationInput ReadCommand(byte[] packet)
        {
            if (ReadKind(packet) != Kind.Command)
                throw new InvalidDataException("Expected a command packet.");
            return ReplicationWire.DecodeInput(packet.AsMemory(2));
        }

        internal static byte[] Reject() => new[] { Version, (byte)Kind.Rejected };

        internal static Kind ReadKind(byte[] packet)
        {
            if (packet.Length < 2 || packet[0] != Version)
                throw new InvalidDataException("Unsupported DragonData container protocol.");
            return (Kind)packet[1];
        }

        private static BinaryReader Open(byte[] packet, Kind expected)
        {
            if (ReadKind(packet) != expected)
                throw new InvalidDataException("Unexpected DragonData packet kind.");
            return new BinaryReader(new MemoryStream(packet, 2, packet.Length - 2, writable: false), Text);
        }

        private static int ReadCount(BinaryReader reader)
        {
            var count = reader.ReadUInt16();
            if (count > MaximumContainers)
                throw new InvalidDataException("Too many containers in one message.");
            return count;
        }

        private static void WriteHeader(BinaryWriter writer, Kind kind)
        {
            writer.Write(Version);
            writer.Write((byte)kind);
        }

        private static void WriteName(BinaryWriter writer, string name)
        {
            var bytes = Text.GetBytes(name);
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadName(BinaryReader reader)
        {
            var length = reader.ReadUInt16();
            if (length == 0 || length > MaximumNameBytes || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid container name length.");
            return Text.GetString(reader.ReadBytes(length));
        }

        private static void RequireEnd(BinaryReader reader)
        {
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Unexpected bytes after the DragonData message.");
        }
    }
}
