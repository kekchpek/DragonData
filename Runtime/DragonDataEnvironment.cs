using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Kekchpek.DragonData
{
    /// <summary>Owns a set of DragonData containers and their save files.</summary>
    public sealed partial class DragonDataEnvironment
    {
        private const string NoSaveContainerName = "__NO_SAVE_CONTAINER__";
        private const string DirectWriteError = "DragonData cannot change data directly while a batch is active. Use the active batch.";

        private readonly Dictionary<string, Container> containers = new Dictionary<string, Container>(StringComparer.Ordinal);
        private readonly Dictionary<string, Func<Subcontainer>> factories = new Dictionary<string, Func<Subcontainer>>(StringComparer.Ordinal);
        private readonly Dictionary<Type, Func<Subcontainer, Subcontainer>> converters = new Dictionary<Type, Func<Subcontainer, Subcontainer>>();
        private readonly SaveStorage storage;
        private Dictionary<string, Func<IBindableList>> listFactories;
        private DragonDataBatch activeBatch;

        public DragonDataEnvironment() : this(SaveStorage.DefaultDirectory) { }

        public DragonDataEnvironment(string saveDirectory)
        {
            storage = new SaveStorage(saveDirectory);
        }

        /// <summary>Starts the single write batch for this environment.</summary>
        /// <exception cref="InvalidOperationException">A batch is already active. The attempt also logs a Unity error.</exception>
        public DragonDataBatch BeginBatch()
        {
            if (activeBatch != null)
            {
                const string message = "DragonData already has an active batch in this environment.";
                Debug.LogError(message);
                throw new InvalidOperationException(message);
            }
            activeBatch = new DragonDataBatch(this);
            return activeBatch;
        }

        /// <summary>Whether this environment has an open write batch.</summary>
        public bool HasActiveBatch => activeBatch != null;

        internal bool IsActiveBatch(DragonDataBatch batch) => ReferenceEquals(activeBatch, batch);

        internal void EndBatch(DragonDataBatch batch)
        {
            if (IsActiveBatch(batch))
                activeBatch = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool RejectDirectWrite()
        {
            if (activeBatch == null)
                return false;
            Debug.LogError(DirectWriteError);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void RequireDirectWrite()
        {
            if (RejectDirectWrite())
                throw new InvalidOperationException(DirectWriteError);
        }

        /// <summary>Gets an in-memory handle and initializes a missing entry to the type's default.</summary>
        public Mutable<T> GetValue<T>(string dataName) where T : unmanaged
            => GetValue<T>(NoSaveContainerName, dataName, default);

        /// <summary>Gets an in-memory handle and initializes a missing entry to <paramref name="defaultValue"/>.</summary>
        public Mutable<T> GetValue<T>(string dataName, T defaultValue) where T : unmanaged
            => GetValue(NoSaveContainerName, dataName, defaultValue);

        /// <summary>Gets a handle and initializes a missing entry to the type's default.</summary>
        public Mutable<T> GetValue<T>(string containerName, string dataName) where T : unmanaged
            => GetValue<T>(containerName, dataName, default);

        /// <summary>Gets a handle and initializes a missing entry to <paramref name="defaultValue"/>.</summary>
        public Mutable<T> GetValue<T>(string containerName, string dataName, T defaultValue) where T : unmanaged
            => GetOrCreateValue(containerName, dataName, in defaultValue, ValueFactory<T>.Create, registerFactory: true);

        /// <summary>Gets an in-memory reference handle and initializes a missing entry to <paramref name="defaultValue"/>.</summary>
        public Mutable<T> GetReferenceValue<T>(string dataName, T defaultValue = null) where T : class
            => GetOrCreateValue(NoSaveContainerName, dataName, in defaultValue, ReferenceFactory<T>.Create, registerFactory: false);

        /// <summary>Gets a saveable reference handle and initializes a missing entry to <paramref name="defaultValue"/>.</summary>
        public Mutable<T> GetReferenceValue<T>(string containerName, string dataName, T defaultValue = null)
            where T : class, ISaveableObject, new()
            => containerName == NoSaveContainerName
                ? GetReferenceValue(dataName, defaultValue)
                : GetOrCreateValue(containerName, dataName, in defaultValue, SaveableFactory<T>.Create, registerFactory: true);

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
        /// <remarks>Call Save to persist the removal. Call GetValue or GetReferenceValue to create the entry again.</remarks>
        public bool RemoveValue<T>(string containerName, string dataName)
            => !RejectDirectWrite() && FindSubcontainer<T>(containerName, dataName)?.RemoveValue(dataName) == true;

        /// <summary>Gets the shared list for this container, element type and name, creating it empty if needed.</summary>
        /// <remarks>Loading the container replaces the list contents in place and publishes a reset.</remarks>
        public BindableList<T> GetList<T>(string containerName, string listName) where T : unmanaged
        {
            ValidateEntryNames(containerName, listName, nameof(listName));
            if (activeBatch != null)
            {
                if (containers.TryGetValue(containerName, out var existing) && existing.FindList(typeof(T), listName) is BindableList<T> list)
                    return list;
                RequireDirectWrite();
            }
            var container = GetOrCreateContainer(containerName);
            listFactories ??= new Dictionary<string, Func<IBindableList>>(StringComparer.Ordinal);
            RegisterFactory(listFactories, ListFactory<T>.Name, ListFactory<T>.Create);
            return (BindableList<T>)container.GetList(typeof(T), listName, this, ListFactory<T>.Create);
        }

        /// <summary>Gets the shared string list for this container and name, creating it empty if needed.</summary>
        /// <remarks>Loading the container updates the same list instance. Strings may be null or empty.</remarks>
        public BindableStringList GetStringList(string containerName, string listName)
        {
            ValidateEntryNames(containerName, listName, nameof(listName));
            if (activeBatch != null)
            {
                if (containers.TryGetValue(containerName, out var existing) && existing.FindList(typeof(string), listName) is BindableStringList list)
                    return list;
                RequireDirectWrite();
            }
            return (BindableStringList)GetOrCreateContainer(containerName).GetList(typeof(string), listName, this, CreateStringList);
        }

        public void SetConverter<T1, T2>(Func<T1, T2> converter) where T1 : unmanaged where T2 : unmanaged
        {
            if (converter == null)
                throw new ArgumentNullException(nameof(converter));
            // Both concrete subcontainers are rooted when a migration is registered.
            RegisterFactory(factories, typeof(T1).FullName, ValueFactory<T1>.Create);
            RegisterFactory(factories, typeof(T2).FullName, ValueFactory<T2>.Create);
            converters[typeof(T1)] = source => ((UnmanagedSubcontainer<T1>)source).Convert(converter);
        }

        public void Load(string containerName, string saveName)
        {
            if (containerName == NoSaveContainerName || RejectDirectWrite())
                return;

            SaveStorage.ValidateName(containerName, nameof(containerName));
            SaveStorage.ValidateName(saveName, nameof(saveName));
            var existing = containers.TryGetValue(containerName, out var container);
            container ??= new Container();
            IEnumerable<IBindableList> resetLists = null;
            try
            {
                if (storage.Load(containerName, saveName, stream => resetLists = container.Load(stream, saveName, this)) && !existing)
                    containers.Add(containerName, container);
            }
            catch (Exception error)
            {
                Debug.LogError($"DragonData could not load '{containerName}/{saveName}': {error.Message}");
                return;
            }

            if (resetLists != null)
                foreach (var list in resetLists)
                    list.NotifyReset();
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

        internal IBindableList CreateBindableList(TypeMetadata metadata)
        {
            IBindableList result;
            if (listFactories != null && listFactories.TryGetValue(metadata.TypeName, out var factory))
            {
                result = factory();
            }
            else
            {
                var type = RequirePersistedType(metadata.TypeName);
                result = (IBindableList)Activator.CreateInstance(typeof(BindableList<>).MakeGenericType(type));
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

        private Mutable<T> GetOrCreateValue<T>(string containerName, string dataName, in T defaultValue,
            Func<Subcontainer<T>> create, bool registerFactory, bool initialize = true)
        {
            ValidateEntryNames(containerName, dataName, nameof(dataName));
            containers.TryGetValue(containerName, out var container);
            var subcontainer = container?.FindSubcontainer<T>();
            if (initialize && activeBatch != null && (subcontainer == null || !subcontainer.TryGetValue(dataName, out _)))
                RequireDirectWrite();
            if (subcontainer == null)
            {
                container ??= GetOrCreateContainer(containerName);
                if (registerFactory)
                    RegisterFactory(factories, typeof(T).FullName, create);
                subcontainer = container.GetSubcontainer(create);
                subcontainer.Environment = this;
            }
            var cache = subcontainer.CreateReadIndexCache(dataName, in defaultValue, initialize);
            return new Mutable<T>(subcontainer, cache, in defaultValue);
        }

        private static void ValidateLookupType<T>(string containerName)
        {
            if (ValueLookup<T>.IsUnmanaged)
                return;

            var type = typeof(T);
            if (containerName == NoSaveContainerName)
            {
                if (!type.IsValueType)
                    return;
                throw new ArgumentException($"DragonData requires an unmanaged struct or a reference type, but received '{type}'.");
            }

            if (!ValueLookup<T>.Saveable.IsSupported)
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
            if (containers.TryGetValue(containerName, out var container))
            {
                var subcontainer = container.FindSubcontainer<T>();
                if (subcontainer != null)
                    return subcontainer;
            }
            ValidateLookupType<T>(containerName);
            if (container == null)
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

        private static class ValueFactory<T> where T : unmanaged
        {
            internal static readonly Func<Subcontainer<T>> Create = () => new UnmanagedSubcontainer<T>();
        }

        private static class ReferenceFactory<T> where T : class
        {
            internal static readonly Func<Subcontainer<T>> Create = () => new Subcontainer<T>();
        }

        private static class SaveableFactory<T> where T : class, ISaveableObject, new()
        {
            internal static readonly Func<Subcontainer<T>> Create = () => new SaveableObjectSubcontainer<T>();
        }

        private static class ValueLookup<T>
        {
            internal static readonly bool IsUnmanaged = typeof(T).IsValueType &&
                Nullable.GetUnderlyingType(typeof(T)) == null && UnsafeUtility.IsUnmanaged<T>();

            internal static class Saveable
            {
                internal static readonly bool IsSupported = IsSaveableClass(typeof(T));
            }
        }

        private static readonly Func<IBindableList> CreateStringList = () => new BindableStringList();

        private static class ListFactory<T> where T : unmanaged
        {
            internal static readonly string Name = typeof(T).FullName;
            internal static readonly Func<IBindableList> Create = () => new BindableList<T>();
        }
    }
}
