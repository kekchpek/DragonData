using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kekchpek.DragonData.Networking.Tests
{
    public sealed class AuthoritativeStringListTests
    {
        private const ushort NamesField = 1;
        private const ushort ScoreField = 2;
        private const string WriteError = "DragonData cannot change a server-authoritative list on the client.";
        private static readonly ReplicationCodec<int> Int32 = new ReplicationCodec<int>(
            (writer, value) => writer.Write(value), reader => reader.ReadInt32());

        [Test]
        public void InitialStringValidationAllowsRetryAfterCorrectingTheServerList()
        {
            var scope = new ReplicationScope(new DragonDataEnvironment());
            var names = scope.RegisterAuthoritativeStringList(NamesField, "Lobby", "Names");
            names.Add(new string('x', 1024 * 1024 + 1));

            Assert.Throws<ArgumentOutOfRangeException>(() => new ReplicationServer(scope));

            names[0] = "Ready";
            var server = new ReplicationServer(scope);
            Assert.That(server.Snapshot().IsSnapshot, Is.True);
            Assert.Throws<InvalidOperationException>(() => new ReplicationServer(scope));
        }

        [Test]
        public void RemoteCommandReplicatesOnlyTheChangedStringAndUpdatesScalarAtomically()
        {
            const ushort rename = 5;
            const int index = 2_500;
            var names = new string[5_000];
            for (var item = 0; item < names.Length; item++)
                names[item] = "Игрок";
            const string renamed = "名前 🎮";
            var pair = new Pair(names);
            var notifications = 0;
            pair.ClientNames.Bind(changes =>
            {
                notifications++;
                Assert.That(changes.Length, Is.EqualTo(1));
                Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Replace));
                Assert.That(changes[0].Index, Is.EqualTo(index));
                Assert.That(changes[0].OldItems[0], Is.EqualTo("Игрок"));
                Assert.That(changes[0].NewItems[0], Is.EqualTo(renamed));
                Assert.That(pair.ClientNames[index], Is.EqualTo(renamed));
                Assert.That(pair.ClientScore.Value, Is.EqualTo(3));
            });
            pair.Server.RegisterCommand(rename, payload =>
            {
                names[index] = Encoding.UTF8.GetString(payload.ToArray());
                return pair.ServerScope.CreatePatch().Set(ScoreField, 3).SetStringList(NamesField, names);
            });

            var sequence = pair.Client.ExecuteRemoteCommand(rename, Encoding.UTF8.GetBytes(renamed));
            Assert.That(pair.ClientNames[index], Is.EqualTo("Игрок"));
            Assert.That(pair.Client.PendingCount, Is.Zero);
            Assert.That(pair.Receive(), Is.True);
            Assert.That(pair.ClientNames[index], Is.EqualTo("Игрок"));

            var frame = pair.Server.Flush();
            Assert.That(frame.IsSnapshot, Is.False);
            Assert.That(frame.Payload.Length, Is.LessThan(96));
            Assert.That(pair.Apply(frame), Is.True);
            Assert.That(pair.Client.ProcessedThrough, Is.EqualTo(sequence));
            Assert.That(pair.ClientNames.GetReadOnlySpan().SequenceEqual(names), Is.True);
            Assert.That(notifications, Is.EqualTo(1));
        }

        [Test]
        public void InsertAndRemoveDistinguishNullEmptyAndNonAsciiStrings()
        {
            var pair = new Pair(new[] { null, string.Empty, "끝" });
            Assert.That(pair.ClientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { null, string.Empty, "끝" }));
            var changes = new List<BindableListChange<string>>();
            pair.ClientNames.BindAdded(changes.Add);
            pair.ClientNames.BindRemoved(changes.Add);

            Assert.That(pair.CommitNames(new[] { "中文", null, string.Empty, "끝" }), Is.True);
            Assert.That(pair.CommitNames(new[] { "中文", string.Empty, "끝" }), Is.True);

            Assert.That(pair.ClientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "中文", string.Empty, "끝" }));
            Assert.That(changes.Count, Is.EqualTo(2));
            Assert.That(changes[0].Kind, Is.EqualTo(BindableListChangeKind.Add));
            Assert.That(changes[0].Index, Is.Zero);
            Assert.That(changes[0].NewItems[0], Is.EqualTo("中文"));
            Assert.That(changes[1].Kind, Is.EqualTo(BindableListChangeKind.Remove));
            Assert.That(changes[1].Index, Is.EqualTo(1));
            Assert.That(changes[1].OldItems[0], Is.Null);
        }

        [Test]
        public void AuthoritativeStringsRejectClientMutationBeforeSnapshotAndDuringNotification()
        {
            var pair = new Pair(new[] { "server" }, installInitialSnapshot: false);
            LogAssert.Expect(LogType.Error, WriteError);
            pair.ClientNames.Add("client");
            Assert.That(pair.ClientNames.Count, Is.Zero);
            Assert.That(pair.Apply(pair.Server.Snapshot()), Is.True);

            var notifications = 0;
            pair.ClientNames.Bind(_ =>
            {
                notifications++;
                LogAssert.Expect(LogType.Error, WriteError);
                pair.ClientNames[0] = "callback";
            });
            using (var batch = pair.ClientEnvironment.BeginBatch())
            {
                LogAssert.Expect(LogType.Error, WriteError);
                Assert.Throws<InvalidOperationException>(() => batch.Edit(pair.ClientNames));
            }
            Assert.That(pair.CommitNames(new[] { "updated" }), Is.True);

            Assert.That(pair.ClientNames[0], Is.EqualTo("updated"));
            Assert.That(notifications, Is.EqualTo(1));
        }

        [Test]
        public void ATruncatedStringDeltaLeavesAllFieldsAndRevisionUnapplied()
        {
            var pair = new Pair(new[] { "original" });
            var revision = pair.Client.Revision;
            var notifications = 0;
            pair.ClientNames.Bind(_ => notifications++);
            var patch = pair.ServerScope.CreatePatch().Set(ScoreField, 17).SetStringList(NamesField, new[] { "naïve 🌿" });
            Assert.That(pair.Server.Commit(patch), Is.True);
            var valid = pair.Server.Flush();
            var truncated = new StateFrame(valid.BaseRevision, valid.Revision, valid.ProcessedThrough, false,
                valid.Payload.Slice(0, valid.Payload.Length - 1));

            var error = Assert.Catch<Exception>(() => pair.Apply(truncated));
            Assert.That(error, Is.TypeOf<EndOfStreamException>().Or.TypeOf<InvalidDataException>());
            Assert.That(pair.Client.Revision, Is.EqualTo(revision));
            Assert.That(pair.ClientNames[0], Is.EqualTo("original"));
            Assert.That(pair.ClientScore.Value, Is.Zero);
            Assert.That(notifications, Is.Zero);

            Assert.That(pair.Apply(valid), Is.True);
            Assert.That(pair.ClientNames[0], Is.EqualTo("naïve 🌿"));
            Assert.That(pair.ClientScore.Value, Is.EqualTo(17));
            Assert.That(notifications, Is.EqualTo(1));
        }

        [Test]
        public void MissedStringDeltaUsesResyncSnapshotAsTheNextBase()
        {
            var pair = new Pair(new[] { "initial" });
            Assert.That(pair.Server.Commit(pair.ServerScope.CreatePatch().SetStringList(NamesField, new[] { "first" })), Is.True);
            var missed = pair.Server.Flush();
            Assert.That(pair.Server.Commit(pair.ServerScope.CreatePatch().SetStringList(NamesField,
                new[] { "第二", null, string.Empty })), Is.True);
            var later = pair.Server.Flush();
            Assert.That(later.BaseRevision, Is.EqualTo(missed.Revision));

            Assert.That(pair.Apply(later), Is.False);
            Assert.That(pair.ClientNames[0], Is.EqualTo("initial"));
            Assert.That(pair.Client.TryRequestResync(0, out var request), Is.True);
            Assert.That(pair.Apply(pair.Server.Resync(request)), Is.True);
            Assert.That(pair.ClientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "第二", null, string.Empty }));

            Assert.That(pair.CommitNames(new[] { "第二", "third", string.Empty }), Is.True);
            Assert.That(pair.ClientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "第二", "third", string.Empty }));
            Assert.That(pair.Apply(missed), Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StringAndUnmanagedListFieldModesRejectMismatchedSnapshots(bool serverUsesStrings)
        {
            var serverScope = new ReplicationScope(new DragonDataEnvironment());
            var clientScope = new ReplicationScope(new DragonDataEnvironment());
            if (serverUsesStrings)
            {
                serverScope.RegisterAuthoritativeStringList(NamesField, "World", "names");
                clientScope.RegisterAuthoritativeList(NamesField, "World", "names", Int32);
            }
            else
            {
                serverScope.RegisterAuthoritativeList(NamesField, "World", "names", Int32);
                clientScope.RegisterAuthoritativeStringList(NamesField, "World", "names");
            }
            var server = new ReplicationServer(serverScope);
            var client = new ReplicationClient(clientScope, _ => true);

            Assert.Throws<InvalidDataException>(() => client.Apply(server.Snapshot()));
        }

        [Test]
        public void StringPatchOwnsTheInputArrayAndChecksTheElementLimit()
        {
            var pair = new Pair(Array.Empty<string>(), maxElements: 1);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                pair.ServerScope.CreatePatch().SetStringList(NamesField, new[] { "one", "two" }));
            var tooLarge = new string('é', ((1024 * 1024) / 2) + 1);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                pair.ServerScope.CreatePatch().SetStringList(NamesField, new[] { tooLarge }));

            var input = new[] { "approved" };
            var patch = pair.ServerScope.CreatePatch().SetStringList(NamesField, input);
            input[0] = "edited after patch creation";
            Assert.That(pair.Server.Commit(patch), Is.True);
            Assert.That(pair.Apply(pair.Server.Flush()), Is.True);
            Assert.That(pair.ClientNames.GetReadOnlySpan().ToArray(), Is.EqualTo(new[] { "approved" }));
        }

        private sealed class Pair
        {
            private readonly Queue<ReplicationInput> inputs = new Queue<ReplicationInput>();
            internal readonly DragonDataEnvironment ClientEnvironment = new DragonDataEnvironment();
            internal readonly ReplicationScope ServerScope = new ReplicationScope(new DragonDataEnvironment());
            internal readonly ReplicationClient Client;
            internal readonly ReplicationServer Server;
            internal readonly BindableStringList ClientNames;
            internal readonly Mutable<int> ClientScore;

            internal Pair(string[] names, bool installInitialSnapshot = true, int maxElements = 65536)
            {
                var clientScope = new ReplicationScope(ClientEnvironment);
                ClientNames = clientScope.RegisterAuthoritativeStringList(NamesField, "World", "names", maxElements);
                ServerScope.RegisterAuthoritativeStringList(NamesField, "World", "names", maxElements).AddRange(names);
                ClientScore = clientScope.RegisterValue(ScoreField, "World", "score", Int32);
                ServerScope.RegisterValue(ScoreField, "World", "score", Int32);
                Server = new ReplicationServer(ServerScope);
                Client = new ReplicationClient(clientScope, input =>
                {
                    inputs.Enqueue(input);
                    return true;
                });
                if (installInitialSnapshot)
                    Assert.That(Apply(Server.Snapshot()), Is.True);
            }

            internal bool Receive() => Server.Receive(ReplicationWire.DecodeInput(ReplicationWire.Encode(inputs.Dequeue())));

            internal bool Apply(StateFrame frame) => Client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(frame)));

            internal bool CommitNames(string[] names)
            {
                Assert.That(Server.Commit(ServerScope.CreatePatch().SetStringList(NamesField, names)), Is.True);
                return Apply(Server.Flush());
            }
        }
    }
}
