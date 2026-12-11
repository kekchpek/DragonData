using System;
using UnityEngine;

namespace Kekchpek.DragonData
{
    /// <summary>A DragonData entry that can synchronize with a Unity Transform.</summary>
    public readonly struct TransformBinding
    {
        private readonly Mutable<TransformData> entry;

        internal TransformBinding(Mutable<TransformData> entry) => this.entry = entry;

        /// <summary>Reads or writes the stored local Transform data.</summary>
        public TransformData Value
        {
            get => entry.Value;
            set => UnityValueBinding<Transform, TransformData>.Set(entry, in value);
        }

        /// <summary>Binds this entry to a Transform on the Unity main thread.</summary>
        /// <remarks>A missing entry takes the target's current data. In LateUpdate, stored changes take priority.</remarks>
        public void Bind(Transform transform)
            => DragonDataSynchronizer.Bind(transform, in entry,
                static (synchronizer, target, storage, name) => new Registration(synchronizer, target, storage, name));

        /// <summary>Disconnects this entry from the Transform on the Unity main thread, if it is bound.</summary>
        public void Unbind(Transform transform) => DragonDataSynchronizer.Unbind(transform, in entry);

        private sealed class Registration : UnityValueBinding<Transform, TransformData>
        {
            internal Registration(DragonDataSynchronizer synchronizer, Transform target, Subcontainer<TransformData> storage,
                string name) : base(synchronizer, target, storage, name) { }

            protected override TransformData Capture() => TransformData.Read(Target);

            protected override TransformData Apply(in TransformData value)
            {
                value.ApplyTo(Target);
                return Capture();
            }
        }
    }
}
