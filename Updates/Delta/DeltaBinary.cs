namespace LauncherVI.Updates;

internal static class DeltaBinary
{
    // Positive lengths introduce literal bytes. Negative lengths copy a range
    // at the specified offset in the verified base, never in the output itself.
    internal static byte[] Apply(BinaryReader reader, byte[] source, int length, CancellationToken ct)
    {
        byte[] target = new byte[length];
        int position = 0;
        int commands = 0;
        while (position < target.Length)
        {
            ct.ThrowIfCancellationRequested();
            int count = reader.ReadInt32();
            int remaining = target.Length - position;
            if (count == 0 || count > remaining || count < -remaining || ++commands > 1_000_000)
                throw new InvalidDataException("Invalid binary delta length.");
            if (count > 0)
                reader.BaseStream.ReadExactly(target.AsSpan(position, count));
            else
            {
                count = -count;
                int offset = reader.ReadInt32();
                if (offset < 0 || offset > source.Length - count)
                    throw new InvalidDataException("Invalid binary delta offset.");
                source.AsSpan(offset, count).CopyTo(target.AsSpan(position));
            }
            position += count;
        }
        return target;
    }
}
