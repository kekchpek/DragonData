using System;
using System.Collections.Generic;
using System.IO;

namespace Kekchpek.DragonData
{
    public sealed partial class DragonDataEnvironment
    {
        public const int MaximumContainerSnapshotBytes = 4 * 1024 * 1024;

        /// <summary>Captures a named container's unmanaged values, unmanaged lists and string lists in memory.</summary>
        /// <remarks>An absent container is captured as empty. Saveable objects require the persistence API.</remarks>
        public byte[] CaptureContainer(string containerName, int maximumBytes = MaximumContainerSnapshotBytes)
        {
            ValidateSnapshotContainer(containerName);
            if (maximumBytes < 2 || maximumBytes > MaximumContainerSnapshotBytes)
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));
            if (!containers.TryGetValue(containerName, out var container))
                return Container.CaptureEmpty();

            using var stream = new SnapshotWriteStream(maximumBytes);
            container.Capture(stream);
            return stream.ToArray();
        }

        /// <summary>Replaces named containers as one update and notifies existing handles afterward.</summary>
        /// <remarks>Each snapshot is validated before any data is installed. Active save slots are preserved.</remarks>
        public void ApplyContainerSnapshots(IReadOnlyDictionary<string, byte[]> snapshots)
            => ApplyContainerSnapshots(snapshots, onApplied: null);

        /// <summary>Applies snapshots and invokes a callback before publishing the change notifications.</summary>
        /// <remarks>The callback runs after the update closes, including a successful empty update. If it throws, the data has already been applied.</remarks>
        public void ApplyContainerSnapshots(IReadOnlyDictionary<string, byte[]> snapshots, Action onApplied)
        {
            if (snapshots == null)
                throw new ArgumentNullException(nameof(snapshots));
            if (snapshots.Count == 0)
            {
                if (onApplied != null)
                {
                    RequireDirectWrite();
                    onApplied();
                }
                return;
            }

            RequireDirectWrite();
            var prepared = new List<(string Name, Container NewContainer, Container.SnapshotReplacement Replacement)>(snapshots.Count);
            using (BeginBatch())
            {
                var newContainers = 0;
                foreach (var pair in snapshots)
                {
                    ValidateSnapshotContainer(pair.Key);
                    if (pair.Value == null || pair.Value.Length < 2 || pair.Value.Length > MaximumContainerSnapshotBytes)
                        throw new InvalidDataException("Invalid DragonData container snapshot length.");
                    var existing = containers.TryGetValue(pair.Key, out var container);
                    container ??= new Container();
                    using var stream = new MemoryStream(pair.Value, writable: false);
                    var replacement = container.PrepareSnapshot(stream, this);
                    prepared.Add((pair.Key, existing ? null : container, replacement));
                    if (!existing)
                        newContainers++;
                }

                containers.EnsureCapacity(checked(containers.Count + newContainers));
                foreach (var entry in prepared)
                {
                    entry.Replacement.Apply();
                    if (entry.NewContainer != null)
                        containers.Add(entry.Name, entry.NewContainer);
                }
            }

            onApplied?.Invoke();
            foreach (var entry in prepared)
                entry.Replacement.Notify();
        }

        private static void ValidateSnapshotContainer(string containerName)
        {
            SaveStorage.ValidateName(containerName, nameof(containerName));
            if (containerName == NoSaveContainerName)
                throw new ArgumentException("Container snapshots require a named container.", nameof(containerName));
        }

        private sealed class SnapshotWriteStream : MemoryStream
        {
            private readonly int limit;

            internal SnapshotWriteStream(int limit) => this.limit = limit;

            public override void Write(byte[] buffer, int offset, int count)
            {
                Reserve(count);
                base.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Reserve(buffer.Length);
                base.Write(buffer);
            }

            public override void WriteByte(byte value)
            {
                Reserve(1);
                base.WriteByte(value);
            }

            private void Reserve(int length)
            {
                var required = Position + length;
                if (required > limit)
                    throw new InvalidDataException("DragonData container snapshot exceeds the configured limit.");
                if (required > Capacity)
                    Capacity = (int)Math.Min(limit, Math.Max(required, Math.Max(256, (long)Capacity * 2)));
            }
        }
    }
}
