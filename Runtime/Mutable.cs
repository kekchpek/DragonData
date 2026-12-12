using System;

namespace Kekchpek.DragonData
{
    /// <summary>A read-write handle to a DragonData entry and its change notifications.</summary>
    /// <remarks>Reads return the handle's default while the entry is absent. Call GetValue or GetReferenceValue to create it before writing.</remarks>
    public readonly struct Mutable<T>
    {
        private readonly Subcontainer<T> _subcontainer;
        private readonly Subcontainer.ReadIndexCache _readIndex;
        private readonly T _defaultValue;

        internal Mutable(Subcontainer<T> subcontainer, Subcontainer.ReadIndexCache readIndex, in T defaultValue)
        {
            _subcontainer = subcontainer;
            _readIndex = readIndex;
            _defaultValue = defaultValue;
        }

        internal Subcontainer<T> Subcontainer => _subcontainer ?? throw new InvalidOperationException(
            "Get a DragonData handle through GetValue or GetReferenceValue before using it.");

        internal string Name => _readIndex.Name;

        /// <summary>Runs after a change handler is bound to this entry.</summary>
        public event Action OnAnySubscription
        {
            add => Subcontainer.AddSubscriptionObserver(Name, value, cleared: false);
            remove => Subcontainer.RemoveSubscriptionObserver(Name, value, cleared: false);
        }

        /// <summary>Runs after the last change handler is removed from this entry.</summary>
        public event Action OnSubscriptionsCleared
        {
            add => Subcontainer.AddSubscriptionObserver(Name, value, cleared: true);
            remove => Subcontainer.RemoveSubscriptionObserver(Name, value, cleared: true);
        }

        public T Value
        {
            get => Subcontainer.Get(_readIndex, in _defaultValue);
            set => Subcontainer.Set(Name, in value, force: false);
        }

        public static implicit operator Bindable<T>(Mutable<T> mutable)
            => new Bindable<T>(mutable._subcontainer, mutable._readIndex, in mutable._defaultValue);

        /// <summary>Sets the value and notifies handlers if it changes.</summary>
        public void Set(T value) => Subcontainer.Set(Name, in value, force: false);

        /// <summary>Sets the value and notifies handlers even if it compares equal.</summary>
        public void ForceSet(T value) => Subcontainer.Set(Name, in value, force: true);

        /// <summary>Copies the source's current value and follows subsequent changes.</summary>
        public void Proxy(Bindable<T> source) => Subcontainer.Proxy(Name, source);

        /// <summary>Stops following a proxied source and keeps the most recent value.</summary>
        public void StopProxying()
        {
            var subcontainer = Subcontainer;
            if (subcontainer.Environment?.RejectDirectWrite() != true)
                subcontainer.StopProxying(Name);
        }

        public void Bind(Action handler, bool callImmediately = true)
            => Subcontainer.Bind(Name, handler, callImmediately);

        public void Bind(ChangeHandler<T> handler, bool callImmediately = true)
            => Subcontainer.Bind(Name, in _defaultValue, handler, callImmediately);

        public void Bind(Action<T, T> handler) => Subcontainer.Bind(Name, in _defaultValue, handler);

        public void Bind(RefChangeHandler<T> handler, bool callImmediately = true)
            => Subcontainer.Bind(Name, in _defaultValue, handler, callImmediately);

        public void Unbind(Action handler) => Subcontainer.Unbind(Name, handler);

        public void Unbind(ChangeHandler<T> handler) => Subcontainer.Unbind(Name, handler);

        public void Unbind(Action<T, T> handler) => Subcontainer.Unbind(Name, handler);

        public void Unbind(RefChangeHandler<T> handler) => Subcontainer.Unbind(Name, handler);

        internal void BindAction(Action<T> handler, bool callImmediately)
            => Subcontainer.BindAction(Name, in _defaultValue, handler, callImmediately);

        internal void UnbindAction(Action<T> handler) => Subcontainer.UnbindAction(Name, handler);
    }
}
