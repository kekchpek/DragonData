using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Kekchpek.DragonData.Networking.Tests
{
    public sealed class ReplicationTests
    {
        private const ushort X = 1;
        private const ushort Y = 2;
        private const ushort Items = 3;
        private static readonly ReplicationCodec<int> Int32 = new ReplicationCodec<int>(
            (writer, value) => writer.Write(value), reader => reader.ReadInt32());

        [Test]
        public void ConsecutiveIndependentSetsKeepOnlyTheirFinalPrediction()
        {
            var pair = new Pair((scope, input) => scope.CreatePatch().Set(X, (int)input.CommandId));
            var observed = new List<int>();
            pair.ClientX.Bind(value => observed.Add(value), callImmediately: false);

            var first = pair.Predict(11, pair.ClientScope.CreatePatch().Set(X, 11));
            var second = pair.Predict(12, pair.ClientScope.CreatePatch().Set(X, 12));
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));

            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.ProcessedThrough, Is.EqualTo(first.Sequence));
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));

            Assert.That(pair.Receive(second), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(observed, Is.EqualTo(new[] { 11, 12 }));
        }

        [Test]
        public void ACoalescedServerDeltaCoversBothCommandsWithoutIntermediateValues()
        {
            var pair = new Pair((scope, input) => scope.CreatePatch().Set(X, (int)input.CommandId));
            var first = pair.Predict(11, pair.ClientScope.CreatePatch().Set(X, 11));
            var second = pair.Predict(12, pair.ClientScope.CreatePatch().Set(X, 12));
            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Receive(second), Is.True);

            var frame = pair.Server.Flush();
            Assert.That(frame.ProcessedThrough, Is.EqualTo(second.Sequence));
            Assert.That(pair.Apply(frame), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(pair.Server.Flush(), Is.Null);
        }

        [Test]
        public void EqualServerValueWithoutInputProgressKeepsPredictionPending()
        {
            var pair = new Pair((scope, input) => null);
            var first = pair.Predict(1, pair.ClientScope.CreatePatch().Set(X, 11));
            pair.Server.Commit(pair.ServerScope.CreatePatch().Set(X, 11));

            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));
            Assert.That(pair.Client.ProcessedThrough, Is.Zero);
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));

            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.PendingCount, Is.Zero);
        }

        [Test]
        public void EmptyCorrectionSuppressesAWholeDependentPatchButKeepsIndependentOnes()
        {
            var pair = new Pair((scope, input) => input.CommandId == 3 ? scope.CreatePatch().Set(Y, 30) : null);
            var first = pair.Predict(1, pair.ClientScope.CreatePatch().Set(X, 11));
            var dependent = pair.Predict(2, pair.ClientScope.CreatePatch().Expect(X, 11)
                .Set(X, 12).SetList<int>(Items, new[] { 1, 2 }));
            var independent = pair.Predict(3, pair.ClientScope.CreatePatch().Set(Y, 30));
            Assert.That(pair.ClientItems.Count, Is.EqualTo(2));
            Assert.That(pair.Client.PendingCount, Is.EqualTo(3));

            var coherentUpdates = 0;
            pair.ClientX.Bind(_ =>
            {
                Assert.That(pair.ClientY.Value, Is.EqualTo(30));
                Assert.That(pair.ClientItems.Count, Is.Zero);
                coherentUpdates++;
            }, callImmediately: false);
            Assert.That(pair.Receive(first), Is.True);
            var frame = pair.Server.Flush();
            Assert.That(frame.BaseRevision, Is.EqualTo(frame.Revision));
            Assert.That(pair.Apply(frame), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(10));
            Assert.That(pair.ClientY.Value, Is.EqualTo(30));
            Assert.That(pair.ClientItems.Count, Is.Zero);
            Assert.That(pair.Client.PendingCount, Is.EqualTo(2));
            Assert.That(coherentUpdates, Is.EqualTo(1));

            Assert.That(pair.Receive(dependent), Is.True);
            Assert.That(pair.Receive(independent), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(coherentUpdates, Is.EqualTo(1));
        }

        [Test]
        public void TimeoutRequestsOneSnapshotAndWaitsForAuthoritativeCoverage()
        {
            var pair = new Pair((scope, input) => null);
            var first = pair.Predict(1, pair.ClientScope.CreatePatch().Set(X, 11), 0);
            var second = pair.Predict(2, pair.ClientScope.CreatePatch().Set(X, 12), 4);
            Assert.That(pair.Client.TryRequestResync(4.9, out _), Is.False);
            Assert.That(pair.Client.TryRequestResync(5, out var request), Is.True);
            request = ReplicationWire.DecodeResync(ReplicationWire.Encode(request));
            Assert.That(request.AfterInputSequence, Is.EqualTo(second.Sequence));
            Assert.That(pair.Client.TryRequestResync(5.1, out _), Is.False);

            Assert.That(pair.Apply(pair.Server.Resync(request)), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.Client.TryRequestResync(5.2, out _), Is.False);

            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Receive(second), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(10));
            Assert.That(pair.Client.PendingCount, Is.Zero);
        }

        [Test]
        public void AGapRequestsTheWholeScopeAndAnOlderSnapshotCannotOverwriteIt()
        {
            var pair = new Pair((scope, input) => null);
            var oldSnapshot = pair.Server.Snapshot();
            pair.Server.Commit(pair.ServerScope.CreatePatch().Set(X, 11));
            var dropped = pair.Server.Flush();
            pair.Server.Commit(pair.ServerScope.CreatePatch().Set(X, 12).SetList<int>(Items, new[] { 3, 5 }));
            var afterGap = pair.Server.Flush();
            Assert.That(afterGap.BaseRevision, Is.EqualTo(dropped.Revision));
            Assert.That(pair.Apply(afterGap), Is.False);
            Assert.That(pair.ClientX.Value, Is.EqualTo(10));

            Assert.That(pair.Client.TryRequestResync(0, out var request), Is.True);
            Assert.That(pair.Apply(pair.Server.Resync(request)), Is.True);
            Assert.That(pair.Apply(oldSnapshot), Is.False);
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));
            Assert.That(pair.ClientItems.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { 3, 5 }));
        }

        [Test]
        public void DuplicateOrOutOfOrderInputNeverExecutesASecondTime()
        {
            var calls = 0;
            var pair = new Pair((scope, input) => { calls++; return null; });
            var first = pair.Predict(1, null);
            var second = pair.Predict(1, null);
            Assert.That(pair.Receive(second), Is.False);
            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Receive(first), Is.False);
            Assert.That(pair.Receive(second), Is.True);
            Assert.That(calls, Is.EqualTo(2));
        }

        [TestCase(1, 128)]
        [TestCase(8, 8)]
        public void JournalBudgetRejectsBeforeAllocatingASequenceAndRecoversAfterProgress(int groups, int bytes)
        {
            var pair = new Pair((scope, input) => null, groups, bytes);
            var first = pair.Predict(1, pair.ClientScope.CreatePatch().Set(X, 11));
            var second = pair.ClientScope.CreatePatch().Expect(X, 11).Set(Y, 30);

            Assert.Throws<InvalidOperationException>(() => pair.Predict(2, second));
            Assert.That(pair.ClientY.Value, Is.Zero);
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);

            var retry = pair.Predict(2, second);
            Assert.That(retry.Sequence, Is.EqualTo(first.Sequence + 1));
            Assert.That(pair.Receive(retry), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.PendingCount, Is.Zero);
        }

        [Test]
        public void SnapshotWithAnUnknownFieldCannotInstallPartOfTheScope()
        {
            var pair = new Pair((scope, input) => null);
            var payload = pair.Server.Snapshot().Payload.ToArray();
            payload[4] = 100;
            var frame = new StateFrame(0, 1, 0, true, payload);

            Assert.Throws<InvalidDataException>(() => pair.Apply(frame));
            Assert.That(pair.Client.Revision, Is.Zero);
            Assert.That(pair.ClientX.Value, Is.EqualTo(10));
        }

        [Test]
        public void WireRejectsMalformedHeadersAndOwnsItsPayload()
        {
            var payload = new byte[] { 5 };
            var input = new ReplicationInput(1, 3, payload);
            payload[0] = 9;
            var encoded = ReplicationWire.Encode(input);
            Assert.That(ReplicationWire.DecodeInput(encoded).Payload.Span[0], Is.EqualTo(5));
            Assert.Throws<InvalidDataException>(() => ReplicationWire.DecodeState(encoded));
            Assert.Throws<InvalidDataException>(() => ReplicationWire.DecodeResync(encoded));
            encoded[0]++;
            Assert.Throws<InvalidDataException>(() => ReplicationWire.DecodeInput(encoded));
        }

        private sealed class Pair
        {
            internal readonly ReplicationScope ClientScope;
            internal readonly ReplicationScope ServerScope;
            internal readonly ReplicationClient Client;
            internal readonly ReplicationServer Server;
            internal readonly Mutable<int> ClientX;
            internal readonly Mutable<int> ClientY;
            internal readonly BindableList<int> ClientItems;

            internal Pair(Func<ReplicationScope, ReplicationInput, ReplicationPatch> handle,
                int maxPendingPredictions = 256, int maxPendingPayloadBytes = ReplicationScope.MaximumPayloadBytes)
            {
                ClientScope = new ReplicationScope(new DragonDataEnvironment());
                ServerScope = new ReplicationScope(new DragonDataEnvironment());
                ClientX = ClientScope.RegisterValue(X, "State", "X", Int32, 10);
                ClientY = ClientScope.RegisterValue(Y, "State", "Y", Int32);
                ClientItems = ClientScope.RegisterList(Items, "State", "Items", Int32);
                ServerScope.RegisterValue(X, "State", "X", Int32, 10);
                ServerScope.RegisterValue(Y, "State", "Y", Int32);
                ServerScope.RegisterList(Items, "State", "Items", Int32);
                Server = new ReplicationServer(ServerScope, input => handle(ServerScope, input));
                Client = new ReplicationClient(ClientScope, TimeSpan.FromSeconds(5), maxPendingPredictions, maxPendingPayloadBytes);
                Assert.That(Apply(Server.Snapshot()), Is.True);
            }

            internal ReplicationInput Predict(ushort command, ReplicationPatch patch, double now = 0)
                => Client.Predict(command, ReadOnlyMemory<byte>.Empty, patch, now);

            internal bool Receive(ReplicationInput input) => Server.Receive(ReplicationWire.DecodeInput(ReplicationWire.Encode(input)));

            internal bool Apply(StateFrame frame) => Client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(frame)));
        }
    }
}
