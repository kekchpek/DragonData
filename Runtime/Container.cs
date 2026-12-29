using System;
using System.Collections.Generic;
using System.IO;

namespace Kekchpek.DragonData
{
    internal sealed class Container
    {
        private const byte ValuesFormatVersion = 1;
        private const byte ListsFormatVersion = 2;
        private const byte ObjectsFormatVersion = 3;
        private const byte StringListsFormatVersion = 4;
        private const byte ValueBlock = 1;
        private const byte ListBlock = 2;
        private const byte ObjectBlock = 3;
        private const byte StringListBlock = 4;
        private Dictionary<Type, Subcontainer> subcontainers = new Dictionary<Type, Subcontainer>();
        private Dictionary<(Type Type, string Name), IBindableList> lists;

        internal string SaveName { get; private set; } = "default";
        internal ulong Revision { get; private set; }

        internal void MarkChanged() => Revision = unchecked(Revision + 1);

        internal void AttachEntries()
        {
            foreach (var subcontainer in subcontainers.Values)
                subcontainer.Container = this;
            if (lists != null)
                foreach (var list in lists.Values)
                    list.Container = this;
        }

        internal Subcontainer<T> FindSubcontainer<T>()
            => subcontainers.TryGetValue(typeof(T), out var subcontainer) ? (Subcontainer<T>)subcontainer : null;

        internal Subcontainer<T> GetSubcontainer<T>(Func<Subcontainer<T>> create)
        {
            var subcontainer = FindSubcontainer<T>();
            if (subcontainer == null)
            {
                subcontainer = create();
                subcontainer.Container = this;
                subcontainers.Add(typeof(T), subcontainer);
            }
            return subcontainer;
        }

        internal IBindableList FindList(Type elementType, string listName)
            => lists != null && lists.TryGetValue((elementType, listName), out var list) ? list : null;

        internal IBindableList GetList(Type elementType, string listName, DragonDataEnvironment environment,
            Func<IBindableList> create)
        {
            lists ??= new Dictionary<(Type Type, string Name), IBindableList>();
            var key = (elementType, listName);
            if (!lists.TryGetValue(key, out var list))
            {
                list = create();
                list.Environment = environment;
                list.Container = this;
                lists.Add(key, list);
                MarkChanged();
            }
            return list;
        }

        internal void Save(Stream stream) => WriteContents(stream, snapshot: false);

        internal void Capture(Stream stream) => WriteContents(stream, snapshot: true);

        internal static byte[] CaptureEmpty() => new[] { ValuesFormatVersion, BitConverter.IsLittleEndian ? (byte)1 : (byte)0 };

        private void WriteContents(Stream stream, bool snapshot)
        {
            using var writer = new BinaryWriter(stream, Subcontainer.TextEncoding, leaveOpen: true);
            var hasLists = lists != null && lists.Count > 0;
            var version = hasLists ? ListsFormatVersion : ValuesFormatVersion;
            if (hasLists)
            {
                foreach (var list in lists.Values)
                {
                    if (list is not BindableStringList)
                        continue;
                    version = StringListsFormatVersion;
                    break;
                }
            }
            foreach (var subcontainer in subcontainers.Values)
            {
                if (subcontainer is ISaveableObjectSubcontainer && subcontainer.Count > 0)
                {
                    if (snapshot)
                        throw new NotSupportedException("DragonData container snapshots support unmanaged values, unmanaged lists and string lists.");
                    version = Math.Max(version, ObjectsFormatVersion);
                    break;
                }
            }
            writer.Write(version);
            writer.Write(BitConverter.IsLittleEndian);
            foreach (var subcontainer in subcontainers.Values)
            {
                if (subcontainer.Count == 0)
                    continue;
                if (subcontainer is ISaveableObjectSubcontainer)
                {
                    writer.Write(ObjectBlock);
                    writer.Write(subcontainer.DataType.FullName);
                }
                else
                {
                    if (version != ValuesFormatVersion)
                        writer.Write(ValueBlock);
                    subcontainer.Metadata.Write(writer);
                }
                subcontainer.Write(writer);
            }

            if (hasLists)
            {
                foreach (var pair in lists)
                {
                    var isStringList = pair.Value is BindableStringList;
                    writer.Write(isStringList ? StringListBlock : ListBlock);
                    writer.Write(pair.Key.Name);
                    if (!isStringList)
                        pair.Value.Metadata.Write(writer);
                    pair.Value.Write(writer);
                }
            }
        }

        internal IEnumerable<IBindableList> Load(Stream stream, string saveName, DragonDataEnvironment environment)
        {
            var incoming = ReadContents(stream, environment, snapshot: false);
            // A user-defined loader or converter can start a batch while the save is being parsed.
            if (environment.HasActiveBatch)
                throw new InvalidOperationException("DragonData cannot replace data while a batch is active.");

            var previousLists = lists;
            ReserveExistingKeys(incoming);
            ApplyContents(incoming);
            SaveName = saveName;
            return previousLists?.Values;
        }

        internal SnapshotReplacement PrepareSnapshot(Stream stream, DragonDataEnvironment environment)
        {
            foreach (var subcontainer in subcontainers.Values)
                if (subcontainer is ISaveableObjectSubcontainer && subcontainer.Count > 0)
                    throw new NotSupportedException("DragonData container snapshots cannot replace saveable object values.");

            var incoming = ReadContents(stream, environment, snapshot: true);
            ReserveExistingKeys(incoming);
            List<Action> notifications = null;
            foreach (var pair in subcontainers)
            {
                var notify = pair.Value.PrepareSnapshotNotification(incoming.subcontainers[pair.Key]);
                if (notify != null)
                    (notifications ??= new List<Action>()).Add(notify);
            }
            if (lists != null)
            {
                foreach (var pair in lists)
                {
                    var notify = pair.Value.PrepareSnapshotNotification(incoming.lists[pair.Key]);
                    if (notify != null)
                        (notifications ??= new List<Action>()).Add(notify);
                }
            }
            return new SnapshotReplacement(this, incoming, notifications);
        }

        private static Container ReadContents(Stream stream, DragonDataEnvironment environment, bool snapshot)
        {
            using var reader = new BinaryReader(stream, Subcontainer.TextEncoding, leaveOpen: true);
            var version = reader.ReadByte();
            if (version < ValuesFormatVersion || version > StringListsFormatVersion || (snapshot && version == ObjectsFormatVersion))
                throw new InvalidDataException("Unsupported DragonData container version.");
            if (reader.ReadByte() != (BitConverter.IsLittleEndian ? 1 : 0))
                throw new InvalidDataException("The save byte order differs from this platform.");

            var incoming = new Container();
            var loaded = incoming.subcontainers;
            var sourceTypes = new HashSet<Type>();
            Dictionary<(Type Type, string Name), IBindableList> loadedLists = null;
            while (stream.Position < stream.Length)
            {
                var block = version == ValuesFormatVersion ? ValueBlock : reader.ReadByte();
                if (block == ListBlock || (block == StringListBlock && version == StringListsFormatVersion))
                {
                    var name = reader.ReadString();
                    IBindableList list = block == StringListBlock
                        ? new BindableStringList()
                        : environment.CreateBindableList(TypeMetadata.Read(reader));
                    list.Environment = environment;
                    loadedLists ??= new Dictionary<(Type Type, string Name), IBindableList>();
                    if (!loadedLists.TryAdd((list.DataType, name), list))
                        throw new InvalidDataException($"Repeated DragonData list: '{list.DataType.FullName}/{name}'.");
                    list.Read(reader);
                    continue;
                }
                Subcontainer subcontainer;
                if (block == ValueBlock)
                    subcontainer = environment.CreateSubcontainer(TypeMetadata.Read(reader));
                else if (block == ObjectBlock && version >= ObjectsFormatVersion && !snapshot)
                    subcontainer = environment.CreateObjectSubcontainer(reader.ReadString());
                else
                    throw new InvalidDataException("Unknown DragonData container block.");

                if (!sourceTypes.Add(subcontainer.DataType))
                    throw new InvalidDataException($"Repeated DragonData type block: '{subcontainer.DataType.FullName}'.");
                subcontainer.Read(reader);
                var converted = snapshot ? subcontainer : environment.Convert(subcontainer);
                converted.Environment = environment;
                if (!loaded.TryAdd(converted.DataType, converted))
                    loaded[converted.DataType].MergeFrom(converted);
            }
            incoming.lists = loadedLists;
            return incoming;
        }

        private void ReserveExistingKeys(Container incoming)
        {
            // Reserve all keys before transferring the validated data to the objects held by existing handles.
            foreach (var type in subcontainers.Keys)
                incoming.subcontainers.TryAdd(type, null);
            if (lists != null)
            {
                incoming.lists ??= new Dictionary<(Type Type, string Name), IBindableList>();
                foreach (var key in lists.Keys)
                    incoming.lists.TryAdd(key, null);
            }
        }

        private void ApplyContents(Container incoming)
        {
            foreach (var pair in subcontainers)
            {
                pair.Value.ReplaceData(incoming.subcontainers[pair.Key]);
                incoming.subcontainers[pair.Key] = pair.Value;
            }
            if (lists != null)
            {
                foreach (var pair in lists)
                {
                    pair.Value.ReplaceData(incoming.lists[pair.Key]);
                    incoming.lists[pair.Key] = pair.Value;
                }
            }
            subcontainers = incoming.subcontainers;
            lists = incoming.lists;
            AttachEntries();
            MarkChanged();
        }

        internal sealed class SnapshotReplacement
        {
            private readonly Container target;
            private readonly Container incoming;
            private readonly List<Action> notifications;

            internal SnapshotReplacement(Container target, Container incoming, List<Action> notifications)
            {
                this.target = target;
                this.incoming = incoming;
                this.notifications = notifications;
            }

            internal void Apply() => target.ApplyContents(incoming);

            internal void Notify()
            {
                if (notifications != null)
                    foreach (var notify in notifications)
                        notify();
            }
        }
    }
}
