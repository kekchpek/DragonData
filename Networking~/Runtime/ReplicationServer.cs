using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Produces authoritative updates for one registered scope and one peer.</summary>
    /// <remarks>
    /// Use the server on the scope's environment thread. Route authority writes through this instance and send every
    /// returned frame in order on the same reliable stream.
    /// </remarks>
    public sealed class ReplicationServer
    {
        private readonly ReplicationScope scope;
        private readonly Func<ReplicationInput, ReplicationPatch> handler;
        private readonly Dictionary<ushort, object> state;
        private readonly Dictionary<ushort, object> beforeFlush = new Dictionary<ushort, object>();
        private ulong sentRevision;
        private ulong sentThrough;
        private bool busy;

        public ReplicationServer(ReplicationScope scope, Func<ReplicationInput, ReplicationPatch> handler)
        {
            this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
            this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
            scope.Seal();
            state = scope.Capture();
        }

        public ulong Revision { get; private set; }
        public ulong ProcessedThrough { get; private set; }

        /// <summary>Processes the next input. Returns false for a duplicate or a gap.</summary>
        /// <remarks>A null patch or a patch whose conditions fail still consumes the input sequence.</remarks>
        public bool Receive(ReplicationInput input)
        {
            EnsureIdle();
            if (input.Sequence <= ProcessedThrough || input.Sequence - ProcessedThrough != 1)
                return false;

            busy = true;
            try
            {
                var patch = handler(input);
                if (patch == null || !Apply(patch, input.Sequence))
                    ProcessedThrough = input.Sequence;
                return true;
            }
            finally
            {
                busy = false;
            }
        }

        /// <summary>Applies an authoritative change that originated on the server.</summary>
        /// <returns>Whether the patch's conditions held, including patches with no writes.</returns>
        public bool Commit(ReplicationPatch patch)
        {
            if (patch == null)
                throw new ArgumentNullException(nameof(patch));
            EnsureIdle();
            busy = true;
            try
            {
                return Apply(patch, ProcessedThrough);
            }
            finally
            {
                busy = false;
            }
        }

        /// <summary>Produces accumulated replacements and the input cutoff since the last frame.</summary>
        /// <returns>The next frame, or null if neither the state nor the cutoff advanced.</returns>
        public StateFrame Flush()
        {
            EnsureIdle();
            if (Revision == sentRevision && ProcessedThrough == sentThrough)
                return null;

            busy = true;
            try
            {
                var replacements = new Dictionary<ushort, object>(beforeFlush.Count);
                foreach (var previous in beforeFlush)
                {
                    var current = state[previous.Key];
                    if (!scope.Equal(previous.Key, previous.Value, current))
                        replacements.Add(previous.Key, current);
                }

                var frame = new StateFrame(sentRevision, Revision, ProcessedThrough, false, scope.Encode(replacements));
                MarkSent();
                return frame;
            }
            finally
            {
                busy = false;
            }
        }

        /// <summary>Produces a complete state frame and uses it as the base for subsequent deltas.</summary>
        public StateFrame Snapshot()
        {
            EnsureIdle();
            busy = true;
            try
            {
                var frame = new StateFrame(0, Revision, ProcessedThrough, true, scope.Encode(state));
                MarkSent();
                return frame;
            }
            finally
            {
                busy = false;
            }
        }

        /// <summary>Answers a scoped refresh request with the state and cutoff currently available.</summary>
        /// <remarks>The cutoff can be earlier than the requested input sequence.</remarks>
        public StateFrame Resync(ResyncRequest request) => Snapshot();

        private bool Apply(ReplicationPatch patch, ulong processedThrough)
        {
            if (!ReferenceEquals(patch.Scope, scope))
                throw new ArgumentException("The replication patch belongs to a different scope.", nameof(patch));
            patch.Seal();
            if (!patch.Matches(state))
                return false;

            Dictionary<ushort, object> changed = null;
            foreach (var write in patch.Writes)
            {
                if (!scope.Equal(write.Key, state[write.Key], write.Value))
                {
                    changed ??= new Dictionary<ushort, object>();
                    changed.Add(write.Key, write.Value);
                }
            }
            if (changed == null)
            {
                ProcessedThrough = processedThrough;
                return true;
            }

            var nextRevision = checked(Revision + 1);
            // Reserve the journal slots before applying the live batch.
            beforeFlush.EnsureCapacity(checked(beforeFlush.Count + changed.Count));
            var committed = false;
            try
            {
                scope.Apply(changed, () =>
                {
                    foreach (var write in changed)
                    {
                        beforeFlush.TryAdd(write.Key, state[write.Key]);
                        state[write.Key] = write.Value;
                    }
                    Revision = nextRevision;
                    ProcessedThrough = processedThrough;
                    committed = true;
                });
            }
            catch (Exception error) when (committed)
            {
                Debug.LogException(error);
            }
            return true;
        }

        private void MarkSent()
        {
            sentRevision = Revision;
            sentThrough = ProcessedThrough;
            beforeFlush.Clear();
        }

        private void EnsureIdle()
        {
            if (busy)
                throw new InvalidOperationException("The replication server cannot be entered from its own callbacks.");
        }
    }
}
