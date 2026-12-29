using System;
using System.Buffers;
using System.IO;
using System.Text;

namespace Kekchpek.DragonData
{
    internal static class StringListEncoding
    {
        internal const int MaximumEncodedBytes = 1024 * 1024;
        private const int StackBufferBytes = 256;
        private const int StringOverheadBytes = 32;
        private static readonly UTF8Encoding Encoding = new UTF8Encoding(false, true);

        internal static void Validate(string value) => GetEncodedLength(value);

        internal static int GetDecodedSize(string value)
            => value == null ? 0 : GetDecodedSize(value.Length);

        internal static void Write(BinaryWriter writer, string value)
        {
            var length = GetEncodedLength(value);
            writer.Write(length);
            if (length <= 0)
                return;

            byte[] rented = null;
            Span<byte> bytes = length <= StackBufferBytes
                ? stackalloc byte[length]
                : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);
            try
            {
                Encoding.GetBytes(value.AsSpan(), bytes);
                writer.Write(bytes);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        internal static string Read(BinaryReader reader)
        {
            var remainingBytes = int.MaxValue;
            return Read(reader, ref remainingBytes);
        }

        internal static string Read(BinaryReader reader, ref int remainingDecodedBytes)
        {
            var length = reader.ReadInt32();
            if (length == -1)
                return null;
            if (length < 0 || length > MaximumEncodedBytes)
                throw new InvalidDataException("Invalid DragonData string list element length.");
            if (length == 0)
            {
                ChargeDecodedSize(0, ref remainingDecodedBytes);
                return string.Empty;
            }

            var stream = reader.BaseStream;
            if (stream.CanSeek && length > stream.Length - stream.Position)
                throw new EndOfStreamException("Incomplete DragonData string list element.");

            byte[] rented = null;
            Span<byte> bytes = length <= StackBufferBytes
                ? stackalloc byte[length]
                : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);
            try
            {
                var unread = bytes;
                while (!unread.IsEmpty)
                {
                    var read = stream.Read(unread);
                    if (read == 0)
                        throw new EndOfStreamException("Incomplete DragonData string list element.");
                    unread = unread.Slice(read);
                }

                ChargeDecodedSize(Encoding.GetCharCount(bytes), ref remainingDecodedBytes);
                return Encoding.GetString(bytes);
            }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException("Invalid UTF-8 in a DragonData string list element.", error);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static int GetEncodedLength(string value)
        {
            if (value == null)
                return -1;
            if (value.Length <= MaximumEncodedBytes)
            {
                var length = Encoding.GetByteCount(value);
                if (length <= MaximumEncodedBytes)
                    return length;
            }
            throw new ArgumentOutOfRangeException(nameof(value), "A string list element may use at most 1 MiB of UTF-8 data.");
        }

        private static int GetDecodedSize(int chars) => checked(StringOverheadBytes + chars * sizeof(char));

        private static void ChargeDecodedSize(int chars, ref int remainingBytes)
        {
            var size = GetDecodedSize(chars);
            if (size > remainingBytes)
                throw new InvalidDataException("Decoded DragonData string list elements exceed the configured limit.");
            remainingBytes -= size;
        }
    }
}
