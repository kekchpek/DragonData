using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Kekchpek.DragonData.Networking.Tests
{
    public sealed class LatestReplicationTests
    {
        private const ushort X = 1;
        private const ushort Y = 2;
        private const ushort Reliable = 3;
        private static readonly ReplicationCodec<int> Int32 = new ReplicationCodec<int>(
            (writer, value) => writer.Write(value), reader => reader.ReadInt32());

        [Test]
        public void ADelayedDisjointFieldIsAcceptedWithoutASequenceGapCheck()
        {
            var pair = new Pair();
            var initial = pair.Client.FlushLatest(0);
            Assert.That(pair.Server.ReceiveLatest(initial), Is.True);

            pair.ClientX.Value = 11;
            var first = pair.Client.FlushLatest(.125);
            pair.ClientY.Value = 21;
            var second = pair.Client.FlushLatest(.25);

            Assert.That(second.Sequence, Is.GreaterThan(first.Sequence));
            Assert.That(pair.Server.ReceiveLatest(second), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(10));
            Assert.That(pair.ServerY.Value, Is.EqualTo(21));
            Assert.That(pair.Server.ReceiveLatest(first), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(11));
            Assert.That(pair.ServerY.Value, Is.EqualTo(21));
            Assert.That(pair.Server.ReceiveLatest(first), Is.False);
            Assert.That(pair.Server.ReceiveLatest(initial), Is.False);
        }

        [Test]
        public void AnOlderFrameOnlyUpdatesItsNonOverlappingFields()
        {
            var pair = new Pair();
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(0)), Is.True);

            pair.ClientX.Value = 11;
            pair.ClientY.Value = 21;
            var older = pair.Client.FlushLatest(.125);
            pair.ClientX.Value = 12;
            var newer = pair.Client.FlushLatest(.25);

            Assert.That(pair.Server.ReceiveLatest(newer), Is.True);
            Assert.That(pair.Server.ReceiveLatest(older), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(12));
            Assert.That(pair.ServerY.Value, Is.EqualTo(21));
            Assert.That(pair.Server.ReceiveLatest(older), Is.False);
        }

        [Test]
        public void FullRefreshRecoversALostUnchangedValueWhileAnotherFieldChanges()
        {
            var pair = new Pair();
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(0)), Is.True);
            pair.ClientX.Value = 11;
            Assert.That(pair.Client.FlushLatest(.125), Is.Not.Null);

            pair.ClientY.Value = 21;
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(.25)), Is.True);
            pair.ClientY.Value = 22;
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(.75)), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(10));
            Assert.That(pair.ServerY.Value, Is.EqualTo(22));
            Assert.That(pair.Client.FlushLatest(.875), Is.Null);

            var observed = new List<(int X, int Y)>();
            pair.ServerX.Bind(value => observed.Add((value, pair.ServerY.Value)), callImmediately: false);
            pair.ClientY.Value = 23;
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(1)), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(11));
            Assert.That(pair.ServerY.Value, Is.EqualTo(23));
            Assert.That(observed, Is.EqualTo(new[] { (11, 23) }));
            Assert.That(pair.Client.FlushLatest(1.125), Is.Null);
        }

        [Test]
        public void DefaultRefreshUsesTheReplicationClockAndRejectsAnInvalidInterval()
        {
            var scope = new ReplicationScope(new DragonDataEnvironment());
            scope.RegisterLatestValue(X, "State", "X", Int32, 10);
            Assert.Throws<ArgumentOutOfRangeException>(() => new ReplicationClient(scope, _ => true,
                latestRefreshInterval: TimeSpan.Zero));

            var client = new ReplicationClient(scope, _ => true);
            var first = client.FlushLatest(0);
            Assert.That(client.FlushLatest(.125), Is.Null);
            Assert.That(client.FlushLatest(.25).Sequence, Is.EqualTo(first.Sequence + 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => client.FlushLatest(.125));
        }

        [Test]
        public void FailedEncodingDoesNotConsumeTheSequenceOrDiscardTheValues()
        {
            var scope = new ReplicationScope(new DragonDataEnvironment());
            var canEncode = false;
            var codec = new ReplicationCodec<int>((writer, value) =>
            {
                if (!canEncode)
                    throw new IOException("The sample could not be encoded.");
                writer.Write(value);
            }, reader => reader.ReadInt32());
            scope.RegisterLatestValue(X, "State", "X", codec, 10);
            var client = new ReplicationClient(scope, _ => true);

            Assert.Throws<IOException>(() => client.FlushLatest(0));
            canEncode = true;
            Assert.That(client.FlushLatest(0).Sequence, Is.EqualTo(1));
            Assert.That(client.FlushLatest(0), Is.Null);
        }

        [Test]
        public void ARejectedValueDoesNotBlockAnotherFieldOrAdvanceItsWatermark()
        {
            var pair = new Pair(validateX: value => value >= 0);
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(0)), Is.True);

            pair.ClientX.Value = 11;
            var acceptedX = pair.Client.FlushLatest(.125);
            pair.ClientX.Value = -1;
            pair.ClientY.Value = 21;
            var rejectedX = pair.Client.FlushLatest(.25);

            Assert.That(pair.Server.ReceiveLatest(rejectedX), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(10));
            Assert.That(pair.ServerY.Value, Is.EqualTo(21));
            Assert.That(pair.Server.ReceiveLatest(acceptedX), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(11));
            Assert.That(pair.Server.ReceiveLatest(rejectedX), Is.False);
        }

        [Test]
        public void LatestFramesAndReliableCommandsDoNotChangeEachOthersState()
        {
            var pair = new Pair();
            pair.ClientX.Value = 11;
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(0)), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(11));
            Assert.That(pair.ServerReliable.Value, Is.EqualTo(30));
            Assert.That(pair.Server.ProcessedThrough, Is.Zero);
            Assert.That(pair.Server.Revision, Is.Zero);
            Assert.That(pair.Server.Flush(), Is.Null);

            pair.ClientX.Value = 12;
            Assert.That(pair.Client.Apply(pair.Server.Snapshot()), Is.True);
            Assert.That(pair.ClientX.Value, Is.EqualTo(12));
            Assert.That(pair.ClientReliable.Value, Is.EqualTo(30));
            Assert.Throws<ArgumentException>(() => pair.ClientScope.CreatePatch().Set(X, 99));
            Assert.Throws<ArgumentException>(() => pair.ServerScope.CreatePatch().Expect(X, 11));

            pair.Client.RegisterCommand(1, _ => pair.ClientScope.CreatePatch().Set(Reliable, 31));
            pair.Server.RegisterCommand(1, _ => pair.ServerScope.CreatePatch().Set(Reliable, 32));
            var inputSequence = pair.Client.ExecuteCommand(1, ReadOnlyMemory<byte>.Empty, 0);
            Assert.That(inputSequence, Is.EqualTo(1));
            Assert.That(pair.ClientReliable.Value, Is.EqualTo(31));
            Assert.That(pair.Client.PendingCount, Is.EqualTo(1));

            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(.125)), Is.True);
            Assert.That(pair.ServerReliable.Value, Is.EqualTo(30));
            Assert.That(pair.Server.Receive(pair.Commands.Dequeue()), Is.True);
            pair.ClientX.Value = 13;
            Assert.That(pair.Client.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientReliable.Value, Is.EqualTo(32));
            Assert.That(pair.Client.ProcessedThrough, Is.EqualTo(inputSequence));
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(pair.ServerX.Value, Is.EqualTo(12));
            Assert.That(pair.ClientX.Value, Is.EqualTo(13));
        }

        [Test]
        public void LatestAndReliableRegistrationsShareIdsAndAddressesAndFreezeTogether()
        {
            var scope = new ReplicationScope(new DragonDataEnvironment());
            scope.RegisterLatestValue(X, "State", "X", Int32);
            scope.RegisterValue(Reliable, "State", "Reliable", Int32);

            Assert.Throws<ArgumentException>(() => scope.RegisterValue(X, "State", "Other", Int32));
            Assert.Throws<ArgumentException>(() => scope.RegisterValue(Y, "State", "X", Int32));
            Assert.Throws<ArgumentException>(() => scope.RegisterLatestValue(Reliable, "State", "Other", Int32));
            Assert.Throws<ArgumentException>(() => scope.RegisterLatestValue(Y, "State", "Reliable", Int32));

            new ReplicationClient(scope, _ => true);
            Assert.Throws<InvalidOperationException>(() => scope.RegisterLatestValue(Y, "State", "Y", Int32));
        }

        [Test]
        public void MalformedFramesCannotPartiallyApplyOrAdvanceFreshness()
        {
            var pair = new Pair();
            Assert.That(pair.Server.ReceiveLatest(pair.Client.FlushLatest(0)), Is.True);
            pair.ClientX.Value = 11;
            pair.ClientY.Value = 21;
            var valid = pair.Client.FlushLatest(.125);

            var notifications = 0;
            pair.ServerX.Bind(_ => notifications++, callImmediately: false);
            pair.ServerY.Bind(_ => notifications++, callImmediately: false);
            void ExpectRejected(ReadOnlyMemory<byte> payload)
            {
                Assert.Throws<InvalidDataException>(() => pair.Server.ReceiveLatest(new LatestFrame(valid.Sequence, payload)));
                Assert.That(pair.ServerX.Value, Is.EqualTo(10));
                Assert.That(pair.ServerY.Value, Is.EqualTo(20));
                Assert.That(notifications, Is.Zero);
            }

            ExpectRejected(valid.Payload.Slice(0, valid.Payload.Length - 1));

            const int secondIdOffset = sizeof(int) + sizeof(ushort) + sizeof(int);
            var corrupt = valid.Payload.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(corrupt.AsSpan(secondIdOffset), ushort.MaxValue);
            ExpectRejected(corrupt);
            var firstId = BinaryPrimitives.ReadUInt16LittleEndian(corrupt.AsSpan(sizeof(int)));
            BinaryPrimitives.WriteUInt16LittleEndian(corrupt.AsSpan(secondIdOffset), firstId);
            ExpectRejected(corrupt);

            Assert.That(pair.Server.ReceiveLatest(valid), Is.True);
            Assert.That(pair.ServerX.Value, Is.EqualTo(11));
            Assert.That(pair.ServerY.Value, Is.EqualTo(21));
            Assert.That(notifications, Is.EqualTo(2));
        }

        [Test]
        public void LatestWireRoundTripOwnsThePayloadAndUsesItsOwnMessageKind()
        {
            var pair = new Pair();
            var original = pair.Client.FlushLatest(0);
            var payload = original.Payload.ToArray();
            var frame = new LatestFrame(original.Sequence, payload);
            payload[^1]++;

            var packet = ReplicationWire.Encode(frame);
            Assert.That(packet[1], Is.EqualTo(5));
            Assert.Throws<InvalidDataException>(() => ReplicationWire.DecodeInput(packet));
            var decoded = ReplicationWire.DecodeLatest(packet);
            packet[^1]++;
            Assert.That(decoded.Sequence, Is.EqualTo(original.Sequence));
            CollectionAssert.AreEqual(original.Payload.ToArray(), decoded.Payload.ToArray());
            Assert.That(pair.Server.ReceiveLatest(decoded), Is.True);
        }

        private sealed class Pair
        {
            internal readonly ReplicationScope ClientScope = new ReplicationScope(new DragonDataEnvironment());
            internal readonly ReplicationScope ServerScope = new ReplicationScope(new DragonDataEnvironment());
            internal readonly Queue<ReplicationInput> Commands = new Queue<ReplicationInput>();
            internal readonly ReplicationClient Client;
            internal readonly ReplicationServer Server;
            internal readonly Mutable<int> ClientX;
            internal readonly Mutable<int> ClientY;
            internal readonly Mutable<int> ServerX;
            internal readonly Mutable<int> ServerY;
            internal readonly Mutable<int> ClientReliable;
            internal readonly Mutable<int> ServerReliable;

            internal Pair(Predicate<int> validateX = null)
            {
                ClientX = ClientScope.RegisterLatestValue(X, "State", "X", Int32, 10);
                ClientY = ClientScope.RegisterLatestValue(Y, "State", "Y", Int32, 20);
                ClientReliable = ClientScope.RegisterValue(Reliable, "State", "Reliable", Int32, 30);
                ServerX = ServerScope.RegisterLatestValue(X, "State", "X", Int32, 10, validateX);
                ServerY = ServerScope.RegisterLatestValue(Y, "State", "Y", Int32, 20);
                ServerReliable = ServerScope.RegisterValue(Reliable, "State", "Reliable", Int32, 30);
                Client = new ReplicationClient(ClientScope, input =>
                {
                    Commands.Enqueue(input);
                    return true;
                }, latestRefreshInterval: TimeSpan.FromSeconds(1));
                Server = new ReplicationServer(ServerScope);
            }
        }
    }
}
