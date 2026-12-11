using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Installs authoritative snapshots into the shared DragonData environment.</summary>
    public sealed class DragonDataClient : IDisposable
    {
        private const int FramesPerPump = 8;
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

        private readonly DragonDataEnvironment environment;
        private readonly HashSet<string> containers;
        private readonly TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly CancellationTokenSource cancellation;
        private readonly Task<ContainerTcpPeer> connecting;
        private ContainerTcpPeer peer;
        private ulong submittedThrough;
        private bool disposed;
        private bool pumping;

        internal DragonDataClient(DragonDataEnvironment environment, string host, int port, string[] containers)
        {
            this.environment = environment;
            this.containers = ContainerProtocol.ValidateNames(environment, containers);
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("Supply a server IP address or host name.", nameof(host));
            if (port <= 0 || port > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(port));

            cancellation = new CancellationTokenSource(ConnectTimeout);
            connecting = ContainerTcpPeer.ConnectAsync(host, port, cancellation.Token);
        }

        /// <summary>Completes once the first authoritative snapshot has been applied.</summary>
        public Task Ready => ready.Task;

        public bool IsConnected => !disposed && ready.Task.Status == TaskStatus.RanToCompletion;
        public Exception Error { get; private set; }
        public ulong ProcessedThrough { get; private set; }

        /// <summary>Queues a game command without modifying local data.</summary>
        public bool TrySendCommand(ushort commandId, ReadOnlyMemory<byte> payload, out ulong sequence)
        {
            sequence = 0;
            if (!IsConnected)
                return false;
            var next = checked(submittedThrough + 1);
            if (!peer.TrySend(ContainerProtocol.Command(new ReplicationInput(next, commandId, payload))))
                return false;
            submittedThrough = sequence = next;
            return true;
        }

        /// <summary>Applies queued snapshots on the environment thread. In play mode DragonDataNetwork calls this automatically.</summary>
        public void Pump()
        {
            if (disposed || pumping || environment.HasActiveBatch)
                return;
            pumping = true;
            try
            {
                if (!ready.Task.IsCompleted && clock.Elapsed >= ConnectTimeout)
                    throw new TimeoutException("Timed out waiting for the first DragonData snapshot.");
                if (peer == null)
                {
                    if (!connecting.IsCompleted)
                        return;
                    peer = connecting.GetAwaiter().GetResult();
                    if (!peer.TrySend(ContainerProtocol.Subscribe(containers)))
                        throw new IOException("Could not send the DragonData subscription.");
                }

                var count = 0;
                while (count < FramesPerPump && peer.TryReceive(out var packet))
                {
                    count++;
                    Apply(packet);
                    if (disposed || environment.HasActiveBatch)
                        return;
                }
                if (count < FramesPerPump && peer.IsClosed)
                    throw new IOException("The DragonData server closed the connection.", peer.Error);
            }
            catch (Exception error)
            {
                Error = error;
                ready.TrySetException(error);
                Dispose();
            }
            finally
            {
                pumping = false;
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            cancellation.Cancel();
            cancellation.Dispose();
            if (peer != null)
                peer.Dispose();
            else
                _ = connecting.ContinueWith(CloseUnclaimedPeer, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            ready.TrySetCanceled();
            DragonDataNetwork.Release(this);
        }

        private void Apply(byte[] packet)
        {
            if (ContainerProtocol.ReadKind(packet) == ContainerProtocol.Kind.Rejected)
                throw new IOException("The server rejected the selected DragonData containers or could not send their state.");
            var snapshots = ContainerProtocol.ReadState(packet, containers, !ready.Task.IsCompleted, out var processedThrough);
            if (processedThrough < ProcessedThrough || processedThrough > submittedThrough)
                throw new InvalidDataException("Invalid command progress in a server snapshot.");

            var applied = false;
            try
            {
                environment.ApplyContainerSnapshots(snapshots, () =>
                {
                    ProcessedThrough = processedThrough;
                    applied = true;
                });
            }
            catch (Exception error) when (applied)
            {
                UnityEngine.Debug.LogException(error);
            }
            ready.TrySetResult(true);
        }

        private static void CloseUnclaimedPeer(Task<ContainerTcpPeer> task)
        {
            if (task.Status == TaskStatus.RanToCompletion)
                task.Result.Dispose();
            else
                _ = task.Exception;
        }
    }
}
