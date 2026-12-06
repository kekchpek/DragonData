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
        private const byte ValueBlock = 1;
        private const byte ListBlock = 2;
        private const byte ObjectBlock = 3;
        private Dictionary<Type, Subcontainer> subcontainers = new Dictionary<Type, Subcontainer>();
        private Dictionary<(Type Type, string Name), IHyperList> lists;

        internal string SaveName { get; private set; } = "default";

        internal Subcontainer<T> FindSubcontainer<T>()
            => subcontainers.TryGetValue(typeof(T), out var subcontainer) ? (Subcontainer<T>)subcontainer : null;

        internal Subcontainer<T> GetSubcontainer<T>(Func<Subcontainer<T>> create)
        {
            var subcontainer = FindSubcontainer<T>();
            if (subcontainer == null)
            {
                subcontainer = create();
                subcontainers.Add(typeof(T), subcontainer);
            }
            return subcontainer;
        }

        internal HyperList<T> GetList<T>(string listName) where T : unmanaged
        {
            lists ??= new Dictionary<(Type Type, string Name), IHyperList>();
            var key = (typeof(T), listName);
            if (!lists.TryGetValue(key, out var list))
            {
                list = new HyperList<T>();
                lists.Add(key, list);
            }
            return (HyperList<T>)list;
        }

        internal void Save(Stream stream)
        {
            using var writer = new BinaryWriter(stream, Subcontainer.TextEncoding, leaveOpen: true);
            var hasLists = lists != null && lists.Count > 0;
            var version = hasLists ? ListsFormatVersion : ValuesFormatVersion;
            foreach (var subcontainer in subcontainers.Values)
            {
                if (subcontainer is ISaveableObjectSubcontainer && subcontainer.Count > 0)
                {
                    version = ObjectsFormatVersion;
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
                    writer.Write(ListBlock);
                    writer.Write(pair.Key.Name);
                    pair.Value.Metadata.Write(writer);
                    pair.Value.Write(writer);
                }
            }
        }

        internal void Load(Stream stream, string saveName, DragonDataEnvironment environment)
        {
            using var reader = new BinaryReader(stream, Subcontainer.TextEncoding, leaveOpen: true);
            var version = reader.ReadByte();
            if (version != ValuesFormatVersion && version != ListsFormatVersion && version != ObjectsFormatVersion)
                throw new InvalidDataException("Unsupported DragonData container version.");
            if (reader.ReadByte() != (BitConverter.IsLittleEndian ? 1 : 0))
                throw new InvalidDataException("The save byte order differs from this platform.");

            var loaded = new Dictionary<Type, Subcontainer>();
            var sourceTypes = new HashSet<Type>();
            Dictionary<(Type Type, string Name), IHyperList> loadedLists = null;
            while (stream.Position < stream.Length)
            {
                var block = version == ValuesFormatVersion ? ValueBlock : reader.ReadByte();
                if (block == ListBlock)
                {
                    var name = reader.ReadString();
                    var list = environment.CreateHyperList(TypeMetadata.Read(reader));
                    loadedLists ??= new Dictionary<(Type Type, string Name), IHyperList>();
                    if (!loadedLists.TryAdd((list.DataType, name), list))
                        throw new InvalidDataException($"Repeated DragonData list: '{list.DataType.FullName}/{name}'.");
                    list.Read(reader);
                    continue;
                }
                Subcontainer subcontainer;
                if (block == ValueBlock)
                    subcontainer = environment.CreateSubcontainer(TypeMetadata.Read(reader));
                else if (block == ObjectBlock && version == ObjectsFormatVersion)
                    subcontainer = environment.CreateObjectSubcontainer(reader.ReadString());
                else
                    throw new InvalidDataException("Unknown DragonData container block.");

                if (!sourceTypes.Add(subcontainer.DataType))
                    throw new InvalidDataException($"Repeated DragonData type block: '{subcontainer.DataType.FullName}'.");
                subcontainer.Read(reader);
                var converted = environment.Convert(subcontainer);
                if (!loaded.TryAdd(converted.DataType, converted))
                    loaded[converted.DataType].MergeFrom(converted);
            }

            // Reserve all keys before transferring the validated data to the objects held by existing handles.
            foreach (var type in subcontainers.Keys)
                loaded.TryAdd(type, null);
            if (lists != null)
            {
                loadedLists ??= new Dictionary<(Type Type, string Name), IHyperList>();
                foreach (var key in lists.Keys)
                    loadedLists.TryAdd(key, null);
            }

            foreach (var pair in subcontainers)
            {
                pair.Value.ReplaceData(loaded[pair.Key]);
                loaded[pair.Key] = pair.Value;
            }
            if (lists != null)
            {
                foreach (var pair in lists)
                {
                    pair.Value.ReplaceData(loadedLists[pair.Key]);
                    loadedLists[pair.Key] = pair.Value;
                }
            }
            subcontainers = loaded;
            lists = loadedLists;
            SaveName = saveName;
        }
    }
}
