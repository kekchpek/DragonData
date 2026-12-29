using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Kekchpek.DragonData.Networking.Tests
{
    public sealed class AuthoritativeListJournalTests
    {
        private const ushort ItemsField = 1;
        private const ushort ScoreField = 2;
        private const int RawMultiSpliceMarker = -4;

        private static readonly ReplicationCodec<int> Int32 = new ReplicationCodec<int>(
            (writer, value) => writer.Write(value), reader => reader.ReadInt32());

        [TestCase(false)]
        [TestCase(true)]
        public void RemovingTheHeadAndAppendingSendTwoSmallOrderedChanges(bool useBatch)
        {
            const int itemCount = 10000;
            var items = new int[itemCount];
            for (var index = 0; index < items.Length; index++)
                items[index] = index;
            var peer = new Peer(items);
            var notifications = 0;
            var observed = new List<BindableListChange<int>>();
            peer.ClientItems.Bind(changes =>
            {
                notifications++;
                Assert.That(peer.ClientItems.Count, Is.EqualTo(itemCount));
                Assert.That(peer.ClientItems[0], Is.EqualTo(1));
                Assert.That(peer.ClientItems[itemCount - 1], Is.EqualTo(itemCount));
                foreach (var change in changes)
                    observed.Add(change);
            });

            if (useBatch)
            {
                using var batch = peer.ServerEnvironment.BeginBatch();
                var editor = batch.Edit(peer.ServerItems);
                editor.RemoveAt(0);
                editor.Add(itemCount);
                batch.Commit();
            }
            else
            {
                peer.ServerItems.RemoveAt(0);
                peer.ServerItems.Add(itemCount);
            }

            Assert.That(peer.ClientItems[0], Is.Zero);
            var frame = peer.Server.Flush();
            Assert.That(frame, Is.Not.Null);
            Assert.That(frame.Payload.Length, Is.LessThan(64));
            Assert.That(peer.Apply(frame), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().SequenceEqual(peer.ServerItems.GetReadOnlySpan()), Is.True);
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(observed.Count, Is.EqualTo(2));
            Assert.That(observed[0].Kind, Is.EqualTo(BindableListChangeKind.Remove));
            Assert.That(observed[0].Index, Is.Zero);
            Assert.That(observed[0].OldItems.ToArray(), Is.EqualTo(new[] { 0 }));
            Assert.That(observed[1].Kind, Is.EqualTo(BindableListChangeKind.Add));
            Assert.That(observed[1].Index, Is.EqualTo(itemCount - 1));
            Assert.That(observed[1].NewItems.ToArray(), Is.EqualTo(new[] { itemCount }));
            Assert.That(peer.Server.Flush(), Is.Null);
        }

        [Test]
        public void InsertingAndRemovingTheSameRangeLeavesNoPendingFrame()
        {
            var peer = new Peer(new[] { 10, 20, 30 });
            var confirmedRevision = peer.Client.Revision;

            peer.ServerItems.InsertRange(1, new[] { 10, 20 });
            peer.ServerItems.RemoveRange(1, 2);

            Assert.That(peer.Server.Flush(), Is.Null);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20, 30 }));
            peer.ServerItems.Add(40);
            var frame = peer.Server.Flush();
            Assert.That(frame.BaseRevision, Is.EqualTo(confirmedRevision));
            Assert.That(peer.Apply(frame), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20, 30, 40 }));
        }

        [Test]
        public void SameIndexOperationsRespectTheirOrderAndRangeLength()
        {
            var peer = new Peer(new[] { 10, 20 });
            peer.ServerItems.RemoveAt(0);
            peer.ServerItems.Insert(0, 30);
            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 30, 20 }));

            peer.ServerItems.InsertRange(1, new[] { 40, 50 });
            peer.ServerItems.RemoveAt(1);
            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 30, 50, 20 }));
        }

        [Test]
        public void ATemporaryCountAboveTheLimitCanBeSentWhenTheFinalCountFits()
        {
            var peer = new Peer(CreateEnvironment(new[] { 10, 20 }), maxElements: 2);

            peer.ServerItems.Add(30);
            peer.ServerItems.RemoveAt(0);

            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 30 }));
        }

        [Test]
        public void AJournaledReplacementAppliesEvenIfTheItemsCompareEqual()
        {
            var codec = new ReplicationCodec<Item>(
                (writer, item) => { writer.Write(item.Id); writer.Write(item.Quantity); },
                reader => new Item(reader.ReadInt32(), reader.ReadInt32()));
            var serverScope = new ReplicationScope(new DragonDataEnvironment());
            var serverItems = serverScope.RegisterAuthoritativeList(ItemsField, "State", "Items", codec);
            serverItems.Add(new Item(1, 10));
            var server = new ReplicationServer(serverScope);
            var clientScope = new ReplicationScope(new DragonDataEnvironment());
            var clientItems = clientScope.RegisterAuthoritativeList(ItemsField, "State", "Items", codec);
            var client = new ReplicationClient(clientScope, _ => true);
            Assert.That(client.Apply(ThroughWire(server.Snapshot())), Is.True);
            var notifications = 0;
            clientItems.BindReplaced(change =>
            {
                notifications++;
                Assert.That(change.OldItems[0].Quantity, Is.EqualTo(10));
                Assert.That(change.NewItems[0].Quantity, Is.EqualTo(20));
            });

            serverItems[0] = new Item(1, 20);

            Assert.That(client.Apply(ThroughWire(server.Flush())), Is.True);
            Assert.That(clientItems[0].Quantity, Is.EqualTo(20));
            Assert.That(notifications, Is.EqualTo(1));
        }

        [Test]
        public void ADiscardedBatchDoesNotJournalItsOperations()
        {
            var peer = new Peer(new[] { 10, 20 });

            using (var batch = peer.ServerEnvironment.BeginBatch())
            {
                var editor = batch.Edit(peer.ServerItems);
                editor.RemoveAt(0);
                editor.Add(99);
            }

            Assert.That(peer.Server.Flush(), Is.Null);
            peer.ServerItems.Add(30);
            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20, 30 }));
        }

        [Test]
        public void PeersConsumeTheSameListIndependentlyAndCanTakeNewSnapshots()
        {
            var environment = CreateEnvironment(new[] { 10, 20 });
            var first = new Peer(environment);
            var second = new Peer(environment);
            Assert.That(first.ServerItems, Is.SameAs(second.ServerItems));

            first.ServerItems.RemoveAt(0);
            first.ServerItems.Add(30);
            Assert.That(first.Apply(first.Server.Flush()), Is.True);
            Assert.That(second.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));

            first.ServerItems.Add(40);
            Assert.That(first.Apply(first.Server.Snapshot()), Is.True);
            Assert.That(second.Apply(second.Server.Flush()), Is.True);
            Assert.That(first.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 30, 40 }));
            Assert.That(second.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 30, 40 }));

            first.ServerItems.RemoveAt(1);
            Assert.That(first.Apply(first.Server.Flush()), Is.True);
            Assert.That(second.Apply(second.Server.Flush()), Is.True);
            Assert.That(first.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 40 }));
            Assert.That(second.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 40 }));
            Assert.That(first.Server.Flush(), Is.Null);
            Assert.That(second.Server.Flush(), Is.Null);
        }

        [Test]
        public void AnEncodingErrorLeavesTheEntireChangeSequencePendingForRetry()
        {
            var fail = false;
            var codec = new ReplicationCodec<int>((writer, value) =>
            {
                if (fail && value == 30)
                    throw new IOException("Simulated codec failure.");
                writer.Write(value);
            }, reader => reader.ReadInt32());
            var peer = new Peer(CreateEnvironment(new[] { 10, 20 }), codec: codec);
            var confirmedRevision = peer.Client.Revision;
            peer.ServerItems.RemoveAt(0);
            peer.ServerItems.Add(30);

            fail = true;
            Assert.Throws<IOException>(() => peer.Server.Flush());
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));
            fail = false;
            var frame = peer.Server.Flush();
            Assert.That(frame.BaseRevision, Is.EqualTo(confirmedRevision));
            Assert.That(peer.Apply(frame), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 30 }));
            Assert.That(peer.Server.Flush(), Is.Null);
        }

        [Test]
        public void AWriteDuringEncodingRemainsPendingForTheFollowingFrame()
        {
            BindableList<int> serverItems = null;
            var editDuringEncoding = false;
            var codec = new ReplicationCodec<int>((writer, value) =>
            {
                if (editDuringEncoding && value == 30)
                {
                    editDuringEncoding = false;
                    serverItems.Add(40);
                }
                writer.Write(value);
            }, reader => reader.ReadInt32());
            var peer = new Peer(CreateEnvironment(new[] { 10, 20 }), codec: codec);
            serverItems = peer.ServerItems;
            serverItems.Add(30);

            editDuringEncoding = true;
            var first = peer.Server.Flush();
            Assert.That(peer.Apply(first), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20, 30 }));
            Assert.That(serverItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20, 30, 40 }));

            var next = peer.Server.Flush();
            Assert.That(next.BaseRevision, Is.EqualTo(first.Revision));
            Assert.That(peer.Apply(next), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20, 30, 40 }));
            Assert.That(peer.Server.Flush(), Is.Null);
        }

        [Test]
        public void ALongHistoryCanSendAFullReplacementAndThenResumeIncrementalUpdates()
        {
            var peer = new Peer(new[] { 10, 20 });
            const int edits = 4096;
            for (var index = 0; index < edits; index++)
                peer.ServerItems[index % 2] = index;

            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { edits - 2, edits - 1 }));
            peer.ServerItems.Add(edits);
            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { edits - 2, edits - 1, edits }));
        }

        [Test]
        public void ListExpectationsReadDirectServerWritesBeforeAnyFlush()
        {
            var peer = new Peer(new[] { 10 });
            peer.ServerItems.Add(20);

            var stale = peer.ServerScope.CreatePatch().ExpectList<int>(ItemsField, new[] { 10 }).Set(ScoreField, 2);
            Assert.That(peer.Server.Commit(stale), Is.False);
            var current = peer.ServerScope.CreatePatch().ExpectList<int>(ItemsField, new[] { 10, 20 }).Set(ScoreField, 4);
            Assert.That(peer.Server.Commit(current), Is.True);

            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));
            Assert.That(peer.ClientScore.Value, Is.EqualTo(4));
        }

        [Test]
        public void AListRegisteredForPredictionStillRequiresAPatch()
        {
            var peer = new Peer(CreateEnvironment(new[] { 10 }), authoritative: false);
            peer.ServerItems.Add(20);

            Assert.That(peer.Server.Flush(), Is.Null);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10 }));
            Assert.That(peer.Server.Commit(peer.ServerScope.CreatePatch().SetList<int>(ItemsField, new[] { 10, 20 })), Is.True);
            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));
        }

        [Test]
        public void StringSwapRemovalAndWholeReplacementUseTheJournal()
        {
            var serverScope = new ReplicationScope(new DragonDataEnvironment());
            var clientScope = new ReplicationScope(new DragonDataEnvironment());
            var serverNames = serverScope.RegisterAuthoritativeStringList(ItemsField, "Lobby", "Names");
            var clientNames = clientScope.RegisterAuthoritativeStringList(ItemsField, "Lobby", "Names");
            serverNames.AddRange(new[] { "Анна", string.Empty, null, "李" });
            var server = new ReplicationServer(serverScope);
            var client = new ReplicationClient(clientScope, _ => true);
            Assert.That(client.Apply(ThroughWire(server.Snapshot())), Is.True);

            serverNames.SwapAndRemoveAt(0);
            Assert.That(client.Apply(ThroughWire(server.Flush())), Is.True);
            Assert.That(clientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "李", string.Empty, null }));

            serverNames.TakeCopyFrom(new[] { "Renée", "Игрок" });
            serverNames.Insert(1, null);
            Assert.That(client.Apply(ThroughWire(server.Flush())), Is.True);
            Assert.That(clientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "Renée", null, "Игрок" }));

            serverNames.RemoveAt(1);
            Assert.That(client.Apply(ThroughWire(server.Flush())), Is.True);
            Assert.That(clientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "Renée", "Игрок" }));
        }

        [Test]
        public void AnInvalidSecondSpliceDoesNotApplyTheFirstSpliceOrOtherFields()
        {
            var peer = new Peer(new[] { 10, 20 });
            var confirmedRevision = peer.Client.Revision;
            var notifications = 0;
            peer.ClientItems.Bind(_ => notifications++);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(2);
            writer.Write(ScoreField);
            writer.Write(40);
            writer.Write(ItemsField);
            writer.Write(RawMultiSpliceMarker);
            writer.Write(2);
            writer.Write(0);
            writer.Write(1);
            writer.Write(0);
            writer.Write(2);
            writer.Write(0);
            writer.Write(1);
            writer.Write(30);
            var corrupt = new StateFrame(confirmedRevision, confirmedRevision + 1, 0, false, stream.ToArray());

            Assert.Throws<InvalidDataException>(() => peer.Apply(corrupt));
            Assert.That(peer.Client.Revision, Is.EqualTo(confirmedRevision));
            Assert.That(peer.ClientScore.Value, Is.Zero);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 10, 20 }));
            Assert.That(notifications, Is.Zero);

            peer.ServerItems.RemoveAt(0);
            peer.ServerItems.Add(30);
            Assert.That(peer.Apply(peer.Server.Flush()), Is.True);
            Assert.That(peer.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 20, 30 }));
            Assert.That(notifications, Is.EqualTo(1));
        }

        private static DragonDataEnvironment CreateEnvironment(int[] items)
        {
            var environment = new DragonDataEnvironment();
            environment.GetList<int>("State", "Items").AddRange(items);
            return environment;
        }

        private static StateFrame ThroughWire(StateFrame frame)
        {
            Assert.That(frame, Is.Not.Null);
            return ReplicationWire.DecodeState(ReplicationWire.Encode(frame));
        }

        private readonly struct Item : IEquatable<Item>
        {
            internal readonly int Id;
            internal readonly int Quantity;

            internal Item(int id, int quantity)
            {
                Id = id;
                Quantity = quantity;
            }

            public bool Equals(Item other) => Id == other.Id;
            public override bool Equals(object obj) => obj is Item other && Equals(other);
            public override int GetHashCode() => Id;
        }

        private sealed class Peer
        {
            internal readonly DragonDataEnvironment ServerEnvironment;
            internal readonly ReplicationScope ServerScope;
            internal readonly ReplicationServer Server;
            internal readonly ReplicationClient Client;
            internal readonly Mutable<int> ClientScore;
            internal readonly BindableList<int> ServerItems;
            internal readonly BindableList<int> ClientItems;

            internal Peer(int[] items) : this(CreateEnvironment(items)) { }

            internal Peer(DragonDataEnvironment environment, bool authoritative = true, ReplicationCodec<int> codec = null,
                int maxElements = 65536)
            {
                codec ??= Int32;
                ServerEnvironment = environment;
                ServerScope = new ReplicationScope(environment);
                ServerItems = authoritative
                    ? ServerScope.RegisterAuthoritativeList(ItemsField, "State", "Items", codec, maxElements)
                    : ServerScope.RegisterList(ItemsField, "State", "Items", codec, maxElements);
                ServerScope.RegisterValue(ScoreField, "State", "Score", Int32);
                Server = new ReplicationServer(ServerScope);

                var clientScope = new ReplicationScope(new DragonDataEnvironment());
                ClientItems = authoritative
                    ? clientScope.RegisterAuthoritativeList(ItemsField, "State", "Items", Int32, maxElements)
                    : clientScope.RegisterList(ItemsField, "State", "Items", Int32, maxElements);
                ClientScore = clientScope.RegisterValue(ScoreField, "State", "Score", Int32);
                Client = new ReplicationClient(clientScope, _ => true);
                Assert.That(Apply(Server.Snapshot()), Is.True);
            }

            internal bool Apply(StateFrame frame) => Client.Apply(ThroughWire(frame));
        }
    }
}
