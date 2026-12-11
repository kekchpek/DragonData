namespace Kekchpek.DragonData
{
    public sealed partial class DragonDataEnvironment
    {
        /// <summary>Gets an in-memory Transform binding. The first target seeds a missing entry.</summary>
        public TransformBinding GetTransformBinding(string dataName)
            => GetTransformBinding(NoSaveContainerName, dataName);

        /// <summary>Gets an in-memory Transform binding and initializes a missing entry to the supplied value.</summary>
        public TransformBinding GetTransformBinding(string dataName, TransformData defaultValue)
            => GetTransformBinding(NoSaveContainerName, dataName, defaultValue);

        /// <summary>Gets a Transform binding in the named container. The first target seeds a missing entry.</summary>
        public TransformBinding GetTransformBinding(string containerName, string dataName)
            => new TransformBinding(GetUninitializedBinding(containerName, dataName, TransformData.Identity));

        /// <summary>Gets a Transform binding and initializes a missing entry to the supplied value.</summary>
        public TransformBinding GetTransformBinding(string containerName, string dataName, TransformData defaultValue)
            => new TransformBinding(GetValue(containerName, dataName, defaultValue));

        /// <summary>Gets an in-memory Rigidbody binding. The first target seeds a missing entry.</summary>
        public RigidbodyBinding GetRigidbodyBinding(string dataName)
            => GetRigidbodyBinding(NoSaveContainerName, dataName);

        /// <summary>Gets an in-memory Rigidbody binding and initializes a missing entry to the supplied value.</summary>
        public RigidbodyBinding GetRigidbodyBinding(string dataName, RigidbodyData defaultValue)
            => GetRigidbodyBinding(NoSaveContainerName, dataName, defaultValue);

        /// <summary>Gets a Rigidbody binding in the named container. The first target seeds a missing entry.</summary>
        public RigidbodyBinding GetRigidbodyBinding(string containerName, string dataName)
            => new RigidbodyBinding(GetUninitializedBinding(containerName, dataName, RigidbodyData.Default));

        /// <summary>Gets a Rigidbody binding and initializes a missing entry to the supplied value.</summary>
        public RigidbodyBinding GetRigidbodyBinding(string containerName, string dataName, RigidbodyData defaultValue)
            => new RigidbodyBinding(GetValue(containerName, dataName, defaultValue));

        private Mutable<T> GetUninitializedBinding<T>(string containerName, string dataName, in T defaultValue)
            where T : unmanaged
            => GetOrCreateValue(containerName, dataName, in defaultValue, ValueFactory<T>.Create,
                registerFactory: true, initialize: false);
    }
}
