using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine.Scripting;

namespace Kekchpek.DragonData
{
    internal interface IHyperList
    {
        Type DataType { get; }
        TypeMetadata Metadata { get; }
        void Write(BinaryWriter writer);
        void Read(BinaryReader reader);
        void ReplaceData(IHyperList replacement);
    }

    /// <summary>An array-backed list of persistable values with span and reference access.</summary>
    /// <remarks>Use each list from one thread. Operations that grow or load the list can replace its buffer.</remarks>
    public sealed class HyperList<T> : IHyperList where T : unmanaged
    {
        private const int DefaultCapacity = 4;
        private const int IoChunkSize = 64 * 1024;
        private const byte FormatVersion = 1;

        private T[] _items;
        private int _count;

        [Preserve]
        public HyperList() : this(0) { }

        public HyperList(int capacity)
        {
            if (capacity < 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            _items = capacity == 0 ? Array.Empty<T>() : new T[capacity];
        }

        /// <summary>Creates a list backed by the supplied array, with every slot included in the list.</summary>
        public HyperList(T[] initialBuffer)
        {
            _items = initialBuffer ?? throw new ArgumentNullException(nameof(initialBuffer));
            _count = initialBuffer.Length;
        }

        public int Count => _count;

        /// <summary>Returns the backing array, including its spare capacity.</summary>
        public T[] Buffer => _items;

        public T this[int index]
        {
            get => GetRef(index);
            set => GetRef(index) = value;
        }

        public ref T GetRef(int index)
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return ref _items[index];
        }

        public void Add(T item)
        {
            if (_count == _items.Length)
                EnsureCapacity(checked(_count + 1));
            _items[_count++] = item;
        }

        public void AddRange(ReadOnlySpan<T> items)
        {
            var newCount = checked(_count + items.Length);
            EnsureCapacity(newCount);
            items.CopyTo(_items.AsSpan(_count));
            _count = newCount;
        }

        public void Clear()
        {
            if (_count > 0)
            {
                Array.Clear(_items, 0, _items.Length);
                _count = 0;
            }
        }

        public void RemoveAt(int index)
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            _count--;
            if (index < _count)
                Array.Copy(_items, index + 1, _items, index, _count - index);
        }

        /// <summary>Removes an element in constant time by moving the last element into its slot.</summary>
        public void SwapAndRemoveAt(int index)
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            _count--;
            _items[index] = _items[_count];
            _items[_count] = default;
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

        public void Insert(int index, T item)
        {
            if ((uint)index > (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (_count == _items.Length)
                EnsureCapacity(checked(_count + 1));
            if (index < _count)
                Array.Copy(_items, index, _items, index + 1, _count - index);
            _items[index] = item;
            _count++;
        }

        public void InsertRange(int index, ReadOnlySpan<T> items)
        {
            if ((uint)index > (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (items.IsEmpty)
                return;

            var newCount = checked(_count + items.Length);
            EnsureCapacity(newCount);
            var tail = _items.AsSpan(index + items.Length, _count - index);
            // Copy an aliased source if shifting the tail would overwrite it.
            if (items.Overlaps(tail))
                items = items.ToArray();
            _items.AsSpan(index, _count - index).CopyTo(tail);
            items.CopyTo(_items.AsSpan(index));
            _count = newCount;
        }

        /// <summary>Removes up to count elements, stopping at the end of the list.</summary>
        public void RemoveRange(int index, int count)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (index >= _count || count == 0)
                return;

            var removed = Math.Min(count, _count - index);
            var tailLength = _count - index - removed;
            Array.Copy(_items, index + removed, _items, index, tailLength);
            _count -= removed;
            Array.Clear(_items, _count, removed);
        }

        public T PopBack()
        {
            if (_count == 0)
                throw new InvalidOperationException("The HyperList is empty.");
            return _items[--_count];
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
            if (source.Length > _items.Length)
                _items = new T[source.Length];
            source.CopyTo(_items);
            _count = source.Length;
        }

        public void CopyTo(Span<T> destination) => GetReadOnlySpan().CopyTo(destination);

        public void TrimEnd(int clearFrom)
        {
            if (clearFrom < 0)
                throw new ArgumentOutOfRangeException(nameof(clearFrom));
            if (clearFrom < _count)
            {
                Array.Clear(_items, clearFrom, _count - clearFrom);
                _count = clearFrom;
            }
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

        public Span<T> GetSpan() => _items.AsSpan(0, _count);

        public ReadOnlySpan<T> GetReadOnlySpan() => _items.AsSpan(0, _count);

        /// <summary>Writes the current list to the stream and leaves the stream open.</summary>
        public void Save(Stream stream)
        {
            var metadata = TypeMetadata.For<T>();
            using var writer = new BinaryWriter(stream, Subcontainer.TextEncoding, leaveOpen: true);
            writer.Write(FormatVersion);
            writer.Write(BitConverter.IsLittleEndian);
            metadata.Write(writer);
            Write(writer);
        }

        /// <summary>Reads one list from the stream and replaces the current entries on success.</summary>
        /// <remarks>The stream stays open and later data stays unread.</remarks>
        public void Load(Stream stream)
        {
            using var reader = new BinaryReader(stream, Subcontainer.TextEncoding, leaveOpen: true);
            if (reader.ReadByte() != FormatVersion)
                throw new InvalidDataException("Unsupported DragonData HyperList version.");
            if (reader.ReadByte() != (BitConverter.IsLittleEndian ? 1 : 0))
                throw new InvalidDataException("The HyperList byte order differs from this platform.");
            if (!TypeMetadata.For<T>().Matches(TypeMetadata.Read(reader)))
                throw new InvalidDataException($"Saved metadata does not match HyperList element type '{typeof(T).FullName}'.");
            Read(reader);
        }

        Type IHyperList.DataType => typeof(T);
        TypeMetadata IHyperList.Metadata => TypeMetadata.For<T>();

        void IHyperList.Write(BinaryWriter writer) => Write(writer);
        void IHyperList.Read(BinaryReader reader) => Read(reader);

        void IHyperList.ReplaceData(IHyperList replacement)
        {
            var typed = (HyperList<T>)replacement;
            _items = typed?._items ?? Array.Empty<T>();
            _count = typed?._count ?? 0;
        }

        private void EnsureCapacity(int requiredCapacity)
        {
            if (requiredCapacity <= _items.Length)
                return;
            var capacity = Math.Max(requiredCapacity, Math.Max(DefaultCapacity, (long)_items.Length * 2));
            Array.Resize(ref _items, (int)Math.Min(int.MaxValue, capacity));
        }

        private void Write(BinaryWriter writer)
        {
            var bytes = MemoryMarshal.AsBytes(GetReadOnlySpan());
            writer.Write(_count);
            while (!bytes.IsEmpty)
            {
                var length = Math.Min(IoChunkSize, bytes.Length);
                writer.Write(bytes.Slice(0, length));
                bytes = bytes.Slice(length);
            }
        }

        private void Read(BinaryReader reader)
        {
            var count = reader.ReadInt32();
            var stream = reader.BaseStream;
            var elementSize = TypeMetadata.For<T>().Size;
            var bytes = (long)count * elementSize;
            var seekable = stream.CanSeek;
            if (count < 0 || bytes > int.MaxValue || (seekable && bytes > stream.Length - stream.Position))
                throw new InvalidDataException("Invalid DragonData HyperList element count.");

            // Grow with the data on streams where the declared count cannot be checked against the length.
            var initialCount = seekable ? count : Math.Min(count, Math.Max(1, IoChunkSize / elementSize));
            var incoming = initialCount == 0 ? Array.Empty<T>() : new T[initialCount];
            var position = 0;
            while (position < count)
            {
                ReadItems(stream, incoming.AsSpan(position));
                position = incoming.Length;
                if (position < count)
                    Array.Resize(ref incoming, (int)Math.Min(count, (long)position * 2));
            }
            _items = incoming;
            _count = count;
        }

        private static void ReadItems(Stream stream, Span<T> items)
        {
            var bytes = MemoryMarshal.AsBytes(items);
            while (!bytes.IsEmpty)
            {
                var read = stream.Read(bytes.Slice(0, Math.Min(IoChunkSize, bytes.Length)));
                if (read == 0)
                    throw new EndOfStreamException("Incomplete DragonData HyperList elements.");
                bytes = bytes.Slice(read);
            }
        }
    }
}
