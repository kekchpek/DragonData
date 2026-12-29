using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Produces authoritative updates for one registered scope and one peer.</summary>
    /// <remarks>
    /// Use the server on the scope's environment thread and send every returned frame in order on the same reliable stream.
    /// </remarks>
    public sealed class ReplicationServer
    {
        private readonly ReplicationScope scope;
        private readonly ReplicationCommandRegistry commands = new ReplicationCommandRegistry();
        private readonly Func<ReplicationInput, ReplicationPatch> fallbackHandler;
        private readonly Dictionary<ushort, object> state;
        private readonly Dictionary<ushort, object> beforeFlush = new Dictionary<ushort, object>();
        private ulong sentRevision;
        private ulong sentThrough;
        private bool busy;

        /// <summary>Creates a server with per-command handlers registered through <see cref="RegisterCommand"/>.</summary>
        public ReplicationServer(ReplicationScope scope) : this(null, scope) { }

        /// <summary>Creates a server with a fallback handler for incoming commands without a registered handler.</summary>
        public ReplicationServer(ReplicationScope scope, Func<ReplicationInput, ReplicationPatch> handler)
            : this(handler ?? throw new ArgumentNullException(nameof(handler)), scope) { }

        private ReplicationServer(Func<ReplicationInput, ReplicationPatch> fallbackHandler, ReplicationScope scope)
        {
            this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
            this.fallbackHandler = fallbackHandler;
            state = scope.CaptureServerState();
        }

        public ulong Revision { get; private set; }
        public ulong ProcessedThrough { get; private set; }

        /// <summary>Registers a handler shared by incoming commands and commands initiated by the host.</summary>
        /// <remarks>Return an authoritative patch for this scope, or null to leave its state unchanged.</remarks>
        public void RegisterCommand(ushort commandId, Func<ReadOnlyMemory<byte>, ReplicationPatch> handler)
        {
            EnsureIdle();
            commands.Register(commandId, handler);
        }

        /// <summary>Processes the next input. Returns false for a duplicate or a gap.</summary>
        /// <remarks>An unknown command with no fallback handler, a null patch or a patch whose conditions fail
        /// still consumes the input sequence.</remarks>
        public bool Receive(ReplicationInput input)
        {
            EnsureIdle();
            if (input.Sequence <= ProcessedThrough || input.Sequence - ProcessedThrough != 1)
                return false;

            ExecuteCommandCore(input.CommandId, input.Payload, input);
            return true;
        }

        /// <summary>Applies the latest values from this peer together, skipping stale or rejected entries.</summary>
        /// <returns>True when at least one field accepted a newer value.</returns>
        /// <remarks>The transport must route frames from this session's peer. Gaps are allowed.</remarks>
        public bool ReceiveLatest(LatestFrame frame)
        {
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            EnsureIdle();
            busy = true;
            var committed = false;
            try
            {
                return scope.ApplyLatest(frame, () => committed = true);
            }
            catch (Exception error) when (committed)
            {
                Debug.LogException(error);
                return true;
            }
            finally
            {
                busy = false;
            }
        }

        /// <summary>Executes a registered command initiated by the host without consuming a peer input sequence.</summary>
        /// <returns>True when the handler returns a patch and its conditions hold.</returns>
        public bool ExecuteCommand(ushort commandId, ReadOnlyMemory<byte> commandPayload)
        {
            EnsureIdle();
            return ExecuteCommandCore(commandId, commandPayload, null);
        }

        private bool ExecuteCommandCore(ushort commandId, ReadOnlyMemory<byte> commandPayload, ReplicationInput? input)
        {
            busy = true;
            try
            {
                ReplicationPatch patch;
                if (commands.TryGetHandler(commandId, out var handler))
                    patch = handler(commandPayload);
                else if (input.HasValue)
                    patch = fallbackHandler?.Invoke(input.Value);
                else
                    throw new ArgumentException($"Command {commandId} is not registered.", nameof(commandId));

                var processedThrough = input?.Sequence ?? ProcessedThrough;
                if (patch != null && Apply(patch, processedThrough))
                    return true;

                ProcessedThrough = processedThrough;
                return false;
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

        /// <summary>Produces accumulated replacements, server list operations and the input cutoff since the last frame.</summary>
        /// <returns>The next frame, or null if neither the state nor the cutoff advanced.</returns>
        public StateFrame Flush()
        {
            EnsureIdle();
            busy = true;
            try
            {
                var journal = scope.CaptureDeltas();
                if (journal == null && Revision == sentRevision && ProcessedThrough == sentThrough)
                    return null;

                var replacements = new Dictionary<ushort, object>(beforeFlush.Count);
                foreach (var previous in beforeFlush)
                {
                    var current = state[previous.Key];
                    if (!scope.Equal(previous.Key, previous.Value, current))
                        replacements.Add(previous.Key, current);
                }

                var revision = GetFrameRevision(journal != null);
                var frame = new StateFrame(sentRevision, revision, ProcessedThrough, false,
                    scope.Encode(replacements, journal: journal));
                MarkSent(revision, journal);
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
                var snapshot = scope.CaptureSnapshot(state, out var journal, out var hasListChanges);
                var revision = GetFrameRevision(hasListChanges);
                var frame = new StateFrame(0, revision, ProcessedThrough, true, scope.Encode(snapshot));
                MarkSent(revision, journal);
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
            if (!patch.MatchesServerState(state))
                return false;

            Dictionary<ushort, object> changed = null;
            var replacements = 0;
            foreach (var write in patch.Writes)
            {
                if (!scope.ServerValueEquals(write.Key, state, write.Value))
                {
                    changed ??= new Dictionary<ushort, object>();
                    changed.Add(write.Key, write.Value);
                    if (state.ContainsKey(write.Key))
                        replacements++;
                }
            }
            if (changed == null)
            {
                ProcessedThrough = processedThrough;
                return true;
            }

            var nextRevision = checked(Revision + 1);
            // Reserve the journal slots before applying the live batch.
            beforeFlush.EnsureCapacity(checked(beforeFlush.Count + replacements));
            var committed = false;
            try
            {
                scope.Apply(changed, () =>
                {
                    foreach (var write in changed)
                    {
                        if (!state.TryGetValue(write.Key, out var previous))
                            continue;
                        beforeFlush.TryAdd(write.Key, previous);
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

        private ulong GetFrameRevision(bool hasListChanges)
            => hasListChanges && Revision == sentRevision ? checked(Revision + 1) : Revision;

        private void MarkSent(ulong revision, IReadOnlyDictionary<ushort, object> journal)
        {
            scope.ConsumeDeltas(journal);
            Revision = sentRevision = revision;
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
