using System;
using System.Collections.Generic;
using System.IO;

namespace Kekchpek.DragonData.Networking
{
    public sealed partial class ReplicationScope
    {
        private abstract class ListField<T> : Field
        {
            private readonly BindableListBase<T> handle;
            private readonly int maxElements;
            private readonly bool authoritative;
            private readonly int slotSize;
            private readonly int deltaMarker;
            private readonly int journalMarker;
            private readonly int? snapshotMarker;
            private bool protectedClient;
            private BindableListJournal<T> serverJournal;
            private int sentCount;

            protected ListField(BindableListBase<T> handle, int maxElements, bool authoritative, int slotSize,
                int deltaMarker, int journalMarker, int? snapshotMarker = null)
            {
                this.handle = handle;
                this.maxElements = maxElements;
                this.authoritative = authoritative;
                this.slotSize = slotSize;
                this.deltaMarker = deltaMarker;
                this.journalMarker = journalMarker;
                this.snapshotMarker = snapshotMarker;
            }

            internal override bool IsList => true;
            internal override bool IsAuthoritativeList => authoritative;
            internal override bool HasPendingDelta
                => serverJournal != null && (serverJournal.RequiresReplacement || serverJournal.Operations.Count != 0);

            internal override void ProtectClientWrites()
            {
                if (!authoritative)
                    return;
                handle.ProtectFromLocalWrites();
                protectedClient = true;
            }

            internal override object Capture()
                => Copy(handle.GetReadOnlySpan());

            internal override void StartJournal()
            {
                if (!authoritative)
                    return;
                serverJournal = handle.TrackChanges(slotSize);
                sentCount = handle.Count;
            }

            internal override object CaptureDelta()
            {
                if (!HasPendingDelta)
                    return null;

                var revision = serverJournal.Revision;
                var items = handle.GetReadOnlySpan();
                CheckLength(items.Length);
                var bytes = (long)items.Length * slotSize + MeasureElements(items);
                if (serverJournal.RequiresReplacement)
                {
                    if (sentCount == 0 && items.IsEmpty)
                    {
                        serverJournal.ClearThrough(revision);
                        return null;
                    }
                    return new JournalDelta(revision, items.Length, bytes, new[] { new ListSplice<T>(0, sentCount, Copy(items)) });
                }

                var entries = serverJournal.Operations;
                if (entries.Count == 1)
                    return new JournalDelta(revision, items.Length, bytes, new[] { entries[0] });

                var operations = new ListSplice<T>[entries.Count];
                long operationBytes = 0;
                for (var index = 0; index < operations.Length; index++)
                {
                    var operation = entries[index];
                    operations[index] = operation;
                    operationBytes += (long)operation.Inserted.Length * slotSize + MeasureElements(operation.Inserted.Span);
                }
                return new JournalDelta(revision, items.Length, Math.Max(bytes, operationBytes), operations);
            }

            internal override object CaptureForSnapshot(out object pendingDelta)
            {
                var items = (T[])Capture();
                pendingDelta = serverJournal == null ? null : new JournalDelta(serverJournal.Revision, items.Length, 0, null);
                return items;
            }

            internal override void ConsumeDelta(object delta)
            {
                var captured = (JournalDelta)delta;
                sentCount = captured.Count;
                serverJournal.ClearThrough(captured.Revision);
            }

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

            internal override bool CurrentEquals(object value) => handle.ContentEquals((T[])value);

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
                StageSplice(edit, index, removed, items.AsSpan(index, inserted));
            }

            internal override void StageDelta(DragonDataBatch batch, object changes)
            {
                var edit = batch.EditList(handle, replicated: protectedClient);
                foreach (var splice in (ListSplice<T>[])changes)
                    StageSplice(edit, splice.Index, splice.Removed, splice.Inserted.Span);
            }

            private static void StageSplice(BindableListEditor<T> edit, int index, int removed, ReadOnlySpan<T> inserted)
            {
                var replaced = Math.Min(removed, inserted.Length);
                if (replaced != 0)
                    edit.SetRange(index, inserted.Slice(0, replaced));
                if (removed > replaced)
                    edit.RemoveRange(index + replaced, removed - replaced);
                if (inserted.Length > replaced)
                    edit.InsertRange(index + replaced, inserted.Slice(replaced));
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

            internal override void WriteJournalDelta(BinaryWriter writer, object delta, ref int remainingBytes)
            {
                var captured = (JournalDelta)delta;
                ChargeBytes(captured.DecodedBytes, ref remainingBytes);
                var operations = captured.Operations;
                if (operations.Length == 1)
                    writer.Write(deltaMarker);
                else
                {
                    writer.Write(journalMarker);
                    writer.Write(operations.Length);
                }

                foreach (var splice in operations)
                {
                    writer.Write(splice.Index);
                    writer.Write(splice.Removed);
                    writer.Write(splice.Inserted.Length);
                    WriteElements(writer, splice.Inserted.Span);
                }
            }

            internal override object ReadDelta(BinaryReader reader, object previous, ref int remainingBytes, out object changes)
            {
                var baseline = (T[])previous;
                var marker = reader.ReadInt32();
                if (marker == journalMarker)
                    return ReadJournalDelta(reader, baseline, ref remainingBytes, out changes);
                if (marker != deltaMarker)
                    throw new InvalidDataException("Invalid server-authoritative list update kind.");

                var count = ReadSpliceRange(reader, baseline.Length, maxElements, out var index, out var removed, out var inserted);
                var prefix = baseline.AsSpan(0, index);
                var suffix = baseline.AsSpan(index + removed);
                ChargeBytes((long)count * slotSize + MeasureElements(prefix) + MeasureElements(suffix), ref remainingBytes);
                var result = count == 0 ? Array.Empty<T>() : new T[count];
                prefix.CopyTo(result);
                ReadElements(reader, result.AsSpan(index, inserted), ref remainingBytes);
                suffix.CopyTo(result.AsSpan(index + inserted));
                changes = new[] { new ListSplice<T>(index, removed, result.AsMemory(index, inserted)) };
                return result;
            }

            private T[] ReadJournalDelta(BinaryReader reader, T[] baseline, ref int remainingBytes, out object changes)
            {
                var operationCount = reader.ReadInt32();
                if (operationCount < 2 || operationCount > BindableListJournal<T>.MaximumOperations)
                    throw new InvalidDataException("Invalid server-authoritative list operation count.");

                var operations = new ListSplice<T>[operationCount];
                var count = baseline.Length;
                var peakCount = count;
                var operationBytes = remainingBytes;
                // Only the published count must fit maxElements. An append followed by a removal can
                // exceed that count transiently. Temporary inserts still come out of the byte budget.
                var intermediateLimit = count + remainingBytes / slotSize;
                for (var operation = 0; operation < operationCount; operation++)
                {
                    var limit = operation == operationCount - 1 ? maxElements : intermediateLimit;
                    count = ReadSpliceRange(reader, count, limit, out var index, out var removed, out var inserted);
                    peakCount = Math.Max(peakCount, count);
                    ChargeBytes((long)inserted * slotSize, ref operationBytes);
                    var items = inserted == 0 ? Array.Empty<T>() : new T[inserted];
                    ReadElements(reader, items, ref operationBytes);
                    operations[operation] = new ListSplice<T>(index, removed, items);
                }

                var result = ApplySplices(baseline, operations, count, peakCount);
                ChargeBytes(MeasurePayload(result), ref remainingBytes);
                remainingBytes = Math.Min(remainingBytes, operationBytes);
                changes = operations;
                return result;
            }

            private static int ReadSpliceRange(BinaryReader reader, int count, int limit, out int index, out int removed,
                out int inserted)
            {
                index = reader.ReadInt32();
                removed = reader.ReadInt32();
                inserted = reader.ReadInt32();
                var length = (long)count - removed + inserted;
                if (index < 0 || index > count || removed < 0 || removed > count - index ||
                    inserted < 0 || length > limit || (removed == 0 && inserted == 0))
                    throw new InvalidDataException("Invalid server-authoritative list update range.");
                return (int)length;
            }

            private static T[] ApplySplices(T[] baseline, ListSplice<T>[] operations, int finalCount, int peakCount)
            {
                if (finalCount == 0)
                    return Array.Empty<T>();
                var result = new T[peakCount];
                baseline.AsSpan().CopyTo(result);
                var count = baseline.Length;
                foreach (var splice in operations)
                {
                    var inserted = splice.Inserted.Span;
                    if (inserted.Length != splice.Removed)
                    {
                        var tail = splice.Index + splice.Removed;
                        result.AsSpan(tail, count - tail).CopyTo(result.AsSpan(splice.Index + inserted.Length));
                    }
                    inserted.CopyTo(result.AsSpan(splice.Index));
                    count += inserted.Length - splice.Removed;
                }
                if (peakCount != finalCount)
                    Array.Resize(ref result, finalCount);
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

            private readonly struct JournalDelta
            {
                internal readonly ulong Revision;
                internal readonly int Count;
                internal readonly long DecodedBytes;
                internal readonly ListSplice<T>[] Operations;

                internal JournalDelta(ulong revision, int count, long decodedBytes, ListSplice<T>[] operations)
                {
                    Revision = revision;
                    Count = count;
                    DecodedBytes = decodedBytes;
                    Operations = operations;
                }
            }
        }

        private sealed class UnmanagedListField<T> : ListField<T> where T : unmanaged
        {
            private readonly ReplicationCodec<T> codec;

            internal UnmanagedListField(BindableList<T> handle, ReplicationCodec<T> codec, int maxElements, bool authoritative)
                : base(handle, maxElements, authoritative, ElementSize<T>.Bytes, deltaMarker: -1, journalMarker: -4)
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
                : base(handle, maxElements, authoritative: true, slotSize: IntPtr.Size, deltaMarker: -3, journalMarker: -5,
                    snapshotMarker: -2) { }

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
