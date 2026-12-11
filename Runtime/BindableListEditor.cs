using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Kekchpek.DragonData
{
    /// <summary>Reads and edits the staged contents of a list in an open DragonData batch.</summary>
    public sealed class BindableListEditor<T> : DragonDataBatch.IChanges where T : unmanaged
    {
        private readonly DragonDataBatch batch;
        private readonly BindableList<T> list;
        private readonly int originalCount;
        private int count;
        private int peakCount;
        private List<Operation> operations;
        private T[] preparedStorage;
        private BindableListChange<T>[] notifications;
        private BindableList<T>.DeferredNotification deferredNotification;

        internal BindableListEditor(DragonDataBatch batch, BindableList<T> list)
        {
            this.batch = batch;
            this.list = list;
            originalCount = count = peakCount = list.Count;
        }

        /// <summary>Gets the number of items after the staged operations.</summary>
        public int Count
        {
            get
            {
                batch.EnsureOpen();
                return count;
            }
        }

        /// <summary>Gets or stages a replacement at an index in the edited list.</summary>
        public T this[int index]
        {
            get
            {
                batch.EnsureOpen();
                ValidateIndex(index);
                return ReadStaged(index);
            }
            set
            {
                batch.EnsureOpen();
                ValidateIndex(index);
                Stage(new Operation(BindableListChangeKind.Replace, index, 1, value), count);
            }
        }

        public void Add(T item) => Insert(count, item);

        public void AddRange(ReadOnlySpan<T> items) => InsertRange(count, items);

        public void Insert(int index, T item)
        {
            batch.EnsureOpen();
            ValidatePosition(index);
            Stage(new Operation(BindableListChangeKind.Add, index, 1, item), checked(count + 1));
        }

        public void InsertRange(int index, ReadOnlySpan<T> items)
        {
            batch.EnsureOpen();
            ValidatePosition(index);
            if (items.IsEmpty)
                return;
            var newCount = checked(count + items.Length);
            Stage(new Operation(BindableListChangeKind.Add, index, items.Length, items: items.ToArray()), newCount);
        }

        /// <summary>Stages replacements for an existing range.</summary>
        public void SetRange(int index, ReadOnlySpan<T> items)
        {
            batch.EnsureOpen();
            ValidatePosition(index);
            if (items.Length > count - index)
                throw new ArgumentOutOfRangeException(nameof(items));
            if (!items.IsEmpty)
                Stage(new Operation(BindableListChangeKind.Replace, index, items.Length, items: items.ToArray()), count);
        }

        public void Clear() => RemoveRange(0, count);

        public void RemoveAt(int index)
        {
            batch.EnsureOpen();
            ValidateIndex(index);
            Stage(new Operation(BindableListChangeKind.Remove, index, 1), count - 1);
        }

        /// <summary>Stages a removal and moves the last item into the vacated slot, if needed.</summary>
        public void SwapAndRemoveAt(int index)
        {
            batch.EnsureOpen();
            ValidateIndex(index);
            Stage(new Operation(BindableListChangeKind.SwapRemove, index, 1), count - 1);
        }

        public bool Remove(T item)
        {
            var index = IndexOf(item);
            if (index < 0)
                return false;
            RemoveAt(index);
            return true;
        }

        public bool SwapAndRemove(T item)
        {
            var index = IndexOf(item);
            if (index < 0)
                return false;
            SwapAndRemoveAt(index);
            return true;
        }

        /// <summary>Stages removal of up to <paramref name="count"/> items from the given index.</summary>
        public void RemoveRange(int index, int count)
        {
            batch.EnsureOpen();
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (index >= this.count || count == 0)
                return;
            var removed = Math.Min(count, this.count - index);
            Stage(new Operation(BindableListChangeKind.Remove, index, removed), this.count - removed);
        }

        public T PopBack()
        {
            batch.EnsureOpen();
            if (count == 0)
                throw new InvalidOperationException("The BindableList is empty.");
            var index = count - 1;
            var item = ReadStaged(index);
            Stage(new Operation(BindableListChangeKind.Remove, index, 1), index);
            return item;
        }

        public int IndexOf(T item, IEqualityComparer<T> comparer = null)
        {
            batch.EnsureOpen();
            comparer ??= EqualityComparer<T>.Default;
            for (var index = 0; index < count; index++)
                if (comparer.Equals(ReadStaged(index), item))
                    return index;
            return -1;
        }

        public bool Contains(T item, IEqualityComparer<T> comparer = null) => IndexOf(item, comparer) >= 0;

        /// <summary>Stages replacement of the full list with a copy of the input.</summary>
        public void TakeCopyFrom(ReadOnlySpan<T> items)
        {
            batch.EnsureOpen();
            Stage(new Operation(BindableListChangeKind.Reset, 0, items.Length, items: items.ToArray()), items.Length);
        }

        public void TrimEnd(int clearFrom)
        {
            batch.EnsureOpen();
            if (clearFrom < 0)
                throw new ArgumentOutOfRangeException(nameof(clearFrom));
            if (clearFrom < count)
                Stage(new Operation(BindableListChangeKind.Remove, clearFrom, count - clearFrom), clearFrom);
        }

        void DragonDataBatch.IChanges.Prepare()
        {
            if (operations == null)
                return;
            if (list.Count != originalCount)
                throw new InvalidOperationException("The list changed outside the active DragonData batch.");

            preparedStorage = list.PrepareCapacity(peakCount);
            if (!list.HasObservers)
                return;
            notifications = new BindableListChange<T>[operations.Count];
            deferredNotification = new BindableList<T>.DeferredNotification(notifications);
            for (var index = 0; index < operations.Count; index++)
            {
                var operation = operations[index];
                switch (operation.Kind)
                {
                    case BindableListChangeKind.Replace when operation.Items == null:
                        operation.OldItems = new[] { default, operation.Item };
                        break;
                    case BindableListChangeKind.Remove:
                    case BindableListChangeKind.Replace:
                    case BindableListChangeKind.SwapRemove:
                        operation.OldItems = new T[operation.Length];
                        break;
                }
                if (operation.Kind == BindableListChangeKind.Add)
                    operation.NewItems = operation.Items ?? new[] { operation.Item };
                else if (operation.Kind == BindableListChangeKind.Replace)
                    operation.NewItems = operation.Items;
                operations[index] = operation;
            }
        }

        void DragonDataBatch.IChanges.Apply()
        {
            if (operations == null)
                return;
            list.UsePreparedCapacity(preparedStorage);
            for (var index = 0; index < operations.Count; index++)
            {
                var operation = operations[index];
                var movedFrom = -1;
                T movedItem = default;
                if (operation.OldItems != null)
                    list.GetReadOnlySpan().Slice(operation.Index, operation.Length).CopyTo(operation.OldItems);

                var item = operation.Item;
                var items = operation.Items == null ? MemoryMarshal.CreateReadOnlySpan(ref item, 1) : operation.Items.AsSpan();
                switch (operation.Kind)
                {
                    case BindableListChangeKind.Add:
                        list.ApplyInsert(operation.Index, items);
                        break;
                    case BindableListChangeKind.Remove:
                        list.ApplyRemove(operation.Index, operation.Length);
                        break;
                    case BindableListChangeKind.Replace:
                        list.ApplyReplace(operation.Index, items);
                        break;
                    case BindableListChangeKind.SwapRemove:
                        if (notifications != null && operation.Index != list.Count - 1)
                        {
                            movedFrom = list.Count - 1;
                            movedItem = list[movedFrom];
                        }
                        list.ApplySwapRemove(operation.Index);
                        break;
                    case BindableListChangeKind.Reset:
                        list.ApplyReset(items);
                        break;
                }

                if (notifications != null)
                {
                    notifications[index] = operation.Kind == BindableListChangeKind.Replace && operation.Items == null
                        ? new BindableListChange<T>(operation.Index, operation.OldItems, count: 1)
                        : new BindableListChange<T>(operation.Kind, operation.Index, operation.OldItems,
                            operation.NewItems, movedFrom, movedItem);
                }
            }
            if (deferredNotification != null)
                list.EnqueueNotification(deferredNotification);
        }

        void DragonDataBatch.IChanges.Notify()
        {
            if (deferredNotification == null)
                return;
            deferredNotification = null;
            list.PublishPending();
        }

        void DragonDataBatch.IChanges.Discard()
        {
            if (deferredNotification != null)
                list.CancelNotification(deferredNotification);
            operations = null;
            notifications = null;
            deferredNotification = null;
            preparedStorage = null;
        }

        private void Stage(Operation operation, int newCount)
        {
            operations ??= new List<Operation>();
            operations.Add(operation);
            count = newCount;
            peakCount = Math.Max(peakCount, count);
        }

        private T ReadStaged(int index)
        {
            if (operations == null)
                return list[index];

            // Trace the result index back to the operation that wrote it or its original slot.
            var length = count;
            for (var position = operations.Count - 1; position >= 0; position--)
            {
                var operation = operations[position];
                var offset = index - operation.Index;
                switch (operation.Kind)
                {
                    case BindableListChangeKind.Add:
                        if ((uint)offset < (uint)operation.Length)
                            return operation.GetItem(offset);
                        if (offset >= 0)
                            index -= operation.Length;
                        length -= operation.Length;
                        break;
                    case BindableListChangeKind.Remove:
                        if (offset >= 0)
                            index += operation.Length;
                        length += operation.Length;
                        break;
                    case BindableListChangeKind.Replace:
                        if ((uint)offset < (uint)operation.Length)
                            return operation.GetItem(offset);
                        break;
                    case BindableListChangeKind.SwapRemove:
                        if (offset == 0)
                            index = length;
                        length++;
                        break;
                    case BindableListChangeKind.Reset:
                        return operation.GetItem(index);
                }
            }
            return list[index];
        }

        private void ValidateIndex(int index)
        {
            if ((uint)index >= (uint)count)
                throw new ArgumentOutOfRangeException(nameof(index));
        }

        private void ValidatePosition(int index)
        {
            if ((uint)index > (uint)count)
                throw new ArgumentOutOfRangeException(nameof(index));
        }

        private struct Operation
        {
            internal readonly BindableListChangeKind Kind;
            internal readonly int Index;
            internal readonly int Length;
            internal readonly T Item;
            internal readonly T[] Items;
            internal T[] OldItems;
            internal T[] NewItems;

            internal Operation(BindableListChangeKind kind, int index, int length, T item = default, T[] items = null)
            {
                Kind = kind;
                Index = index;
                Length = length;
                Item = item;
                Items = items;
                OldItems = null;
                NewItems = null;
            }

            internal T GetItem(int index) => Items == null ? Item : Items[index];
        }
    }
}
