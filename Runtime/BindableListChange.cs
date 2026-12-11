using System;

namespace Kekchpek.DragonData
{
    /// <summary>Identifies a committed list operation.</summary>
    public enum BindableListChangeKind
    {
        Add,
        Remove,
        Replace,
        SwapRemove,
        Reset
    }

    /// <summary>A committed list operation. Its index refers to its position in the sequence of operations.</summary>
    public readonly struct BindableListChange<T> where T : unmanaged
    {
        private readonly ReadOnlyMemory<T> oldItems;
        private readonly ReadOnlyMemory<T> newItems;
        private readonly int movedFrom;

        internal BindableListChange(BindableListChangeKind kind, int index, T[] oldItems, T[] newItems,
            int movedFrom = -1, T movedItem = default)
            : this(kind, index, new ReadOnlyMemory<T>(oldItems), new ReadOnlyMemory<T>(newItems), movedFrom, movedItem) { }

        internal BindableListChange(int index, T[] items, int count)
            : this(BindableListChangeKind.Replace, index, items.AsMemory(0, count), items.AsMemory(count), -1, default) { }

        private BindableListChange(BindableListChangeKind kind, int index, ReadOnlyMemory<T> oldItems,
            ReadOnlyMemory<T> newItems, int movedFrom, T movedItem)
        {
            Kind = kind;
            Index = index;
            this.oldItems = oldItems;
            this.newItems = newItems;
            this.movedFrom = movedFrom;
            MovedItem = movedItem;
        }

        public BindableListChangeKind Kind { get; }
        public int Index { get; }
        public ReadOnlySpan<T> OldItems => oldItems.Span;
        public ReadOnlySpan<T> NewItems => newItems.Span;

        /// <summary>The former index of the last item moved into <see cref="Index"/>, or -1 if nothing moved.</summary>
        public int MovedFrom => Kind == BindableListChangeKind.SwapRemove ? movedFrom : -1;

        /// <summary>The item moved into <see cref="Index"/> by a swap removal, when <see cref="MovedFrom"/> is nonnegative.</summary>
        public T MovedItem { get; }
    }

    /// <summary>Receives ordered operations after they have all been applied.</summary>
    public delegate void BindableListChangeHandler<T>(ReadOnlySpan<BindableListChange<T>> changes) where T : unmanaged;

    /// <summary>Receives a single operation from the committed sequence.</summary>
    public delegate void BindableListOperationHandler<T>(BindableListChange<T> change) where T : unmanaged;
}
