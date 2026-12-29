using System;
using System.Collections.Generic;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Collects checks and writes to apply together to registered fields.</summary>
    /// <remarks>A session freezes the patch when it accepts it. List inputs are copied when added.</remarks>
    public sealed class ReplicationPatch
    {
        private readonly Dictionary<ushort, object> writes = new Dictionary<ushort, object>();
        private Dictionary<ushort, object> expectations;
        private bool sealedPatch;

        internal ReplicationPatch(ReplicationScope scope) => Scope = scope;

        /// <summary>Stages a scalar replacement. Later writes to the same field replace earlier writes.</summary>
        public ReplicationPatch Set<T>(ushort id, T value) where T : unmanaged
        {
            EnsureOpen();
            Scope.CheckValueType<T>(id);
            writes[id] = value;
            return this;
        }

        /// <summary>Requires a scalar value in the input state before any writes are applied.</summary>
        public ReplicationPatch Expect<T>(ushort id, T value) where T : unmanaged
        {
            EnsureOpen();
            Scope.CheckValueType<T>(id);
            (expectations ??= new Dictionary<ushort, object>())[id] = value;
            return this;
        }

        /// <summary>Stages replacement of a registered list with a copy of the input.</summary>
        public ReplicationPatch SetList<T>(ushort id, ReadOnlySpan<T> items) where T : unmanaged
        {
            EnsureOpen();
            writes[id] = Scope.CopyList(id, items);
            return this;
        }

        /// <summary>Stages replacement of a registered server-owned string list.</summary>
        public ReplicationPatch SetStringList(ushort id, ReadOnlySpan<string> items)
        {
            EnsureOpen();
            writes[id] = Scope.CopyList(id, items);
            return this;
        }

        /// <summary>Requires the given list contents, in order, before any writes are applied.</summary>
        public ReplicationPatch ExpectList<T>(ushort id, ReadOnlySpan<T> items) where T : unmanaged
        {
            EnsureOpen();
            var expected = Scope.CopyList(id, items);
            (expectations ??= new Dictionary<ushort, object>())[id] = expected;
            return this;
        }

        internal ReplicationScope Scope { get; }
        internal IReadOnlyDictionary<ushort, object> Writes => writes;
        internal IEnumerable<ushort> GuardKeys => expectations == null ? Array.Empty<ushort>() : expectations.Keys;
        internal long PayloadBytes => Scope.MeasurePayload(writes) + (expectations == null ? 0 : Scope.MeasurePayload(expectations));

        internal bool IsIndependentSet
        {
            get
            {
                if (expectations != null || writes.Count != 1)
                    return false;
                foreach (var id in writes.Keys)
                    return Scope.IsScalar(id);
                return false;
            }
        }

        internal void Seal() => sealedPatch = true;

        internal bool Matches(IReadOnlyDictionary<ushort, object> candidate)
        {
            if (expectations == null)
                return true;
            foreach (var expected in expectations)
                if (!candidate.TryGetValue(expected.Key, out var value) || !Scope.Equal(expected.Key, value, expected.Value))
                    return false;
            return true;
        }

        internal bool MatchesServerState(IReadOnlyDictionary<ushort, object> state)
        {
            if (expectations == null)
                return true;
            foreach (var expected in expectations)
                if (!Scope.ServerValueEquals(expected.Key, state, expected.Value))
                    return false;
            return true;
        }

        internal bool TryApply(Dictionary<ushort, object> candidate)
        {
            if (!Matches(candidate))
                return false;
            foreach (var write in writes)
                candidate[write.Key] = write.Value;
            return true;
        }

        private void EnsureOpen()
        {
            if (sealedPatch)
                throw new InvalidOperationException("The replication patch has already been submitted.");
        }
    }
}
