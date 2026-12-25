using System;
using System.Collections.Generic;

namespace Kekchpek.DragonData.Networking
{
    internal sealed class ReplicationCommandRegistry
    {
        private Dictionary<ushort, Func<ReadOnlyMemory<byte>, ReplicationPatch>> handlers;

        internal void Register(ushort commandId, Func<ReadOnlyMemory<byte>, ReplicationPatch> handler)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            handlers ??= new Dictionary<ushort, Func<ReadOnlyMemory<byte>, ReplicationPatch>>();
            if (!handlers.TryAdd(commandId, handler))
                throw new ArgumentException($"Command {commandId} is already registered.", nameof(commandId));
        }

        internal bool TryGetHandler(ushort commandId, out Func<ReadOnlyMemory<byte>, ReplicationPatch> handler)
        {
            if (handlers != null)
                return handlers.TryGetValue(commandId, out handler);

            handler = null;
            return false;
        }
    }
}
