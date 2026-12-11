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
        private readonly double predictionTimeout;
        private readonly int maxPendingPredictions;
        private readonly int maxPendingPayloadBytes;
        private readonly List<PendingPrediction> pending = new List<PendingPrediction>();
        private Dictionary<ushort, object> confirmed;
        private Dictionary<ushort, object> visible;
        private ulong submittedThrough;
        private ulong requiredRevision;
        private ulong requiredProcessedThrough;
        private long pendingPayloadBytes;
        private double lastTime = double.NegativeInfinity;
        private double lastRequestTime = double.NegativeInfinity;
        private bool updating;

        public ReplicationClient(ReplicationScope scope, TimeSpan? predictionTimeout = null,
            int maxPendingPredictions = 256, int maxPendingPayloadBytes = ReplicationScope.MaximumPayloadBytes)
        {
            this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
            this.predictionTimeout = (predictionTimeout ?? TimeSpan.FromSeconds(5)).TotalSeconds;
            if (this.predictionTimeout <= 0)
                throw new ArgumentOutOfRangeException(nameof(predictionTimeout));
            if (maxPendingPredictions <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxPendingPredictions));
            if (maxPendingPayloadBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxPendingPayloadBytes));
            this.maxPendingPredictions = maxPendingPredictions;
            this.maxPendingPayloadBytes = maxPendingPayloadBytes;
            scope.Seal();
        }

        /// <summary>The number of prediction groups still in the journal.</summary>
        public int PendingCount => pending.Count;

        /// <summary>The revision of the installed authoritative state.</summary>
        public ulong Revision { get; private set; }

        /// <summary>The last input already accounted for by the installed authoritative state.</summary>
        public ulong ProcessedThrough { get; private set; }

        /// <summary>Applies an optional local prediction and returns the input to send over the reliable ordered channel.</summary>
        /// <remarks>Supply monotonically increasing seconds. A null prediction submits just the input. Send inputs in the order returned.</remarks>
        public ReplicationInput Predict(ushort commandId, ReadOnlyMemory<byte> commandPayload, ReplicationPatch prediction,
            double nowSeconds)
        {
            BeginUpdate();
            try
            {
                if (confirmed == null)
                    throw new InvalidOperationException("Install an initial authoritative snapshot before submitting inputs.");
                if (prediction != null && !ReferenceEquals(prediction.Scope, scope))
                    throw new ArgumentException("The prediction belongs to another replication scope.", nameof(prediction));
                CheckTime(nowSeconds);

                var sequence = checked(submittedThrough + 1);
                var input = new ReplicationInput(sequence, commandId, commandPayload);
                if (prediction == null || prediction.Writes.Count == 0)
                {
                    submittedThrough = sequence;
                    return input;
                }

                var append = !CanCompact(sequence, prediction);
                var since = append ? nowSeconds : pending[pending.Count - 1].Since;
                var bytes = prediction.PayloadBytes;
                var nextPayloadBytes = pendingPayloadBytes + bytes - (append ? 0 : pending[pending.Count - 1].PayloadBytes);
                if ((append && pending.Count == maxPendingPredictions) || nextPayloadBytes > maxPendingPayloadBytes)
                    throw new InvalidOperationException("The prediction journal is full. Wait for state progress or submit without prediction.");

                prediction.Seal();
                var group = new PendingPrediction(sequence, since, prediction, bytes);
                var writes = prediction.Matches(visible) ? prediction.Writes : null;
                Publish(writes, () =>
                {
                    if (writes != null)
                        UpdateValues(visible, writes);
                    if (append)
                        pending.Add(group);
                    else
                        pending[pending.Count - 1] = group;
                    pendingPayloadBytes = nextPayloadBytes;
                    submittedThrough = sequence;
                });
                return input;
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

                var values = scope.Decode(frame.Payload, requireSnapshot: frame.IsSnapshot);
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
                });
                return true;
            }
            finally
            {
                updating = false;
            }
        }

        /// <summary>Requests a snapshot after a missing base or an overdue prediction.</summary>
        /// <remarks>Supply monotonic seconds from the same clock as <see cref="Predict"/>. Retries are spaced by the prediction timeout.</remarks>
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

        private void Publish(IReadOnlyDictionary<ushort, object> values, Action onApplied)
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
                    if (!scope.Equal(pair.Key, visible[pair.Key], pair.Value))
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
                });
            }
            catch (Exception exception) when (committed)
            {
                // A failed subscriber must not consume an input number without returning its command.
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
