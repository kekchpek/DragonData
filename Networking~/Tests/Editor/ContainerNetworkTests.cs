using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using NUnit.Framework;
using SharedData = Kekchpek.DragonData.DragonData;

namespace Kekchpek.DragonData.Networking.Tests
{
    public sealed class ContainerNetworkTests
    {
        [Test]
        public void SharedServerReplicatesNamedContainersAndNotifiesExistingBindings()
        {
            var world = Name();
            var rules = Name();
            var local = Name();
            var position = SharedData.GetValue(world, "position", 7);
            var tick = SharedData.GetValue(rules, "tick", 3);
            var items = SharedData.GetList<int>(world, "items");
            items.Add(4);
            var secret = SharedData.GetValue(local, "secret", 91);

            var mirror = new DragonDataEnvironment();
            var remotePosition = mirror.GetValue(world, "position", -1);
            var remoteTick = mirror.GetValue(rules, "tick", -1);
            var remoteItems = mirror.GetList<int>(world, "items");
            var localSecret = mirror.GetValue(local, "secret", 13);
            var changes = new List<(int Position, int Tick, int[] Items)>();
            var itemChanges = new List<BindableListChangeKind>();
            remotePosition.Bind(value => changes.Add((value, remoteTick.Value, remoteItems.GetReadOnlySpan().ToArray())),
                callImmediately: false);
            remoteItems.Bind(operations =>
            {
                foreach (var operation in operations)
                    itemChanges.Add(operation.Kind);
            });

            var subset = new DragonDataEnvironment();
            var subsetPosition = subset.GetValue(world, "position", -1);
            var subsetTick = subset.GetValue(rules, "tick", -1);

            using var server = DragonDataNetwork.StartServer(IPAddress.Loopback, 0, world, rules);
            using var client = new DragonDataClient(mirror, "127.0.0.1", server.Port, new[] { world, rules });
            using var subsetClient = new DragonDataClient(subset, "127.0.0.1", server.Port, new[] { world });
            PumpUntil(server, () => client.IsConnected && subsetClient.IsConnected, client, subsetClient);

            Assert.That(remotePosition.Value, Is.EqualTo(7));
            Assert.That(remoteTick.Value, Is.EqualTo(3));
            Assert.That(subsetPosition.Value, Is.EqualTo(7));
            Assert.That(subsetTick.Value, Is.EqualTo(-1));
            Assert.That(localSecret.Value, Is.EqualTo(13));
            Assert.That(changes, Has.Count.EqualTo(1));
            Assert.That(changes[0].Position, Is.EqualTo(7));
            Assert.That(changes[0].Tick, Is.EqualTo(3));
            Assert.That(changes[0].Items, Is.EqualTo(new[] { 4 }));
            Assert.That(itemChanges, Is.EqualTo(new[] { BindableListChangeKind.Reset }));

            position.Value = 8;
            secret.Value = 92;
            PumpUntil(server, () => remotePosition.Value == 8 && subsetPosition.Value == 8, client, subsetClient);
            Assert.That(localSecret.Value, Is.EqualTo(13));

            items[0] = 5;
            PumpUntil(server, () => remoteItems[0] == 5, client, subsetClient);
            Assert.That(itemChanges, Is.EqualTo(new[] { BindableListChangeKind.Reset, BindableListChangeKind.Reset }));

            using (var batch = SharedData.BeginBatch())
            {
                batch.Set(position, 9);
                batch.Set(tick, 5);
                batch.Edit(items).Add(6);
                batch.Commit();
            }
            PumpUntil(server, () => remotePosition.Value == 9 && subsetPosition.Value == 9, client, subsetClient);
            Assert.That(changes, Has.Count.EqualTo(3));
            Assert.That(changes[2].Position, Is.EqualTo(9));
            Assert.That(changes[2].Tick, Is.EqualTo(5));
            Assert.That(changes[2].Items, Is.EqualTo(new[] { 5, 6 }));
            Assert.That(subsetTick.Value, Is.EqualTo(-1));
            Assert.That(mirror.GetList<int>(world, "items"), Is.SameAs(remoteItems));

            SharedData.GetValue(world, "new-key", 42);
            PumpUntil(server, () => mirror.TryGetValue<int>(world, "new-key", out var value) && value == 42,
                client, subsetClient);
            Assert.That(SharedData.RemoveValue<int>(world, "new-key"), Is.True);
            PumpUntil(server, () => !mirror.TryGetValue<int>(world, "new-key", out _), client, subsetClient);
        }

        [Test]
        public void SharedClientAppliesSnapshotsAndReleasesItsRoleWhenDisposed()
        {
            var world = Name();
            var authority = new DragonDataEnvironment();
            authority.GetValue(world, "position", 23);
            var sharedPosition = SharedData.GetValue(world, "position", -1);

            using var server = new DragonDataServer(authority, IPAddress.Loopback, 0, new[] { world });
            using (var client = DragonDataNetwork.Connect("127.0.0.1", server.Port, world))
            {
                PumpUntil(server, () => client.IsConnected, client);
                Assert.That(sharedPosition.Value, Is.EqualTo(23));
                Assert.Throws<InvalidOperationException>(() => DragonDataNetwork.StartServer(IPAddress.Loopback, 0, world));
            }

            using var newServer = DragonDataNetwork.StartServer(IPAddress.Loopback, 0, world);
            Assert.That(newServer.IsRunning, Is.True);
            Assert.That(newServer.Port, Is.GreaterThan(0));
            Assert.That(sharedPosition.Value, Is.EqualTo(23));
        }

        [Test]
        public void CommandsAdvanceTheirClientCutoffIncludingCommandsWithoutChanges()
        {
            var world = Name();
            var position = SharedData.GetValue(world, "position", 7);
            var mirror = new DragonDataEnvironment();
            var remotePosition = mirror.GetValue(world, "position", -1);
            var seen = new List<(int PeerId, ushort CommandId, ulong Sequence)>();

            using var server = DragonDataNetwork.StartServer(IPAddress.Loopback, 0, world);
            server.CommandReceived += (peerId, input) =>
            {
                seen.Add((peerId, input.CommandId, input.Sequence));
                if (input.CommandId == 1 && input.Payload.Length == 1)
                    position.Value = input.Payload.Span[0];
            };
            using var client = new DragonDataClient(mirror, "127.0.0.1", server.Port, new[] { world });
            PumpUntil(server, () => client.IsConnected, client);

            Assert.That(client.TrySendCommand(1, new byte[] { 15 }, out var first), Is.True);
            Assert.That(remotePosition.Value, Is.EqualTo(7));
            PumpUntil(server, () => client.ProcessedThrough == first, client);
            Assert.That(remotePosition.Value, Is.EqualTo(15));

            Assert.That(client.TrySendCommand(2, ReadOnlyMemory<byte>.Empty, out var second), Is.True);
            PumpUntil(server, () => client.ProcessedThrough == second, client);
            Assert.That(remotePosition.Value, Is.EqualTo(15));
            Assert.That(second, Is.EqualTo(first + 1));
            Assert.That(seen, Has.Count.EqualTo(2));
            Assert.That(seen[0], Is.EqualTo((seen[1].PeerId, (ushort)1, first)));
            Assert.That(seen[1].CommandId, Is.EqualTo((ushort)2));
        }

        [Test]
        public void ServerRejectsAClientThatRequestsAnUnservedContainer()
        {
            var world = Name();
            var privateName = Name();
            SharedData.GetValue(world, "position", 7);
            SharedData.GetValue(privateName, "secret", 99);

            var mirror = new DragonDataEnvironment();
            var position = mirror.GetValue(world, "position", -1);
            var secret = mirror.GetValue(privateName, "secret", -1);
            using var server = DragonDataNetwork.StartServer(IPAddress.Loopback, 0, world);
            using var client = new DragonDataClient(mirror, "127.0.0.1", server.Port, new[] { world, privateName });
            PumpUntil(server, () => client.Ready.IsCompleted, client);

            Assert.That(client.Ready.IsFaulted, Is.True);
            Assert.That(client.Ready.Exception?.InnerException, Is.TypeOf<IOException>());
            Assert.That(client.IsConnected, Is.False);
            Assert.That(position.Value, Is.EqualTo(-1));
            Assert.That(secret.Value, Is.EqualTo(-1));
        }

        [Test]
        public void OversizeContainerDisconnectsOnlyItsSubscriber()
        {
            var authority = new DragonDataEnvironment();
            var world = Name();
            var rules = Name();
            var items = authority.GetList<byte>(world, "items");
            var tick = authority.GetValue(rules, "tick", 3);
            var mirror = new DragonDataEnvironment();
            var remoteTick = mirror.GetValue(rules, "tick", -1);

            using var server = new DragonDataServer(authority, IPAddress.Loopback, 0, new[] { world, rules });
            using var affected = new DragonDataClient(new DragonDataEnvironment(), "127.0.0.1", server.Port, new[] { world });
            using var unaffected = new DragonDataClient(mirror, "127.0.0.1", server.Port, new[] { rules });
            PumpUntil(server, () => affected.IsConnected && unaffected.IsConnected, affected, unaffected);

            // The values alone fill the snapshot limit. The container metadata also needs space.
            items.AddRange(new byte[DragonDataEnvironment.MaximumContainerSnapshotBytes]);
            tick.Value = 4;
            PumpUntil(server, () => affected.Error != null, affected, unaffected);
            PumpUntil(server, () => remoteTick.Value == 4, unaffected);

            Assert.That(server.LastError, Is.TypeOf<InvalidDataException>());
            Assert.That(affected.IsConnected, Is.False);
            Assert.That(server.IsRunning && unaffected.IsConnected, Is.True);
        }

        private static string Name() => "tcp-" + Guid.NewGuid().ToString("N");

        private static void PumpUntil(DragonDataServer server, Func<bool> condition, params DragonDataClient[] clients)
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                server.Pump();
                foreach (var client in clients)
                    client.Pump();
                if (condition())
                    return;
                foreach (var client in clients)
                    if (client.Error != null)
                        Assert.Fail(client.Error.ToString());
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                    Assert.Fail($"Timed out pumping DragonData TCP. Server error: {server.LastError}");
                Thread.Sleep(1);
            }
        }
    }
}
