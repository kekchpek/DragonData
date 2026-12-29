using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Kekchpek.DragonData.Networking.Tests
{
    public sealed class RemoteCommandTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void RemoteCommandExecutesOnServerAndLeavesTheClientUnchangedUntilTheReply(bool registerLocalHandler)
        {
            const ushort valueId = 1;
            const ushort commandId = 23;
            var codec = new ReplicationCodec<int>((writer, value) => writer.Write(value), reader => reader.ReadInt32());
            var serverScope = new ReplicationScope(new DragonDataEnvironment());
            var serverValue = serverScope.RegisterValue(valueId, "State", "Value", codec, 10);
            var server = new ReplicationServer(serverScope);
            server.RegisterCommand(commandId, message => serverScope.CreatePatch().Set(valueId, (int)message.Span[0]));

            var clientScope = new ReplicationScope(new DragonDataEnvironment());
            var clientValue = clientScope.RegisterValue(valueId, "State", "Value", codec);
            var commands = new Queue<ReplicationInput>();
            var client = new ReplicationClient(clientScope, input =>
            {
                commands.Enqueue(input);
                return true;
            });
            Assert.That(client.Apply(server.Snapshot()), Is.True);
            var localCalls = 0;
            if (registerLocalHandler)
                client.RegisterCommand(commandId, _ =>
                {
                    localCalls++;
                    return clientScope.CreatePatch().Set(valueId, 99);
                });

            var payload = new byte[] { 42 };
            var sequence = client.ExecuteRemoteCommand(commandId, payload);
            payload[0] = 90;

            Assert.That(sequence, Is.EqualTo(1));
            Assert.That(localCalls, Is.Zero);
            Assert.That(client.PendingCount, Is.Zero);
            Assert.That(clientValue.Value, Is.EqualTo(10));
            Assert.That(server.Receive(ReplicationWire.DecodeInput(ReplicationWire.Encode(commands.Dequeue()))), Is.True);
            Assert.That(serverValue.Value, Is.EqualTo(42));
            Assert.That(client.Apply(server.Flush()), Is.True);
            Assert.That(client.ProcessedThrough, Is.EqualTo(sequence));
            Assert.That(clientValue.Value, Is.EqualTo(42));
        }

        [Test]
        public void RemoteAndLocalCommandsShareOrderingAndTransportRetries()
        {
            var server = new ReplicationServer(new ReplicationScope(new DragonDataEnvironment()));
            var transportReady = false;
            var attempts = new List<ulong>();
            var delivered = new Queue<ReplicationInput>();
            var client = new ReplicationClient(new ReplicationScope(new DragonDataEnvironment()), input =>
            {
                attempts.Add(input.Sequence);
                if (!transportReady)
                    return false;
                delivered.Enqueue(input);
                return true;
            });
            Assert.That(client.Apply(server.Snapshot()), Is.True);
            var localCalls = 0;
            client.RegisterCommand(2, _ =>
            {
                localCalls++;
                return null;
            });

            var first = client.ExecuteRemoteCommand(1, ReadOnlyMemory<byte>.Empty);
            Assert.Throws<InvalidOperationException>(() => client.ExecuteCommand(2, ReadOnlyMemory<byte>.Empty, 0));
            Assert.That(localCalls, Is.Zero);
            Assert.That(client.PendingCount, Is.Zero);
            Assert.That(delivered, Is.Empty);

            transportReady = true;
            var second = client.ExecuteCommand(2, ReadOnlyMemory<byte>.Empty, 0);
            Assert.That(second, Is.EqualTo(first + 1));
            Assert.That(localCalls, Is.EqualTo(1));
            Assert.That(attempts, Is.EqualTo(new[] { first, first, first, second }));
            Assert.That(server.Receive(delivered.Dequeue()), Is.True);
            Assert.That(server.Receive(delivered.Dequeue()), Is.True);
            Assert.That(client.Apply(server.Flush()), Is.True);
            Assert.That(client.ProcessedThrough, Is.EqualTo(second));
        }

        [Test]
        public void RemoteCommandRequiresASnapshotAndRejectsReentrantSends()
        {
            var server = new ReplicationServer(new ReplicationScope(new DragonDataEnvironment()));
            ReplicationClient client = null;
            var transportCalls = 0;
            client = new ReplicationClient(new ReplicationScope(new DragonDataEnvironment()), _ =>
            {
                transportCalls++;
                Assert.Throws<InvalidOperationException>(() => client.ExecuteRemoteCommand(6, ReadOnlyMemory<byte>.Empty));
                return true;
            });

            Assert.Throws<InvalidOperationException>(() => client.ExecuteRemoteCommand(5, ReadOnlyMemory<byte>.Empty));
            Assert.That(transportCalls, Is.Zero);
            Assert.That(client.Apply(server.Snapshot()), Is.True);
            Assert.That(client.ExecuteRemoteCommand(5, ReadOnlyMemory<byte>.Empty), Is.EqualTo(1));
            Assert.That(transportCalls, Is.EqualTo(1));
        }
    }
}
