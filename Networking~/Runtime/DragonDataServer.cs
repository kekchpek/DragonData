using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Serves named containers from the shared DragonData environment over TCP.</summary>
    public sealed class DragonDataServer : IDisposable
    {
        private const int MaximumPeers = 32;
        private const int MessagesPerPeerPerPump = 32;
        private const double SendInterval = 0.05;
        private const double HandshakeTimeout = 10;

        private readonly DragonDataEnvironment environment;
        private readonly ContainerTcpListener listener;
        private readonly HashSet<string> allowed;
        private readonly Dictionary<string, CachedSnapshot> cache = new Dictionary<string, CachedSnapshot>(StringComparer.Ordinal);
        private readonly List<Peer> peers = new List<Peer>();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private double nextSendAt;
        private int nextPeerId;
        private bool disposed;
        private bool pumping;

        internal DragonDataServer(DragonDataEnvironment environment, IPAddress address, int port, string[] containers)
        {
            this.environment = environment;
            allowed = ContainerProtocol.ValidateNames(environment, containers);
            foreach (var name in allowed)
                cache.Add(name, new CachedSnapshot(environment.GetContainerRevision(name), environment.CaptureContainer(name)));
            listener = new ContainerTcpListener(address ?? throw new ArgumentNullException(nameof(address)), port);
            Port = listener.Port;
        }

        public int Port { get; }
        public bool IsRunning => !disposed;
        public Exception LastError { get; private set; }

        /// <summary>Receives a game command and its connection ID on the DragonData thread.</summary>
        /// <remarks>Validate the command before writing authoritative values through the normal DragonData API.</remarks>
        public event Action<int, ReplicationInput> CommandReceived;

        /// <summary>Processes network work on the environment thread. In play mode DragonDataNetwork calls this automatically.</summary>
        public void Pump()
        {
            if (disposed || pumping || environment.HasActiveBatch)
                return;
            pumping = true;
            try
            {
                PumpCore();
            }
            finally
            {
                pumping = false;
            }
        }

        private void PumpCore()
        {
            if (listener.Error != null)
            {
                LastError = listener.Error;
                Dispose();
                return;
            }

            var now = clock.Elapsed.TotalSeconds;
            for (var index = 0; index < 16 && listener.TryAccept(out var connection); index++)
            {
                if (peers.Count < MaximumPeers)
                    peers.Add(new Peer(connection, ++nextPeerId, now));
                else
                    connection.Dispose();
            }

            // Handle commands before capturing the tick's state, so every recipient sees the same committed cut.
            for (var index = peers.Count - 1; index >= 0; index--)
            {
                var peer = peers[index];
                if (!PumpPeer(peer, now))
                {
                    peer.Connection.Dispose();
                    peers.RemoveAt(index);
                }
                if (disposed || environment.HasActiveBatch)
                    return;
            }

            if (now < nextSendAt)
                return;
            nextSendAt = now + SendInterval;

            foreach (var peer in peers)
            {
                if (peer.Names == null || peer.Rejected)
                    continue;
                try
                {
                    SendState(peer);
                }
                catch (Exception error) when (error is IOException || error is InvalidDataException ||
                    error is NotSupportedException || error is InvalidOperationException)
                {
                    LastError = error;
                    Reject(peer);
                }
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            listener.Dispose();
            foreach (var peer in peers)
                peer.Connection.Dispose();
            peers.Clear();
            cache.Clear();
            DragonDataNetwork.Release(this);
        }

        private bool PumpPeer(Peer peer, double now)
        {
            if (peer.Rejected)
                return !peer.Connection.IsClosed && now - peer.ConnectedAt < HandshakeTimeout;

            try
            {
                for (var count = 0; count < MessagesPerPeerPerPump && peer.Connection.TryReceive(out var packet); count++)
                {
                    if (peer.Names == null)
                    {
                        peer.Names = ContainerProtocol.ReadSubscription(packet);
                        if (!peer.Names.IsSubsetOf(allowed))
                        {
                            Reject(peer);
                            return true;
                        }
                    }
                    else
                    {
                        var input = ContainerProtocol.ReadCommand(packet);
                        if (input.Sequence <= peer.ProcessedThrough)
                            continue;
                        if (input.Sequence - peer.ProcessedThrough != 1)
                            throw new InvalidDataException("Command sequence has a gap.");
                        HandleCommand(peer, input);
                        if (disposed || environment.HasActiveBatch)
                            return true;
                    }
                }
            }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is ArgumentException)
            {
                LastError = error;
                return false;
            }

            return !peer.Connection.IsClosed && (peer.Names != null || now - peer.ConnectedAt < HandshakeTimeout);
        }

        private void HandleCommand(Peer peer, ReplicationInput input)
        {
            try
            {
                CommandReceived?.Invoke(peer.Id, input);
            }
            catch (Exception error)
            {
                LastError = error;
                UnityEngine.Debug.LogException(error);
            }
            peer.ProcessedThrough = input.Sequence;
        }

        private void SendState(Peer peer)
        {
            if (peer.PendingPacket != null)
            {
                if (!peer.Connection.TrySend(peer.PendingPacket))
                    return;
                if (peer.PendingRevisions != null)
                    foreach (var pair in peer.PendingRevisions)
                        peer.SentRevisions[pair.Key] = pair.Value;
                peer.SentThrough = peer.PendingThrough;
                peer.PendingPacket = null;
                peer.PendingRevisions = null;
                return;
            }

            Dictionary<string, byte[]> replacements = null;
            foreach (var name in peer.Names)
            {
                var revision = environment.GetContainerRevision(name);
                if (peer.SentRevisions.TryGetValue(name, out var sent) && sent == revision)
                    continue;
                var snapshot = cache[name];
                if (snapshot.Revision != revision)
                {
                    snapshot = new CachedSnapshot(revision, environment.CaptureContainer(name));
                    cache[name] = snapshot;
                }
                replacements ??= new Dictionary<string, byte[]>(StringComparer.Ordinal);
                replacements.Add(name, snapshot.Bytes);
            }

            if (replacements == null && peer.SentThrough == peer.ProcessedThrough)
                return;
            var packet = ContainerProtocol.State(peer.ProcessedThrough, replacements ?? EmptySnapshots);
            if (!peer.Connection.TrySend(packet))
            {
                peer.PendingPacket = packet;
                peer.PendingThrough = peer.ProcessedThrough;
                if (replacements != null)
                {
                    peer.PendingRevisions = new Dictionary<string, ulong>(StringComparer.Ordinal);
                    foreach (var name in replacements.Keys)
                        peer.PendingRevisions.Add(name, cache[name].Revision);
                }
                return;
            }
            if (replacements != null)
                foreach (var name in replacements.Keys)
                    peer.SentRevisions[name] = cache[name].Revision;
            peer.SentThrough = peer.ProcessedThrough;
        }

        private static readonly Dictionary<string, byte[]> EmptySnapshots = new Dictionary<string, byte[]>();

        private static void Reject(Peer peer)
        {
            peer.Rejected = true;
            peer.PendingPacket = null;
            peer.PendingRevisions = null;
            if (!peer.Connection.TrySend(ContainerProtocol.Reject()))
                peer.Connection.Dispose();
        }

        private sealed class Peer
        {
            internal readonly ContainerTcpPeer Connection;
            internal readonly int Id;
            internal readonly double ConnectedAt;
            internal readonly Dictionary<string, ulong> SentRevisions = new Dictionary<string, ulong>(StringComparer.Ordinal);
            internal HashSet<string> Names;
            internal bool Rejected;
            internal ulong ProcessedThrough;
            internal ulong SentThrough;
            internal byte[] PendingPacket;
            internal Dictionary<string, ulong> PendingRevisions;
            internal ulong PendingThrough;

            internal Peer(ContainerTcpPeer connection, int id, double connectedAt)
            {
                Connection = connection;
                Id = id;
                ConnectedAt = connectedAt;
            }
        }

        private readonly struct CachedSnapshot
        {
            internal readonly ulong Revision;
            internal readonly byte[] Bytes;

            internal CachedSnapshot(ulong revision, byte[] bytes)
            {
                Revision = revision;
                Bytes = bytes;
            }
        }
    }
}
