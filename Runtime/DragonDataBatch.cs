using System;
using System.Collections.Generic;

namespace Kekchpek.DragonData
{
    /// <summary>Stages writes to existing values and lists in one DragonData environment.</summary>
    /// <remarks>Use on the owning environment's thread. Dispose an uncommitted batch to discard its writes.</remarks>
    public sealed class DragonDataBatch : IDisposable
    {
        private readonly DragonDataEnvironment environment;
        private Dictionary<object, IChanges> changes;
        private bool committing;

        internal DragonDataBatch(DragonDataEnvironment environment) => this.environment = environment;

        /// <summary>Reads a staged value if present, or the handle's current value otherwise.</summary>
        public T Get<T>(Mutable<T> target)
        {
            var subcontainer = GetOwnedSubcontainer(target);
            if (changes != null && changes.TryGetValue(subcontainer, out var group) &&
                ((Changes<T>)group).Staged.TryGetValue(target.Name, out var pending))
                return pending;
            return target.Value;
        }

        /// <summary>Stages a replacement value. Repeated writes to the same entry keep the last value.</summary>
        public void Set<T>(Mutable<T> target, T value)
        {
            var subcontainer = GetOwnedSubcontainer(target);
            changes ??= new Dictionary<object, IChanges>();
            if (!changes.TryGetValue(subcontainer, out var group))
            {
                group = new Changes<T>(subcontainer);
                changes.Add(subcontainer, group);
            }
            ((Changes<T>)group).Staged[target.Name] = value;
        }

        /// <summary>Gets the editor for an existing list in this environment.</summary>
        /// <remarks>The editor observes staged changes and is valid until the batch closes.</remarks>
        /// <exception cref="InvalidOperationException">The list is server-authoritative on the client.</exception>
        public BindableListEditor<T> Edit<T>(BindableList<T> list) where T : unmanaged
            => EditList(list, replicated: false);

        /// <summary>Gets the editor for an existing string list in this environment.</summary>
        /// <remarks>The editor observes staged changes and is valid until the batch closes.</remarks>
        /// <exception cref="InvalidOperationException">The list is server-authoritative on the client.</exception>
        public BindableListEditor<string> Edit(BindableStringList list) => EditList(list, replicated: false);

        internal BindableListEditor<T> EditReplicatedList<T>(BindableList<T> list) where T : unmanaged
            => EditList(list, replicated: true);

        internal BindableListEditor<T> EditList<T>(BindableListBase<T> list, bool replicated)
        {
            EnsureOpen();
            if (list == null)
                throw new ArgumentNullException(nameof(list));
            if (!ReferenceEquals(list.Owner, environment))
                throw new ArgumentException("The DragonData list must belong to this environment.", nameof(list));
            if (!replicated)
                list.RequireUnprotectedWrite();

            changes ??= new Dictionary<object, IChanges>();
            if (!changes.TryGetValue(list, out var group))
            {
                group = new BindableListEditor<T>(this, list);
                changes.Add(list, group);
            }
            return (BindableListEditor<T>)group;
        }

        /// <summary>Validates and applies all writes before notifying subscribers, then closes the batch.</summary>
        /// <remarks>A validation failure discards the batch. Exceptions from subscribers occur after the writes are committed.</remarks>
        public void Commit() => Commit(null);

        /// <summary>Commits the writes and invokes a callback before publishing the change notifications.</summary>
        /// <remarks>The callback runs only after a successful commit and after the batch closes. Exceptions from the callback propagate after the writes are committed.</remarks>
        public void Commit(Action onApplied)
        {
            EnsureOpen();
            var pending = changes;
            try
            {
                try
                {
                    committing = true;
                    if (pending != null)
                    {
                        foreach (var group in pending.Values)
                            group.Prepare();
                        foreach (var group in pending.Values)
                            group.Apply();
                    }
                }
                finally
                {
                    committing = false;
                    Close();
                }

                onApplied?.Invoke();
                if (pending != null)
                    foreach (var group in pending.Values)
                        group.Notify();
            }
            finally
            {
                Discard(pending);
            }
        }

        /// <summary>Closes the batch and discards any pending writes.</summary>
        public void Dispose()
        {
            if (committing)
                throw new InvalidOperationException("DragonData cannot dispose a batch during its commit.");
            var pending = changes;
            Close();
            Discard(pending);
        }

        private void Close()
        {
            changes = null;
            environment.EndBatch(this);
        }

        private static void Discard(Dictionary<object, IChanges> pending)
        {
            if (pending != null)
                foreach (var group in pending.Values)
                    group.Discard();
        }

        private Subcontainer<T> GetOwnedSubcontainer<T>(Mutable<T> target)
        {
            EnsureOpen();
            var subcontainer = target.Subcontainer;
            if (!ReferenceEquals(subcontainer.Environment, environment))
                throw new ArgumentException("The DragonData value belongs to a different environment.", nameof(target));
            return subcontainer;
        }

        internal void EnsureOpen()
        {
            if (committing || !environment.IsActiveBatch(this))
                throw new InvalidOperationException("The DragonData batch is not open for writes.");
        }

        internal interface IChanges
        {
            void Prepare();
            void Apply();
            void Notify();
            void Discard();
        }

        private sealed class Changes<T> : IChanges
        {
            private readonly Subcontainer<T> subcontainer;
            private List<Write> prepared;

            internal readonly Dictionary<string, T> Staged = new Dictionary<string, T>(StringComparer.Ordinal);

            internal Changes(Subcontainer<T> subcontainer) => this.subcontainer = subcontainer;

            public void Prepare()
            {
                foreach (var pair in Staged)
                {
                    var value = pair.Value;
                    var index = subcontainer.PrepareBatchWrite(pair.Key, in value, out var previous);
                    if (index >= 0)
                    {
                        prepared ??= new List<Write>(Staged.Count);
                        prepared.Add(new Write(index, pair.Key, in previous, in value));
                    }
                }
            }

            public void Apply()
            {
                if (prepared == null)
                    return;
                foreach (var write in prepared)
                    subcontainer.ApplyBatchWrite(write.Index, in write.Value);
            }

            public void Notify()
            {
                if (prepared == null)
                    return;
                foreach (var write in prepared)
                    subcontainer.NotifyChange(write.Name, in write.Previous, in write.Value);
            }

            public void Discard() { }

            private readonly struct Write
            {
                internal readonly int Index;
                internal readonly string Name;
                internal readonly T Previous;
                internal readonly T Value;

                internal Write(int index, string name, in T previous, in T value)
                {
                    Index = index;
                    Name = name;
                    Previous = previous;
                    Value = value;
                }
            }
        }
    }
}
