using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Kekchpek.DragonData.Tests
{
    public sealed class BindableStringListTests
    {
        [Test]
        public void StringListsCopyInputAndKeepNamedKeysIndependent()
        {
            var source = new[] { "Alice", "Bob" };
            var standalone = new BindableStringList(source);
            source[0] = "Changed";
            Assert.That(standalone[0], Is.EqualTo("Alice"));
            Assert.That(new BindableStringList(8).Count, Is.Zero);

            var container = $"string-list-{Guid.NewGuid():N}";
            var list = DragonData.GetStringList(container, "items");
            DragonData.GetList<int>(container, "items").Add(17);
            list.Add("Alice");

            Assert.That(DragonData.SharedEnvironment.GetStringList(container, "items"), Is.SameAs(list));
            Assert.That(DragonData.GetStringList(container, "other"), Is.Not.SameAs(list));
            Assert.That(new DragonDataEnvironment().GetStringList(container, "items").Count, Is.Zero);
            Assert.That(DragonData.GetList<int>(container, "items")[0], Is.EqualTo(17));
            Assert.That(list[0], Is.EqualTo("Alice"));
        }

        [Test]
        public void StringListBatchPublishesOrderedChangesWithCommittedScalar()
        {
            var environment = new DragonDataEnvironment();
            var list = environment.GetStringList("World", "items");
            list.AddRange(new[] { null, "avant" });
            var count = environment.GetValue("World", "count", 10);
            var calls = 0;
            list.Bind(changes =>
            {
                calls++;
                Assert.That(count.Value, Is.EqualTo(20));
                Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "東京", string.Empty }));
                Assert.That(changes.Length, Is.EqualTo(3));
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Replace));
                Assert.That(changes[0].OldItems[0], Is.EqualTo("avant"));
                Assert.That(changes[0].NewItems[0], Is.EqualTo("東京"));
                Assert.That(changes[1].Kind, Is.EqualTo(BindableListChangeKind.Add));
                Assert.That(changes[1].NewItems[0], Is.Empty);
                Assert.That(changes[2].Kind, Is.EqualTo(BindableListChangeKind.Remove));
                Assert.That(changes[2].OldItems[0], Is.Null);
            });

            using var batch = environment.BeginBatch();
            var edit = batch.Edit(list);
            edit[1] = "東京";
            edit.Add(string.Empty);
            edit.RemoveAt(0);
            batch.Set(count, 20);

            Assert.That(edit[0], Is.EqualTo("東京"));
            Assert.That(list[0], Is.Null);
            Assert.That(count.Value, Is.EqualTo(10));
            Assert.That(calls, Is.Zero);

            batch.Commit();
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void StandaloneRoundTripPreservesUnicodeNullEmptyAndTrailingData()
        {
            var values = new[] { "Привет 🌱", null, string.Empty, "東京", "a\0b", new string('界', 700) };
            var source = new BindableStringList(values);
            using var stream = new MemoryStream();
            source.Save(stream);
            stream.WriteByte(42);
            stream.Position = 0;

            var target = new BindableStringList(new[] { "old" });
            var resets = 0;
            target.Bind(changes =>
            {
                Assert.That(changes.Length, Is.EqualTo(1));
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Reset));
                Assert.That(target.GetReadOnlySpan().ToArray(), Is.EqualTo(values));
                resets++;
            });

            target.Load(stream);
            Assert.That(resets, Is.EqualTo(1));
            Assert.That(stream.ReadByte(), Is.EqualTo(42));
        }

        [Test]
        public void TruncatedStandaloneRecordKeepsListAndSubscriptionsIntact()
        {
            using var stream = new MemoryStream();
            new BindableStringList(new[] { "new", "東京" }).Save(stream);
            stream.SetLength(stream.Length - 1);
            stream.Position = 0;

            var target = new BindableStringList(new[] { "prior" });
            var notifications = 0;
            target.Bind(_ => notifications++);

            var error = Assert.Catch<Exception>(() => target.Load(stream));
            Assert.That(error, Is.TypeOf<EndOfStreamException>().Or.TypeOf<InvalidDataException>());
            Assert.That(target.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "prior" }));
            Assert.That(notifications, Is.Zero);
        }

        [Test]
        public void InvalidUtf8DoesNotReplaceTheExistingStringList()
        {
            using var stream = new MemoryStream();
            new BindableStringList(new[] { "a" }).Save(stream);
            stream.Position = stream.Length - 1;
            stream.WriteByte(0xff);
            stream.Position = 0;

            var list = new BindableStringList(new[] { "previous" });
            Assert.Throws<InvalidDataException>(() => list.Load(stream));
            Assert.That(list[0], Is.EqualTo("previous"));
        }

        [Test]
        public void StandaloneStringLimitCountsUtf8Bytes()
        {
            var atLimit = new string('é', (1024 * 1024) / 2);
            using var stream = new MemoryStream();
            var list = new BindableStringList(new[] { atLimit });
            list.Save(stream);
            stream.Position = 0;
            var restored = new BindableStringList();
            restored.Load(stream);
            Assert.That(restored[0] == atLimit, Is.True);

            using var tooLarge = new MemoryStream();
            list[0] = atLimit + "a";
            Assert.Throws<ArgumentOutOfRangeException>(() => list.Save(tooLarge));
        }

        [Test]
        public void ContainerSaveRestoresStringAndUnmanagedListsAndSavedObjectsTogether()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dragondata-string-list-{Guid.NewGuid():N}");
            try
            {
                var server = new DragonDataEnvironment(directory);
                var values = new[] { null, string.Empty, "你好" };
                server.GetStringList("Player", "inventory").AddRange(values);
                server.GetStringList("Player", "quests").Add("Пролог");
                server.GetList<int>("Player", "inventory").Add(42);
                server.GetReferenceValue("Player", "progress", new Progress { Level = 3 });
                server.Save("Player", "slot");

                var restored = new DragonDataEnvironment(directory);
                var existing = restored.GetStringList("Player", "inventory");
                existing.Add("previous");
                var existingProgress = restored.GetReferenceValue<Progress>("Player", "progress");
                var resets = 0;
                existing.Bind(changes =>
                {
                    Assert.That(changes.Length, Is.EqualTo(1));
                    Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Reset));
                    Assert.That(existingProgress.Value.Level, Is.EqualTo(3));
                    Assert.That(restored.GetList<int>("Player", "inventory")[0], Is.EqualTo(42));
                    resets++;
                });

                restored.Load("Player", "slot");

                Assert.That(restored.GetStringList("Player", "inventory"), Is.SameAs(existing));
                Assert.That(existing.GetReadOnlySpan().ToArray(), Is.EqualTo(values));
                Assert.That(restored.GetStringList("Player", "quests")[0], Is.EqualTo("Пролог"));
                Assert.That(resets, Is.EqualTo(1));
            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
        }

        [Test]
        public void ApplyingStringSnapshotsPreservesHandleAndNotifiesOnlyOnContentChanges()
        {
            var target = new DragonDataEnvironment();
            var names = target.GetStringList("World", "names");
            names.Add("old");
            var source = new DragonDataEnvironment();
            var values = new[] { string.Empty, null, "Ångström" };
            source.GetStringList("World", "names").AddRange(values);
            source.GetList<int>("World", "names").Add(42);
            var resets = 0;
            names.Bind(changes =>
            {
                Assert.That(changes.Length, Is.EqualTo(1));
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Reset));
                resets++;
            });

            var snapshot = new Dictionary<string, byte[]> { ["World"] = source.CaptureContainer("World") };
            target.ApplyContainerSnapshots(snapshot);
            target.ApplyContainerSnapshots(snapshot);

            Assert.That(target.GetStringList("World", "names"), Is.SameAs(names));
            Assert.That(names.GetReadOnlySpan().ToArray(), Is.EqualTo(values));
            Assert.That(target.GetList<int>("World", "names")[0], Is.EqualTo(42));
            Assert.That(resets, Is.EqualTo(1));

            var previousFormat = new DragonDataEnvironment();
            previousFormat.GetList<int>("World", "names").Add(13);
            snapshot["World"] = previousFormat.CaptureContainer("World");
            Assert.That(snapshot["World"][0], Is.EqualTo((byte)2));
            target.ApplyContainerSnapshots(snapshot);

            Assert.That(names.Count, Is.Zero);
            Assert.That(target.GetList<int>("World", "names")[0], Is.EqualTo(13));
            Assert.That(resets, Is.EqualTo(2));
        }

        private sealed class Progress : ISaveableObject
        {
            public Progress() { }

            internal int Level;

            public void Save(BinaryWriter writer) => writer.Write(Level);

            public void Load(BinaryReader reader) => Level = reader.ReadInt32();
        }
    }
}
