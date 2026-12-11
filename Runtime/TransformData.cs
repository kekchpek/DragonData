using System;
using UnityEngine;

namespace Kekchpek.DragonData
{
    /// <summary>A Transform's position, rotation, and scale in its parent's coordinate space.</summary>
    [Serializable]
    public struct TransformData : IEquatable<TransformData>
    {
        public static TransformData Identity => new TransformData(Vector3.zero, Quaternion.identity, Vector3.one);

        public Vector3 LocalPosition;
        public Quaternion LocalRotation;
        public Vector3 LocalScale;

        public TransformData(Vector3 localPosition, Quaternion localRotation, Vector3 localScale)
        {
            LocalPosition = localPosition;
            LocalRotation = localRotation;
            LocalScale = localScale;
        }

        /// <summary>Captures the current local Transform values on the Unity main thread.</summary>
        public static TransformData Capture(Transform transform)
        {
            if (transform == null)
                throw new ArgumentNullException(nameof(transform));
            return Read(transform);
        }

        internal static TransformData Read(Transform transform)
        {
            transform.GetLocalPositionAndRotation(out var position, out var rotation);
            return new TransformData(position, rotation, transform.localScale);
        }

        internal readonly void ApplyTo(Transform transform)
        {
            transform.GetLocalPositionAndRotation(out var position, out var rotation);
            if (!position.Equals(LocalPosition) || !rotation.Equals(LocalRotation))
                transform.SetLocalPositionAndRotation(LocalPosition, LocalRotation);
            if (!transform.localScale.Equals(LocalScale))
                transform.localScale = LocalScale;
        }

        public readonly bool Equals(TransformData other) => LocalPosition.Equals(other.LocalPosition)
            && LocalRotation.Equals(other.LocalRotation) && LocalScale.Equals(other.LocalScale);

        public override readonly bool Equals(object obj) => obj is TransformData other && Equals(other);

        public override readonly int GetHashCode() => HashCode.Combine(LocalPosition, LocalRotation, LocalScale);
    }
}
