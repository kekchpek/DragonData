using System;
using UnityEngine;

namespace Kekchpek.DragonData
{
    internal abstract class UnityValueBinding
    {
        protected DragonDataSynchronizer Synchronizer { get; private set; }

        protected UnityValueBinding(DragonDataSynchronizer synchronizer) => Synchronizer = synchronizer;

        internal abstract void Initialize();
        internal abstract void Resume();
        internal abstract void Pause();
        internal abstract void Synchronize();
        protected abstract void Release();

        internal void Detach()
        {
            var synchronizer = Synchronizer;
            if (synchronizer is null)
                return;
            Synchronizer = null;
            synchronizer.Remove(this);
            try
            {
                Release();
            }
            finally
            {
                synchronizer.RemoveIfEmptyInEditMode();
            }
        }
    }

    internal abstract class UnityValueBinding<TTarget, TData> : UnityValueBinding
        where TTarget : Component
        where TData : unmanaged, IEquatable<TData>
    {
        private Subcontainer<TData> subcontainer;
        private string dataName;
        private Action onChanged;
        private TData lastStored;
        private TData lastObserved;
        private bool subscribed;
        private bool seedPending;
        private bool hasStored;
        private bool dirty;
        private bool expectOwnNotification;

        protected TTarget Target { get; private set; }
        protected ref readonly TData LastObserved => ref lastObserved;

        protected UnityValueBinding(DragonDataSynchronizer synchronizer, TTarget target, Subcontainer<TData> subcontainer,
            string dataName)
            : base(synchronizer)
        {
            Target = target;
            this.subcontainer = subcontainer;
            this.dataName = dataName;
            onChanged = MarkDirty;
        }

        internal bool Matches(TTarget target, Subcontainer<TData> storage, string name)
            => Target == target && ReferenceEquals(subcontainer, storage) && dataName == name;

        internal override void Initialize()
        {
            seedPending = !subcontainer.TryGetValue(dataName, out _);
            if (seedPending && !subcontainer.Environment.HasActiveBatch)
                Seed();
            if (Synchronizer.isActiveAndEnabled)
                Subscribe();
        }

        internal static void Set(in Mutable<TData> entry, in TData value)
        {
            var subcontainer = entry.Subcontainer;
            if (subcontainer.Environment.RejectDirectWrite())
                return;
            if (!subcontainer.TryGetValue(entry.Name, out _))
                subcontainer.EnsureValue(entry.Name, entry.Value);
            subcontainer.Set(entry.Name, in value, force: false);
        }

        protected abstract TData Capture();
        protected abstract TData Apply(in TData value);

        internal override void Synchronize()
        {
            if (!subscribed)
                return;
            if (Target == null)
            {
                Detach();
                return;
            }

            if (subcontainer.Environment.HasActiveBatch)
                return;

            if (!subcontainer.TryGetValue(dataName, out var stored))
            {
                if (seedPending)
                    Seed();
                else
                    hasStored = false;
                return;
            }

            seedPending = false;
            // Load can replace entries silently. The callback also catches ForceSet and changes that revert within a frame.
            if (dirty || !hasStored || !stored.Equals(lastStored))
            {
                dirty = false;
                hasStored = true;
                lastStored = stored;
                lastObserved = Apply(in stored);
                return;
            }

            var observed = Capture();
            if (observed.Equals(lastObserved))
                return;
            lastObserved = observed;
            if (observed.Equals(stored))
                return;

            lastStored = observed;
            expectOwnNotification = true;
            try
            {
                subcontainer.Set(dataName, in observed, force: false);
            }
            finally
            {
                expectOwnNotification = false;
            }
        }

        private void Seed()
        {
            var observed = Capture();
            subcontainer.EnsureValue(dataName, in observed);
            seedPending = false;
            hasStored = true;
            lastStored = observed;
            lastObserved = observed;
        }

        private void MarkDirty()
        {
            if (expectOwnNotification)
                expectOwnNotification = false;
            else
                dirty = true;
        }

        internal override void Resume()
        {
            if (subscribed || !Synchronizer.isActiveAndEnabled)
                return;
            hasStored = false;
            Subscribe();
        }

        private void Subscribe()
        {
            subscribed = true;
            subcontainer.Bind(dataName, onChanged, callImmediately: false);
        }

        internal override void Pause()
        {
            if (!subscribed || Synchronizer.isActiveAndEnabled)
                return;
            subscribed = false;
            subcontainer.Unbind(dataName, onChanged);
        }

        protected override void Release()
        {
            var storage = subcontainer;
            var name = dataName;
            var handler = onChanged;
            var wasSubscribed = subscribed;
            onChanged = null;
            subcontainer = null;
            dataName = null;
            Target = null;
            subscribed = false;
            if (wasSubscribed)
                storage.Unbind(name, handler);
        }
    }
}
