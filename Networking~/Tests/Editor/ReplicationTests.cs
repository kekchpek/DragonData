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
            pair.Client.RegisterCommand(11, _ => pair.ClientScope.CreatePatch().Set(X, 11));
            pair.Client.RegisterCommand(12, _ => pair.ClientScope.CreatePatch().Set(X, 12));
            var observed = new List<int>();
            pair.ClientX.Bind(value => observed.Add(value), callImmediately: false);

            var first = pair.Execute(11);
            var second = pair.Execute(12);
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));

            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.ProcessedThrough, Is.EqualTo(first));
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
            pair.Client.RegisterCommand(11, _ => pair.ClientScope.CreatePatch().Set(X, 11));
            pair.Client.RegisterCommand(12, _ => pair.ClientScope.CreatePatch().Set(X, 12));
            var first = pair.Execute(11);
            var second = pair.Execute(12);
            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Receive(second), Is.True);

            var frame = pair.Server.Flush();
            Assert.That(frame.ProcessedThrough, Is.EqualTo(second));
            Assert.That(pair.Apply(frame), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(pair.Server.Flush(), Is.Null);
        }

        [Test]
        public void EqualServerValueWithoutInputProgressKeepsPredictionPending()
        {
            var pair = new Pair((scope, input) => null);
            pair.Client.RegisterCommand(1, _ => pair.ClientScope.CreatePatch().Set(X, 11));
            var first = pair.Execute(1);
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
            pair.Client.RegisterCommand(1, _ => pair.ClientScope.CreatePatch().Set(X, 11));
            pair.Client.RegisterCommand(2, _ => pair.ClientScope.CreatePatch().Expect(X, 11)
                .Set(X, 12).SetList<int>(Items, new[] { 1, 2 }));
            pair.Client.RegisterCommand(3, _ => pair.ClientScope.CreatePatch().Set(Y, 30));
            var first = pair.Execute(1);
            var dependent = pair.Execute(2);
            var independent = pair.Execute(3);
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
            pair.Client.RegisterCommand(1, _ => pair.ClientScope.CreatePatch().Set(X, 11));
            pair.Client.RegisterCommand(2, _ => pair.ClientScope.CreatePatch().Set(X, 12));
            var first = pair.Execute(1, 0);
            var second = pair.Execute(2, 4);
            Assert.That(pair.Client.TryRequestResync(4.9, out _), Is.False);
            Assert.That(pair.Client.TryRequestResync(5, out var request), Is.True);
            request = ReplicationWire.DecodeResync(ReplicationWire.Encode(request));
            Assert.That(request.AfterInputSequence, Is.EqualTo(second));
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
            pair.Client.RegisterCommand(1, _ => null);
            var first = pair.TakeCommand(pair.Execute(1));
            var second = pair.TakeCommand(pair.Execute(1));
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(pair.ClientX.Value, Is.EqualTo(10));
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
            pair.Client.RegisterCommand(1, _ => pair.ClientScope.CreatePatch().Set(X, 11));
            pair.Client.RegisterCommand(2, _ => pair.ClientScope.CreatePatch().Expect(X, 11).Set(Y, 30));
            var first = pair.Execute(1);

            Assert.Throws<InvalidOperationException>(() => pair.Execute(2));
            Assert.That(pair.ClientY.Value, Is.Zero);
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Commands, Is.Empty);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);

            var retry = pair.Execute(2);
            Assert.That(retry, Is.EqualTo(first + 1));
            Assert.That(pair.Receive(retry), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.PendingCount, Is.Zero);
        }

        [Test]
        public void CommandRegistrationRejectsDuplicateUnknownAndNullHandlers()
        {
            var pair = new Pair((scope, input) => null);
            pair.Client.RegisterCommand(1, _ => pair.ClientScope.CreatePatch().Set(X, 11));

            Assert.Throws<ArgumentException>(() => pair.Client.RegisterCommand(1, _ => null));
            Assert.Throws<ArgumentNullException>(() => pair.Client.RegisterCommand(2, null));
            Assert.Throws<ArgumentException>(() => pair.Execute(2));
            Assert.That(pair.Commands, Is.Empty);
            Assert.That(pair.ClientX.Value, Is.EqualTo(10));

            var sequence = pair.Execute(1);
            Assert.That(sequence, Is.EqualTo(1));
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));
            Assert.That(pair.TakeCommand(sequence).CommandId, Is.EqualTo(1));
        }

        [Test]
        public void ExecuteUsesCopiedPayloadAndAppliesPatchBeforeSending()
        {
            var pair = new Pair((scope, input) => scope.CreatePatch().Set(X, (int)input.Payload.Span[0]));
            var payload = new byte[] { 11 };
            pair.Client.RegisterCommand(1, copiedPayload =>
            {
                payload[0] = 90;
                return pair.ClientScope.CreatePatch().Set(X, (int)copiedPayload.Span[0]);
            });
            var sentWhileVisible = new List<int>();
            pair.AcceptCommand = _ =>
            {
                sentWhileVisible.Add(pair.ClientX.Value);
                return true;
            };

            var sequence = pair.Client.ExecuteCommand(1, payload, 0);

            Assert.That(sentWhileVisible, Is.EqualTo(new[] { 11 }));
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.Receive(sequence), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));
            Assert.That(pair.Client.PendingCount, Is.Zero);
        }

        [Test]
        public void FailedHandoffRetainsPredictionAndBlocksTheNextHandlerUntilRetry()
        {
            var pair = new Pair((scope, input) => scope.CreatePatch().Set(X, 10 + (int)input.CommandId));
            var firstCalls = 0;
            var secondCalls = 0;
            pair.Client.RegisterCommand(1, _ =>
            {
                firstCalls++;
                return pair.ClientScope.CreatePatch().Set(X, 11);
            });
            pair.Client.RegisterCommand(2, _ =>
            {
                secondCalls++;
                return pair.ClientScope.CreatePatch().Set(X, 12);
            });
            var accepting = false;
            var attempts = new List<ulong>();
            pair.AcceptCommand = input =>
            {
                attempts.Add(input.Sequence);
                return accepting;
            };

            var first = pair.Execute(1);
            Assert.That(first, Is.EqualTo(1));
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));
            Assert.That(pair.Client.TryFlushCommand(), Is.False);
            Assert.Throws<InvalidOperationException>(() => pair.Execute(2));
            Assert.That(firstCalls, Is.EqualTo(1));
            Assert.That(secondCalls, Is.Zero);
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));
            Assert.That(pair.Commands, Is.Empty);

            accepting = true;
            Assert.That(pair.Client.TryFlushCommand(), Is.True);
            Assert.That(pair.Client.TryFlushCommand(), Is.True);
            var second = pair.Execute(2);
            Assert.That(second, Is.EqualTo(first + 1));
            Assert.That(firstCalls, Is.EqualTo(1));
            Assert.That(secondCalls, Is.EqualTo(1));
            Assert.That(attempts, Is.EqualTo(new[] { first, first, first, first, second }));
            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Receive(second), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));
            Assert.That(pair.Client.PendingCount, Is.Zero);
        }

        [Test]
        public void TransportCallbackCannotExecuteOrRetryCommandsReentrantly()
        {
            var pair = new Pair((scope, input) => null);
            pair.Client.RegisterCommand(1, _ => null);
            pair.AcceptCommand = _ =>
            {
                Assert.Throws<InvalidOperationException>(() => pair.Execute(1));
                Assert.Throws<InvalidOperationException>(() => pair.Client.TryFlushCommand());
                return true;
            };

            var sequence = pair.Execute(1);
            Assert.That(pair.Commands.Count, Is.EqualTo(1));
            Assert.That(pair.Receive(sequence), Is.True);
        }

        [Test]
        public void ConfirmationClearsTheRetainedCommandIfTransportThrewAfterQueuingIt()
        {
            var pair = new Pair((scope, input) => scope.CreatePatch().Set(X, 11));
            pair.Client.RegisterCommand(1, _ => pair.ClientScope.CreatePatch().Set(X, 11));
            pair.AcceptCommand = input =>
            {
                pair.Commands.Enqueue(input);
                throw new IOException("Transport failed after queuing the command.");
            };

            Assert.Throws<IOException>(() => pair.Execute(1));
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));
            Assert.That(pair.Receive(1), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.Client.TryFlushCommand(), Is.True);
            Assert.That(pair.Commands, Is.Empty);
            Assert.That(pair.Client.PendingCount, Is.Zero);
        }

        [Test]
        public void RegisteredServerHandlerProcessesHostAndRemoteCommandsWithOnlyRemoteAcknowledgments()
        {
            var pair = new Pair();
            var handledValues = new List<int>();
            pair.Client.RegisterCommand(1, _ => null);
            pair.Server.RegisterCommand(1, payload =>
            {
                var previous = (int)payload.Span[0];
                var next = (int)payload.Span[1];
                handledValues.Add(next);
                return pair.ServerScope.CreatePatch().Expect(X, previous).Set(X, next);
            });

            Assert.That(pair.Server.ExecuteCommand(1, new byte[] { 10, 11 }), Is.True);
            var hostOnly = pair.Server.Flush();
            Assert.That(hostOnly.ProcessedThrough, Is.Zero);
            Assert.That(pair.Apply(hostOnly), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));

            var first = pair.Client.ExecuteCommand(1, new byte[] { 11, 12 }, 0);
            Assert.That(pair.Receive(first), Is.True);
            Assert.That(pair.Server.ExecuteCommand(1, new byte[] { 12, 13 }), Is.True);
            var combined = pair.Server.Flush();
            Assert.That(combined.ProcessedThrough, Is.EqualTo(first));
            Assert.That(pair.Apply(combined), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(13));

            var second = pair.Client.ExecuteCommand(1, new byte[] { 13, 14 }, 1);
            Assert.That(second, Is.EqualTo(first + 1));
            Assert.That(pair.Receive(second), Is.True);
            var received = pair.Server.Flush();
            Assert.That(received.ProcessedThrough, Is.EqualTo(second));
            Assert.That(pair.Apply(received), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(14));
            Assert.That(handledValues, Is.EqualTo(new[] { 11, 12, 13, 14 }));
        }

        [Test]
        public void ServerExecutionReportsRejectedAndSuccessfulNoOpCommands()
        {
            var pair = new Pair();
            pair.Server.RegisterCommand(1, _ => null);
            pair.Server.RegisterCommand(2, _ => pair.ServerScope.CreatePatch().Expect(X, 11).Set(X, 12));
            pair.Server.RegisterCommand(3, _ => pair.ServerScope.CreatePatch().Expect(X, 10));
            pair.Server.RegisterCommand(4, _ => pair.ServerScope.CreatePatch().Set(X, 10));

            Assert.Throws<ArgumentException>(() => pair.Server.RegisterCommand(1, _ => null));
            Assert.Throws<ArgumentNullException>(() => pair.Server.RegisterCommand(5, null));
            Assert.Throws<ArgumentException>(() => pair.Server.ExecuteCommand(5, ReadOnlyMemory<byte>.Empty));
            Assert.That(pair.Server.ExecuteCommand(1, ReadOnlyMemory<byte>.Empty), Is.False);
            Assert.That(pair.Server.ExecuteCommand(2, ReadOnlyMemory<byte>.Empty), Is.False);
            Assert.That(pair.Server.ExecuteCommand(3, ReadOnlyMemory<byte>.Empty), Is.True);
            Assert.That(pair.Server.ExecuteCommand(4, ReadOnlyMemory<byte>.Empty), Is.True);
            Assert.That(pair.Server.ProcessedThrough, Is.Zero);
            Assert.That(pair.Server.Revision, Is.Zero);
            Assert.That(pair.Server.Flush(), Is.Null);
        }

        [TestCase((ushort)1)]
        [TestCase((ushort)2)]
        [TestCase((ushort)3)]
        public void ServerAcknowledgesUnknownAndRejectedRemoteCommandsWithoutChangingState(ushort commandId)
        {
            var pair = new Pair();
            pair.Client.RegisterCommand(commandId, _ => null);
            pair.Server.RegisterCommand(1, _ => null);
            pair.Server.RegisterCommand(2, _ => pair.ServerScope.CreatePatch().Expect(X, 11).Set(X, 12));

            var sequence = pair.Execute(commandId);
            Assert.That(pair.Receive(sequence), Is.True);
            var acknowledgment = pair.Server.Flush();
            Assert.That(acknowledgment.ProcessedThrough, Is.EqualTo(sequence));
            Assert.That(acknowledgment.BaseRevision, Is.EqualTo(acknowledgment.Revision));
            Assert.That(pair.Apply(acknowledgment), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(10));
        }

        [Test]
        public void ServerFallbackHandlesOnlyUnregisteredRemoteCommands()
        {
            var fallbackInputs = new List<ReplicationInput>();
            var pair = new Pair((scope, input) =>
            {
                fallbackInputs.Add(input);
                return scope.CreatePatch().Set(X, 20);
            });
            pair.Server.RegisterCommand(1, _ => null);
            pair.Client.RegisterCommand(1, _ => null);
            pair.Client.RegisterCommand(2, _ => null);

            Assert.That(pair.Server.ExecuteCommand(1, ReadOnlyMemory<byte>.Empty), Is.False);
            Assert.Throws<ArgumentException>(() => pair.Server.ExecuteCommand(2, ReadOnlyMemory<byte>.Empty));
            Assert.That(pair.Receive(pair.Execute(1)), Is.True);
            Assert.That(fallbackInputs, Is.Empty);

            var second = pair.Execute(2);
            Assert.That(pair.Receive(second), Is.True);
            Assert.That(fallbackInputs.Count, Is.EqualTo(1));
            Assert.That(fallbackInputs[0].Sequence, Is.EqualTo(second));
            Assert.That(fallbackInputs[0].CommandId, Is.EqualTo(2));
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(20));
        }

        [Test]
        public void ServerCommandHandlerCannotExecuteAnotherCommandReentrantly()
        {
            var pair = new Pair();
            pair.Server.RegisterCommand(1, _ =>
            {
                Assert.Throws<InvalidOperationException>(() => pair.Server.ExecuteCommand(2, ReadOnlyMemory<byte>.Empty));
                return pair.ServerScope.CreatePatch().Set(X, 11);
            });
            pair.Server.RegisterCommand(2, _ => pair.ServerScope.CreatePatch().Set(X, 12));

            Assert.That(pair.Server.ExecuteCommand(1, ReadOnlyMemory<byte>.Empty), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(11));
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
            internal readonly Queue<ReplicationInput> Commands = new Queue<ReplicationInput>();
            internal Func<ReplicationInput, bool> AcceptCommand = _ => true;

            internal Pair(Func<ReplicationScope, ReplicationInput, ReplicationPatch> handle = null,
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
                Server = handle == null
                    ? new ReplicationServer(ServerScope)
                    : new ReplicationServer(ServerScope, input => handle(ServerScope, input));
                Client = new ReplicationClient(ClientScope, TrySendCommand, TimeSpan.FromSeconds(5), maxPendingPredictions,
                    maxPendingPayloadBytes);
                Assert.That(Apply(Server.Snapshot()), Is.True);
            }

            internal ulong Execute(ushort commandId, double now = 0)
                => Client.ExecuteCommand(commandId, ReadOnlyMemory<byte>.Empty, now);

            internal ReplicationInput TakeCommand(ulong sequence)
            {
                var input = Commands.Dequeue();
                Assert.That(input.Sequence, Is.EqualTo(sequence));
                return input;
            }

            internal bool Receive(ulong sequence) => Receive(TakeCommand(sequence));

            internal bool Receive(ReplicationInput input) => Server.Receive(ReplicationWire.DecodeInput(ReplicationWire.Encode(input)));

            internal bool Apply(StateFrame frame) => Client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(frame)));

            private bool TrySendCommand(ReplicationInput input)
            {
                if (!AcceptCommand(input))
                    return false;

                Commands.Enqueue(input);
                return true;
            }
        }
    }
}
