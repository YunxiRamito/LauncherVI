using System.Buffers.Binary;
using System.Numerics;

namespace LauncherVI.Updates;

internal static class DeltaEncoder
{
    // Sample one window per 16 bytes in the old file. Scanning the new file
    // byte by byte recovers matches after insertions or changes in alignment.
    // One candidate per bucket bounds memory and work even for repetitive data.
    internal static byte[]? TryEncode(byte[] source, byte[] target)
    {
        const int minimum = 16;
        if (source.Length < minimum || target.Length < 256) return null;
        int bits = Math.Clamp(BitOperations.Log2((uint)source.Length) - 2, 8, 21);
        var slots = new int[1 << bits];
        for (int i = 0; i <= source.Length - minimum; i += minimum)
            slots[Bucket(source, i)] = i;

        using var result = new MemoryStream();
        using var writer = new BinaryWriter(result);
        int pending = 0;
        int commands = 0;
        for (int pos = 0; pos <= target.Length - minimum;)
        {
            int offset = slots[Bucket(target, pos)];
            if (!target.AsSpan(pos, minimum).SequenceEqual(source.AsSpan(offset, minimum)))
            {
                pos++;
                continue;
            }
            // Include any unaligned bytes immediately preceding the sampled window.
            while (pos > pending && offset > 0 && target[pos - 1] == source[offset - 1])
            {
                pos--;
                offset--;
            }
            WriteLiteral(pos);
            int count = minimum;
            while (pos + count < target.Length && offset + count < source.Length &&
                   target[pos + count] == source[offset + count]) count++;
            writer.Write(-count);
            writer.Write(offset);
            if (++commands >= 1_000_000) return null;
            pos += count;
            pending = pos;
        }
        WriteLiteral(target.Length);
        return result.Length + 36 < target.Length ? result.ToArray() : null;

        int Bucket(byte[] data, int start)
        {
            ulong sample = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(start));
            return (int)(unchecked(sample * 0x9e3779b97f4a7c15UL) >> (64 - bits));
        }

        void WriteLiteral(int end)
        {
            if (pending == end) return;
            commands++;
            writer.Write(end - pending);
            writer.Write(target, pending, end - pending);
        }
    }
}
