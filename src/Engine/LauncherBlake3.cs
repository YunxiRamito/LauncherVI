using System.Buffers.Binary;

namespace LauncherVI.Engine;

/// <summary>
/// BLAKE3（hash 模式，单线程）的托管实现。
/// <para>
/// 只有一处用途：Darner 用它给可执行文件算"这个 exe 已经预热过"的标记名
/// （<c>%DARNER_HOME%\warmed\&lt;blake3(exe)[:16]&gt;</c>）。我们自己在编译着色器阶段已经把
/// 着色器/管线做完，替它写好这个标记，端口启动时就不会再跑一遍自己的预编译、也不再弹
/// <c>DarnerPreload</c> 窗口。
/// </para>
/// 校验向量（官方）：空串 → af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262，
/// "abc" → 6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85。
/// </summary>
internal static class LauncherBlake3
{
    private static readonly uint[] Ivy =
    [
        0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
    ];

    private static readonly int[] MessagePermutation = [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];

    private const int BlockLength = 64;
    private const int ChunkLength = 1024;
    private const uint FlagChunkStart = 1 << 0;
    private const uint FlagChunkEnd = 1 << 1;
    private const uint FlagParent = 1 << 2;
    private const uint FlagRoot = 1 << 3;

    /// <summary>整个文件的 BLAKE3 摘要（32 字节）。流式读取，避免大文件进入 LOH。</summary>
    internal static byte[] HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        Span<byte> chunk = stackalloc byte[ChunkLength];
        Span<byte> next = stackalloc byte[ChunkLength];
        var stack = new List<uint[]>();
        ulong chunkIndex = 0;

        int filled = ReadFullChunk(stream, chunk);
        while (filled == ChunkLength)
        {
            int nextFilled = ReadFullChunk(stream, next);
            if (nextFilled == 0)
            {
                // 当前块就是最后一块，跳出后按根节点输出。
                break;
            }

            uint[] cv = ChunkChainingValue(chunk, chunkIndex, out _);
            ulong completed = chunkIndex + 1;
            while ((completed & 1) == 0 && stack.Count > 0)
            {
                uint[] left = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                cv = ParentChainingValue(left, cv);
                completed >>= 1;
            }
            stack.Add(cv);
            chunkIndex++;
            next[..nextFilled].CopyTo(chunk);
            filled = nextFilled;
        }

        NodeOutput output = ChunkNode(chunk[..filled], chunkIndex);
        while (stack.Count > 0)
        {
            uint[] left = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            output = ParentNode(left, output.ChainingValue());
        }

        return output.RootBytes();
    }

    private static int ReadFullChunk(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0)
                break;
            total += read;
        }
        return total;
    }

    /// <summary>摘要的前 16 个十六进制字符，Darner 的标记名就用这一截。</summary>
    internal static string FilePrefix16(string path) =>
        Convert.ToHexString(HashFile(path))[..16].ToLowerInvariant();

    internal static byte[] Hash(ReadOnlySpan<byte> input)
    {
        int chunkCount = Math.Max(1, (input.Length + ChunkLength - 1) / ChunkLength);
        var stack = new List<uint[]>();

        // 叶子层：除最后一块，其余全部压成 CV，并按二进制进位合并。
        for (int index = 0; index < chunkCount - 1; index++)
        {
            var chunk = input.Slice(index * ChunkLength, ChunkLength);
            uint[] cv = ChunkChainingValue(chunk, (ulong)index, out _);
            int completed = index + 1;
            while ((completed & 1) == 0 && stack.Count > 0)
            {
                uint[] left = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                cv = ParentChainingValue(left, cv);
                completed >>= 1;
            }
            stack.Add(cv);
        }

        // 最后一块保留完整输出，因为根节点要不要带 ROOT 标志取决于这里。
        int lastOffset = (chunkCount - 1) * ChunkLength;
        var lastChunk = input.Slice(lastOffset, input.Length - lastOffset);
        NodeOutput output = ChunkNode(lastChunk, (ulong)(chunkCount - 1));

        while (stack.Count > 0)
        {
            uint[] left = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            output = ParentNode(left, output.ChainingValue());
        }

        return output.RootBytes();
    }

    /// <summary>一个 chunk 的链值，同时把最后一块的输出结构带出来（单块输入要用它算根）。</summary>
    private static uint[] ChunkChainingValue(ReadOnlySpan<byte> chunk, ulong counter, out NodeOutput last)
    {
        uint[] cv = (uint[])Ivy.Clone();
        int blocks = Math.Max(1, (chunk.Length + BlockLength - 1) / BlockLength);
        for (int block = 0; block < blocks; block++)
        {
            uint[] words = BlockWords(chunk, block, out int length);
            uint flags = (block == 0 ? FlagChunkStart : 0u) | (block == blocks - 1 ? FlagChunkEnd : 0u);
            if (block == blocks - 1)
            {
                last = new NodeOutput(cv, words, length, flags);
                return Compress(cv, words, counter, length, flags)[..8];
            }
            cv = Compress(cv, words, counter, length, flags)[..8];
        }

        last = new NodeOutput(cv, new uint[16], 0, FlagChunkEnd);
        return cv;
    }

    private static NodeOutput ChunkNode(ReadOnlySpan<byte> chunk, ulong counter)
    {
        _ = ChunkChainingValue(chunk, counter, out NodeOutput last);
        return last;
    }

    private static uint[] ParentChainingValue(uint[] left, uint[] right)
    {
        uint[] words = new uint[16];
        Array.Copy(left, 0, words, 0, 8);
        Array.Copy(right, 0, words, 8, 8);
        return Compress(Ivy, words, 0, BlockLength, FlagParent)[..8];
    }

    private static NodeOutput ParentNode(uint[] left, uint[] right)
    {
        uint[] words = new uint[16];
        Array.Copy(left, 0, words, 0, 8);
        Array.Copy(right, 0, words, 8, 8);
        return new NodeOutput(Ivy, words, BlockLength, FlagParent);
    }

    private static uint[] BlockWords(ReadOnlySpan<byte> chunk, int block, out int length)
    {
        int offset = block * BlockLength;
        length = Math.Min(BlockLength, chunk.Length - offset);
        var words = new uint[16];
        Span<byte> padded = stackalloc byte[BlockLength];
        padded.Clear();
        chunk.Slice(offset, length).CopyTo(padded);
        for (int i = 0; i < 16; i++)
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(padded.Slice(i * 4, 4));
        return words;
    }

    private readonly record struct NodeOutput(uint[] Cv, uint[] Words, int Length, uint Flags)
    {
        /// <summary>根节点：带 ROOT 标志压缩一次，取前 8 个字。</summary>
        internal byte[] RootBytes()
        {
            uint[] state = Compress(Cv, Words, 0, Length, Flags | FlagRoot);
            var result = new byte[32];
            for (int i = 0; i < 8; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(i * 4, 4), state[i]);
            return result;
        }

        internal uint[] ChainingValue() => Compress(Cv, Words, 0, Length, Flags)[..8];
    }

    private static uint[] Compress(uint[] cv, uint[] blockWords, ulong counter, int blockLength, uint flags)
    {
        uint[] state =
        [
            cv[0], cv[1], cv[2], cv[3], cv[4], cv[5], cv[6], cv[7],
            Ivy[0], Ivy[1], Ivy[2], Ivy[3],
            (uint)counter, (uint)(counter >> 32), (uint)blockLength, flags,
        ];
        uint[] message = (uint[])blockWords.Clone();

        for (int round = 0; round < 7; round++)
        {
            Mix(state, 0, 4, 8, 12, message[0], message[1]);
            Mix(state, 1, 5, 9, 13, message[2], message[3]);
            Mix(state, 2, 6, 10, 14, message[4], message[5]);
            Mix(state, 3, 7, 11, 15, message[6], message[7]);
            Mix(state, 0, 5, 10, 15, message[8], message[9]);
            Mix(state, 1, 6, 11, 12, message[10], message[11]);
            Mix(state, 2, 7, 8, 13, message[12], message[13]);
            Mix(state, 3, 4, 9, 14, message[14], message[15]);

            var permuted = new uint[16];
            for (int i = 0; i < 16; i++)
                permuted[i] = message[MessagePermutation[i]];
            message = permuted;
        }

        var output = new uint[16];
        for (int i = 0; i < 8; i++)
        {
            output[i] = state[i] ^ state[i + 8];
            output[i + 8] = state[i + 8] ^ cv[i];
        }
        return output;
    }

    private static void Mix(uint[] state, int a, int b, int c, int d, uint x, uint y)
    {
        state[a] = state[a] + state[b] + x;
        state[d] = RotateRight(state[d] ^ state[a], 16);
        state[c] += state[d];
        state[b] = RotateRight(state[b] ^ state[c], 12);
        state[a] = state[a] + state[b] + y;
        state[d] = RotateRight(state[d] ^ state[a], 8);
        state[c] += state[d];
        state[b] = RotateRight(state[b] ^ state[c], 7);
    }

    private static uint RotateRight(uint value, int shift) => (value >> shift) | (value << (32 - shift));
}
