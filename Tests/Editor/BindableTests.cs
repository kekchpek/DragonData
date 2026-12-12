using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Kekchpek.DragonData.Tests
{
    public class BindableTests
    {
        [Test]
        public void FirstGetValueSetsTheDefaultAndAllCopiesShareTheEntry()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var first = data.GetValue("game", "score", 3);
            Assert.That(data.TryGetValue<int>("game", "score", out var stored), Is.True);
            Assert.That(stored, Is.EqualTo(3));
            var second = data.GetValue("game", "score", 7);
            Bindable<int> reader = first;

            Assert.That(second.Value, Is.EqualTo(3));
            Assert.That(reader.Value, Is.EqualTo(3));
            data.GetValue<int>("game", "score").Set(10);
            Assert.That(first.Value, Is.EqualTo(10));
            Assert.That(reader.Value, Is.EqualTo(10));
            Assert.That(data.GetValue("game", "score", 2.5f).Value, Is.EqualTo(2.5f));
            Assert.That(data.GetValue("other", "score", 23).Value, Is.EqualTo(23));
            Assert.That(data.GetValue<int>("game", "visits").Value, Is.Zero);
        }

        [Test]
        public void DefaultHandlesReportThatTheyNeedAnEntry()
        {
            var mutable = default(Mutable<int>);
            Bindable<int> bindable = mutable;

            Assert.That(Assert.Throws<InvalidOperationException>(() => mutable.Set(8)).Message,
                Does.Contain("GetValue"));
            Assert.That(Assert.Throws<InvalidOperationException>(() => _ = bindable.Value).Message,
                Does.Contain("GetValue"));
        }

        [Test]
        public void RemovedHandlesReadTheirDefaultsAndCanWriteAfterGetValueRecreatesTheEntry()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var first = data.GetValue("game", "score", 3);
            var second = data.GetValue("game", "score", 7);
            var source = data.GetValue("other", "source", 2);
            Bindable<int> reader = second;
            var computed = first.ConvertTo(value => value * 2);
            first.Set(20);
            var notifications = new List<(int Previous, int Current)>();
            first.Bind((previous, current) => notifications.Add((previous, current)));

            Assert.That(data.RemoveValue<int>("game", "score"), Is.True);
            Assert.That(first.Value, Is.EqualTo(3));
            Assert.That(reader.Value, Is.EqualTo(7));
            Assert.That(computed.Value, Is.EqualTo(6));
            Assert.That(Assert.Throws<InvalidOperationException>(() => first.Set(25)).Message,
                Does.Contain("GetValue"));
            Assert.Throws<InvalidOperationException>(() => first.Value = 25);
            Assert.Throws<InvalidOperationException>(() => first.ForceSet(25));
            Assert.Throws<InvalidOperationException>(() => first.Proxy(source));
            Assert.That(data.TryGetValue<int>("game", "score", out _), Is.False);
            Assert.That(data.RemoveValue<int>("game", "score"), Is.False);
            Assert.That(notifications, Is.Empty);

            data.GetValue("game", "score", 11);
            Assert.That(first.Value, Is.EqualTo(11));
            Assert.That(reader.Value, Is.EqualTo(11));
            Assert.That(notifications, Is.Empty);
            first.Set(25);
            Assert.That(reader.Value, Is.EqualTo(25));
            Assert.That(notifications, Is.EqualTo(new[] { (11, 25) }));
        }

        [Test]
        public void ExistingHandlesFollowTheirKeysWhenRemovalMovesAnEntryAndItsOldIndexIsReused()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var removed = data.GetValue("game", "first", -1);
            removed.Set(10);
            Bindable<int> removedReader = data.GetValue("game", "first", -2);
            var moved = data.GetValue("game", "last", 20);
            Bindable<int> movedReader = moved;
            var movedReaderCopy = movedReader;

            Assert.That(removed.Value, Is.EqualTo(10));
            Assert.That(removedReader.Value, Is.EqualTo(10));
            Assert.That(moved.Value, Is.EqualTo(20));
            Assert.That(movedReader.Value, Is.EqualTo(20));

            Assert.That(data.RemoveValue<int>("game", "first"), Is.True);
            data.GetValue("game", "replacement", 30);

            Assert.That(removed.Value, Is.EqualTo(-1));
            Assert.That(removedReader.Value, Is.EqualTo(-2));
            Assert.That(movedReader.Value, Is.EqualTo(20));
            Assert.That(movedReaderCopy.Value, Is.EqualTo(20));
            Assert.That(moved.Value, Is.EqualTo(20));

            data.GetValue("game", "first", 40);
            for (var index = 0; index < 8; index++)
                data.GetValue("game", $"extra-{index}", index);

            Assert.That(removed.Value, Is.EqualTo(40));
            Assert.That(removedReader.Value, Is.EqualTo(40));
            Assert.That(movedReaderCopy.Value, Is.EqualTo(20));
            Assert.That(moved.Value, Is.EqualTo(20));
        }

        [Test]
        public void HandlesWithTheSameKeyAndDefaultRemainEqualAfterRefreshingTheirIndex()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            data.GetValue("game", "first", 10);
            var first = data.GetValue("game", "last", 20);
            var second = data.GetValue("game", new string("last".ToCharArray()), 20);
            Bindable<int> firstReader = first;
            Bindable<int> secondReader = second;
            var hash = firstReader.GetHashCode();

            Assert.That(first.Equals(second), Is.True);
            Assert.That(firstReader.Equals(secondReader), Is.True);
            Assert.That(firstReader.Equals((Bindable<int>)data.GetValue("game", "last", -1)), Is.False);

            Assert.That(data.RemoveValue<int>("game", "first"), Is.True);
            Assert.That(firstReader.Value, Is.EqualTo(20));

            Assert.That(first.Equals(second), Is.True);
            Assert.That(firstReader.Equals(secondReader), Is.True);
            Assert.That(firstReader.GetHashCode(), Is.EqualTo(hash));
            Assert.That(secondReader.GetHashCode(), Is.EqualTo(hash));
        }

        [Test]
        public void AllSubscriptionShapesReceiveChangesAndCanBeRemovedThroughAnotherHandle()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var mutable = data.GetValue("game", "score", 3);
            Bindable<int> readOnly = mutable;
            var notifications = new List<string>();
            var additions = 0;
            var cleared = 0;
            Action onBound = () => additions++;
            Action onCleared = () => cleared++;
            Action blind = () => notifications.Add("blind");
            Action<int, int> full = (previous, current) => notifications.Add($"{previous}->{current}");
            ChangeHandler<int> change = value => notifications.Add($"value={value}");
            RefChangeHandler<int> byRef = (in int value) => notifications.Add($"ref={value}");

            mutable.OnAnySubscription += onBound;
            mutable.OnSubscriptionsCleared += onCleared;
            readOnly.Bind(blind, callImmediately: false);
            mutable.Bind(full);
            readOnly.Bind(change);
            mutable.Bind(byRef);
            Assert.That(additions, Is.EqualTo(4));
            Assert.That(notifications, Is.EqualTo(new[] { "value=3", "ref=3" }));

            notifications.Clear();
            mutable.Value = 9;
            mutable.Value = 9;
            Assert.That(notifications, Is.EqualTo(new[] { "blind", "3->9", "value=9", "ref=9" }));

            mutable.Unbind(blind);
            readOnly.Unbind(full);
            mutable.Unbind(change);
            Assert.That(cleared, Is.Zero);
            readOnly.Unbind(byRef);
            readOnly.Unbind(byRef);
            Assert.That(cleared, Is.EqualTo(1));

            notifications.Clear();
            mutable.Value = 11;
            Assert.That(notifications, Is.Empty);
            mutable.OnAnySubscription -= onBound;
            mutable.OnSubscriptionsCleared -= onCleared;
            mutable.Bind(blind);
            Assert.That(notifications, Is.EqualTo(new[] { "blind" }));
            mutable.Unbind(blind);
            Assert.That(additions, Is.EqualTo(4));
            Assert.That(cleared, Is.EqualTo(1));
        }

        [Test]
        public void DuplicateRemovalLeavesTheOlderRegistrationInOrder()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var entry = data.GetValue<int>("game", "score");
            var order = new List<string>();
            ChangeHandler<int> duplicate = _ => order.Add("duplicate");
            ChangeHandler<int> middle = _ => order.Add("middle");
            ChangeHandler<int> tail = _ => order.Add("tail");

            entry.Bind(duplicate, callImmediately: false);
            entry.Bind(middle, callImmediately: false);
            entry.Bind(duplicate, callImmediately: false);
            entry.Bind(tail, callImmediately: false);
            entry.Unbind(duplicate);
            entry.Value = 1;
            Assert.That(order, Is.EqualTo(new[] { "duplicate", "middle", "tail" }));

            order.Clear();
            entry.Unbind(duplicate);
            entry.Value = 2;
            Assert.That(order, Is.EqualTo(new[] { "middle", "tail" }));
        }

        [Test]
        public void TypedActionCallbacksCanBeRemovedWithAnEqualDelegate()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var entry = data.GetValue("game", "score", 6);
            Bindable<int> reader = entry;
            var values = new List<int>();
            Action<int> action = new Action<int>(values.Add);
            Action<int> equalAction = new Action<int>(values.Add);

            reader.Bind(action);
            entry.Bind(action, callImmediately: false);
            reader.Unbind(equalAction);
            entry.Set(7);
            entry.Unbind(equalAction);
            entry.Set(8);

            Assert.That(values, Is.EqualTo(new[] { 6, 7 }));
        }

        [Test]
        public void NestedDispatchSeesNewHandlersWhileTheOuterDispatchSkipsThemAndRemovedHandlers()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var entry = data.GetValue<int>("game", "score");
            var order = new List<string>();
            ChangeHandler<int> removed = value => order.Add($"removed={value}");
            ChangeHandler<int> added = value => order.Add($"added={value}");
            ChangeHandler<int> first = value =>
            {
                order.Add($"first={value}");
                if (value == 1)
                {
                    entry.Unbind(removed);
                    entry.Bind(added, callImmediately: false);
                    entry.Value = 2;
                }
            };

            entry.Bind(first, callImmediately: false);
            entry.Bind(removed, callImmediately: false);
            entry.Value = 1;
            Assert.That(order, Is.EqualTo(new[] { "first=1", "first=2", "added=2" }));
            Assert.That(entry.Value, Is.EqualTo(2));

            order.Clear();
            entry.Bind(removed, callImmediately: false);
            entry.Value = 3;
            Assert.That(order, Is.EqualTo(new[] { "first=3", "added=3", "removed=3" }));
        }

        [Test]
        public void ForceSetNotifiesForAnEqualValueAndExplicitWritesBreakProxying()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var destination = data.GetValue<int>("game", "destination");
            var source = data.GetValue("game", "source", 7);
            var values = new List<int>();
            destination.Bind(values.Add, callImmediately: false);

            destination.Proxy(source);
            source.Value = 8;
            source.ForceSet(8);
            destination.Value = 8;
            source.Value = 9;
            Assert.That(values, Is.EqualTo(new[] { 7, 8, 8 }));
            Assert.That(destination.Value, Is.EqualTo(8));

            destination.Proxy(source);
            destination.ForceSet(9);
            source.Value = 10;
            destination.Proxy(source);
            destination.StopProxying();
            source.Value = 11;
            Assert.That(values, Is.EqualTo(new[] { 7, 8, 8, 9, 9, 10 }));
            Assert.That(destination.Value, Is.EqualTo(10));
        }

        [Test]
        public void RemovingAProxyTargetUpdatesStorageBeforeUnbindingAndStopsSourceUpdates()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var target = data.GetValue("game", "target", 3);
            var source = data.GetValue("game", "source", 7);
            var cleared = 0;
            source.OnSubscriptionsCleared += () =>
            {
                Assert.That(data.TryGetValue<int>("game", "target", out _), Is.False);
                Assert.That(source.Value, Is.EqualTo(7));
                cleared++;
            };
            target.Proxy(source);

            Assert.That(data.RemoveValue<int>("game", "target"), Is.True);
            Assert.That(cleared, Is.EqualTo(1));
            source.Set(8);
            Assert.That(data.TryGetValue<int>("game", "target", out _), Is.False);
            Assert.That(target.Value, Is.EqualTo(3));
            data.GetValue("game", "target", 11);
            source.Set(9);
            Assert.That(target.Value, Is.EqualTo(11));
        }

        [Test]
        public void AnExplicitWriteUsesTheIndexAfterAProxyUnbindCallbackCompactsTheArray()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            data.GetValue("game", "first", 1);
            var target = data.GetValue("game", "target", 2);
            var source = data.GetValue("other", "source", 3);
            source.OnSubscriptionsCleared += () =>
            {
                Assert.That(data.RemoveValue<int>("game", "first"), Is.True);
                data.GetValue("game", "new", 4);
            };
            target.Proxy(source);

            target.Set(5);

            Assert.That(target.Value, Is.EqualTo(5));
            Assert.That(data.TryGetValue<int>("game", "new", out var added), Is.True);
            Assert.That(added, Is.EqualTo(4));
        }

        [Test]
        public void ProxyRejectsSelfAndCyclesWithoutBreakingAWorkingChain()
        {
            var data = new DragonDataEnvironment(Path.GetTempPath());
            var first = data.GetValue<int>("game", "first");
            var second = data.GetValue<int>("game", "second");
            var source = data.GetValue("game", "source", 5);

            first.Proxy(second);
            second.Proxy(source);
            Assert.Throws<InvalidOperationException>(() => first.Proxy(first));
            Assert.Throws<InvalidOperationException>(() => source.Proxy(first));
            source.Value = 7;
            Assert.That(first.Value, Is.EqualTo(7));
            Assert.That(second.Value, Is.EqualTo(7));
        }
    }
}
