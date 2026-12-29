using System;

namespace Kekchpek.DragonData
{
    /// <summary>Accesses the application's shared DragonData environment.</summary>
    public static class DragonData
    {
        private static DragonDataEnvironment Environment => Shared.Instance;

        /// <summary>The environment used by the static DragonData API.</summary>
        public static DragonDataEnvironment SharedEnvironment => Environment;

        private static class Shared
        {
            internal static readonly DragonDataEnvironment Instance = new DragonDataEnvironment();

            static Shared() { }
        }

        /// <inheritdoc cref="DragonDataEnvironment.BeginBatch"/>
        public static DragonDataBatch BeginBatch() => Environment.BeginBatch();

        /// <inheritdoc cref="DragonDataEnvironment.GetValue{T}(string)"/>
        public static Mutable<T> GetValue<T>(string dataName) where T : unmanaged
            => Environment.GetValue<T>(dataName);

        /// <inheritdoc cref="DragonDataEnvironment.GetValue{T}(string, T)"/>
        public static Mutable<T> GetValue<T>(string dataName, T defaultValue) where T : unmanaged
            => Environment.GetValue(dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.GetValue{T}(string, string)"/>
        public static Mutable<T> GetValue<T>(string containerName, string dataName) where T : unmanaged
            => Environment.GetValue<T>(containerName, dataName);

        /// <inheritdoc cref="DragonDataEnvironment.GetValue{T}(string, string, T)"/>
        public static Mutable<T> GetValue<T>(string containerName, string dataName, T defaultValue) where T : unmanaged
            => Environment.GetValue(containerName, dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.GetTransformBinding(string)"/>
        public static TransformBinding GetTransformBinding(string dataName)
            => Environment.GetTransformBinding(dataName);

        /// <inheritdoc cref="DragonDataEnvironment.GetTransformBinding(string, TransformData)"/>
        public static TransformBinding GetTransformBinding(string dataName, TransformData defaultValue)
            => Environment.GetTransformBinding(dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.GetTransformBinding(string, string)"/>
        public static TransformBinding GetTransformBinding(string containerName, string dataName)
            => Environment.GetTransformBinding(containerName, dataName);

        /// <inheritdoc cref="DragonDataEnvironment.GetTransformBinding(string, string, TransformData)"/>
        public static TransformBinding GetTransformBinding(string containerName, string dataName, TransformData defaultValue)
            => Environment.GetTransformBinding(containerName, dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.GetRigidbodyBinding(string)"/>
        public static RigidbodyBinding GetRigidbodyBinding(string dataName)
            => Environment.GetRigidbodyBinding(dataName);

        /// <inheritdoc cref="DragonDataEnvironment.GetRigidbodyBinding(string, RigidbodyData)"/>
        public static RigidbodyBinding GetRigidbodyBinding(string dataName, RigidbodyData defaultValue)
            => Environment.GetRigidbodyBinding(dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.GetRigidbodyBinding(string, string)"/>
        public static RigidbodyBinding GetRigidbodyBinding(string containerName, string dataName)
            => Environment.GetRigidbodyBinding(containerName, dataName);

        /// <inheritdoc cref="DragonDataEnvironment.GetRigidbodyBinding(string, string, RigidbodyData)"/>
        public static RigidbodyBinding GetRigidbodyBinding(string containerName, string dataName, RigidbodyData defaultValue)
            => Environment.GetRigidbodyBinding(containerName, dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.GetReferenceValue{T}(string, T)"/>
        public static Mutable<T> GetReferenceValue<T>(string dataName, T defaultValue = null) where T : class
            => Environment.GetReferenceValue(dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.GetReferenceValue{T}(string, string, T)"/>
        public static Mutable<T> GetReferenceValue<T>(string containerName, string dataName, T defaultValue = null)
            where T : class, ISaveableObject, new()
            => Environment.GetReferenceValue(containerName, dataName, defaultValue);

        /// <inheritdoc cref="DragonDataEnvironment.TryGetValue{T}"/>
        public static bool TryGetValue<T>(string containerName, string dataName, out T value)
            => Environment.TryGetValue(containerName, dataName, out value);

        /// <inheritdoc cref="DragonDataEnvironment.RemoveValue{T}"/>
        public static bool RemoveValue<T>(string containerName, string dataName)
            => Environment.RemoveValue<T>(containerName, dataName);

        /// <inheritdoc cref="DragonDataEnvironment.GetList{T}"/>
        public static BindableList<T> GetList<T>(string containerName, string listName) where T : unmanaged
            => Environment.GetList<T>(containerName, listName);

        /// <summary>Gets the shared string list for this container and name, creating it empty if needed.</summary>
        public static BindableStringList GetStringList(string containerName, string listName)
            => Environment.GetStringList(containerName, listName);

        public static void SetConverter<T1, T2>(Func<T1, T2> converter) where T1 : unmanaged where T2 : unmanaged
            => Environment.SetConverter(converter);

        public static void Load(string containerName, string saveName) => Environment.Load(containerName, saveName);

        public static void Save(string containerName) => Environment.Save(containerName);

        public static void Save(string containerName, string overrideSaveName)
            => Environment.Save(containerName, overrideSaveName);

        public static void SaveAll() => Environment.SaveAll();
    }
}
