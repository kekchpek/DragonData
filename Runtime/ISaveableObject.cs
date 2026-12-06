using System.IO;

namespace Kekchpek.DragonData
{
    /// <summary>Defines the binary representation of a class stored in a DragonData save.</summary>
    /// <remarks>
    /// Use a concrete class with a public parameterless constructor. A load creates a new instance and
    /// calls <see cref="Load"/> to restore its state. Keep any format version needed by the class in
    /// the data written by <see cref="Save"/>.
    /// </remarks>
    public interface ISaveableObject
    {
        /// <summary>Writes this object's data to the supplied writer.</summary>
        /// <remarks>The writer and its stream belong to DragonData. Use them only during this call and leave them open.</remarks>
        void Save(BinaryWriter writer);

        /// <summary>Restores this object's state from its saved data.</summary>
        /// <remarks>
        /// The reader's stream is limited to this object's data. Consume the entire record, seeking to
        /// its end if deliberately skipping bytes. Use the reader and stream only during this call and
        /// leave them open.
        /// </remarks>
        void Load(BinaryReader reader);
    }
}
