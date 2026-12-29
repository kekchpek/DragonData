using System;
using System.Collections.Generic;

namespace Kekchpek.DragonData
{
    internal readonly struct ListSplice<T>
    {
        internal readonly int Index;
        internal readonly int Removed;
        internal readonly ReadOnlyMemory<T> Inserted;

        internal ListSplice(int index, int removed, ReadOnlyMemory<T> inserted)
        {
            Index = index;
            Removed = removed;
            Inserted = inserted;
        }
    }

    // A list can be replicated on several streams with independent flush boundaries.
    internal sealed class BindableListJournal<T>
    {
        internal const int MaximumOperations = 256;
        private const int MaximumRetainedBytes = 4 * 1024 * 1024;

        private readonly int slotSize;
        private readonly List<ListSplice<T>> operations = new List<ListSplice<T>>();
        private long retainedBytes;

        internal BindableListJournal(int slotSize) => this.slotSize = slotSize;

        internal IReadOnlyList<ListSplice<T>> Operations => operations;
        internal bool RequiresReplacement { get; private set; }
        internal ulong Revision { get; private set; }

        internal void Record(int index, int removed, ReadOnlySpan<T> inserted, ref T[] snapshot)
        {
            if (removed == 0 && inserted.IsEmpty)
                return;
            Revision = unchecked(Revision + 1);
            if (RequiresReplacement)
                return;

            if (inserted.IsEmpty && operations.Count != 0)
            {
                var previous = operations[operations.Count - 1];
                // An immediate removal of exactly the inserted slots restores the prior list.
                if (previous.Removed == 0 && previous.Index == index && previous.Inserted.Length == removed)
                {
                    retainedBytes -= MeasureBytes(previous.Inserted.Span);
                    operations.RemoveAt(operations.Count - 1);
                    return;
                }
            }

            var bytes = MeasureBytes(inserted);
            if (operations.Count == MaximumOperations || retainedBytes + bytes > MaximumRetainedBytes)
            {
                Reset(requiresReplacement: true);
                return;
            }

            snapshot ??= inserted.ToArray();
            operations.Add(new ListSplice<T>(index, removed, snapshot));
            retainedBytes += bytes;
        }

        internal void RecordReplacement()
        {
            Revision = unchecked(Revision + 1);
            Reset(requiresReplacement: true);
        }

        internal void ClearThrough(ulong revision)
        {
            // A reentrant edit may have coalesced with the captured history while encoding.
            Reset(requiresReplacement: Revision != revision);
        }

        private void Reset(bool requiresReplacement)
        {
            operations.Clear();
            retainedBytes = 0;
            RequiresReplacement = requiresReplacement;
        }

        private long MeasureBytes(ReadOnlySpan<T> items)
        {
            var bytes = (long)items.Length * slotSize;
            if (typeof(T) == typeof(string))
            {
                foreach (var item in items)
                    if ((string)(object)item is { } value)
                        bytes += 32L + (long)value.Length * sizeof(char);
            }
            return bytes;
        }
    }
}
