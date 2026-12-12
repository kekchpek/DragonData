using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Kekchpek.DragonData.Tests
{
    public sealed class DragonDataSnapshotTests
    {
        [Test]
        public void MalformedSecondSnapshotLeavesAllContainersAndBindingsIntact()
        {
            var source = new DragonDataEnvironment();
            source.GetValue("World", "tick", 20);
            var target = new DragonDataEnvironment();
            var tick = target.GetValue("World", "tick", 10);
            var score = target.GetValue("Player", "score", 5);
            var callbacks = 0;
            tick.Bind(() => callbacks++, callImmediately: false);

            Assert.Throws<InvalidDataException>(() => target.ApplyContainerSnapshots(new Dictionary<string, byte[]>
            {
                ["World"] = source.CaptureContainer("World"),
                ["Player"] = new byte[] { 0, 0 }
            }));

            Assert.That(tick.Value, Is.EqualTo(10));
            Assert.That(score.Value, Is.EqualTo(5));
            Assert.That(callbacks, Is.Zero);
            Assert.That(target.HasActiveBatch, Is.False);
        }

        [Test]
        public void SnapshotCallbacksObserveAllContainersAndKeepTheExistingListHandle()
        {
            var source = new DragonDataEnvironment();
            source.GetValue("World", "tick", 20);
            source.GetValue("Player", "score", 30);
            source.GetList<int>("Player", "items").AddRange(new[] { 2, 4 });
            var target = new DragonDataEnvironment();
            var tick = target.GetValue("World", "tick", 10);
            var score = target.GetValue("Player", "score", 5);
            var items = target.GetList<int>("Player", "items");
            items.Add(1);
            var observed = new List<(int Previous, int Current)>();
            tick.Bind((previous, current) =>
            {
                Assert.That(target.HasActiveBatch, Is.False);
                Assert.That(score.Value, Is.EqualTo(30));
                Assert.That(items.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 2, 4 }));
                observed.Add((previous, current));
            });
            var resets = 0;
            items.Bind(changes =>
            {
                Assert.That(changes.Length, Is.EqualTo(1));
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Reset));
                Assert.That(tick.Value, Is.EqualTo(20));
                resets++;
            });

            var frame = new Dictionary<string, byte[]>
            {
                ["World"] = source.CaptureContainer("World"),
                ["Player"] = source.CaptureContainer("Player")
            };
            target.ApplyContainerSnapshots(frame);
            target.ApplyContainerSnapshots(frame);

            Assert.That(target.GetList<int>("Player", "items"), Is.SameAs(items));
            Assert.That(observed, Is.EqualTo(new[] { (10, 20) }));
            Assert.That(resets, Is.EqualTo(1));
        }

        [Test]
        public void SnapshotDiscoversNewEntriesAndRemovesKeysAbsentFromItsSource()
        {
            var source = new DragonDataEnvironment();
            source.GetValue("State", "new", 17L);
            var target = new DragonDataEnvironment();
            var old = target.GetValue<int>("State", "old");
            old.Set(6);
            var removalValues = new List<(int Previous, int Current)>();
            old.Bind((previous, current) => removalValues.Add((previous, current)));

            target.ApplyContainerSnapshots(new Dictionary<string, byte[]> { ["State"] = source.CaptureContainer("State") });

            Assert.That(target.TryGetValue<long>("State", "new", out var created), Is.True);
            Assert.That(created, Is.EqualTo(17));
            Assert.That(target.TryGetValue<int>("State", "old", out _), Is.False);
            Assert.That(old.Value, Is.Zero);
            Assert.That(removalValues, Is.EqualTo(new[] { (6, 0) }));
        }

        [Test]
        public void ExistingHandlesFollowTheirKeysWhenSnapshotReordersEntries()
        {
            var target = new DragonDataEnvironment();
            Bindable<int> first = target.GetValue("State", "first", 10);
            var second = target.GetValue("State", "second", 20);
            Assert.That(first.Value, Is.EqualTo(10));
            Assert.That(second.Value, Is.EqualTo(20));

            var source = new DragonDataEnvironment();
            source.GetValue("State", "second", 200);
            source.GetValue("State", "first", 100);
            var frame = new Dictionary<string, byte[]> { ["State"] = source.CaptureContainer("State") };

            target.ApplyContainerSnapshots(frame, () =>
            {
                Assert.That(first.Value, Is.EqualTo(100));
                Assert.That(second.Value, Is.EqualTo(200));
            });

            Assert.That(first.Value, Is.EqualTo(100));
            Assert.That(second.Value, Is.EqualTo(200));
        }

        [Test]
        public void SnapshotRejectsReservedNamesOversizeAndSaveableObjects()
        {
            const string runtimeOnly = "__NO_SAVE_CONTAINER__";
            var environment = new DragonDataEnvironment();
            environment.GetValue("State", "value", 1);
            var empty = environment.CaptureContainer("Missing");
            Assert.Throws<ArgumentException>(() => environment.CaptureContainer(runtimeOnly));
            Assert.Throws<ArgumentException>(() => environment.ApplyContainerSnapshots(
                new Dictionary<string, byte[]> { [runtimeOnly] = empty }));
            Assert.Throws<InvalidDataException>(() => environment.CaptureContainer("State", maximumBytes: 2));

            var reference = environment.GetReferenceValue("State", "object", new SerializerProbe());
            Assert.Throws<NotSupportedException>(() => environment.CaptureContainer("State"));
            Assert.Throws<NotSupportedException>(() => environment.ApplyContainerSnapshots(
                new Dictionary<string, byte[]> { ["State"] = empty }));
            Assert.Throws<InvalidDataException>(() => environment.ApplyContainerSnapshots(
                new Dictionary<string, byte[]> { ["Missing"] = new byte[] { 3, 0 } }));
            Assert.That(reference.Value, Is.Not.Null);
        }

        [Test]
        public void ApplyingASnapshotDoesNotChangeTheSaveSlot()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dragondata-snapshot-{Guid.NewGuid():N}");
            try
            {
                var target = new DragonDataEnvironment(directory);
                var value = target.GetValue("State", "value", 10);
                target.Save("State", "backup");
                target.Load("State", "backup");

                var source = new DragonDataEnvironment();
                source.GetValue("State", "value", 20);
                target.ApplyContainerSnapshots(new Dictionary<string, byte[]> { ["State"] = source.CaptureContainer("State") });
                target.Save("State");

                Assert.That(value.Value, Is.EqualTo(20));
                Assert.That(Directory.GetFiles(directory, "*.ddsave"), Has.Length.EqualTo(1));
                value.Set(99);
                target.Load("State", "backup");
                Assert.That(value.Value, Is.EqualTo(20));
            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
        }

        private sealed class SerializerProbe : ISaveableObject
        {
            public SerializerProbe() { }

            public void Load(BinaryReader reader) => throw new AssertionException("Snapshots must never invoke this loader.");

            public void Save(BinaryWriter writer) => throw new AssertionException("Snapshots must never invoke this writer.");
        }
    }
}
