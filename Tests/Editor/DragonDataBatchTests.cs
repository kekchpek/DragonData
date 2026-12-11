using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kekchpek.DragonData.Tests
{
    public sealed class DragonDataBatchTests
    {
        private string directory;
        private DragonDataEnvironment environment;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), $"dragondata-batch-{Guid.NewGuid():N}");
            environment = new DragonDataEnvironment(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [Test]
        public void CommitPublishesOnlyFinalValuesAfterApplyingAllWrites()
        {
            var first = environment.GetValue<int>("State", "first", 10);
            var otherValue = environment.GetValue<long>("Other", "value", 1);
            var changes = new List<(int Previous, int Current, long Other)>();
            first.Bind((previous, current) => changes.Add((previous, current, otherValue.Value)));

            using var batch = environment.BeginBatch();
            Assert.That(batch.Get(first), Is.EqualTo(10));
            batch.Set(first, 20);
            batch.Set(first, 25);
            batch.Set(otherValue, 2);

            Assert.That(batch.Get(first), Is.EqualTo(25));
            Assert.That(first.Value, Is.EqualTo(10));
            Assert.That(otherValue.Value, Is.EqualTo(1));
            Assert.That(changes, Is.Empty);

            batch.Commit();

            Assert.That(first.Value, Is.EqualTo(25));
            Assert.That(otherValue.Value, Is.EqualTo(2));
            Assert.That(changes, Is.EqualTo(new[] { (10, 25, 2L) }));
            first.Set(30);
            Assert.That(changes, Is.EqualTo(new[] { (10, 25, 2L), (25, 30, 2L) }));
        }

        [Test]
        public void DirectWritesAreRejectedUntilBatchIsDisposed()
        {
            var value = environment.GetValue("State", "value", 1);
            var notifications = 0;
            value.Bind(() => notifications++, callImmediately: false);

            using (var batch = environment.BeginBatch())
            {
                batch.Set(value, 2);
                ExpectBatchError();
                value.Value = 3;
                ExpectBatchError();
                value.Set(4);
                ExpectBatchError();
                value.ForceSet(1);
                ExpectBatchError();
                Assert.That(environment.RemoveValue<int>("State", "value"), Is.False);

                Assert.That(value.Value, Is.EqualTo(1));
                Assert.That(batch.Get(value), Is.EqualTo(2));
                Assert.That(notifications, Is.Zero);
            }

            Assert.That(value.Value, Is.EqualTo(1));
            value.Set(5);
            Assert.That(value.Value, Is.EqualTo(5));
            Assert.That(notifications, Is.EqualTo(1));
        }

        [Test]
        public void NestedBatchFailsButOtherEnvironmentsCanWriteAndBeginBatches()
        {
            var other = new DragonDataEnvironment(directory);
            var first = environment.GetValue("State", "value", 1);
            var second = other.GetValue("State", "value", 2);

            using var batch = environment.BeginBatch();
            ExpectBatchError();
            Assert.Throws<InvalidOperationException>(() => environment.BeginBatch());

            second.Set(3);
            using (var otherBatch = other.BeginBatch())
            {
                otherBatch.Set(second, 4);
                otherBatch.Commit();
            }

            batch.Set(first, 5);
            batch.Commit();
            using var next = environment.BeginBatch();
            Assert.That(first.Value, Is.EqualTo(5));
            Assert.That(second.Value, Is.EqualTo(4));
        }

        [Test]
        public void ExistingValuesCanBeReadButImplicitCreationAndLoadAreBlocked()
        {
            var value = environment.GetValue("State", "value", 1);
            environment.Save("State");
            value.Set(2);

            using (var batch = environment.BeginBatch())
            {
                Assert.That(environment.GetValue("State", "value", 9).Value, Is.EqualTo(2));
                ExpectBatchError();
                Assert.Throws<InvalidOperationException>(() => environment.GetValue<int>("State", "missing"));
                ExpectBatchError();
                environment.Load("State", "default");

                Assert.That(environment.TryGetValue<int>("State", "missing", out _), Is.False);
                Assert.That(value.Value, Is.EqualTo(2));
            }

            environment.Load("State", "default");
            Assert.That(value.Value, Is.EqualTo(1));
        }

        [Test]
        public void NamedListsRejectDirectMutationsDuringBatch()
        {
            var list = environment.GetList<int>("State", "items");
            list.Add(1);
            var standalone = new BindableList<int>();

            using (var batch = environment.BeginBatch())
            {
                Assert.That(environment.GetList<int>("State", "items"), Is.SameAs(list));
                Assert.That(list[0], Is.EqualTo(1));
                ExpectBatchError();
                list.Add(2);
                ExpectBatchError();
                list[0] = 3;
                ExpectBatchError();
                list.SetRange(0, new[] { 4 });
                ExpectBatchError();
                list.RemoveAt(0);
                ExpectBatchError();
                Assert.Throws<InvalidOperationException>(() => list.PopBack());
                Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1 }));

                standalone.Add(1);
                Assert.That(standalone.Count, Is.EqualTo(1));
            }

            list.Add(2);
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 2 }));
        }

        [Test]
        public void ListEditorsReadStagedOperationsAndPublishAfterTheWholeBatchIsApplied()
        {
            var first = environment.GetList<int>("State", "first");
            first.AddRange(new[] { 10, 20, 30 });
            var second = environment.GetList<int>("State", "second");
            second.Add(7);
            var revision = environment.GetValue<int>("State", "revision", 1);
            var finalFirst = new[] { 11, 30, 23, 40 };
            var finalSecond = new[] { 9 };
            var changesPublished = new List<BindableListChange<int>[]>();
            var removed = new List<int>();
            var scalarNotifications = 0;
            first.Bind(changes =>
            {
                Assert.That(revision.Value, Is.EqualTo(2));
                Assert.That(second.GetReadOnlySpan().ToArray(), Is.EqualTo(finalSecond));
                Assert.That(first.GetReadOnlySpan().ToArray(), Is.EqualTo(finalFirst));
                changesPublished.Add(changes.ToArray());
            });
            first.BindRemoved(change => removed.Add(change.OldItems[0]));
            revision.Bind(() =>
            {
                Assert.That(first.GetReadOnlySpan().ToArray(), Is.EqualTo(finalFirst));
                Assert.That(second.GetReadOnlySpan().ToArray(), Is.EqualTo(finalSecond));
                scalarNotifications++;
            }, callImmediately: false);

            using var batch = environment.BeginBatch();
            var edit = batch.Edit(first);
            edit.RemoveAt(1);
            Assert.That(edit.Count, Is.EqualTo(2));
            Assert.That(edit[1], Is.EqualTo(30));
            var insert = new[] { 21, 22 };
            edit.InsertRange(1, insert);
            insert[1] = -1;
            Assert.That(edit[2], Is.EqualTo(22));
            edit[0] = 11;
            var replacement = new[] { 22, 23 };
            edit.SetRange(1, replacement);
            replacement[0] = -1;
            Assert.That(edit[1], Is.EqualTo(22));
            edit.SwapAndRemoveAt(1);
            edit.Add(40);
            Assert.That(edit[1], Is.EqualTo(30));
            Assert.That(edit[2], Is.EqualTo(23));
            Assert.That(edit[3], Is.EqualTo(40));
            var other = batch.Edit(second);
            other.Clear();
            other.Add(9);
            batch.Set(revision, 2);

            Assert.That(first.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20, 30 }));
            Assert.That(second.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 7 }));
            Assert.That(revision.Value, Is.EqualTo(1));
            Assert.That(changesPublished, Is.Empty);

            batch.Commit();

            Assert.That(scalarNotifications, Is.EqualTo(1));
            Assert.That(changesPublished.Count, Is.EqualTo(1));
            var published = changesPublished[0];
            Assert.That(Array.ConvertAll(published, change => change.Kind), Is.EqualTo(new[]
            {
                BindableListChangeKind.Remove, BindableListChangeKind.Add, BindableListChangeKind.Replace,
                BindableListChangeKind.Replace, BindableListChangeKind.SwapRemove, BindableListChangeKind.Add
            }));
            Assert.That(Array.ConvertAll(published, change => change.Index), Is.EqualTo(new[] { 1, 1, 0, 1, 1, 3 }));
            Assert.That(published[1].NewItems.ToArray(), Is.EqualTo(new[] { 21, 22 }));
            Assert.That(published[3].OldItems.ToArray(), Is.EqualTo(new[] { 21, 22 }));
            Assert.That(published[3].NewItems.ToArray(), Is.EqualTo(new[] { 22, 23 }));
            Assert.That(published[4].MovedFrom, Is.EqualTo(3));
            Assert.That(published[4].MovedItem, Is.EqualTo(30));
            Assert.That(removed, Is.EqualTo(new[] { 20, 22 }));
            Assert.Throws<InvalidOperationException>(() => edit.Add(99));
        }

        [Test]
        public void ListEditorRejectsForeignListsAndInvalidIndicesAndDiscardsOnDispose()
        {
            var list = environment.GetList<int>("State", "items");
            list.AddRange(new[] { 1, 2 });
            var foreign = new DragonDataEnvironment(directory).GetList<int>("State", "items");
            var standalone = new BindableList<int>();
            var notifications = 0;
            list.Bind(_ => notifications++);
            using var batch = environment.BeginBatch();

            Assert.Throws<ArgumentException>(() => batch.Edit(foreign));
            Assert.Throws<ArgumentException>(() => batch.Edit(standalone));
            var edit = batch.Edit(list);
            Assert.Throws<ArgumentOutOfRangeException>(() => edit.RemoveAt(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => edit.SetRange(1, new[] { 3, 4 }));
            edit.RemoveRange(1, 100);
            Assert.That(edit.Count, Is.EqualTo(1));
            Assert.That(edit[0], Is.EqualTo(1));
            batch.Dispose();

            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(notifications, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => _ = edit.Count);
        }

        [Test]
        public void FailedScalarValidationDoesNotApplyThePreparedListOrPublishChanges()
        {
            var list = environment.GetList<int>("State", "items");
            list.AddRange(new[] { 1, 2 });
            var initial = list.GetReadOnlySpan();
            var missing = environment.GetValue<int>("State", "missing");
            Assert.That(environment.RemoveValue<int>("State", "missing"), Is.True);
            var notifications = 0;
            list.Bind(_ => notifications++);
            using var batch = environment.BeginBatch();
            var edit = batch.Edit(list);
            edit.AddRange(new[] { 3, 4, 5, 6 });
            batch.Set(missing, 10);

            Assert.Throws<InvalidOperationException>(() => batch.Commit());

            Assert.That(notifications, Is.Zero);
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(initial.Overlaps(list.GetReadOnlySpan()), Is.True);
            Assert.Throws<InvalidOperationException>(() => edit.Add(99));
        }

        [Test]
        public void LoadingIntoAnEmptyEnvironmentAttachesTheBatchGuards()
        {
            environment.GetValue("State", "value", 1);
            environment.GetList<int>("State", "items").Add(2);
            environment.Save("State");

            var restored = new DragonDataEnvironment(directory);
            restored.Load("State", "default");
            using var batch = restored.BeginBatch();
            var value = restored.GetValue<int>("State", "value");
            var list = restored.GetList<int>("State", "items");

            ExpectBatchError();
            value.Set(3);
            ExpectBatchError();
            list.Add(4);
            Assert.That(value.Value, Is.EqualTo(1));
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 2 }));

            batch.Set(value, 3);
            batch.Commit();
            list.Add(4);
            Assert.That(value.Value, Is.EqualTo(3));
            Assert.That(list.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 2, 4 }));
        }

        [Test]
        public void InvalidTargetsCannotPartiallyApplyTheBatch()
        {
            var value = environment.GetValue("State", "value", 1);
            var missing = environment.GetValue("State", "missing", 2);
            Assert.That(environment.RemoveValue<int>("State", "missing"), Is.True);
            var foreign = new DragonDataEnvironment(directory).GetValue("State", "value", 3);

            using (var batch = environment.BeginBatch())
            {
                batch.Set(value, 4);
                Assert.Throws<ArgumentException>(() => batch.Set(foreign, 5));
                Assert.That(value.Value, Is.EqualTo(1));
                Assert.That(foreign.Value, Is.EqualTo(3));
            }

            using (var batch = environment.BeginBatch())
            {
                batch.Set(value, 4);
                batch.Set(missing, 5);
                Assert.Throws<InvalidOperationException>(() => batch.Commit());
                Assert.That(value.Value, Is.EqualTo(1));
                value.Set(6);
                Assert.That(value.Value, Is.EqualTo(6));
            }
        }

        [Test]
        public void CommitRejectsLinkedTargetsWithoutChangingValuesOrDetachingTheProxy()
        {
            var first = environment.GetValue("State", "first", 1);
            var source = environment.GetValue("State", "source", 2);
            var linked = environment.GetValue<int>("State", "linked");
            linked.Proxy(source);

            using var batch = environment.BeginBatch();
            batch.Set(first, 3);
            batch.Set(linked, 4);
            Assert.Throws<InvalidOperationException>(() => batch.Commit());

            Assert.That(first.Value, Is.EqualTo(1));
            Assert.That(linked.Value, Is.EqualTo(2));
            source.Set(5);
            Assert.That(linked.Value, Is.EqualTo(5));
        }

        [Test]
        public void ProxyFromAnotherEnvironmentCannotWriteDuringAnActiveBatch()
        {
            var sourceEnvironment = new DragonDataEnvironment(directory);
            var source = sourceEnvironment.GetValue("State", "source", 1);
            var linked = environment.GetValue<int>("State", "linked");
            linked.Proxy(source);

            using (var batch = environment.BeginBatch())
            {
                ExpectBatchError();
                source.Set(2);
                Assert.That(source.Value, Is.EqualTo(2));
                Assert.That(linked.Value, Is.EqualTo(1));
            }

            source.Set(3);
            Assert.That(linked.Value, Is.EqualTo(3));
        }

        [Test]
        public void CommitReleasesTheBatchBeforeCallingSubscribers()
        {
            var value = environment.GetValue("State", "value", 1);
            var other = environment.GetValue("State", "other", 2);
            value.Bind(() =>
            {
                using var second = environment.BeginBatch();
                second.Set(other, 3);
                second.Commit();
            }, callImmediately: false);

            using var first = environment.BeginBatch();
            first.Set(value, 4);
            first.Commit();

            Assert.That(value.Value, Is.EqualTo(4));
            Assert.That(other.Value, Is.EqualTo(3));
        }

        [Test]
        public void OnAppliedRunsAfterAllWritesAndBeforeSubscribers()
        {
            var value = environment.GetValue<int>("State", "value");
            var list = environment.GetList<int>("State", "items");
            var called = false;
            value.Bind(() => Assert.That(called, Is.True), callImmediately: false);

            using var batch = environment.BeginBatch();
            batch.Set(value, 7);
            batch.Edit(list).Add(42);
            batch.Commit(() =>
            {
                Assert.That(value.Value, Is.EqualTo(7));
                Assert.That(list[0], Is.EqualTo(42));
                called = true;
            });

            Assert.That(called, Is.True);
        }

        [Test]
        public void AWriteFromAScalarSubscriberDoesNotOvertakeTheListsCommittedChanges()
        {
            var value = environment.GetValue<int>("State", "value");
            var list = environment.GetList<int>("State", "list");
            var added = new List<(int, int)>();
            list.BindAdded(change => added.Add((change.Index, change.NewItems[0])));
            value.Bind(() => list.Add(20), callImmediately: false);

            using var batch = environment.BeginBatch();
            batch.Set(value, 1);
            batch.Edit(list).Add(10);
            batch.Commit();

            Assert.That(added, Is.EqualTo(new[] { (0, 10), (1, 20) }));
        }

        [Test]
        public void ACommitFromAListSubscriberPublishesAfterTheCurrentNotification()
        {
            var list = environment.GetList<int>("State", "list");
            var added = new List<int>();
            list.BindAdded(change =>
            {
                var item = change.NewItems[0];
                if (item != 10)
                    return;
                using var batch = environment.BeginBatch();
                batch.Edit(list).Add(20);
                batch.Commit();
            });
            list.BindAdded(change => added.Add(change.NewItems[0]));

            list.Add(10);

            Assert.That(added, Is.EqualTo(new[] { 10, 20 }));
        }

        [Test]
        public void AssignmentCannotFinishIfItsComparerOpensABatch()
        {
            var value = environment.GetValue<ComparedValue>("key");
            DragonDataBatch batch = null;
            ComparedValue.Compare = () => batch = environment.BeginBatch();
            try
            {
                ExpectBatchError();
                value.Set(new ComparedValue(1));
                Assert.That(value.Value.Number, Is.Zero);
            }
            finally
            {
                ComparedValue.Compare = null;
                batch?.Dispose();
            }
        }

        private readonly struct ComparedValue : IEquatable<ComparedValue>
        {
            internal static Action Compare;
            internal readonly int Number;

            internal ComparedValue(int number) => Number = number;

            public bool Equals(ComparedValue other)
            {
                Compare?.Invoke();
                return Number == other.Number;
            }
        }

        [Test]
        public void StaticFacadeBatchesWritesToSharedHandles()
        {
            var name = $"batch-{Guid.NewGuid():N}";
            var value = DragonData.GetValue("State", name, 1);
            try
            {
                using var batch = DragonData.BeginBatch();
                batch.Set(value, 2);
                batch.Commit();

                Assert.That(value.Value, Is.EqualTo(2));
            }
            finally
            {
                DragonData.RemoveValue<int>("State", name);
            }
        }

        private static void ExpectBatchError() => LogAssert.Expect(LogType.Error, new Regex("(?i)batch|transaction"));
    }
}
