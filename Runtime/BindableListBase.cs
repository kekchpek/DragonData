using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Kekchpek.DragonData
{
    internal interface IBindableList
    {
        Type DataType { get; }
        TypeMetadata Metadata { get; }
        DragonDataEnvironment Environment { get; set; }
        Container Container { get; set; }
        void Write(BinaryWriter writer);
        void Read(BinaryReader reader);
        void ReplaceData(IBindableList replacement);
        Action PrepareSnapshotNotification(IBindableList replacement);
        void NotifyReset();
    }

    /// <summary>Provides array-backed storage and notifications for DragonData list types.</summary>
    /// <remarks>Use the list on one thread. Use the owning environment's write batch to group edits.</remarks>
    public abstract class BindableListBase<T> : IBindableList
    {
        private const int DefaultCapacity = 4;
        internal const string ProtectedWriteError = "DragonData cannot change a server-authoritative list on the client.";

        private T[] _items;
        private int _count;
        private DragonDataEnvironment _environment;
        private Container _container;
        private BindableListChangeHandler<T> _changed;
        private BindableListOperationHandler<T> _added;
        private BindableListOperationHandler<T> _removed;
        private BindableListOperationHandler<T> _replaced;
        private bool _publishing;
        private bool _protectedFromLocalWrites;
        private DeferredNotification _firstNotification;
        private DeferredNotification _lastNotification;
        private List<WeakReference<BindableListJournal<T>>> _journals;

        private protected BindableListBase(int capacity)
        {
            if (capacity < 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            _items = capacity == 0 ? Array.Empty<T>() : new T[capacity];
        }

        /// <summary>Copies the supplied values into a new list.</summary>
        private protected BindableListBase(T[] initialBuffer)
        {
            if (initialBuffer == null)
                throw new ArgumentNullException(nameof(initialBuffer));
            _items = initialBuffer.AsSpan().ToArray();
            _count = initialBuffer.Length;
        }

        public int Count => _count;

        public T this[int index]
        {
            get
            {
                ValidateIndex(index);
                return _items[index];
            }
            set
            {
                if (RejectLocalWrite())
                    return;
                ValidateIndex(index);
                if (_changed == null && _replaced == null)
                {
                    _items[index] = value;
                    _container?.MarkChanged();
                    RecordSplice(index, removed: 1, inserted: 1);
                    return;
                }
                var change = new BindableListChange<T>(index, new[] { _items[index], value }, count: 1);
                _items[index] = value;
                _container?.MarkChanged();
                RecordSplice(index, removed: 1, inserted: 1);
                PublishSingle(change);
            }
        }

        /// <summary>Subscribes to future changes. Each callback receives the ordered operations of one write or batch.</summary>
        public void Bind(BindableListChangeHandler<T> handler) => _changed += handler;

        public void Unbind(BindableListChangeHandler<T> handler) => _changed -= handler;

        public void BindAdded(BindableListOperationHandler<T> handler) => _added += handler;

        public void UnbindAdded(BindableListOperationHandler<T> handler) => _added -= handler;

        public void BindRemoved(BindableListOperationHandler<T> handler) => _removed += handler;

        public void UnbindRemoved(BindableListOperationHandler<T> handler) => _removed -= handler;

        public void BindReplaced(BindableListOperationHandler<T> handler) => _replaced += handler;

        public void UnbindReplaced(BindableListOperationHandler<T> handler) => _replaced -= handler;

        public void Add(T item)
        {
            if (RejectLocalWrite())
                return;
            var index = _count;
            var newCount = checked(index + 1);
            if (newCount > _items.Length)
                UsePreparedCapacity(PrepareCapacity(newCount));
            if (_changed == null && _added == null)
            {
                _items[index] = item;
                _count = newCount;
                _container?.MarkChanged();
                RecordSplice(index, removed: 0, inserted: 1);
                return;
            }
            var change = new BindableListChange<T>(BindableListChangeKind.Add, index, null, new[] { item });
            _items[index] = item;
            _count = newCount;
            _container?.MarkChanged();
            RecordSplice(index, removed: 0, inserted: 1);
            PublishSingle(change);
        }

        public void AddRange(ReadOnlySpan<T> items)
        {
            if (!RejectLocalWrite())
                InsertCore(_count, items);
        }

        public void Clear()
        {
            if (!RejectLocalWrite() && _count != 0)
                RemoveCore(0, _count);
        }

        public void RemoveAt(int index)
        {
            if (RejectLocalWrite())
                return;
            ValidateIndex(index);
            RemoveCore(index, 1);
        }

        /// <summary>Removes an element in constant time by moving the last element into its slot.</summary>
        public void SwapAndRemoveAt(int index)
        {
            if (RejectLocalWrite())
                return;
            ValidateIndex(index);
            SwapRemoveCore(index);
        }

        public bool Remove(T item)
        {
            if (RejectLocalWrite())
                return false;
            var index = IndexOf(item);
            if (index < 0 || RejectLocalWrite())
                return false;
            ValidateIndex(index);
            RemoveCore(index, 1);
            return true;
        }

        public bool SwapAndRemove(T item)
        {
            if (RejectLocalWrite())
                return false;
            var index = IndexOf(item);
            if (index < 0 || RejectLocalWrite())
                return false;
            ValidateIndex(index);
            SwapRemoveCore(index);
            return true;
        }

        public void Insert(int index, T item)
            => InsertRange(index, MemoryMarshal.CreateReadOnlySpan(ref item, 1));

        public void InsertRange(int index, ReadOnlySpan<T> items)
        {
            if (RejectLocalWrite())
                return;
            if ((uint)index > (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            InsertCore(index, items);
        }

        /// <summary>Replaces existing items beginning at the specified index.</summary>
        public void SetRange(int index, ReadOnlySpan<T> items)
        {
            if (RejectLocalWrite())
                return;
            if ((uint)index > (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (items.Length > _count - index)
                throw new ArgumentOutOfRangeException(nameof(items), "The replacement must fit within the list.");
            if (items.IsEmpty)
                return;
            if (_changed == null && _replaced == null)
            {
                ApplyReplace(index, items);
                return;
            }
            var oldItems = _items.AsSpan(index, items.Length).ToArray();
            var newItems = items.ToArray();
            ApplyReplace(index, newItems);
            PublishSingle(new BindableListChange<T>(BindableListChangeKind.Replace, index, oldItems, newItems));
        }

        /// <summary>Removes up to count elements, stopping at the end of the list.</summary>
        public void RemoveRange(int index, int count)
        {
            if (RejectLocalWrite())
                return;
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (index < _count && count != 0)
                RemoveCore(index, Math.Min(count, _count - index));
        }

        public T PopBack()
        {
            RequireUnprotectedWrite();
            _environment?.RequireDirectWrite();
            if (_count == 0)
                throw new InvalidOperationException("The BindableList is empty.");
            var index = _count - 1;
            var item = _items[index];
            RemoveCore(index, 1);
            return item;
        }

        public int IndexOf(T item, IEqualityComparer<T> comparer = null)
        {
            comparer ??= EqualityComparer<T>.Default;
            for (var index = 0; index < _count; index++)
                if (comparer.Equals(_items[index], item))
                    return index;
            return -1;
        }

        public bool Contains(T item, IEqualityComparer<T> comparer = null) => IndexOf(item, comparer) >= 0;

        public void TakeCopyFrom(ReadOnlySpan<T> source)
        {
            if (RejectLocalWrite())
                return;
            if (source.Length > _items.Length)
                _items = new T[source.Length];
            ApplyReset(source);
            NotifyReset();
        }

        public void CopyTo(Span<T> destination) => GetReadOnlySpan().CopyTo(destination);

        public void TrimEnd(int clearFrom)
        {
            if (RejectLocalWrite())
                return;
            if (clearFrom < 0)
                throw new ArgumentOutOfRangeException(nameof(clearFrom));
            if (clearFrom < _count)
                RemoveCore(clearFrom, _count - clearFrom);
        }

        public bool ContentEquals(ReadOnlySpan<T> other, IEqualityComparer<T> comparer = null)
        {
            if (other.Length != _count)
                return false;
            comparer ??= EqualityComparer<T>.Default;
            for (var index = 0; index < _count; index++)
                if (!comparer.Equals(_items[index], other[index]))
                    return false;
            return true;
        }

        /// <summary>Returns a view of the current elements. Obtain a fresh view after mutating the list.</summary>
        public ReadOnlySpan<T> GetReadOnlySpan() => _items.AsSpan(0, _count);

        /// <summary>Writes the current list to the stream and leaves the stream open.</summary>
        public void Save(Stream stream)
        {
            using var writer = new BinaryWriter(stream, Subcontainer.TextEncoding, leaveOpen: true);
            WriteHeader(writer);
            WriteData(writer);
        }

        /// <summary>Reads one list from the stream and publishes a reset after replacing its contents.</summary>
        /// <remarks>The stream stays open and later data stays unread.</remarks>
        public void Load(Stream stream)
        {
            if (RejectLocalWrite())
                return;
            using var reader = new BinaryReader(stream, Subcontainer.TextEncoding, leaveOpen: true);
            ReadHeader(reader);
            var incoming = ReadData(reader);
            if (RejectLocalWrite())
                return;
            _items = incoming;
            _count = incoming.Length;
            _container?.MarkChanged();
            RecordReplacement();
            NotifyReset();
        }

        private protected abstract TypeMetadata Metadata { get; }
        private protected abstract void WriteHeader(BinaryWriter writer);
        private protected abstract void ReadHeader(BinaryReader reader);
        private protected abstract void WriteData(BinaryWriter writer);
        private protected abstract T[] ReadData(BinaryReader reader);
        private protected virtual bool PersistedContentEquals(ReadOnlySpan<T> other) => ContentEquals(other);

        Type IBindableList.DataType => typeof(T);
        TypeMetadata IBindableList.Metadata => Metadata;
        DragonDataEnvironment IBindableList.Environment
        {
            get => _environment;
            set => _environment = value;
        }
        Container IBindableList.Container
        {
            get => _container;
            set => _container = value;
        }

        void IBindableList.Write(BinaryWriter writer) => WriteData(writer);

        void IBindableList.Read(BinaryReader reader)
        {
            _items = ReadData(reader);
            _count = _items.Length;
        }

        void IBindableList.ReplaceData(IBindableList replacement)
        {
            var typed = (BindableListBase<T>)replacement;
            if (_protectedFromLocalWrites)
            {
                var incoming = typed == null ? ReadOnlySpan<T>.Empty : typed.GetReadOnlySpan();
                if (!PersistedContentEquals(incoming))
                    Debug.LogError(ProtectedWriteError);
                return;
            }
            _items = typed?._items ?? Array.Empty<T>();
            _count = typed?._count ?? 0;
            RecordReplacement();
        }

        void IBindableList.NotifyReset()
        {
            if (!_protectedFromLocalWrites)
                NotifyReset();
        }

        Action IBindableList.PrepareSnapshotNotification(IBindableList replacement)
        {
            if (_protectedFromLocalWrites || _changed == null)
                return null;
            var incoming = (BindableListBase<T>)replacement;
            return ContentEquals(incoming == null ? ReadOnlySpan<T>.Empty : incoming.GetReadOnlySpan())
                ? null
                : NotifyReset;
        }

        internal DragonDataEnvironment Owner => _environment;
        internal bool HasObservers => _changed != null || _added != null || _removed != null || _replaced != null;

        internal BindableListJournal<T> TrackChanges(int slotSize = 1)
        {
            var journal = new BindableListJournal<T>(slotSize);
            _journals ??= new List<WeakReference<BindableListJournal<T>>>();
            for (var index = _journals.Count - 1; index >= 0; index--)
                if (!_journals[index].TryGetTarget(out _))
                    _journals.RemoveAt(index);
            _journals.Add(new WeakReference<BindableListJournal<T>>(journal));
            return journal;
        }

        internal void ProtectFromLocalWrites()
        {
            if (_protectedFromLocalWrites)
                return;
            _environment?.RequireDirectWrite();
            _protectedFromLocalWrites = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void RequireUnprotectedWrite()
        {
            if (_protectedFromLocalWrites)
                ThrowProtectedWrite();
        }

        private static void ThrowProtectedWrite()
        {
            Debug.LogError(ProtectedWriteError);
            throw new InvalidOperationException(ProtectedWriteError);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool RejectLocalWrite()
        {
            if (!_protectedFromLocalWrites)
                return _environment?.RejectDirectWrite() == true;
            Debug.LogError(ProtectedWriteError);
            return true;
        }

        internal T[] PrepareCapacity(int requiredCapacity)
        {
            if (requiredCapacity <= _items.Length)
                return null;
            var capacity = Math.Max(requiredCapacity, Math.Max(DefaultCapacity, (long)_items.Length * 2));
            var prepared = new T[(int)Math.Min(int.MaxValue, capacity)];
            _items.AsSpan(0, _count).CopyTo(prepared);
            return prepared;
        }

        internal void UsePreparedCapacity(T[] buffer)
        {
            if (buffer != null)
                _items = buffer;
        }

        internal void ApplyInsert(int index, ReadOnlySpan<T> items)
        {
            _items.AsSpan(index, _count - index).CopyTo(_items.AsSpan(index + items.Length));
            items.CopyTo(_items.AsSpan(index));
            _count += items.Length;
            _container?.MarkChanged();
            RecordSplice(index, removed: 0, inserted: items.Length);
        }

        internal void ApplyReplace(int index, ReadOnlySpan<T> items)
        {
            items.CopyTo(_items.AsSpan(index));
            _container?.MarkChanged();
            RecordSplice(index, removed: items.Length, inserted: items.Length);
        }

        internal void ApplyRemove(int index, int count)
        {
            var tailLength = _count - index - count;
            if (tailLength != 0)
                Array.Copy(_items, index + count, _items, index, tailLength);
            _count -= count;
            Array.Clear(_items, _count, count);
            _container?.MarkChanged();
            RecordSplice(index, removed: count, inserted: 0);
        }

        internal void ApplySwapRemove(int index)
        {
            _count--;
            _items[index] = _items[_count];
            _items[_count] = default;
            _container?.MarkChanged();
            if (index != _count)
                RecordSplice(index, removed: 1, inserted: 1);
            RecordSplice(_count, removed: 1, inserted: 0);
        }

        internal void ApplyReset(ReadOnlySpan<T> items)
        {
            items.CopyTo(_items);
            if (items.Length < _count)
                Array.Clear(_items, items.Length, _count - items.Length);
            _count = items.Length;
            _container?.MarkChanged();
            RecordReplacement();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordSplice(int index, int removed, int inserted)
        {
            if (_journals != null)
                RecordSpliceForJournals(index, removed, _items.AsSpan(index, inserted));
        }

        private void RecordSpliceForJournals(int index, int removed, ReadOnlySpan<T> inserted)
        {
            T[] snapshot = null;
            for (var journalIndex = _journals.Count - 1; journalIndex >= 0; journalIndex--)
            {
                if (_journals[journalIndex].TryGetTarget(out var journal))
                    journal.Record(index, removed, inserted, ref snapshot);
                else
                    _journals.RemoveAt(journalIndex);
            }
            if (_journals.Count == 0)
                _journals = null;
        }

        private void RecordReplacement()
        {
            if (_journals == null)
                return;
            for (var index = _journals.Count - 1; index >= 0; index--)
            {
                if (_journals[index].TryGetTarget(out var journal))
                    journal.RecordReplacement();
                else
                    _journals.RemoveAt(index);
            }
            if (_journals.Count == 0)
                _journals = null;
        }

        internal void Publish(ReadOnlySpan<BindableListChange<T>> changes)
        {
            if (changes.IsEmpty || !HasObservers)
                return;
            if (_publishing || _firstNotification != null)
            {
                EnqueueNotification(new DeferredNotification(changes.ToArray()));
                PublishPending();
                return;
            }
            PublishCore(changes);
        }

        internal void EnqueueNotification(DeferredNotification notification)
        {
            if (_lastNotification == null)
                _firstNotification = notification;
            else
                _lastNotification.Next = notification;
            _lastNotification = notification;
        }

        internal void PublishPending()
        {
            if (!_publishing && _firstNotification != null)
                PublishCore(default);
        }

        internal void CancelNotification(DeferredNotification notification)
        {
            DeferredNotification previous = null;
            for (var pending = _firstNotification; pending != null; pending = pending.Next)
            {
                if (ReferenceEquals(pending, notification))
                {
                    if (previous == null)
                        _firstNotification = pending.Next;
                    else
                        previous.Next = pending.Next;
                    if (ReferenceEquals(_lastNotification, pending))
                        _lastNotification = previous;
                    pending.Next = null;
                    return;
                }
                previous = pending;
            }
        }

        private void PublishCore(ReadOnlySpan<BindableListChange<T>> first)
        {
            _publishing = true;
            try
            {
                if (!first.IsEmpty)
                    Notify(first);
                while (_firstNotification != null)
                {
                    var pending = _firstNotification;
                    _firstNotification = pending.Next;
                    pending.Next = null;
                    if (_firstNotification == null)
                        _lastNotification = null;
                    Notify(pending.Changes);
                }
            }
            finally
            {
                _publishing = false;
                _firstNotification = null;
                _lastNotification = null;
            }
        }

        internal sealed class DeferredNotification
        {
            internal readonly BindableListChange<T>[] Changes;
            internal DeferredNotification Next;

            internal DeferredNotification(BindableListChange<T>[] changes) => Changes = changes;
        }

        private void ValidateIndex(int index)
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
        }

        private void InsertCore(int index, ReadOnlySpan<T> items)
        {
            if (items.IsEmpty)
                return;
            var prepared = PrepareCapacity(checked(_count + items.Length));
            var snapshot = _changed != null || _added != null ? items.ToArray() : null;
            if (snapshot != null)
                items = snapshot;
            // An unobserved self-insertion may still need a copy if shifting the tail overwrites the source.
            else if (items.Overlaps((prepared ?? _items).AsSpan(index + items.Length, _count - index)))
                items = items.ToArray();
            UsePreparedCapacity(prepared);
            ApplyInsert(index, items);
            if (snapshot != null)
                PublishSingle(new BindableListChange<T>(BindableListChangeKind.Add, index, null, snapshot));
        }

        private void RemoveCore(int index, int count)
        {
            var snapshot = _changed != null || _removed != null ? _items.AsSpan(index, count).ToArray() : null;
            ApplyRemove(index, count);
            if (snapshot != null)
                PublishSingle(new BindableListChange<T>(BindableListChangeKind.Remove, index, snapshot, null));
        }

        private void SwapRemoveCore(int index)
        {
            if (_changed == null && _removed == null)
            {
                ApplySwapRemove(index);
                return;
            }
            var tail = _count - 1;
            var movedFrom = index == tail ? -1 : tail;
            var change = new BindableListChange<T>(BindableListChangeKind.SwapRemove, index,
                new[] { _items[index] }, null, movedFrom, movedFrom < 0 ? default : _items[tail]);
            ApplySwapRemove(index);
            PublishSingle(change);
        }

        private void NotifyReset()
        {
            if (_changed != null)
                PublishSingle(new BindableListChange<T>(BindableListChangeKind.Reset, 0, null, null));
        }

        private void PublishSingle(BindableListChange<T> change)
            => Publish(MemoryMarshal.CreateReadOnlySpan(ref change, 1));

        private void Notify(ReadOnlySpan<BindableListChange<T>> changes)
        {
            var added = _added;
            var removed = _removed;
            var replaced = _replaced;
            _changed?.Invoke(changes);
            if (added == null && removed == null && replaced == null)
                return;
            foreach (var change in changes)
            {
                switch (change.Kind)
                {
                    case BindableListChangeKind.Add:
                        added?.Invoke(change);
                        break;
                    case BindableListChangeKind.Remove:
                    case BindableListChangeKind.SwapRemove:
                        removed?.Invoke(change);
                        break;
                    case BindableListChangeKind.Replace:
                        replaced?.Invoke(change);
                        break;
                }
            }
        }
    }
}
