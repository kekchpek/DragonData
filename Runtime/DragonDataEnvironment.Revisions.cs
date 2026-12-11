using System;

namespace Kekchpek.DragonData
{
    public sealed partial class DragonDataEnvironment
    {
        /// <summary>Returns the current revision of a named container, or zero when it has not been created.</summary>
        /// <remarks>Use the environment thread. A successful write advances the revision. Use revisions to detect changes, not to count transactions.</remarks>
        public ulong GetContainerRevision(string containerName)
        {
            if (containerName == NoSaveContainerName)
                throw new ArgumentException("Container revisions require a named container.", nameof(containerName));
            if (containerName != null && containers.TryGetValue(containerName, out var container))
                return container.Revision;

            SaveStorage.ValidateName(containerName, nameof(containerName));
            return 0;
        }
    }
}
