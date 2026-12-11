using System;
using UnityEngine;

namespace Kekchpek.DragonData
{
    /// <summary>A DragonData entry that can synchronize with a Unity 3D Rigidbody.</summary>
    public readonly struct RigidbodyBinding
    {
        private readonly Mutable<RigidbodyData> entry;

        internal RigidbodyBinding(Mutable<RigidbodyData> entry) => this.entry = entry;

        /// <summary>Reads or writes the stored Rigidbody data.</summary>
        public RigidbodyData Value
        {
            get => entry.Value;
            set => UnityValueBinding<Rigidbody, RigidbodyData>.Set(entry, in value);
        }

        /// <summary>Binds this entry to a Rigidbody on the Unity main thread.</summary>
        /// <remarks>A missing entry takes the target's current data. In LateUpdate, stored changes take priority.</remarks>
        public void Bind(Rigidbody rigidbody)
            => DragonDataSynchronizer.Bind(rigidbody, in entry,
                static (synchronizer, target, storage, name) => new Registration(synchronizer, target, storage, name));

        /// <summary>Disconnects this entry from the Rigidbody on the Unity main thread, if it is bound.</summary>
        public void Unbind(Rigidbody rigidbody) => DragonDataSynchronizer.Unbind(rigidbody, in entry);

        private sealed class Registration : UnityValueBinding<Rigidbody, RigidbodyData>
        {
            private double previousTime;
            private bool hasSample;

            internal Registration(DragonDataSynchronizer synchronizer, Rigidbody target, Subcontainer<RigidbodyData> storage,
                string name) : base(synchronizer, target, storage, name) { }

            private static double SampleTime => Physics.simulationMode == SimulationMode.FixedUpdate
                ? Time.fixedTimeAsDouble : Time.timeAsDouble;

            protected override RigidbodyData Capture()
            {
                var sample = RigidbodyData.Capture(Target);
                var time = SampleTime;
                if (hasSample)
                    sample.MeasureAcceleration(in LastObserved, (float)(time - previousTime));
                hasSample = true;
                previousTime = time;
                return sample;
            }

            protected override RigidbodyData Apply(in RigidbodyData value)
            {
                value.ApplyTo(Target);
                // Start measuring from the actual body after applying settings or a new velocity.
                hasSample = false;
                return Capture();
            }
        }
    }
}
