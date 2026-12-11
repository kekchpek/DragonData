using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Kekchpek.DragonData.Networking
{
    internal sealed class ContainerTcpPeer : IDisposable
    {
        internal const int MaximumFrameBytes = 32 * 1024 * 1024;
        private const int MaximumQueuedFrames = 64;

        private readonly TcpClient client;
        private readonly NetworkStream stream;
        private readonly object gate = new object();
        private readonly Queue<byte[]> incoming = new Queue<byte[]>();
        private readonly Queue<byte[]> outgoing = new Queue<byte[]>();
        private readonly SemaphoreSlim outboundReady = new SemaphoreSlim(0);
        private readonly SemaphoreSlim inboundSpace = new SemaphoreSlim(0, 1);
        private int incomingBytes;
        private int outgoingBytes;
        private int outgoingCount;
        private bool waitingForInboundSpace;
        private bool closed;
        private Exception error;

        internal ContainerTcpPeer(TcpClient client)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            stream = client.GetStream();
            client.NoDelay = true;
            _ = Task.Run(RunAsync);
        }

        internal bool IsClosed
        {
            get { lock (gate) return closed; }
        }

        internal Exception Error
        {
            get { lock (gate) return error; }
        }

        internal static async Task<ContainerTcpPeer> ConnectAsync(string host, int port, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("A host name or IP address is required.", nameof(host));
            if (port < 1 || port > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(port));
            cancellationToken.ThrowIfCancellationRequested();

            var client = IPAddress.TryParse(host, out var address) ? new TcpClient(address.AddressFamily) : new TcpClient();
            try
            {
                using (cancellationToken.Register(client.Dispose))
                {
                    try
                    {
                        await client.ConnectAsync(host, port).ConfigureAwait(false);
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                return new ContainerTcpPeer(client);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        // The sender transfers a read-only packet reference. Multiple peers can share the same packet.
        internal bool TrySend(byte[] packet)
        {
            if (packet == null)
                throw new ArgumentNullException(nameof(packet));
            if (packet.Length == 0 || packet.Length > MaximumFrameBytes)
                throw new ArgumentOutOfRangeException(nameof(packet));

            lock (gate)
            {
                if (closed || outgoingCount == MaximumQueuedFrames || packet.Length > MaximumFrameBytes - outgoingBytes)
                    return false;

                outgoing.Enqueue(packet);
                outgoingBytes += packet.Length;
                outgoingCount++;
                outboundReady.Release();
                return true;
            }
        }

        internal bool TryReceive(out byte[] packet)
        {
            lock (gate)
            {
                if (incoming.Count == 0)
                {
                    packet = null;
                    return false;
                }

                packet = incoming.Dequeue();
                incomingBytes -= packet.Length;
                SignalInboundSpace();
                return true;
            }
        }

        public void Dispose() => Close(null, discardIncoming: true);

        private async Task RunAsync()
        {
            try
            {
                await Task.WhenAll(ReadAsync(), WriteAsync()).ConfigureAwait(false);
            }
            finally
            {
                outboundReady.Dispose();
                inboundSpace.Dispose();
            }
        }

        private async Task ReadAsync()
        {
            try
            {
                var header = new byte[sizeof(int)];
                while (await ReadExactlyAsync(header, allowClose: true).ConfigureAwait(false))
                {
                    var size = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (size <= 0 || size > MaximumFrameBytes)
                        throw new InvalidDataException("Invalid DragonData TCP frame size.");
                    if (!await WaitForInboundSpaceAsync(size).ConfigureAwait(false))
                        return;

                    var packet = new byte[size];
                    await ReadExactlyAsync(packet, allowClose: false).ConfigureAwait(false);
                    lock (gate)
                    {
                        if (closed)
                            return;
                        incoming.Enqueue(packet);
                        incomingBytes += size;
                    }
                }
            }
            catch (Exception exception)
            {
                Close(exception);
            }
            finally
            {
                Close(null);
            }
        }

        private async Task<bool> WaitForInboundSpaceAsync(int size)
        {
            while (true)
            {
                lock (gate)
                {
                    if (closed)
                        return false;
                    if (incoming.Count < MaximumQueuedFrames && size <= MaximumFrameBytes - incomingBytes)
                        return true;
                    waitingForInboundSpace = true;
                }
                await inboundSpace.WaitAsync().ConfigureAwait(false);
            }
        }

        private async Task<bool> ReadExactlyAsync(byte[] buffer, bool allowClose)
        {
            var offset = 0;
            while (offset != buffer.Length)
            {
                var read = await stream.ReadAsync(buffer, offset, buffer.Length - offset).ConfigureAwait(false);
                if (read == 0)
                {
                    if (allowClose && offset == 0)
                        return false;
                    throw new EndOfStreamException("The DragonData TCP frame ended early.");
                }
                offset += read;
            }
            return true;
        }

        private async Task WriteAsync()
        {
            try
            {
                var header = new byte[sizeof(int)];
                while (true)
                {
                    await outboundReady.WaitAsync().ConfigureAwait(false);
                    byte[] packet;
                    lock (gate)
                    {
                        if (closed)
                            return;
                        packet = outgoing.Dequeue();
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(header, packet.Length);
                    await stream.WriteAsync(header, 0, header.Length).ConfigureAwait(false);
                    await stream.WriteAsync(packet, 0, packet.Length).ConfigureAwait(false);

                    lock (gate)
                    {
                        if (closed)
                            return;
                        outgoingCount--;
                        outgoingBytes -= packet.Length;
                    }
                }
            }
            catch (Exception exception)
            {
                Close(exception);
            }
        }

        private void Close(Exception reason, bool discardIncoming = false)
        {
            lock (gate)
            {
                if (discardIncoming)
                {
                    incoming.Clear();
                    incomingBytes = 0;
                }
                if (closed)
                    return;

                closed = true;
                error = reason;
                outgoing.Clear();
                outgoingBytes = 0;
                outgoingCount = 0;
                outboundReady.Release();
                SignalInboundSpace();
            }
            client.Dispose();
        }

        private void SignalInboundSpace()
        {
            if (!waitingForInboundSpace)
                return;
            waitingForInboundSpace = false;
            inboundSpace.Release();
        }
    }

    internal sealed class ContainerTcpListener : IDisposable
    {
        private const int MaximumPendingAccepts = 16;

        private readonly TcpListener listener;
        private readonly object gate = new object();
        private readonly Queue<TcpClient> accepted = new Queue<TcpClient>();
        private bool closed;
        private Exception error;

        internal ContainerTcpListener(IPAddress address, int port)
        {
            listener = new TcpListener(address, port);
            listener.Start(MaximumPendingAccepts);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        internal int Port { get; }

        internal Exception Error
        {
            get { lock (gate) return error; }
        }

        internal bool TryAccept(out ContainerTcpPeer peer)
        {
            TcpClient socket;
            lock (gate)
            {
                if (accepted.Count == 0)
                {
                    peer = null;
                    return false;
                }
                socket = accepted.Dequeue();
            }

            try
            {
                peer = new ContainerTcpPeer(socket);
                return true;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public void Dispose() => Close(null);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var socket = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    lock (gate)
                    {
                        if (!closed && accepted.Count < MaximumPendingAccepts)
                        {
                            accepted.Enqueue(socket);
                            continue;
                        }
                    }
                    socket.Dispose();
                }
            }
            catch (Exception exception)
            {
                Close(exception);
            }
        }

        private void Close(Exception reason)
        {
            lock (gate)
            {
                if (closed)
                    return;
                closed = true;
                error = reason;
                while (accepted.Count != 0)
                    accepted.Dequeue().Dispose();
            }
            listener.Stop();
        }
    }
}
