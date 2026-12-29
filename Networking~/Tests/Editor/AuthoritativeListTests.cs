using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kekchpek.DragonData.Networking.Tests
{
    public sealed class AuthoritativeListTests
    {
        private const ushort ItemsField = 1;
        private const ushort ScoreField = 2;
        private const string WriteError = "DragonData cannot change a server-authoritative list on the client.";
        private static readonly ReplicationCodec<int> Int32 = new ReplicationCodec<int>(
            (writer, value) => writer.Write(value), reader => reader.ReadInt32());

        [Test]
        public void RemoteCommandReplicatesASmallListDeltaWithItsScalarWrite()
        {
            const ushort command = 1;
            const int index = 4000;
            var items = new int[10000];
            for (var item = 0; item < items.Length; item++)
                items[item] = item;

            var pair = new Pair(items);
            pair.Server.RegisterCommand(command, _ =>
            {
                var updated = pair.ServerItems.GetReadOnlySpan().ToArray();
                updated[index] = -1;
                return pair.ServerScope.CreatePatch().Set(ScoreField, 12).SetList<int>(ItemsField, updated);
            });

            var notificationCount = 0;
            pair.ClientItems.Bind(changes =>
            {
                notificationCount++;
                Assert.That(pair.ClientScore.Value, Is.EqualTo(12));
                Assert.That(pair.ClientItems[index], Is.EqualTo(-1));
                Assert.That(changes.Length, Is.EqualTo(1));
                var change = changes[0];
                Assert.That(change.Kind, Is.EqualTo(BindableListChangeKind.Replace));
                Assert.That(change.Index, Is.EqualTo(index));
                Assert.That(change.OldItems.ToArray(), Is.EqualTo(new[] { index }));
                Assert.That(change.NewItems.ToArray(), Is.EqualTo(new[] { -1 }));
            });

            var sequence = pair.Client.ExecuteRemoteCommand(command, ReadOnlyMemory<byte>.Empty);
            Assert.That(pair.ClientItems[index], Is.EqualTo(index));
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(pair.Receive(), Is.True);
            Assert.That(pair.ClientItems[index], Is.EqualTo(index));

            var frame = pair.Server.Flush();
            Assert.That(frame.IsSnapshot, Is.False);
            Assert.That(frame.ProcessedThrough, Is.EqualTo(sequence));
            Assert.That(frame.Payload.Length, Is.LessThan(64));
            Assert.That(pair.Apply(frame), Is.True);
            Assert.That(notificationCount, Is.EqualTo(1));
            Assert.That(pair.Client.ProcessedThrough, Is.EqualTo(sequence));
            items[index] = -1;
            Assert.That(pair.ClientItems.GetReadOnlySpan().SequenceEqual(items), Is.True);
        }

        [Test]
        public void IncrementalInsertionRemovalAndClearPreserveDuplicateValues()
        {
            var pair = new Pair(new[] { 7, 7, 9 });
            var observed = new List<BindableListChange<int>>();
            pair.ClientItems.BindAdded(observed.Add);
            pair.ClientItems.BindRemoved(observed.Add);

            Assert.That(pair.CommitItems(new[] { 7, 7, 7, 9 }), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 7, 7, 7, 9 }));
            Assert.That(pair.CommitItems(new[] { 7, 7, 9 }), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 7, 7, 9 }));
            Assert.That(pair.CommitItems(Array.Empty<int>()), Is.True);
            Assert.That(pair.ClientItems.Count, Is.Zero);

            Assert.That(observed.Count, Is.EqualTo(3));
            Assert.That(observed[0].Kind, Is.EqualTo(BindableListChangeKind.Add));
            Assert.That(observed[0].NewItems.ToArray(), Is.EqualTo(new[] { 7 }));
            Assert.That(observed[1].Kind, Is.EqualTo(BindableListChangeKind.Remove));
            Assert.That(observed[1].OldItems.ToArray(), Is.EqualTo(new[] { 7 }));
            Assert.That(observed[2].Kind, Is.EqualTo(BindableListChangeKind.Remove));
            Assert.That(observed[2].OldItems.ToArray(), Is.EqualTo(new[] { 7, 7, 9 }));
        }

        [Test]
        public void AReplacementCanShrinkAndGrowTheMiddleWithoutChangingItsSuffix()
        {
            var pair = new Pair(new[] { 1, 2, 3, 4, 5 });
            var observed = new List<BindableListChangeKind>();
            pair.ClientItems.Bind(changes =>
            {
                foreach (var change in changes)
                    observed.Add(change.Kind);
            });

            Assert.That(pair.CommitItems(new[] { 1, 8, 5 }), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 8, 5 }));
            Assert.That(pair.CommitItems(new[] { 1, 7, 9, 10, 5 }), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 1, 7, 9, 10, 5 }));
            Assert.That(observed, Is.EqualTo(new[]
            {
                BindableListChangeKind.Replace, BindableListChangeKind.Remove,
                BindableListChangeKind.Replace, BindableListChangeKind.Add
            }));
        }

        [Test]
        public void ClientListRejectsLocalWritesIncludingFromAnAuthoritativeNotification()
        {
            var pair = new Pair(new[] { 10 }, installInitialSnapshot: false);
            Assert.That(pair.ClientScopeList, Is.SameAs(pair.ClientItems));

            LogAssert.Expect(LogType.Error, WriteError);
            pair.ClientScopeList.Add(99);
            Assert.That(pair.ClientItems.Count, Is.Zero);
            Assert.That(pair.Apply(pair.Server.Snapshot()), Is.True);

            var notificationCount = 0;
            pair.ClientItems.Bind(changes =>
            {
                notificationCount++;
                LogAssert.Expect(LogType.Error, WriteError);
                pair.ClientItems.Clear();
            });

            Assert.That(pair.CommitItems(new[] { 10, 20 }), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));
            Assert.That(notificationCount, Is.EqualTo(1));
        }

        [Test]
        public void ALocalPatchWritingAnAuthoritativeListIsDroppedAsAGroupAndStillSent()
        {
            const ushort command = 1;
            var pair = new Pair(new[] { 10 });
            pair.Client.RegisterCommand(command, _ => pair.ClientScope.CreatePatch()
                .Set(ScoreField, 75).SetList<int>(ItemsField, new[] { 99 }));
            pair.Server.RegisterCommand(command, _ => pair.ServerScope.CreatePatch()
                .Set(ScoreField, 12).SetList<int>(ItemsField, new[] { 10, 20 }));

            LogAssert.Expect(LogType.Error, WriteError);
            var sequence = pair.Client.ExecuteCommand(command, ReadOnlyMemory<byte>.Empty, 0);
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(pair.ClientScore.Value, Is.Zero);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10 }));

            Assert.That(pair.Receive(), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.ProcessedThrough, Is.EqualTo(sequence));
            Assert.That(pair.ClientScore.Value, Is.EqualTo(12));
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));
        }

        [TestCase(-1, 0, 0)]
        [TestCase(3, 0, 0)]
        [TestCase(1, 2, 0)]
        [TestCase(0, 0, int.MaxValue)]
        public void InvalidDeltaLeavesTheEntireFrameUnapplied(int index, int removed, int inserted)
        {
            var pair = new Pair(new[] { 10, 20 });
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(2);
            writer.Write(ScoreField);
            writer.Write(40);
            writer.Write(ItemsField);
            writer.Write(-1);
            writer.Write(index);
            writer.Write(removed);
            writer.Write(inserted);
            var invalid = new StateFrame(pair.Client.Revision, pair.Client.Revision + 1, 0, false, stream.ToArray());

            Assert.Throws<InvalidDataException>(() => pair.Apply(invalid));
            Assert.That(pair.Client.Revision, Is.EqualTo(invalid.BaseRevision));
            Assert.That(pair.ClientScore.Value, Is.Zero);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));
            Assert.That(pair.CommitItems(new[] { 30 }), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 30 }));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MismatchedListModesRejectAnIncrementalFrame(bool serverUsesDeltas)
        {
            var serverScope = new ReplicationScope(new DragonDataEnvironment());
            var clientScope = new ReplicationScope(new DragonDataEnvironment());
            var serverItems = serverUsesDeltas
                ? serverScope.RegisterAuthoritativeList(ItemsField, "State", "Items", Int32)
                : serverScope.RegisterList(ItemsField, "State", "Items", Int32);
            var clientItems = serverUsesDeltas
                ? clientScope.RegisterList(ItemsField, "State", "Items", Int32)
                : clientScope.RegisterAuthoritativeList(ItemsField, "State", "Items", Int32);
            serverItems.Add(10);
            var server = new ReplicationServer(serverScope);
            var client = new ReplicationClient(clientScope, _ => true);
            Assert.That(client.Apply(server.Snapshot()), Is.True);

            Assert.That(server.Commit(serverScope.CreatePatch().SetList<int>(ItemsField, new[] { 10, 20 })), Is.True);
            Assert.Throws<InvalidDataException>(() => client.Apply(server.Flush()));
            Assert.That(client.Revision, Is.Zero);
            Assert.That(clientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10 }));
        }

        [Test]
        public void MissingDeltaRecoversFromSnapshotAndUsesItAsTheNextDeltaBase()
        {
            var pair = new Pair(new[] { 10 });
            Assert.That(pair.Server.Commit(pair.ServerScope.CreatePatch().SetList<int>(ItemsField, new[] { 10, 20 })), Is.True);
            var missed = pair.Server.Flush();
            Assert.That(pair.Server.Commit(pair.ServerScope.CreatePatch().SetList<int>(ItemsField, new[] { 20, 30 })), Is.True);
            var next = pair.Server.Flush();
            Assert.That(next.BaseRevision, Is.EqualTo(missed.Revision));

            Assert.That(pair.Apply(next), Is.False);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10 }));
            Assert.That(pair.Client.TryRequestResync(0, out var request), Is.True);
            Assert.That(pair.Apply(pair.Server.Resync(request)), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 30 }));

            Assert.That(pair.CommitItems(new[] { 20, 30, 40 }), Is.True);
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 30, 40 }));
            Assert.That(pair.Apply(missed), Is.False);
        }

        [Test]
        public void CancelingListChangesStillAcknowledgeBothCommandsWithoutNotifying()
        {
            const ushort add = 1;
            const ushort remove = 2;
            var pair = new Pair(new[] { 10 });
            pair.Server.RegisterCommand(add, _ => pair.ServerScope.CreatePatch().SetList<int>(ItemsField, new[] { 10, 20 }));
            pair.Server.RegisterCommand(remove, _ => pair.ServerScope.CreatePatch().SetList<int>(ItemsField, new[] { 10 }));
            var notifications = 0;
            pair.ClientItems.Bind(_ => notifications++);

            pair.Client.ExecuteRemoteCommand(add, ReadOnlyMemory<byte>.Empty);
            var lastCommand = pair.Client.ExecuteRemoteCommand(remove, ReadOnlyMemory<byte>.Empty);
            Assert.That(pair.Receive(), Is.True);
            Assert.That(pair.Receive(), Is.True);
            var frame = pair.Server.Flush();
            Assert.That(frame.Payload.Length, Is.EqualTo(sizeof(int)));
            Assert.That(pair.Apply(frame), Is.True);
            Assert.That(pair.Client.ProcessedThrough, Is.EqualTo(lastCommand));
            Assert.That(notifications, Is.Zero);
        }

        private sealed class Pair
        {
            private readonly Queue<ReplicationInput> inputs = new Queue<ReplicationInput>();
            private readonly DragonDataEnvironment clientEnvironment = new DragonDataEnvironment();
            internal readonly ReplicationScope ClientScope;
            internal readonly ReplicationScope ServerScope;
            internal readonly ReplicationClient Client;
            internal readonly ReplicationServer Server;
            internal readonly Mutable<int> ClientScore;
            internal readonly BindableList<int> ClientItems;
            internal readonly BindableList<int> ServerItems;

            internal Pair(int[] items, bool installInitialSnapshot = true)
            {
                ClientScope = new ReplicationScope(clientEnvironment);
                ServerScope = new ReplicationScope(new DragonDataEnvironment());
                ClientItems = ClientScope.RegisterAuthoritativeList(ItemsField, "State", "Items", Int32);
                ServerItems = ServerScope.RegisterAuthoritativeList(ItemsField, "State", "Items", Int32);
                ServerItems.AddRange(items);
                ClientScore = ClientScope.RegisterValue(ScoreField, "State", "Score", Int32);
                ServerScope.RegisterValue(ScoreField, "State", "Score", Int32);

                Server = new ReplicationServer(ServerScope);
                Client = new ReplicationClient(ClientScope, input =>
                {
                    inputs.Enqueue(input);
                    return true;
                });
                if (installInitialSnapshot)
                    Assert.That(Apply(Server.Snapshot()), Is.True);
            }

            internal BindableList<int> ClientScopeList => clientEnvironment.GetList<int>("State", "Items");

            internal bool Receive() => Server.Receive(ReplicationWire.DecodeInput(ReplicationWire.Encode(inputs.Dequeue())));

            internal bool Apply(StateFrame frame) => Client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(frame)));

            internal bool CommitItems(int[] items)
            {
                Assert.That(Server.Commit(ServerScope.CreatePatch().SetList<int>(ItemsField, items)), Is.True);
                return Apply(Server.Flush());
            }
        }
    }
}
