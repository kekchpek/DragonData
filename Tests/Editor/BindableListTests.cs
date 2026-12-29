using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kekchpek.DragonData.Tests
{
    public sealed class BindableListTests
    {
        private string directory;
        private DragonDataEnvironment environment;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), $"dragondata-bindablelist-{Guid.NewGuid():N}");
            environment = new DragonDataEnvironment(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [Test]
        public void MutableArrayOperationsPreserveOrderUntilSwapRemoval()
        {
            var list = new BindableList<int>();
            list.AddRange(new[] { 1, 3, 5 });
            list.Insert(1, 2);
            list.InsertRange(3, new[] { 4, 6 });
            list.Add(7);
            list.SetRange(4, new[] { 5, 6 });
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 2, 3, 4, 5, 6, 7 }));

            Assert.That(list.Remove(2), Is.True);
            Assert.That(list.Remove(99), Is.False);
            list.RemoveAt(2);
            list.SwapAndRemoveAt(0);
            Assert.That(list.SwapAndRemove(5), Is.True);
            Assert.That(list.SwapAndRemove(99), Is.False);
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 7, 3, 6 }));

            Assert.That(list.PopBack(), Is.EqualTo(6));
            list.AddRange(new[] { 8, 9, 10 });
            list.RemoveRange(1, 2);
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 7, 9, 10 }));
            list.RemoveRange(2, 10);
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 7, 9 }));
            list.TrimEnd(1);
            Assert.That(list.Contains(7), Is.True);
            Assert.That(list.IndexOf(9), Is.EqualTo(-1));
            list.Clear();
            Assert.That(list.Count, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => list.PopBack());
        }

        [Test]
        public void ProtectedListsRejectAllDirectWriteOperations()
        {
            var list = environment.GetList<int>("World", "items");
            list.AddRange(new[] { 1, 2 });
            list.ProtectFromLocalWrites();
            var originalRevision = environment.GetContainerRevision("World");
            var callbacks = 0;
            list.Bind(_ => callbacks++);
            using var stream = new MemoryStream();
            new BindableList<int>(new[] { 9 }).Save(stream);
            stream.Position = 0;

            void ExpectRejected(Action attempt)
            {
                LogAssert.Expect(LogType.Error, BindableList<int>.ProtectedWriteError);
                attempt();
            }

            ExpectRejected(() => list[0] = 9);
            ExpectRejected(() => list.Add(9));
            ExpectRejected(() => list.AddRange(new[] { 9 }));
            ExpectRejected(() => list.Insert(0, 9));
            ExpectRejected(() => list.InsertRange(0, new[] { 9 }));
            ExpectRejected(() => list.SetRange(0, new[] { 9 }));
            ExpectRejected(() => Assert.That(list.Remove(1), Is.False));
            ExpectRejected(() => list.RemoveAt(0));
            ExpectRejected(() => list.RemoveRange(0, 1));
            ExpectRejected(() => Assert.That(list.SwapAndRemove(1), Is.False));
            ExpectRejected(() => list.SwapAndRemoveAt(0));
            ExpectRejected(() => list.Clear());
            ExpectRejected(() => list.TrimEnd(0));
            ExpectRejected(() => Assert.Throws<InvalidOperationException>(() => list.PopBack()));
            ExpectRejected(() => list.TakeCopyFrom(new[] { 9 }));
            ExpectRejected(() => list.Load(stream));

            Assert.That(stream.Position, Is.Zero);
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(environment.GetContainerRevision("World"), Is.EqualTo(originalRevision));
            Assert.That(callbacks, Is.Zero);
        }

        [Test]
        public void ReplicatedListBatchKeepsTheLocalWriteGuardDuringCallbacks()
        {
            var list = environment.GetList<int>("World", "items");
            list.Add(1);
            list.ProtectFromLocalWrites();
            var notified = false;
            list.Bind(changes =>
            {
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Add));
                Assert.That(list.Count, Is.EqualTo(2));
                LogAssert.Expect(LogType.Error, BindableList<int>.ProtectedWriteError);
                list.Clear();
                notified = true;
            });

            using var batch = environment.BeginBatch();
            LogAssert.Expect(LogType.Error, BindableList<int>.ProtectedWriteError);
            Assert.Throws<InvalidOperationException>(() => batch.Edit(list));
            batch.EditReplicatedList(list).Add(2);
            batch.Commit(() =>
            {
                LogAssert.Expect(LogType.Error, BindableList<int>.ProtectedWriteError);
                list.Add(9);
            });

            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(notified, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ContainerRestoreSkipsProtectedListsAndUpdatesOtherEntries(bool snapshot)
        {
            var source = new DragonDataEnvironment(directory);
            var incoming = source.GetList<int>("World", "items");
            incoming.Add(9);
            source.GetList<int>("World", "other").Add(2);
            var list = environment.GetList<int>("World", "items");
            var other = environment.GetList<int>("World", "other");
            list.Add(1);
            list.ProtectFromLocalWrites();
            var notifications = 0;
            list.Bind(_ => notifications++);

            void Restore()
            {
                if (snapshot)
                {
                    environment.ApplyContainerSnapshots(new Dictionary<string, byte[]>
                    {
                        ["World"] = source.CaptureContainer("World")
                    });
                    return;
                }

                source.Save("World", "slot");
                environment.Load("World", "slot");
            }

            LogAssert.Expect(LogType.Error, BindableList<int>.ProtectedWriteError);
            Restore();
            Assert.That(environment.GetList<int>("World", "items"), Is.SameAs(list));
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1 }));
            Assert.That(other.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 2 }));

            incoming[0] = 1;
            Restore();
            Assert.That(notifications, Is.Zero);
        }

        [TestCase(4)]
        [TestCase(16)]
        public void InsertingFromTheSameBufferUsesTheOriginalSpan(int capacity)
        {
            var list = new BindableList<int>(capacity);
            list.AddRange(new[] { 1, 2, 3, 4 });

            list.InsertRange(0, list.GetReadOnlySpan().Slice(2, 2));

            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 3, 4, 1, 2, 3, 4 }));
        }

        [Test]
        public void ArrayConstructorCopiesInputAndCopyingExposesOnlyActiveItems()
        {
            var buffer = new[] { 1, 2, 3 };
            var list = new BindableList<int>(buffer);
            buffer[0] = 9;
            Assert.That(list[0], Is.EqualTo(1));
            list[1] = 10;
            Assert.That(buffer[1], Is.EqualTo(2));
            list.TakeCopyFrom(new[] { 3, 1 });

            var copy = new int[2];
            list.CopyTo(copy);
            Assert.That(copy, Is.EqualTo(new[] { 3, 1 }));
            Assert.That(list.ContentEquals(copy), Is.True);
            Assert.That(list.ContentEquals(new[] { 3, 2 }), Is.False);
            Assert.That(list.ContentEquals(buffer), Is.False);
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = list[-1]);
            Assert.Throws<ArgumentOutOfRangeException>(() => list[list.Count] = 5);
            Assert.Throws<ArgumentOutOfRangeException>(() => list.Insert(list.Count + 1, 5));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.RemoveAt(list.Count));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.SetRange(1, new[] { 7, 8 }));
        }

        [Test]
        public void DirectEditsPublishTypedChangesAndRangeNotifications()
        {
            var list = new BindableList<int>(new[] { 10, 20, 30 });
            var all = new List<BindableListChange<int>>();
            var added = new List<BindableListChange<int>>();
            var removed = new List<BindableListChange<int>>();
            var replaced = new List<BindableListChange<int>>();
            BindableListChangeHandler<int> collect = changes =>
            {
                Assert.That(changes.Length, Is.EqualTo(1));
                all.Add(changes[0]);
            };

            list.Bind(collect);
            list.BindAdded(added.Add);
            list.BindRemoved(removed.Add);
            list.BindReplaced(replaced.Add);
            Assert.That(all, Is.Empty);

            list.AddRange(new[] { 40, 50 });
            list[1] = 20;
            list.SetRange(2, new[] { 31, 41 });
            list.SwapAndRemoveAt(0);
            list.RemoveAt(1);
            list.Clear();
            list.Clear();
            list.AddRange(Array.Empty<int>());

            Assert.That(all.Count, Is.EqualTo(6));
            Assert.That(added.Count, Is.EqualTo(1));
            AssertChange(added[0], BindableListChangeKind.Add, 3, Array.Empty<int>(), new[] { 40, 50 });
            Assert.That(replaced.Count, Is.EqualTo(2));
            AssertChange(replaced[0], BindableListChangeKind.Replace, 1, new[] { 20 }, new[] { 20 });
            AssertChange(replaced[1], BindableListChangeKind.Replace, 2, new[] { 30, 40 }, new[] { 31, 41 });
            Assert.That(removed.Count, Is.EqualTo(3));
            Assert.That(removed[0].Kind, Is.EqualTo(BindableListChangeKind.SwapRemove));
            Assert.That(removed[0].Index, Is.Zero);
            Assert.That(removed[0].OldItems.ToArray(), Is.EqualTo(new[] { 10 }));
            Assert.That(removed[0].MovedFrom, Is.EqualTo(4));
            Assert.That(removed[0].MovedItem, Is.EqualTo(50));
            AssertChange(removed[1], BindableListChangeKind.Remove, 1, new[] { 20 }, Array.Empty<int>());
            AssertChange(removed[2], BindableListChangeKind.Remove, 0, new[] { 50, 31, 41 }, Array.Empty<int>());

            list.Unbind(collect);
            list.UnbindAdded(added.Add);
            list.UnbindRemoved(removed.Add);
            list.UnbindReplaced(replaced.Add);
            list.Add(1);
            list[0] = 2;
            list.RemoveAt(0);

            Assert.That(all.Count, Is.EqualTo(6));
            Assert.That(added.Count, Is.EqualTo(1));
            Assert.That(removed.Count, Is.EqualTo(3));
            Assert.That(replaced.Count, Is.EqualTo(2));
        }

        [Test]
        public void ReentrantEditPreservesPayloadAndNotificationOrder()
        {
            var list = new BindableList<int>(new[] { 10 });
            var replacements = new List<int>();
            list.Bind(changes =>
            {
                if (changes[0].NewItems[0] != 20)
                    return;
                list[0] = 30;
                Assert.That(changes[0].NewItems[0], Is.EqualTo(20));
            });
            list.BindReplaced(change => replacements.Add(change.NewItems[0]));

            list[0] = 20;

            Assert.That(list[0], Is.EqualTo(30));
            Assert.That(replacements, Is.EqualTo(new[] { 20, 30 }));
        }

        [Test]
        public void WholeReplacementsNotifyExistingObserversToReadTheCurrentList()
        {
            var list = new BindableList<int>(new[] { 1, 2 });
            var resets = new List<int[]>();
            list.Bind(changes =>
            {
                Assert.That(changes.Length, Is.EqualTo(1));
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Reset));
                resets.Add(list.GetReadOnlySpan().ToArray());
            });

            list.TakeCopyFrom(new[] { 3, 4, 5 });
            using var stream = new MemoryStream();
            new BindableList<int>(new[] { 6, 7 }).Save(stream);
            stream.Position = 0;
            list.Load(stream);

            Assert.That(resets, Is.EqualTo(new[] { new[] { 3, 4, 5 }, new[] { 6, 7 } }));
        }

        [Test]
        public void GetListSharesOnlyTheNamedAndTypedListInTheSameEnvironment()
        {
            var name = $"test-{Guid.NewGuid():N}";
            var list = environment.GetList<int>(name, "items");
            list.Add(15);
            environment.GetValue<int>(name, "items", 27);
            var shared = DragonData.GetList<int>(name, "items");

            Assert.That(environment.GetList<int>(name, "items"), Is.SameAs(list));
            Assert.That(environment.GetList<int>(name, "other"), Is.Not.SameAs(list));
            Assert.That(environment.GetList<int>("Other", "items"), Is.Not.SameAs(list));
            Assert.That(environment.GetList<long>(name, "items").Count, Is.Zero);
            Assert.That(environment.GetValue<int>(name, "items").Value, Is.EqualTo(27));
            Assert.That(DragonData.GetList<int>(name, "items"), Is.SameAs(shared));
            Assert.That(shared, Is.Not.SameAs(list));
            Assert.That(shared.Count, Is.Zero);
            Assert.Throws<ArgumentNullException>(() => environment.GetList<int>(null, "items"));
            Assert.Throws<ArgumentNullException>(() => environment.GetList<int>(name, null));
        }

        [Test]
        public void ContainerRoundTripLoadsListsAndScalarsBeforeAnyHandlesAreAcquired()
        {
            var items = new[] { new Item { Id = 7, Symbol = 'Ж' }, new Item { Id = -3, Symbol = 'a' } };
            environment.GetList<Item>("Player", "предметы").AddRange(items);
            environment.GetList<int>("Player", "предметы").AddRange(new[] { 5, -2, 5 });
            environment.GetValue<int>("Player", "предметы", 68);
            environment.GetList<int>("Settings", "items").Add(42);
            environment.SaveAll();

            var restored = new DragonDataEnvironment(directory);
            restored.Load("Player", "default");
            restored.Load("Settings", "default");

            Assert.That(restored.GetList<Item>("Player", "предметы").GetReadOnlySpan().ToArray(), Is.EqualTo(items));
            Assert.That(restored.GetList<int>("Player", "предметы").GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 5, -2, 5 }));
            Assert.That(restored.GetValue<int>("Player", "предметы").Value, Is.EqualTo(68));
            Assert.That(restored.GetList<int>("Settings", "items")[0], Is.EqualTo(42));
        }

        [Test]
        public void OldListBlocksLoadAndPublishResetAfterTheEntireContainerIsUpdated()
        {
            var storage = new SaveStorage(directory);
            storage.Save("World", "legacy", stream =>
            {
                using var writer = new BinaryWriter(stream, Subcontainer.TextEncoding, leaveOpen: true);
                writer.Write((byte)2);
                writer.Write(BitConverter.IsLittleEndian);
                WriteListHeader(writer, "items", 2);
                writer.Write(17);
                writer.Write(21);
                WriteListHeader(writer, "other", 1);
                writer.Write(55);
            });

            var list = environment.GetList<int>("World", "items");
            var other = environment.GetList<int>("World", "other");
            list.Add(1);
            other.Add(2);
            var resets = 0;
            list.Bind(changes =>
            {
                Assert.That(changes.Length, Is.EqualTo(1));
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Reset));
                Assert.That(other[0], Is.EqualTo(55));
                Assert.That(environment.GetList<int>("World", "items"), Is.SameAs(list));
                resets++;
            });

            environment.Load("World", "legacy");

            Assert.That(resets, Is.EqualTo(1));
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 17, 21 }));
        }

        [Test]
        public void LoadingIntoAnExistingContainerCreatesEveryMissingSavedList()
        {
            environment.GetList<int>("Player", "inventory").Add(42);
            environment.GetList<int>("Player", "quests").AddRange(new[] { 9, 3 });
            environment.GetList<long>("Player", "inventory").Add(5_000_000_000L);
            environment.Save("Player");

            var restored = new DragonDataEnvironment(directory);
            var existing = restored.GetList<int>("Player", "inventory");
            existing.Add(-1);
            restored.Load("Player", "default");

            Assert.That(restored.GetList<int>("Player", "inventory"), Is.SameAs(existing));
            Assert.That(existing.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 42 }));
            Assert.That(restored.GetList<int>("Player", "quests").GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 9, 3 }));
            Assert.That(restored.GetList<long>("Player", "inventory").GetReadOnlySpan().ToArray(),
                Is.EqualTo(new[] { 5_000_000_000L }));
        }

        [Test]
        public void LoadingSlotsReplacesContentsInPlaceAndClearsListsAbsentInLegacySave()
        {
            environment.GetValue<int>("Player", "score", 12);
            environment.Save("Player", "legacy");
            var storage = new SaveStorage(directory);
            Assert.That(storage.Load("Player", "legacy", stream => Assert.That(stream.ReadByte(), Is.EqualTo(1))), Is.True);

            var list = environment.GetList<int>("Player", "items");
            list.AddRange(new[] { 1, 8, 1 });
            environment.Save("Player");
            list[1] = 4;
            environment.Save("Player", "backup");

            environment.Load("Player", "default");
            Assert.That(environment.GetList<int>("Player", "items"), Is.SameAs(list));
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 8, 1 }));
            environment.Load("Player", "legacy");
            Assert.That(environment.GetList<int>("Player", "items"), Is.SameAs(list));
            Assert.That(list.Count, Is.Zero);
            Assert.That(environment.GetValue<int>("Player", "score").Value, Is.EqualTo(12));
            environment.Load("Player", "backup");
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 4, 1 }));

            list.Add(7);
            environment.Save("Player");
            environment.Load("Player", "backup");
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 4, 1, 7 }));
            environment.Load("Player", "default");
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 8, 1 }));
        }

        [Test]
        public void ContainerPersistsEmptyNamedLists()
        {
            environment.GetList<int>("Player", "empty");
            environment.Save("Player");

            var storage = new SaveStorage(directory);
            var loaded = storage.Load("Player", "default", stream =>
            {
                using var reader = new BinaryReader(stream, Subcontainer.TextEncoding, leaveOpen: true);
                Assert.That(reader.ReadByte(), Is.EqualTo(2));
                Assert.That(reader.ReadBoolean(), Is.EqualTo(BitConverter.IsLittleEndian));
                Assert.That(reader.ReadByte(), Is.EqualTo(2));
                Assert.That(reader.ReadString(), Is.EqualTo("empty"));
                Assert.That(TypeMetadata.Read(reader).Matches(TypeMetadata.For<int>()), Is.True);
                Assert.That(reader.ReadInt32(), Is.Zero);
                Assert.That(stream.Position, Is.EqualTo(stream.Length));
            });
            Assert.That(loaded, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BadListBlockRollsBackStagedListsScalarsAndTheSaveSlot(bool duplicate)
        {
            var list = environment.GetList<int>("Player", "items");
            list.Add(10);
            var score = environment.GetValue<int>("Player", "score", 11);
            var changesPublished = 0;
            list.Bind(_ => changesPublished++);
            var storage = new SaveStorage(directory);
            storage.Save("Player", "bad", stream =>
            {
                using var writer = new BinaryWriter(stream, Subcontainer.TextEncoding, leaveOpen: true);
                writer.Write((byte)2);
                writer.Write(BitConverter.IsLittleEndian);
                writer.Write((byte)1);
                TypeMetadata.For<int>().Write(writer);
                writer.Write(1);
                writer.Write("score");
                writer.Write(0);
                writer.Write(90);
                WriteListHeader(writer, "items", 1);
                writer.Write(99);
                WriteListHeader(writer, duplicate ? "items" : "other", 1);
                if (duplicate)
                    writer.Write(100);
            });

            LogAssert.Expect(LogType.Error, new Regex("DragonData could not load 'Player/bad'"));
            environment.Load("Player", "bad");

            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10 }));
            Assert.That(score.Value, Is.EqualTo(11));
            Assert.That(changesPublished, Is.Zero);
            environment.Save("Player");
            Assert.That(File.Exists(Path.Combine(directory, "Player_default.ddsave")), Is.True);
        }

        [Test]
        public void ScalarConvertersDoNotChangeExistingListTypes()
        {
            environment.GetValue<int>("Player", "score", 12);
            environment.GetList<int>("Player", "items").Add(6);
            environment.Save("Player");

            var restored = new DragonDataEnvironment(directory);
            restored.SetConverter<int, long>(value => value * 10L);
            restored.Load("Player", "default");

            Assert.That(restored.GetValue<long>("Player", "score").Value, Is.EqualTo(120L));
            Assert.That(restored.GetList<int>("Player", "items")[0], Is.EqualTo(6));
            Assert.That(restored.GetList<long>("Player", "items").Count, Is.Zero);
        }

        [Test]
        public void StandaloneSavesCanBeReadSequentiallyFromAPartialReadStream()
        {
            using var stream = new MemoryStream();
            using var adapter = new NonSeekableStream(stream);
            adapter.WriteByte(42);
            var first = new BindableList<int>(new[] { 3, -7, 3 });
            first.Save(adapter);
            var second = new BindableList<long>();
            second.Save(adapter);
            adapter.WriteByte(43);
            stream.Position = 0;

            Assert.That(adapter.ReadByte(), Is.EqualTo(42));
            var copy = new BindableList<int>();
            copy.Load(adapter);
            Assert.That(copy.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 3, -7, 3 }));
            second.Add(4L);
            second.Load(adapter);
            Assert.That(second.Count, Is.Zero);
            Assert.That(adapter.ReadByte(), Is.EqualTo(43));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TruncatedStandaloneLoadKeepsThePreviousBuffer(bool seekable)
        {
            using var stream = new MemoryStream();
            new BindableList<int>(new[] { 8, 9 }).Save(stream);
            stream.SetLength(stream.Length - 1);
            stream.Position = 0;
            using var partial = new NonSeekableStream(stream);
            var original = new[] { 2, 4, 6 };
            var target = new BindableList<int>(original);

            if (seekable)
                Assert.Throws<InvalidDataException>(() => target.Load(stream));
            else
                Assert.Throws<EndOfStreamException>(() => target.Load(partial));

            Assert.That(target.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 2, 4, 6 }));
        }

        [Test]
        public void StandaloneLoadRejectsAMismatchedElementType()
        {
            using var stream = new MemoryStream();
            new BindableList<float>(new[] { 1f }).Save(stream);
            stream.Position = 0;
            var target = new BindableList<int>(new[] { 9 });

            Assert.Throws<InvalidDataException>(() => target.Load(stream));
            Assert.That(target[0], Is.EqualTo(9));
        }

        [TestCase(1_000)]
        [TestCase(100_000)]
        public void WarmedListEditsAndNamedLookupsReuseTheListAndBuffer(int operations)
        {
            var list = environment.GetList<int>("Player", "items");
            list.Add(0);
            list.Add(1);
            list.PopBack();
            environment.GetList<int>("Player", "items");
            var initial = list.GetReadOnlySpan();
            var timer = Stopwatch.StartNew();
            var reusesList = true;
            var total = 0L;
            for (var index = 0; index < operations; index++)
            {
                var current = environment.GetList<int>("Player", "items");
                reusesList &= ReferenceEquals(list, current);
                current.Add(index);
                total += current.PopBack();
            }
            timer.Stop();

            Assert.That(total, Is.EqualTo((long)operations * (operations - 1) / 2));
            Assert.That(list.Count, Is.EqualTo(1));
            Assert.That(reusesList, Is.True);
            Assert.That(initial.Overlaps(list.GetReadOnlySpan()), Is.True);
            TestContext.WriteLine($"{operations} list lookups and add/pop pairs took {timer.Elapsed.TotalMilliseconds:F3} ms.");
        }

        [TestCase(1_000)]
        [TestCase(100_000)]
        public void StandaloneStreamRoundTripScalesWithTheNumberOfItems(int itemCount)
        {
            var source = new BindableList<int>(itemCount);
            for (var index = 0; index < itemCount; index++)
                source.Add(index);
            var restored = new BindableList<int>();
            using var stream = new MemoryStream(itemCount * sizeof(int) + 256);
            var warmup = new BindableList<int>(new[] { -1 });
            warmup.Save(stream);
            stream.Position = 0;
            restored.Load(stream);
            stream.SetLength(0);
            stream.Position = 0;

            var timer = Stopwatch.StartNew();
            source.Save(stream);
            timer.Stop();
            var saveTime = timer.Elapsed.TotalMilliseconds;
            stream.Position = 0;
            timer.Restart();
            restored.Load(stream);
            timer.Stop();

            Assert.That(restored.ContentEquals(source.GetReadOnlySpan()), Is.True);
            Assert.That(restored.Count, Is.EqualTo(itemCount));
            TestContext.WriteLine($"Saved {itemCount} integers ({stream.Length} bytes) in {saveTime:F3} ms and loaded them in {timer.Elapsed.TotalMilliseconds:F3} ms.");
        }

        private static void AssertChange(BindableListChange<int> change, BindableListChangeKind kind,
            int index, int[] oldItems, int[] newItems)
        {
            Assert.That(change.Kind, Is.EqualTo(kind));
            Assert.That(change.Index, Is.EqualTo(index));
            Assert.That(change.OldItems.ToArray(), Is.EqualTo(oldItems));
            Assert.That(change.NewItems.ToArray(), Is.EqualTo(newItems));
        }

        private static void WriteListHeader(BinaryWriter writer, string name, int count)
        {
            writer.Write((byte)2);
            writer.Write(name);
            TypeMetadata.For<int>().Write(writer);
            writer.Write(count);
        }

        private struct Item
        {
            internal int Id;
            internal char Symbol;
        }

        private sealed class NonSeekableStream : Stream
        {
            private readonly Stream source;

            internal NonSeekableStream(Stream source) => this.source = source;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, Math.Min(count, 3));
            public override int Read(Span<byte> buffer) => source.Read(buffer.Slice(0, Math.Min(buffer.Length, 3)));
            public override int ReadByte() => source.ReadByte();

            public override void Flush() => source.Flush();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => source.Write(buffer, offset, count);
            public override void Write(ReadOnlySpan<byte> buffer) => source.Write(buffer);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    source.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
