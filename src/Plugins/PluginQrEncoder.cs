using System.Text;

namespace LauncherVI;

/// <summary>
/// Pure-C# ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level M, Versions 1–15).
/// Zero external NuGet packages and zero WinUI types, so it is unit-tested directly inside
/// <c>PluginManifestChecks</c> and renders crisp scannable login QR codes for plugins.
/// </summary>
internal static class PluginQrEncoder
{
    private readonly record struct VersionSpec(
        int Version,
        int EcPerBlock,
        int Group1Blocks,
        int Group1DataCodewords,
        int Group2Blocks,
        int Group2DataCodewords,
        int[] AlignmentCenters)
    {
        internal int Size => 17 + Version * 4;
        internal int TotalDataCodewords => Group1Blocks * Group1DataCodewords + Group2Blocks * Group2DataCodewords;
    }

    // ISO/IEC 18004 Table 9 (Error Correction Level M) + Table E.1 (Alignment coordinates) for Versions 1–15.
    private static readonly VersionSpec[] SpecsM =
    [
        new(1,  10, 1, 16, 0, 0,  []),
        new(2,  16, 1, 28, 0, 0,  [6, 18]),
        new(3,  26, 1, 44, 0, 0,  [6, 22]),
        new(4,  18, 2, 32, 0, 0,  [6, 26]),
        new(5,  24, 2, 43, 0, 0,  [6, 30]),
        new(6,  16, 4, 27, 0, 0,  [6, 34]),
        new(7,  18, 4, 31, 0, 0,  [6, 22, 38]),
        new(8,  22, 2, 38, 2, 39, [6, 24, 42]),
        new(9,  22, 3, 36, 2, 37, [6, 26, 46]),
        new(10, 26, 4, 43, 1, 44, [6, 28, 50]),
        new(11, 30, 1, 50, 4, 51, [6, 30, 54]),
        new(12, 22, 6, 36, 2, 37, [6, 32, 58]),
        new(13, 22, 8, 37, 1, 38, [6, 34, 62]),
        new(14, 24, 4, 40, 5, 41, [6, 26, 46, 66]),
        new(15, 24, 5, 41, 5, 42, [6, 26, 48, 70]),
    ];

    internal readonly record struct QrMatrix(int Version, int Size, bool[,] Modules);

    /// <summary>Validates an already encoded QR supplied by the engine, including its quiet zone.</summary>
    internal static QrMatrix? ParseRows(IReadOnlyList<string>? rows)
    {
        if (rows is null || rows.Count is < 29 or > 185 || (rows.Count - 29) % 4 != 0)
            return null;

        int size = rows.Count;
        var modules = new bool[size, size];
        bool hasDark = false;
        for (int r = 0; r < size; r++)
        {
            string row = rows[r];
            if (row is null || row.Length != size)
                return null;
            for (int c = 0; c < size; c++)
            {
                if (row[c] == '0')
                    continue;
                if (row[c] != '1' || r < 4 || c < 4 || r >= size - 4 || c >= size - 4)
                    return null;
                modules[r, c] = true;
                hasDark = true;
            }
        }
        return hasDark ? new QrMatrix((size - 25) / 4, size, modules) : null;
    }

    /// <summary>
    /// Encodes <paramref name="payload"/> as a UTF-8 Byte-mode QR code (EC Level M).
    /// Returns <c>null</c> when payload is empty or exceeds Version 15-M capacity (412 UTF-8 bytes).
    /// </summary>
    internal static QrMatrix? TryEncode(string? payload)
    {
        if (string.IsNullOrEmpty(payload) || payload.Length > 412)
            return null;

        byte[] utf8 = Encoding.UTF8.GetBytes(payload);
        VersionSpec? chosen = SelectVersion(utf8.Length);
        if (chosen is not { } spec)
            return null;

        byte[] dataCodewords = BuildDataCodewords(utf8, spec);
        byte[] interleaved = BuildInterleavedCodewords(dataCodewords, spec);

        int size = spec.Size;
        var baseModules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(spec, baseModules, isFunction);
        PlaceDataBits(size, baseModules, isFunction, interleaved);

        // Evaluate all 8 standard masks and pick the lowest-penalty matrix.
        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,]? bestModules = null;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            ApplyMask(size, candidate, isFunction, mask);
            WriteFormatBits(size, candidate, mask);
            int penalty = ComputePenalty(size, candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = candidate;
            }
        }

        _ = bestMask;
        return new QrMatrix(spec.Version, size, bestModules!);
    }

    private static VersionSpec? SelectVersion(int byteCount)
    {
        foreach (var spec in SpecsM)
        {
            int countBits = spec.Version <= 9 ? 8 : 16;
            int neededBits = 4 + countBits + byteCount * 8;
            if (neededBits <= spec.TotalDataCodewords * 8)
                return spec;
        }
        return null;
    }

    private static byte[] BuildDataCodewords(byte[] data, VersionSpec spec)
    {
        int totalBits = spec.TotalDataCodewords * 8;
        var bits = new List<bool>(totalBits);

        // Mode indicator: 0100 (Byte mode)
        AppendBits(bits, 0b0100, 4);
        // Character count indicator: 8 bits for V1..V9, 16 bits for V10..V15
        AppendBits(bits, data.Length, spec.Version <= 9 ? 8 : 16);
        foreach (byte b in data)
            AppendBits(bits, b, 8);

        // Terminator (up to 4 zero bits)
        int terminator = Math.Min(4, totalBits - bits.Count);
        AppendBits(bits, 0, terminator);

        // Pad to byte boundary
        while (bits.Count % 8 != 0)
            bits.Add(false);

        var bytes = new byte[spec.TotalDataCodewords];
        int byteCount = bits.Count / 8;
        for (int i = 0; i < byteCount; i++)
        {
            byte value = 0;
            for (int bit = 0; bit < 8; bit++)
                value = (byte)((value << 1) | (bits[i * 8 + bit] ? 1 : 0));
            bytes[i] = value;
        }

        // Pad codewords alternating 0xEC and 0x11
        bool toggle = true;
        for (int i = byteCount; i < bytes.Length; i++)
        {
            bytes[i] = toggle ? (byte)0xEC : (byte)0x11;
            toggle = !toggle;
        }
        return bytes;
    }

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (int i = length - 1; i >= 0; i--)
            bits.Add(((value >> i) & 1) != 0);
    }

    private static byte[] BuildInterleavedCodewords(byte[] dataCodewords, VersionSpec spec)
    {
        int blockCount = spec.Group1Blocks + spec.Group2Blocks;
        var dataBlocks = new byte[blockCount][];
        var ecBlocks = new byte[blockCount][];
        byte[] generator = ReedSolomonGenerator(spec.EcPerBlock);

        int offset = 0;
        for (int b = 0; b < blockCount; b++)
        {
            int len = b < spec.Group1Blocks ? spec.Group1DataCodewords : spec.Group2DataCodewords;
            var block = new byte[len];
            Array.Copy(dataCodewords, offset, block, 0, len);
            offset += len;
            dataBlocks[b] = block;
            ecBlocks[b] = ReedSolomonRemainder(block, generator);
        }

        int maxDataLen = Math.Max(spec.Group1DataCodewords, spec.Group2DataCodewords);
        var result = new List<byte>(spec.TotalDataCodewords + blockCount * spec.EcPerBlock);

        for (int i = 0; i < maxDataLen; i++)
        {
            for (int b = 0; b < blockCount; b++)
            {
                if (i < dataBlocks[b].Length)
                    result.Add(dataBlocks[b][i]);
            }
        }

        for (int i = 0; i < spec.EcPerBlock; i++)
        {
            for (int b = 0; b < blockCount; b++)
                result.Add(ecBlocks[b][i]);
        }

        return result.ToArray();
    }

    // GF(256) arithmetic with primitive polynomial x^8 + x^4 + x^3 + x^2 + 1 (0x11D).
    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static byte[] ReedSolomonGenerator(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < degree)
                    result[j] ^= result[j + 1];
            }
            root = GfMultiply(root, 0x02);
        }
        return result;
    }

    private static byte[] ReedSolomonRemainder(byte[] data, byte[] generator)
    {
        int degree = generator.Length;
        var result = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, degree - 1);
            result[degree - 1] = 0;
            for (int i = 0; i < degree; i++)
                result[i] ^= GfMultiply(generator[i], factor);
        }
        return result;
    }

    private static void DrawFunctionPatterns(VersionSpec spec, bool[,] modules, bool[,] isFunction)
    {
        int size = spec.Size;

        // Timing patterns (row 6 and column 6)
        for (int i = 0; i < size; i++)
        {
            SetFunction(modules, isFunction, 6, i, (i & 1) == 0);
            SetFunction(modules, isFunction, i, 6, (i & 1) == 0);
        }

        // Three 7x7 finder patterns + 1-module separators
        DrawFinder(size, modules, isFunction, 3, 3);
        DrawFinder(size, modules, isFunction, 3, size - 4);
        DrawFinder(size, modules, isFunction, size - 4, 3);

        // Alignment patterns (skipping finder pattern corners)
        int[] centers = spec.AlignmentCenters;
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                bool isCornerFinder =
                    (i == 0 && j == 0) ||
                    (i == 0 && j == centers.Length - 1) ||
                    (i == centers.Length - 1 && j == 0);
                if (!isCornerFinder)
                    DrawAlignment(modules, isFunction, centers[i], centers[j]);
            }
        }

        // Reserve format information areas + fixed dark module
        ReserveFormatAreas(size, modules, isFunction);

        // Version information (Versions >= 7)
        if (spec.Version >= 7)
            WriteVersionBits(spec.Version, size, modules, isFunction);
    }

    private static void DrawFinder(int size, bool[,] modules, bool[,] isFunction, int centerRow, int centerCol)
    {
        for (int dr = -4; dr <= 4; dr++)
        {
            for (int dc = -4; dc <= 4; dc++)
            {
                int r = centerRow + dr;
                int c = centerCol + dc;
                if (r < 0 || r >= size || c < 0 || c >= size)
                    continue;
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                bool dark = dist != 2 && dist != 4;
                SetFunction(modules, isFunction, r, c, dark);
            }
        }
    }

    private static void DrawAlignment(bool[,] modules, bool[,] isFunction, int centerRow, int centerCol)
    {
        for (int dr = -2; dr <= 2; dr++)
        {
            for (int dc = -2; dc <= 2; dc++)
            {
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                SetFunction(modules, isFunction, centerRow + dr, centerCol + dc, dist != 1);
            }
        }
    }

    private static void ReserveFormatAreas(int size, bool[,] modules, bool[,] isFunction)
    {
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                SetFunction(modules, isFunction, 8, i, false);
                SetFunction(modules, isFunction, i, 8, false);
            }
        }
        for (int i = size - 8; i < size; i++)
            SetFunction(modules, isFunction, 8, i, false);
        for (int i = size - 7; i < size; i++)
            SetFunction(modules, isFunction, i, 8, false);

        // Fixed dark module at (4*version + 9, 8) == (size - 8, 8)
        SetFunction(modules, isFunction, size - 8, 8, true);
    }

    private static void WriteVersionBits(int version, int size, bool[,] modules, bool[,] isFunction)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        int bits = (version << 12) | rem;

        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            int a = size - 11 + (i % 3);
            int b = i / 3;
            SetFunction(modules, isFunction, b, a, dark);
            SetFunction(modules, isFunction, a, b, dark);
        }
    }

    internal static int ComputeFormatBitsForM(int mask)
    {
        // EC Level M = 00 (0), 5-bit data = (0 << 3) | mask.
        int data = mask & 0x7;
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        return ((data << 10) | rem) ^ 0x5412;
    }

    private static void WriteFormatBits(int size, bool[,] modules, int mask)
    {
        int bits = ComputeFormatBitsForM(mask);

        // Copy 1 around top-left finder (bit 14 at (8,0) .. bit 0 at (0,8))
        for (int i = 0; i <= 5; i++)
            modules[8, i] = ((bits >> (14 - i)) & 1) != 0;
        modules[8, 7] = ((bits >> 8) & 1) != 0;
        modules[8, 8] = ((bits >> 7) & 1) != 0;
        modules[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 0; i <= 5; i++)
            modules[5 - i, 8] = ((bits >> (5 - i)) & 1) != 0;

        // Copy 2 along bottom-left (bits 14..8) and top-right (bits 7..0)
        for (int i = 0; i < 7; i++)
            modules[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        for (int i = 0; i < 8; i++)
            modules[8, size - 8 + i] = ((bits >> (7 - i)) & 1) != 0;

        modules[size - 8, 8] = true;
    }

    private static void PlaceDataBits(int size, bool[,] modules, bool[,] isFunction, byte[] codewords)
    {
        int totalBits = codewords.Length * 8;
        int bitIndex = 0;
        bool upward = true;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;

            for (int step = 0; step < size; step++)
            {
                int row = upward ? size - 1 - step : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int col = right - dx;
                    if (isFunction[row, col])
                        continue;

                    bool dark = false;
                    if (bitIndex < totalBits)
                    {
                        dark = ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }
                    modules[row, col] = dark;
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(int size, bool[,] modules, bool[,] isFunction, int mask)
    {
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (isFunction[r, c])
                    continue;
                bool invert = mask switch
                {
                    0 => (r + c) % 2 == 0,
                    1 => r % 2 == 0,
                    2 => c % 3 == 0,
                    3 => (r + c) % 3 == 0,
                    4 => ((r / 2) + (c / 3)) % 2 == 0,
                    5 => ((r * c) % 2) + ((r * c) % 3) == 0,
                    6 => (((r * c) % 2) + ((r * c) % 3)) % 2 == 0,
                    7 => (((r + c) % 2) + ((r * c) % 3)) % 2 == 0,
                    _ => false,
                };
                if (invert)
                    modules[r, c] = !modules[r, c];
            }
        }
    }

    private static int ComputePenalty(int size, bool[,] modules)
    {
        int penalty = 0;

        // Rule 1: 5+ consecutive same-colored modules in rows and columns
        for (int r = 0; r < size; r++)
        {
            int runLen = 1;
            bool runColor = modules[r, 0];
            for (int c = 1; c < size; c++)
            {
                if (modules[r, c] == runColor)
                {
                    runLen++;
                }
                else
                {
                    if (runLen >= 5)
                        penalty += 3 + (runLen - 5);
                    runColor = modules[r, c];
                    runLen = 1;
                }
            }
            if (runLen >= 5)
                penalty += 3 + (runLen - 5);
        }

        for (int c = 0; c < size; c++)
        {
            int runLen = 1;
            bool runColor = modules[0, c];
            for (int r = 1; r < size; r++)
            {
                if (modules[r, c] == runColor)
                {
                    runLen++;
                }
                else
                {
                    if (runLen >= 5)
                        penalty += 3 + (runLen - 5);
                    runColor = modules[r, c];
                    runLen = 1;
                }
            }
            if (runLen >= 5)
                penalty += 3 + (runLen - 5);
        }

        // Rule 2: 2x2 blocks of the same color
        for (int r = 0; r < size - 1; r++)
        {
            for (int c = 0; c < size - 1; c++)
            {
                bool color = modules[r, c];
                if (color == modules[r, c + 1] && color == modules[r + 1, c] && color == modules[r + 1, c + 1])
                    penalty += 3;
            }
        }

        // Rule 3: Finder-like 1:1:3:1:1 patterns with 4 light modules on either side
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c <= size - 11; c++)
            {
                if (MatchesFinderPatternHorizontal(modules, r, c))
                    penalty += 40;
            }
        }
        for (int c = 0; c < size; c++)
        {
            for (int r = 0; r <= size - 11; r++)
            {
                if (MatchesFinderPatternVertical(modules, r, c))
                    penalty += 40;
            }
        }

        // Rule 4: Balance of dark and light modules
        int darkCount = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (modules[r, c])
                    darkCount++;
        int total = size * size;
        int k = Math.Abs(darkCount * 20 - total * 10) / total;
        penalty += k * 10;

        return penalty;
    }

    private static bool MatchesFinderPatternHorizontal(bool[,] m, int r, int c)
    {
        bool a = m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6]
            && !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10];
        bool b = !m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3] && m[r, c + 4] && !m[r, c + 5]
            && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10];
        return a || b;
    }

    private static bool MatchesFinderPatternVertical(bool[,] m, int r, int c)
    {
        bool a = m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c]
            && !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c];
        bool b = !m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c] && m[r + 4, c] && !m[r + 5, c]
            && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c];
        return a || b;
    }

    private static void SetFunction(bool[,] modules, bool[,] isFunction, int r, int c, bool dark)
    {
        modules[r, c] = dark;
        isFunction[r, c] = true;
    }
}
