using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine.Scripting;

namespace Kekchpek.DragonData
{
    internal abstract class Subcontainer
    {
        internal static readonly Encoding TextEncoding = new UTF8Encoding(false, true);
        internal DragonDataEnvironment Environment { get; set; }
        internal Container Container { get; set; }
        internal abstract Type DataType { get; }
        internal virtual TypeMetadata Metadata => throw new NotSupportedException("This DragonData subcontainer has no raw value layout.");
        internal abstract int Count { get; }
        internal virtual void Read(BinaryReader reader) => throw new NotSupportedException("This DragonData subcontainer is in-memory only.");
        internal virtual void Write(BinaryWriter writer) => throw new NotSupportedException("This DragonData subcontainer is in-memory only.");
        internal abstract void ReplaceData(Subcontainer replacement);
        internal abstract Action PrepareSnapshotNotification(Subcontainer replacement);
        internal abstract void MergeFrom(Subcontainer incoming);
        internal abstract bool DependsOn(string name, Subcontainer target, string targetName);
        internal abstract void ConnectComputed(string name, Action handler);
        internal abstract void DisconnectComputed(string name, Action handler);

        internal sealed class ReadIndexCache
        {
            internal readonly string Name;
            internal int Index;
            internal ulong LayoutVersion;
            internal int MissingAtCount;

            internal ReadIndexCache(string name, int index = -1, ulong layoutVersion = 0, int missingAtCount = 0)
            {
                Name = name;
                Index = index;
                LayoutVersion = layoutVersion;
                MissingAtCount = missingAtCount;
            }

            // Handle equality includes the entry name regardless of the cached position.
            public override bool Equals(object obj) => obj is ReadIndexCache other && Name == other.Name;

            public override int GetHashCode() => Name.GetHashCode();
        }

        internal void Save(Stream stream)
        {
            using var writer = new BinaryWriter(stream, TextEncoding, leaveOpen: true);
            Write(writer);
        }
    }

    internal class Subcontainer<T> : Subcontainer
    {
        private static readonly EqualityComparer<T> ValueComparer = EqualityComparer<T>.Default;

        private readonly ComputedBinding computed;
        private Dictionary<string, int> indexes;
        private string[] namesByIndex;
        private T[] values = Array.Empty<T>();
        private ulong layoutVersion;
        private Dictionary<string, HandlersCollection<Action>> blindHandlers;
        private Dictionary<string, HandlersCollection<ChangeHandler<T>>> changeHandlers;
        private Dictionary<string, HandlersCollection<Action<T, T>>> fullHandlers;
        private Dictionary<string, HandlersCollection<RefChangeHandler<T>>> refHandlers;
        private Dictionary<string, Action> subscriptionObservers;
        private Dictionary<string, Action> clearedObservers;
        private Dictionary<string, ProxyBinding> proxies;

        internal Subcontainer() { }

        internal Subcontainer(ComputedSource<T> source)
        {
            computed = new ComputedBinding(this, source);
        }

        internal sealed override Type DataType => typeof(T);
        internal sealed override int Count => indexes?.Count ?? 0;
        protected Dictionary<string, int> Indexes => indexes;
        protected ReadOnlySpan<T> Values => values.AsSpan(0, Count);

        internal ReadIndexCache CreateReadIndexCache(string name, in T defaultValue, bool initialize)
        {
            var index = initialize ? EnsureValue(name, in defaultValue) : FindIndex(name);
            return new ReadIndexCache(name, index, layoutVersion, index < 0 ? Count : 0);
        }

        internal T Get(ReadIndexCache cache, in T defaultValue)
        {
            if (computed != null)
                return computed.Source.Evaluate();

            var index = cache.Index;
            if (cache.LayoutVersion == layoutVersion)
            {
                if (index >= 0)
                    return values[index];
                // Appends can make a missing name available without moving existing entries.
                if (cache.MissingAtCount == Count)
                    return defaultValue;
            }

            index = FindIndex(cache.Name);
            cache.Index = index;
            cache.LayoutVersion = layoutVersion;
            if (index >= 0)
                return values[index];
            cache.MissingAtCount = Count;
            return defaultValue;
        }

        internal T Get(string name, in T defaultValue)
        {
            if (computed != null)
                return computed.Source.Evaluate();
            var index = FindIndex(name);
            return index >= 0 ? values[index] : defaultValue;
        }

        internal bool TryGetValue(string name, out T value)
        {
            var index = FindIndex(name);
            value = index >= 0 ? values[index] : default;
            return index >= 0;
        }

        internal bool RemoveValue(string name)
        {
            var index = FindIndex(name);
            if (index < 0)
                return false;

            var lastIndex = indexes.Count - 1;
            if (index != lastIndex)
            {
                // Serialized values occupy the dense prefix of the array.
                var names = GetNamesByIndex();
                var lastName = names[lastIndex];
                indexes[lastName] = index;
                names[index] = lastName;
                values[index] = values[lastIndex];
            }
            indexes.Remove(name);
            values[lastIndex] = default;
            if (namesByIndex != null)
                namesByIndex[lastIndex] = null;
            layoutVersion = unchecked(layoutVersion + 1);
            Container?.MarkChanged();

            // Unbinding can call user code, so the stored data must already be consistent.
            StopProxying(name);
            return true;
        }

        internal void Set(string name, in T value, bool force)
        {
            if (Environment?.RejectDirectWrite() == true)
                return;
            var index = RequireIndex(name);
            if (StopProxying(name))
            {
                if (Environment?.RejectDirectWrite() == true)
                    return;
                index = RequireIndex(name);
            }
            SetCore(name, index, in value, force);
        }

        internal int PrepareBatchWrite(string name, in T value, out T previous)
        {
            var index = RequireIndex(name);
            if (proxies?.ContainsKey(name) == true)
                throw new InvalidOperationException($"DragonData cannot batch a write to proxied value '{name}'. Stop the proxy before opening the batch.");
            previous = values[index];
            return ValueComparer.Equals(previous, value) ? -1 : index;
        }

        internal void ApplyBatchWrite(int index, in T value)
        {
            values[index] = value;
            Container?.MarkChanged();
        }

        internal void Bind(string name, Action handler, bool callImmediately)
        {
            AddHandler(ref blindHandlers, name, handler);
            if (callImmediately)
                handler();
            NotifyObserver(subscriptionObservers, name);
        }

        internal void Bind(string name, in T defaultValue, ChangeHandler<T> handler, bool callImmediately)
            => BindChange(name, in defaultValue, handler, callImmediately, identity: null);

        internal void BindAction(string name, in T defaultValue, Action<T> handler, bool callImmediately)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            BindChange(name, in defaultValue, handler.Invoke, callImmediately, handler);
        }

        private void BindChange(string name, in T defaultValue, ChangeHandler<T> handler, bool callImmediately,
            Delegate identity)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (callImmediately)
                handler(Get(name, in defaultValue));
            AddHandler(ref changeHandlers, name, handler, identity);
            NotifyObserver(subscriptionObservers, name);
        }

        internal void Bind(string name, in T defaultValue, Action<T, T> handler)
        {
            AddHandler(ref fullHandlers, name, handler);
            NotifyObserver(subscriptionObservers, name);
        }

        internal void Bind(string name, in T defaultValue, RefChangeHandler<T> handler, bool callImmediately)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (callImmediately)
            {
                var value = Get(name, in defaultValue);
                handler(in value);
            }
            AddHandler(ref refHandlers, name, handler);
            NotifyObserver(subscriptionObservers, name);
        }

        internal void Unbind(string name, Action handler) => RemoveHandler(blindHandlers, name, handler);
        internal void Unbind(string name, ChangeHandler<T> handler) => RemoveHandler(changeHandlers, name, handler);
        internal void Unbind(string name, Action<T, T> handler) => RemoveHandler(fullHandlers, name, handler);
        internal void Unbind(string name, RefChangeHandler<T> handler) => RemoveHandler(refHandlers, name, handler);
        internal void UnbindAction(string name, Action<T> handler) => RemoveHandler(changeHandlers, name, handler);

        internal sealed override void ConnectComputed(string name, Action handler)
            => Bind(name, handler, callImmediately: false);

        internal sealed override void DisconnectComputed(string name, Action handler) => Unbind(name, handler);

        internal void AddSubscriptionObserver(string name, Action handler, bool cleared)
        {
            if (handler == null)
                return;
            var observers = cleared
                ? clearedObservers ??= new Dictionary<string, Action>(StringComparer.Ordinal)
                : subscriptionObservers ??= new Dictionary<string, Action>(StringComparer.Ordinal);
            observers.TryGetValue(name, out var previous);
            observers[name] = previous + handler;
        }

        internal void RemoveSubscriptionObserver(string name, Action handler, bool cleared)
        {
            var observers = cleared ? clearedObservers : subscriptionObservers;
            if (observers == null || !observers.TryGetValue(name, out var previous))
                return;
            var remaining = previous - handler;
            if (remaining == null)
                observers.Remove(name);
            else
                observers[name] = remaining;
        }

        internal void Proxy(string name, Bindable<T> source)
        {
            if (Environment?.RejectDirectWrite() == true)
                return;
            RequireIndex(name);
            ValidateSource(name, source);
            if (StopProxying(name))
            {
                if (Environment?.RejectDirectWrite() == true)
                    return;
                RequireIndex(name);
                ValidateSource(name, source);
            }

            proxies ??= new Dictionary<string, ProxyBinding>(StringComparer.Ordinal);
            var binding = new ProxyBinding(this, name, source);
            proxies.Add(name, binding);
            try
            {
                source.Bind(binding.Handler, callImmediately: false);
                binding.Apply(source.Value);
            }
            catch
            {
                if (proxies.TryGetValue(name, out var active) && ReferenceEquals(active, binding))
                    StopProxying(name);
                throw;
            }
        }

        internal sealed override bool DependsOn(string name, Subcontainer target, string targetName)
        {
            if (ReferenceEquals(this, target) && name == targetName)
                return true;
            if (computed != null)
                return computed.Source.DependsOn(target, targetName);
            return proxies != null && proxies.TryGetValue(name, out var proxy) &&
                proxy.Source.Subcontainer.DependsOn(proxy.Source.Name, target, targetName);
        }

        private void ValidateSource(string name, Bindable<T> source)
        {
            if (source.Subcontainer.DependsOn(source.Name, this, name))
                throw new InvalidOperationException("A DragonData value cannot proxy itself or form a proxy cycle.");
        }

        internal bool StopProxying(string name)
        {
            if (proxies == null || !proxies.Remove(name, out var proxy))
                return false;
            proxy.Source.Unbind(proxy.Handler);
            return true;
        }

        internal sealed override void ReplaceData(Subcontainer replacement)
        {
            var typed = (Subcontainer<T>)replacement;
            indexes = typed?.indexes;
            namesByIndex = typed?.namesByIndex;
            values = typed?.values ?? Array.Empty<T>();
            layoutVersion = unchecked(layoutVersion + 1);
        }

        internal sealed override Action PrepareSnapshotNotification(Subcontainer replacement)
        {
            if ((blindHandlers?.Count ?? 0) == 0 && (changeHandlers?.Count ?? 0) == 0 &&
                (fullHandlers?.Count ?? 0) == 0 && (refHandlers?.Count ?? 0) == 0)
                return null;

            var observed = new HashSet<string>(StringComparer.Ordinal);
            if (blindHandlers != null)
                observed.UnionWith(blindHandlers.Keys);
            if (changeHandlers != null)
                observed.UnionWith(changeHandlers.Keys);
            if (fullHandlers != null)
                observed.UnionWith(fullHandlers.Keys);
            if (refHandlers != null)
                observed.UnionWith(refHandlers.Keys);

            var incoming = (Subcontainer<T>)replacement;
            List<(string Name, T Previous, T Current)> changes = null;
            foreach (var name in observed)
            {
                var previousPresent = TryGetValue(name, out var previous);
                T current = default;
                var currentPresent = incoming != null && incoming.TryGetValue(name, out current);
                if (previousPresent != currentPresent || !ValueComparer.Equals(previous, current))
                    (changes ??= new List<(string, T, T)>()).Add((name, previous, current));
            }
            if (changes == null)
                return null;

            return () =>
            {
                foreach (var change in changes)
                    NotifyChange(change.Name, change.Previous, change.Current);
            };
        }

        internal sealed override void MergeFrom(Subcontainer incoming)
        {
            var typed = (Subcontainer<T>)incoming;
            if (typed.indexes == null)
                return;
            foreach (var pair in typed.indexes)
            {
                if (indexes != null && indexes.ContainsKey(pair.Key))
                    throw new InvalidDataException($"Multiple DragonData values map to '{typeof(T).FullName}/{pair.Key}'.");
                EnsureValue(pair.Key, in typed.values[pair.Value]);
            }
        }

        internal void SetLoadedData(Dictionary<string, int> loadedIndexes, T[] loadedValues)
        {
            indexes = loadedIndexes;
            values = loadedValues;
            namesByIndex = null;
            layoutVersion = unchecked(layoutVersion + 1);
        }

        internal int EnsureValue(string name, in T defaultValue)
        {
            indexes ??= new Dictionary<string, int>(StringComparer.Ordinal);
            if (indexes.TryGetValue(name, out var index))
                return index;
            index = indexes.Count;
            if (index == values.Length)
            {
                var capacity = index == 0 ? 4 : checked(index * 2);
                if (namesByIndex != null)
                    Array.Resize(ref namesByIndex, capacity);
                Array.Resize(ref values, capacity);
            }
            indexes.Add(name, index);
            values[index] = defaultValue;
            if (namesByIndex != null)
                namesByIndex[index] = name;
            Container?.MarkChanged();
            return index;
        }

        private int FindIndex(string name) => indexes != null && indexes.TryGetValue(name, out var index) ? index : -1;

        private int RequireIndex(string name)
        {
            var index = FindIndex(name);
            if (index < 0)
                throw new InvalidOperationException($"DragonData entry '{name}' is absent. Use GetValue or GetReferenceValue to create it.");
            return index;
        }

        private string[] GetNamesByIndex()
        {
            if (namesByIndex != null)
                return namesByIndex;

            // Only removal from inside the array needs the reverse mapping.
            var names = new string[values.Length];
            foreach (var pair in indexes)
                names[pair.Value] = pair.Key;
            namesByIndex = names;
            return names;
        }

        private void SetCore(string name, int index, in T value, bool force)
        {
            var previous = values[index];
            if (!force && ValueComparer.Equals(previous, value))
                return;
            // A custom equality comparer can open a batch before the assignment.
            if (Environment is { HasActiveBatch: true } owner)
            {
                owner.RejectDirectWrite();
                return;
            }
            values[index] = value;
            Container?.MarkChanged();
            NotifyChange(name, in previous, in value);
        }

        internal void NotifyChange(string name, in T previous, in T value)
        {
            if (blindHandlers != null && blindHandlers.TryGetValue(name, out var blind))
                foreach (var handler in blind)
                    handler();
            if (fullHandlers != null && fullHandlers.TryGetValue(name, out var full))
                foreach (var handler in full)
                    handler(previous, value);
            if (changeHandlers != null && changeHandlers.TryGetValue(name, out var change))
                foreach (var handler in change)
                    handler(value);
            if (refHandlers != null && refHandlers.TryGetValue(name, out var byRef))
                foreach (var handler in byRef)
                    handler(in value);
        }

        private void AddHandler<THandler>(
            ref Dictionary<string, HandlersCollection<THandler>> handlers, string name, THandler handler,
            Delegate identity = null)
            where THandler : Delegate
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            handlers ??= new Dictionary<string, HandlersCollection<THandler>>(StringComparer.Ordinal);
            if (!handlers.TryGetValue(name, out var collection))
            {
                collection = new HandlersCollection<THandler>();
                handlers.Add(name, collection);
            }
            collection.Add(handler, identity);
            if (computed == null)
                return;
            try
            {
                computed.Refresh();
            }
            catch
            {
                if (collection.Remove(identity ?? handler) && collection.IsEmpty &&
                    handlers.TryGetValue(name, out var registered) && ReferenceEquals(registered, collection))
                    handlers.Remove(name);
                throw;
            }
        }

        private void RemoveHandler<THandler>(
            Dictionary<string, HandlersCollection<THandler>> handlers, string name, Delegate handler)
            where THandler : Delegate
        {
            if (handler == null || handlers == null || !handlers.TryGetValue(name, out var collection) ||
                !collection.Remove(handler) || !collection.IsEmpty)
                return;
            handlers.Remove(name);
            if (!HasHandlers(name))
            {
                computed?.Refresh();
                NotifyObserver(clearedObservers, name);
            }
        }

        private bool HasHandlers(string name) => blindHandlers?.ContainsKey(name) == true ||
            fullHandlers?.ContainsKey(name) == true || changeHandlers?.ContainsKey(name) == true ||
            refHandlers?.ContainsKey(name) == true;

        private static void NotifyObserver(Dictionary<string, Action> observers, string name)
        {
            if (observers != null && observers.TryGetValue(name, out var handler))
                handler();
        }

        private sealed class ComputedBinding
        {
            private readonly Subcontainer<T> target;
            private Action onChanged;
            private T previous;
            private bool observing;
            private bool refreshing;

            internal readonly ComputedSource<T> Source;

            internal ComputedBinding(Subcontainer<T> target, ComputedSource<T> source)
            {
                this.target = target;
                Source = source;
            }

            internal void Refresh()
            {
                if (refreshing)
                    return;
                refreshing = true;
                try
                {
                    while (observing != target.HasHandlers(ComputedSource<T>.DataName))
                    {
                        if (observing)
                        {
                            observing = false;
                            previous = default;
                            Source.Disconnect(onChanged);
                            continue;
                        }

                        previous = Source.Evaluate();
                        onChanged ??= OnSourceChanged;
                        observing = true;
                        try
                        {
                            Source.Connect(onChanged);
                        }
                        catch
                        {
                            observing = false;
                            previous = default;
                            try
                            {
                                Source.Disconnect(onChanged);
                            }
                            catch (Exception)
                            {
                                // Disconnect has already attempted every dependency. Keep the setup error.
                            }
                            throw;
                        }
                    }
                }
                finally
                {
                    refreshing = false;
                }
            }

            private void OnSourceChanged()
            {
                if (!observing)
                    return;
                var before = previous;
                var after = Source.Evaluate();
                previous = after;
                target.NotifyChange(ComputedSource<T>.DataName, in before, in after);
            }
        }

        private sealed class ProxyBinding
        {
            private readonly Subcontainer<T> target;
            private readonly string name;
            internal readonly Bindable<T> Source;
            internal readonly ChangeHandler<T> Handler;

            internal ProxyBinding(Subcontainer<T> target, string name, Bindable<T> source)
            {
                this.target = target;
                this.name = name;
                Source = source;
                Handler = Apply;
            }

            internal void Apply(T value)
            {
                if (!target.proxies.TryGetValue(name, out var active) || !ReferenceEquals(active, this))
                    return;
                var index = target.FindIndex(name);
                if (index >= 0)
                    target.SetCore(name, index, in value, force: true);
            }
        }
    }

    internal sealed class UnmanagedSubcontainer<T> : Subcontainer<T> where T : unmanaged
    {
        [Preserve]
        public UnmanagedSubcontainer() { }

        internal override TypeMetadata Metadata => TypeMetadata.For<T>();

        internal override void Write(BinaryWriter writer)
        {
            var count = Count;
            writer.Write(count);
            if (count == 0)
                return;
            foreach (var pair in Indexes)
            {
                writer.Write(pair.Key);
                writer.Write(pair.Value);
            }

            writer.BaseStream.Write(MemoryMarshal.AsBytes(Values));
        }

        internal override void Read(BinaryReader reader)
        {
            var count = reader.ReadInt32();
            var stream = reader.BaseStream;
            var dataBytes = (long)count * Metadata.Size;
            if (count < 0 || dataBytes > int.MaxValue || dataBytes + count * 5L > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid DragonData value count.");
            if (count == 0)
                return;

            var incomingIndexes = new Dictionary<string, int>(count, StringComparer.Ordinal);
            var seenIndexes = new bool[count];
            var mapEnd = stream.Length - dataBytes;
            for (var index = 0; index < count; index++)
            {
                var key = reader.ReadString();
                var valueIndex = reader.ReadInt32();
                if (stream.Position > mapEnd || (uint)valueIndex >= (uint)count ||
                    seenIndexes[valueIndex] || !incomingIndexes.TryAdd(key, valueIndex))
                    throw new InvalidDataException("Invalid DragonData value mapping.");
                seenIndexes[valueIndex] = true;
            }

            var incomingValues = new T[count];
            var bytes = MemoryMarshal.AsBytes(incomingValues.AsSpan());
            while (!bytes.IsEmpty)
            {
                var read = stream.Read(bytes);
                if (read == 0)
                    throw new EndOfStreamException("Incomplete DragonData value array.");
                bytes = bytes.Slice(read);
            }
            SetLoadedData(incomingIndexes, incomingValues);
        }

        internal UnmanagedSubcontainer<TOut> Convert<TOut>(Func<T, TOut> converter) where TOut : unmanaged
        {
            var converted = new UnmanagedSubcontainer<TOut>();
            if (Indexes == null)
                return converted;
            var source = Values;
            var result = new TOut[source.Length];
            for (var index = 0; index < result.Length; index++)
                result[index] = converter(source[index]);
            // The isolated source is discarded after migration. Its validated mapping belongs to the result.
            converted.SetLoadedData(Indexes, result);
            return converted;
        }
    }
}
