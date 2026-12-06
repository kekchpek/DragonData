using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Kekchpek.DragonData
{
    /// <summary>Owns a set of DragonData containers and their save files.</summary>
    public sealed class DragonDataEnvironment
    {
        private const string NoSaveContainerName = "__NO_SAVE_CONTAINER__";

        private readonly Dictionary<string, Container> containers = new Dictionary<string, Container>(StringComparer.Ordinal);
        private readonly Dictionary<string, Func<Subcontainer>> factories = new Dictionary<string, Func<Subcontainer>>(StringComparer.Ordinal);
        private readonly Dictionary<Type, Func<Subcontainer, Subcontainer>> converters = new Dictionary<Type, Func<Subcontainer, Subcontainer>>();
        private readonly SaveStorage storage;
        private Dictionary<string, Func<IHyperList>> listFactories;

        public DragonDataEnvironment() : this(SaveStorage.DefaultDirectory) { }

        public DragonDataEnvironment(string saveDirectory)
        {
            storage = new SaveStorage(saveDirectory);
        }

        /// <summary>Gets an in-memory handle and initializes a missing entry to the type's default.</summary>
        public Mutable<T> GetValue<T>(string dataName)
            => GetValue<T>(NoSaveContainerName, dataName, default);

        /// <summary>Gets an in-memory handle and initializes a missing entry to <paramref name="defaultValue"/>.</summary>
        public Mutable<T> GetValue<T>(string dataName, T defaultValue)
            => GetValue(NoSaveContainerName, dataName, defaultValue);

        /// <summary>Gets a handle and initializes a missing entry to the type's default.</summary>
        public Mutable<T> GetValue<T>(string containerName, string dataName)
            => GetValue<T>(containerName, dataName, default);

        /// <summary>Gets a handle and initializes a missing entry to <paramref name="defaultValue"/>.</summary>
        /// <exception cref="ArgumentException">The type is unsupported for the requested container.</exception>
        public Mutable<T> GetValue<T>(string containerName, string dataName, T defaultValue)
        {
            ValidateEntryNames(containerName, dataName, nameof(dataName));
            containers.TryGetValue(containerName, out var container);
            var subcontainer = container?.FindSubcontainer<T>() ?? CreateValueSubcontainer<T>(containerName, container);
            subcontainer.EnsureValue(dataName, in defaultValue);
            return new Mutable<T>(subcontainer, dataName, in defaultValue);
        }

        /// <summary>Gets the stored value of an existing entry. Returns false when the entry is absent.</summary>
        public bool TryGetValue<T>(string containerName, string dataName, out T value)
        {
            var subcontainer = FindSubcontainer<T>(containerName, dataName);
            if (subcontainer != null)
                return subcontainer.TryGetValue(dataName, out value);
            value = default;
            return false;
        }

        /// <summary>Removes an existing entry from memory and returns whether it was present.</summary>
        /// <remarks>Call Save to persist the removal. Call GetValue to create the entry again.</remarks>
        public bool RemoveValue<T>(string containerName, string dataName)
            => FindSubcontainer<T>(containerName, dataName)?.RemoveValue(dataName) == true;

        /// <summary>Gets the shared list for this container, element type and name, creating it empty if needed.</summary>
        /// <remarks>Loading the container replaces the list contents in place.</remarks>
        public HyperList<T> GetList<T>(string containerName, string listName) where T : unmanaged
        {
            ValidateEntryNames(containerName, listName, nameof(listName));
            var container = GetOrCreateContainer(containerName);
            listFactories ??= new Dictionary<string, Func<IHyperList>>(StringComparer.Ordinal);
            RegisterFactory(listFactories, ListFactory<T>.Name, ListFactory<T>.Create);
            return container.GetList<T>(listName);
        }

        public void SetConverter<T1, T2>(Func<T1, T2> converter) where T1 : unmanaged where T2 : unmanaged
        {
            if (converter == null)
                throw new ArgumentNullException(nameof(converter));
            // Both concrete subcontainers are rooted when a migration is registered.
            RegisterFactory(factories, ValueFactory<T1>.Name, ValueFactory<T1>.CreateUnmanaged);
            RegisterFactory(factories, ValueFactory<T2>.Name, ValueFactory<T2>.CreateUnmanaged);
            converters[typeof(T1)] = source => ((UnmanagedSubcontainer<T1>)source).Convert(converter);
        }

        public void Load(string containerName, string saveName)
        {
            if (containerName == NoSaveContainerName)
                return;

            SaveStorage.ValidateName(containerName, nameof(containerName));
            SaveStorage.ValidateName(saveName, nameof(saveName));
            var existing = containers.TryGetValue(containerName, out var container);
            container ??= new Container();
            try
            {
                if (storage.Load(containerName, saveName, stream => container.Load(stream, saveName, this)) && !existing)
                    containers.Add(containerName, container);
            }
            catch (Exception error)
            {
                Debug.LogError($"DragonData could not load '{containerName}/{saveName}': {error.Message}");
            }
        }

        public void Save(string containerName)
        {
            if (containerName == NoSaveContainerName)
                return;

            var container = FindContainer(containerName);
            storage.Save(containerName, container.SaveName, container.Save);
        }

        public void Save(string containerName, string overrideSaveName)
        {
            if (containerName == NoSaveContainerName)
                return;

            var container = FindContainer(containerName);
            storage.Save(containerName, overrideSaveName, container.Save);
        }

        public void SaveAll()
        {
            foreach (var pair in containers)
                if (pair.Key != NoSaveContainerName)
                    storage.Save(pair.Key, pair.Value.SaveName, pair.Value.Save);
        }

        internal Subcontainer CreateSubcontainer(TypeMetadata metadata)
        {
            Subcontainer result;
            if (factories.TryGetValue(metadata.TypeName, out var factory))
            {
                result = factory();
            }
            else
            {
                var type = RequirePersistedType(metadata.TypeName);
                result = (Subcontainer)Activator.CreateInstance(typeof(UnmanagedSubcontainer<>).MakeGenericType(type));
            }
            if (result is ISaveableObjectSubcontainer || !result.Metadata.Matches(metadata))
                throw new InvalidDataException($"Saved metadata does not match DragonData type '{metadata.TypeName}'.");
            return result;
        }

        internal Subcontainer CreateObjectSubcontainer(string typeName)
        {
            if (factories.TryGetValue(typeName, out var factory))
            {
                var result = factory();
                if (result is ISaveableObjectSubcontainer)
                    return result;
            }
            else
            {
                var type = ResolveType(typeName);
                if (type != null && IsSaveableClass(type))
                    return (Subcontainer)Activator.CreateInstance(typeof(SaveableObjectSubcontainer<>).MakeGenericType(type));
            }
            throw new InvalidDataException($"DragonData saveable object type '{typeName}' is unavailable.");
        }

        internal IHyperList CreateHyperList(TypeMetadata metadata)
        {
            IHyperList result;
            if (listFactories != null && listFactories.TryGetValue(metadata.TypeName, out var factory))
            {
                result = factory();
            }
            else
            {
                var type = RequirePersistedType(metadata.TypeName);
                result = (IHyperList)Activator.CreateInstance(typeof(HyperList<>).MakeGenericType(type));
            }
            if (!result.Metadata.Matches(metadata))
                throw new InvalidDataException($"Saved metadata does not match DragonData list element type '{metadata.TypeName}'.");
            return result;
        }

        internal Subcontainer Convert(Subcontainer source)
        {
            if (converters.TryGetValue(source.DataType, out var converter))
                return converter(source);
            return source;
        }

        private Subcontainer<T> CreateValueSubcontainer<T>(string containerName, Container container)
        {
            var factory = GetValueFactory<T>(containerName);
            container ??= GetOrCreateContainer(containerName);
            if (!ReferenceEquals(factory, ValueFactory<T>.InMemory))
                RegisterFactory(factories, ValueFactory<T>.Name, factory);
            return container.GetSubcontainer(factory);
        }

        private static Func<Subcontainer<T>> GetValueFactory<T>(string containerName)
        {
            if (ValueFactory<T>.IsUnmanaged)
                return ValueFactory<T>.CreateUnmanaged;

            var type = typeof(T);
            if (containerName == NoSaveContainerName)
            {
                if (!type.IsValueType)
                    return ValueFactory<T>.InMemory;
                throw new ArgumentException($"DragonData requires an unmanaged struct or a reference type, but received '{type}'.");
            }

            if (ValueFactory<T>.Saveable.IsSupported)
                return ValueFactory<T>.Saveable.Create;
            throw new ArgumentException($"DragonData requires an unmanaged struct or a concrete {nameof(ISaveableObject)} class with a public parameterless constructor, but received '{type}'.");
        }

        private static void RegisterFactory<TStorage>(Dictionary<string, Func<TStorage>> registered, string name,
            Func<TStorage> create)
        {
            if (registered.TryGetValue(name, out var factory))
            {
                if (factory != create)
                    throw new InvalidOperationException($"Multiple DragonData types have the full name '{name}'.");
            }
            else
            {
                registered.Add(name, create);
            }
        }

        private Container GetOrCreateContainer(string containerName)
        {
            if (!containers.TryGetValue(containerName, out var container))
            {
                SaveStorage.ValidateName(containerName, nameof(containerName));
                container = new Container();
                containers.Add(containerName, container);
            }
            return container;
        }

        private Container FindContainer(string name)
        {
            SaveStorage.ValidateName(name, nameof(name));
            if (!containers.TryGetValue(name, out var container))
                throw new KeyNotFoundException($"DragonData container '{name}' does not exist.");
            return container;
        }

        private Subcontainer<T> FindSubcontainer<T>(string containerName, string dataName)
        {
            ValidateEntryNames(containerName, dataName, nameof(dataName));
            GetValueFactory<T>(containerName);
            if (containers.TryGetValue(containerName, out var container))
                return container.FindSubcontainer<T>();
            SaveStorage.ValidateName(containerName, nameof(containerName));
            return null;
        }

        private static void ValidateEntryNames(string containerName, string name, string nameParameter)
        {
            if (name == null)
                throw new ArgumentNullException(nameParameter);
            if (containerName == null)
                throw new ArgumentNullException(nameof(containerName));
        }

        private static Type RequirePersistedType(string name)
        {
            var type = ResolveType(name);
            if (type == null || !type.IsValueType || Nullable.GetUnderlyingType(type) != null ||
                !UnsafeUtility.IsUnmanaged(type))
                throw new InvalidDataException($"DragonData type '{name}' is unavailable.");
            return type;
        }

        private static bool IsSaveableClass(Type type)
            => type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters &&
                typeof(ISaveableObject).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null;

        private static Type ResolveType(string name)
        {
            var result = Type.GetType(name, throwOnError: false);
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var candidate = assembly.GetType(name, throwOnError: false);
                if (candidate == null)
                    continue;
                if (result != null && result != candidate)
                    throw new InvalidDataException($"Multiple DragonData types have the full name '{name}'.");
                result = candidate;
            }
            return result;
        }

        private static class ValueFactory<T>
        {
            internal static readonly string Name = typeof(T).FullName;
            internal static readonly bool IsUnmanaged = typeof(T).IsValueType &&
                Nullable.GetUnderlyingType(typeof(T)) == null && UnsafeUtility.IsUnmanaged<T>();
            internal static readonly Func<Subcontainer<T>> CreateUnmanaged = () => new UnmanagedSubcontainer<T>();
            internal static readonly Func<Subcontainer<T>> InMemory = () => new Subcontainer<T>();

            internal static class Saveable
            {
                internal static readonly bool IsSupported = IsSaveableClass(typeof(T));
                internal static readonly Func<Subcontainer<T>> Create = () => new SaveableObjectSubcontainer<T>();
            }
        }

        private static class ListFactory<T> where T : unmanaged
        {
            internal static readonly string Name = typeof(T).FullName;
            internal static readonly Func<IHyperList> Create = () => new HyperList<T>();
        }
    }
}
