using System;
using UnityEngine;

namespace Kekchpek.DragonData
{
    /// <summary>A snapshot of the motion and physical parameters of a Unity 3D Rigidbody.</summary>
    [Serializable]
    public struct RigidbodyData : IEquatable<RigidbodyData>
    {
        /// <summary>The body's position in world space.</summary>
        public Vector3 Position;

        /// <summary>The body's orientation in world space.</summary>
        public Quaternion Rotation;

        /// <summary>The body's world-space linear velocity in units per second.</summary>
        public Vector3 LinearVelocity;

        /// <summary>The body's angular velocity in radians per second.</summary>
        public Vector3 AngularVelocity;

        [SerializeField] private Vector3 acceleration;
        [SerializeField] private Vector3 angularAcceleration;

        public float Mass;
        public float LinearDamping;
        public float AngularDamping;
        public float MaxLinearVelocity;
        public float MaxAngularVelocity;
        public float MaxDepenetrationVelocity;
        public float SleepThreshold;
        public int SolverIterations;
        public int SolverVelocityIterations;
        public bool UseGravity;
        public bool IsKinematic;

        /// <summary>The observed change in linear velocity per second.</summary>
        public readonly Vector3 Acceleration => acceleration;

        /// <summary>The observed change in angular velocity per second.</summary>
        public readonly Vector3 AngularAcceleration => angularAcceleration;

        /// <summary>The starting state of a new Rigidbody at the origin with Unity's standard physics settings.</summary>
        public static RigidbodyData Default => new RigidbodyData
        {
            Rotation = Quaternion.identity,
            Mass = 1f,
            AngularDamping = 0.05f,
            MaxLinearVelocity = 1e16f,
            MaxAngularVelocity = 50f,
            MaxDepenetrationVelocity = 10f,
            SleepThreshold = 0.005f,
            SolverIterations = 6,
            SolverVelocityIterations = 1,
            UseGravity = true
        };

        /// <summary>Reads the current body state on Unity's main thread.</summary>
        /// <remarks>A single sample has zero measured acceleration.</remarks>
        /// <exception cref="ArgumentNullException">The body is null or destroyed.</exception>
        public static RigidbodyData Capture(Rigidbody body)
        {
            if (!body)
                throw new ArgumentNullException(nameof(body));

            return new RigidbodyData
            {
                Position = body.position,
                Rotation = body.rotation,
                LinearVelocity = body.linearVelocity,
                LinearDamping = body.linearDamping,
                AngularDamping = body.angularDamping,
                AngularVelocity = body.angularVelocity,
                Mass = body.mass,
                MaxLinearVelocity = body.maxLinearVelocity,
                MaxAngularVelocity = body.maxAngularVelocity,
                MaxDepenetrationVelocity = body.maxDepenetrationVelocity,
                SleepThreshold = body.sleepThreshold,
                SolverIterations = body.solverIterations,
                SolverVelocityIterations = body.solverVelocityIterations,
                UseGravity = body.useGravity,
                IsKinematic = body.isKinematic
            };
        }

        internal void MeasureAcceleration(in RigidbodyData previous, float elapsed)
        {
            if (elapsed > 0f)
            {
                acceleration = (LinearVelocity - previous.LinearVelocity) / elapsed;
                angularAcceleration = (AngularVelocity - previous.AngularVelocity) / elapsed;
                return;
            }

            // A rendered frame can complete without a physics step.
            acceleration = elapsed == 0f && LinearVelocity.Equals(previous.LinearVelocity)
                ? previous.acceleration : Vector3.zero;
            angularAcceleration = elapsed == 0f && AngularVelocity.Equals(previous.AngularVelocity)
                ? previous.angularAcceleration : Vector3.zero;
        }

        internal readonly void ApplyTo(Rigidbody body)
        {
            // Avoid redundant setters so a stationary, sleeping body stays asleep when applying its snapshot.
            if (body.isKinematic != IsKinematic)
                body.isKinematic = IsKinematic;
            if (body.useGravity != UseGravity)
                body.useGravity = UseGravity;
            if (!body.mass.Equals(Mass))
                body.mass = Mass;
            if (!body.linearDamping.Equals(LinearDamping))
                body.linearDamping = LinearDamping;
            if (!body.angularDamping.Equals(AngularDamping))
                body.angularDamping = AngularDamping;
            if (!body.maxLinearVelocity.Equals(MaxLinearVelocity))
                body.maxLinearVelocity = MaxLinearVelocity;
            if (!body.maxAngularVelocity.Equals(MaxAngularVelocity))
                body.maxAngularVelocity = MaxAngularVelocity;
            if (!body.maxDepenetrationVelocity.Equals(MaxDepenetrationVelocity))
                body.maxDepenetrationVelocity = MaxDepenetrationVelocity;
            if (!body.sleepThreshold.Equals(SleepThreshold))
                body.sleepThreshold = SleepThreshold;
            if (body.solverIterations != SolverIterations)
                body.solverIterations = SolverIterations;
            if (body.solverVelocityIterations != SolverVelocityIterations)
                body.solverVelocityIterations = SolverVelocityIterations;
            if (!body.position.Equals(Position))
                body.position = Position;
            if (!body.rotation.Equals(Rotation))
                body.rotation = Rotation;

            if (IsKinematic)
                return;

            if (!body.linearVelocity.Equals(LinearVelocity))
                body.linearVelocity = LinearVelocity;
            if (!body.angularVelocity.Equals(AngularVelocity))
                body.angularVelocity = AngularVelocity;
        }

        public readonly bool Equals(RigidbodyData other) => Equals(in other);

        internal readonly bool Equals(in RigidbodyData other)
            => Position.Equals(other.Position) && Rotation.Equals(other.Rotation) &&
               LinearVelocity.Equals(other.LinearVelocity) && AngularVelocity.Equals(other.AngularVelocity) &&
               acceleration.Equals(other.acceleration) && angularAcceleration.Equals(other.angularAcceleration) &&
               Mass.Equals(other.Mass) && LinearDamping.Equals(other.LinearDamping) &&
               AngularDamping.Equals(other.AngularDamping) && MaxLinearVelocity.Equals(other.MaxLinearVelocity) &&
               MaxAngularVelocity.Equals(other.MaxAngularVelocity) &&
               MaxDepenetrationVelocity.Equals(other.MaxDepenetrationVelocity) &&
               SleepThreshold.Equals(other.SleepThreshold) && SolverIterations == other.SolverIterations &&
               SolverVelocityIterations == other.SolverVelocityIterations && UseGravity == other.UseGravity &&
               IsKinematic == other.IsKinematic;

        public override readonly bool Equals(object obj) => obj is RigidbodyData other && Equals(in other);

        public override readonly int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Position);
            hash.Add(Rotation);
            hash.Add(LinearVelocity);
            hash.Add(AngularVelocity);
            hash.Add(acceleration);
            hash.Add(angularAcceleration);
            hash.Add(Mass);
            hash.Add(LinearDamping);
            hash.Add(AngularDamping);
            hash.Add(MaxLinearVelocity);
            hash.Add(MaxAngularVelocity);
            hash.Add(MaxDepenetrationVelocity);
            hash.Add(SleepThreshold);
            hash.Add(SolverIterations);
            hash.Add(SolverVelocityIterations);
            hash.Add(UseGravity);
            hash.Add(IsKinematic);
            return hash.ToHashCode();
        }
    }
}
