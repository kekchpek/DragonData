using System;

namespace Kekchpek.DragonData
{
    /// <summary>Receives the current value of a DragonData entry.</summary>
    public delegate void ChangeHandler<T>(T value);

    /// <summary>Receives the current value by readonly reference during a notification.</summary>
    public delegate void RefChangeHandler<T>(in T value);

    /// <summary>A read-only handle to a DragonData entry and its change notifications.</summary>
    /// <remarks>Reads return the handle's default while the entry is absent.</remarks>
    public readonly struct Bindable<T>
    {
        private readonly Subcontainer<T> _subcontainer;
        private readonly Subcontainer.ReadIndexCache _readIndex;
        private readonly T _defaultValue;

        internal Bindable(Subcontainer<T> subcontainer, Subcontainer.ReadIndexCache readIndex, in T defaultValue)
        {
            _subcontainer = subcontainer;
            _readIndex = readIndex;
            _defaultValue = defaultValue;
        }

        internal Subcontainer<T> Subcontainer => _subcontainer ?? throw new InvalidOperationException(
            "Get a DragonData handle through GetValue before using it.");

        internal string Name => _readIndex.Name;

        public T Value => Subcontainer.Get(_readIndex, in _defaultValue);

        public void Bind(Action handler, bool callImmediately = true)
            => Subcontainer.Bind(Name, handler, callImmediately);

        public void Bind(ChangeHandler<T> handler, bool callImmediately = true)
            => Subcontainer.Bind(Name, in _defaultValue, handler, callImmediately);

        public void Bind(Action<T, T> handler)
            => Subcontainer.Bind(Name, in _defaultValue, handler);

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
