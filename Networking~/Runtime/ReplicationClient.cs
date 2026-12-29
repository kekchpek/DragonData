using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Keeps the visible scope in sync with authoritative frames and local predictions.</summary>
    /// <remarks>Use on the scope's environment thread. A session receives one ordered stream of authoritative frames.</remarks>
    public sealed class ReplicationClient
    {
        private readonly ReplicationScope scope;
        private readonly Func<ReplicationInput, bool> trySendCommand;
        private readonly ReplicationCommandRegistry commands = new ReplicationCommandRegistry();
        private readonly double predictionTimeout;
        private readonly double latestRefreshInterval;
        private readonly int maxPendingPredictions;
        private readonly int maxPendingPayloadBytes;
        private readonly List<PendingPrediction> pending = new List<PendingPrediction>();
        private Dictionary<ushort, object> confirmed;
        private Dictionary<ushort, object> visible;
        private ReplicationInput? unsentCommand;
        private ulong submittedThrough;
        private ulong requiredRevision;
        private ulong requiredProcessedThrough;
        private ulong latestSequence;
        private long pendingPayloadBytes;
        private double lastTime = double.NegativeInfinity;
        private double lastRequestTime = double.NegativeInfinity;
        private double lastLatestRefresh = double.NegativeInfinity;
        private bool updating;

        /// <summary>Creates a client with the default latest-value refresh interval.</summary>
        public ReplicationClient(ReplicationScope scope, Func<ReplicationInput, bool> trySendCommand,
            TimeSpan? predictionTimeout, int maxPendingPredictions, int maxPendingPayloadBytes)
            : this(scope, trySendCommand, predictionTimeout, maxPendingPredictions, maxPendingPayloadBytes, null) { }

        /// <summary>Creates a client which hands off commands to an ordered, reliable transport.</summary>
        /// <param name="scope">The scope for this session.</param>
        /// <param name="trySendCommand">Enqueues a command for delivery. Return false when the transport cannot accept it yet.
        /// The callback must not reenter this client.</param>
        /// <param name="predictionTimeout">The age after which a pending prediction requests a snapshot.</param>
        /// <param name="maxPendingPredictions">The maximum number of groups in the prediction journal.</param>
        /// <param name="maxPendingPayloadBytes">The maximum number of value bytes in the prediction journal.</param>
        /// <param name="latestRefreshInterval">How often to include unchanged latest values to recover from packet loss.
        /// Defaults to 250 milliseconds.</param>
        public ReplicationClient(ReplicationScope scope, Func<ReplicationInput, bool> trySendCommand,
            TimeSpan? predictionTimeout = null,
            int maxPendingPredictions = 256, int maxPendingPayloadBytes = ReplicationScope.MaximumPayloadBytes,
            TimeSpan? latestRefreshInterval = null)
        {
            this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
            this.trySendCommand = trySendCommand ?? throw new ArgumentNullException(nameof(trySendCommand));
            this.predictionTimeout = (predictionTimeout ?? TimeSpan.FromSeconds(5)).TotalSeconds;
            if (this.predictionTimeout <= 0)
                throw new ArgumentOutOfRangeException(nameof(predictionTimeout));
            this.latestRefreshInterval = (latestRefreshInterval ?? TimeSpan.FromMilliseconds(250)).TotalSeconds;
            if (this.latestRefreshInterval <= 0)
                throw new ArgumentOutOfRangeException(nameof(latestRefreshInterval));
            if (maxPendingPredictions <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxPendingPredictions));
            if (maxPendingPayloadBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxPendingPayloadBytes));
            this.maxPendingPredictions = maxPendingPredictions;
            this.maxPendingPayloadBytes = maxPendingPayloadBytes;
            scope.SealClient();
        }

        /// <summary>The number of prediction groups still in the journal.</summary>
        public int PendingCount => pending.Count;

        /// <summary>The revision of the installed authoritative state.</summary>
        public ulong Revision { get; private set; }

        /// <summary>The last input already accounted for by the installed authoritative state.</summary>
        public ulong ProcessedThrough { get; private set; }

        /// <summary>Registers a local command handler for this client.</summary>
        /// <remarks>Return a patch for this client's scope, or null to submit just the input. Use a patch for changes to scope fields.</remarks>
        public void RegisterCommand(ushort commandId, Func<ReadOnlyMemory<byte>, ReplicationPatch> handler)
        {
            if (updating)
                throw new InvalidOperationException("The replication client is already updating.");
            commands.Register(commandId, handler);
        }

        /// <summary>Executes a registered command locally and hands off its input to the transport.</summary>
        /// <returns>The sequence of the queued command.</returns>
        /// <remarks>Supply monotonic seconds. If the transport declines the command or throws while accepting it,
        /// the client retains it for <see cref="TryFlushCommand"/>. A later command first retries that handoff
        /// and throws if the transport continues to decline it.</remarks>
        public ulong ExecuteCommand(ushort commandId, ReadOnlyMemory<byte> commandPayload, double nowSeconds)
        {
            BeginUpdate();
            try
            {
                EnsureSnapshotInstalled();
                if (!commands.TryGetHandler(commandId, out var handler))
                    throw new ArgumentException($"Command {commandId} is not registered.", nameof(commandId));
                CheckTime(nowSeconds);

                var input = PrepareInput(commandId, commandPayload);
                var patch = handler(input.Payload);
                if (patch != null)
                    ApplyLocalPatch(patch, input.Sequence, nowSeconds);

                return SubmitInput(input);
            }
            finally
            {
                updating = false;
            }
        }

        /// <summary>Submits a command for execution on the server after the initial snapshot is installed.</summary>
        /// <returns>The sequence of the queued command.</returns>
        /// <remarks>Only the server needs a handler. If the transport declines the command or throws while accepting it,
        /// the client retains it for <see cref="TryFlushCommand"/> or the next command's handoff retry.</remarks>
        public ulong ExecuteRemoteCommand(ushort commandId, ReadOnlyMemory<byte> commandPayload)
        {
            BeginUpdate();
            try
            {
                EnsureSnapshotInstalled();
                return SubmitInput(PrepareInput(commandId, commandPayload));
            }
            finally
            {
                updating = false;
            }
        }

        /// <summary>Retries handing off a queued command without running its handler again.</summary>
        /// <returns>True when there is no command waiting for transport capacity.</returns>
        public bool TryFlushCommand()
        {
            BeginUpdate();
            try
            {
                return TrySendUnsentCommand();
            }
            finally
            {
                updating = false;
            }
        }

        /// <summary>Captures changed latest values and periodically refreshes all of them.</summary>
        /// <returns>A frame to deliver independently of commands, or null when no values are due.</returns>
        /// <remarks>Use the same monotonic clock as <see cref="ExecuteCommand"/>. The application delivers the returned frame.</remarks>
        public LatestFrame FlushLatest(double nowSeconds)
        {
            BeginUpdate();
            try
            {
                CheckTime(nowSeconds);
                var refresh = nowSeconds - lastLatestRefresh >= latestRefreshInterval;
                var frame = scope.CaptureLatest(checked(latestSequence + 1), refresh);
                if (frame == null)
                    return null;

                latestSequence = frame.Sequence;
                if (refresh)
                    lastLatestRefresh = nowSeconds;
                return frame;
            }
            finally
            {
                updating = false;
            }
        }

        /// <summary>Installs a complete authoritative frame and publishes the reconciled scope in one batch.</summary>
        /// <returns>True when the frame was installed. Returns false for stale frames or deltas with a missing base.</returns>
        public bool Apply(StateFrame frame)
        {
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            BeginUpdate();
            try
            {
                if (confirmed != null && (frame.Revision < Revision || frame.ProcessedThrough < ProcessedThrough))
                    return false;
                if (confirmed != null && frame.ProcessedThrough > submittedThrough)
                    throw new InvalidDataException("A state frame accounts for an input that was never submitted.");
                if (!frame.IsSnapshot)
                {
                    if (frame.BaseRevision > frame.Revision)
                        throw new InvalidDataException("A state frame precedes its base revision.");
                    if (confirmed != null && frame.Revision == Revision && frame.ProcessedThrough == ProcessedThrough)
                        return false;
                    if (confirmed == null || frame.BaseRevision != Revision)
                    {
                        requiredRevision = Math.Max(requiredRevision, frame.Revision);
                        requiredProcessedThrough = Math.Max(requiredProcessedThrough, frame.ProcessedThrough);
                        return false;
                    }
                }

                var listOperations = !frame.IsSnapshot && scope.HasAuthoritativeLists ? new Dictionary<ushort, object>() : null;
                var values = scope.Decode(frame.Payload, requireSnapshot: frame.IsSnapshot, baseline: confirmed,
                    listOperations: listOperations);
                if (!frame.IsSnapshot && frame.Revision == Revision && values.Count != 0)
                    throw new InvalidDataException("A frame at the current revision cannot contain state changes.");

                var retired = 0;
                while (retired < pending.Count && pending[retired].Sequence <= frame.ProcessedThrough)
                    retired++;
                var next = Reconcile(values, frame.IsSnapshot, retired);
                Publish(next, () =>
                {
                    if (frame.IsSnapshot)
                    {
                        confirmed = values;
                        visible = next;
                    }
                    else
                    {
                        UpdateValues(confirmed, values);
                        UpdateValues(visible, next);
                    }
                    if (retired != 0)
                    {
                        for (var index = 0; index < retired; index++)
                            pendingPayloadBytes -= pending[index].PayloadBytes;
                        pending.RemoveRange(0, retired);
                    }
                    submittedThrough = Math.Max(submittedThrough, frame.ProcessedThrough);
                    Revision = frame.Revision;
                    ProcessedThrough = frame.ProcessedThrough;
                    if (unsentCommand.HasValue && unsentCommand.Value.Sequence <= ProcessedThrough)
                        unsentCommand = null;
                }, listOperations);
                return true;
            }
            finally
            {
                updating = false;
            }
        }

        /// <summary>Requests a snapshot after a missing base or an overdue prediction.</summary>
        /// <remarks>Supply monotonic seconds from the same clock as <see cref="ExecuteCommand"/>. Retries are spaced by the prediction timeout.</remarks>
        public bool TryRequestResync(double nowSeconds, out ResyncRequest request)
        {
            if (updating)
                throw new InvalidOperationException("The replication client is already updating.");
            CheckTime(nowSeconds);
            request = default;
            var needsSnapshot = confirmed == null || Revision < requiredRevision || ProcessedThrough < requiredProcessedThrough;
            var expired = pending.Count != 0 && nowSeconds - pending[0].Since >= predictionTimeout;
            if ((!needsSnapshot && !expired) || nowSeconds - lastRequestTime < predictionTimeout)
                return false;

            lastRequestTime = nowSeconds;
            request = new ResyncRequest(Revision, submittedThrough);
            return true;
        }

        private void ApplyLocalPatch(ReplicationPatch patch, ulong sequence, double nowSeconds)
        {
            if (!ReferenceEquals(patch.Scope, scope))
                throw new InvalidOperationException("The command handler returned a patch for a different replication scope.");
            if (patch.Writes.Count == 0 || scope.RejectPrediction(patch))
                return;

            var append = !CanCompact(sequence, patch);
            var since = append ? nowSeconds : pending[pending.Count - 1].Since;
            var bytes = patch.PayloadBytes;
            var nextPayloadBytes = pendingPayloadBytes + bytes - (append ? 0 : pending[pending.Count - 1].PayloadBytes);
            if ((append && pending.Count == maxPendingPredictions) || nextPayloadBytes > maxPendingPayloadBytes)
                throw new InvalidOperationException("The prediction journal is full. Wait for state progress before executing this command.");

            patch.Seal();
            var group = new PendingPrediction(sequence, since, patch, bytes);
            var writes = patch.Matches(visible) ? patch.Writes : null;
            Publish(writes, () =>
            {
                if (writes != null)
                    UpdateValues(visible, writes);
                if (append)
                    pending.Add(group);
                else
                    pending[pending.Count - 1] = group;
                pendingPayloadBytes = nextPayloadBytes;
            });
        }

        private void EnsureSnapshotInstalled()
        {
            if (confirmed == null)
                throw new InvalidOperationException("Install an initial authoritative snapshot before executing commands.");
        }

        private ReplicationInput PrepareInput(ushort commandId, ReadOnlyMemory<byte> commandPayload)
        {
            if (!TrySendUnsentCommand())
                throw new InvalidOperationException("The previous command is still waiting for the transport.");
            return new ReplicationInput(checked(submittedThrough + 1), commandId, commandPayload);
        }

        private ulong SubmitInput(ReplicationInput input)
        {
            submittedThrough = input.Sequence;
            unsentCommand = input;
            TrySendUnsentCommand();
            return input.Sequence;
        }

        private bool TrySendUnsentCommand()
        {
            if (!unsentCommand.HasValue)
                return true;
            if (!trySendCommand(unsentCommand.Value))
                return false;

            unsentCommand = null;
            return true;
        }

        private Dictionary<ushort, object> Reconcile(Dictionary<ushort, object> values, bool snapshot, int retired)
        {
            var next = new Dictionary<ushort, object>(values);
            for (var index = 0; index < pending.Count; index++)
            {
                var patch = pending[index].Patch;
                if (!snapshot)
                {
                    foreach (var key in patch.Writes.Keys)
                        Seed(next, key);
                }
                if (index < retired)
                    continue;

                if (!snapshot)
                {
                    foreach (var key in patch.GuardKeys)
                        Seed(next, key);
                }
                patch.TryApply(next);
            }
            return next;
        }

        private void Seed(Dictionary<ushort, object> values, ushort id)
        {
            if (!values.ContainsKey(id))
                values.Add(id, confirmed[id]);
        }

        private void Publish(IReadOnlyDictionary<ushort, object> values, Action onApplied,
            IReadOnlyDictionary<ushort, object> listOperations = null)
        {
            if (values == null)
            {
                onApplied();
                return;
            }

            IReadOnlyDictionary<ushort, object> changed = values;
            if (visible != null)
            {
                Dictionary<ushort, object> diff = null;
                foreach (var pair in values)
                    if (listOperations?.ContainsKey(pair.Key) == true || !scope.Equal(pair.Key, visible[pair.Key], pair.Value))
                    {
                        diff ??= new Dictionary<ushort, object>();
                        diff.Add(pair.Key, pair.Value);
                    }
                changed = diff;
            }
            if (changed == null || changed.Count == 0)
            {
                onApplied();
                return;
            }

            var committed = false;
            try
            {
                scope.Apply(changed, () =>
                {
                    onApplied();
                    committed = true;
                }, listOperations);
            }
            catch (Exception exception) when (committed)
            {
                // A failed subscriber must not prevent a committed command from reaching the transport.
                Debug.LogException(exception);
            }
        }

        private bool CanCompact(ulong sequence, ReplicationPatch prediction)
        {
            if (!prediction.IsIndependentSet || pending.Count == 0)
                return false;
            var tail = pending[pending.Count - 1];
            if (tail.Sequence != sequence - 1 || !tail.Patch.IsIndependentSet)
                return false;
            foreach (var id in prediction.Writes.Keys)
                return tail.Patch.Writes.ContainsKey(id);
            return false;
        }

        private void BeginUpdate()
        {
            if (updating)
                throw new InvalidOperationException("The replication client is already updating.");
            updating = true;
        }

        private void CheckTime(double nowSeconds)
        {
            if (double.IsNaN(nowSeconds) || double.IsInfinity(nowSeconds) || nowSeconds < lastTime)
                throw new ArgumentOutOfRangeException(nameof(nowSeconds), "Supply a finite, monotonic timestamp.");
            lastTime = nowSeconds;
        }

        private static void UpdateValues(Dictionary<ushort, object> target, IReadOnlyDictionary<ushort, object> writes)
        {
            foreach (var pair in writes)
                target[pair.Key] = pair.Value;
        }

        private readonly struct PendingPrediction
        {
            internal readonly ulong Sequence;
            internal readonly double Since;
            internal readonly ReplicationPatch Patch;
            internal readonly long PayloadBytes;

            internal PendingPrediction(ulong sequence, double since, ReplicationPatch patch, long payloadBytes)
            {
                Sequence = sequence;
                Since = since;
                Patch = patch;
                PayloadBytes = payloadBytes;
            }
        }
    }
}
