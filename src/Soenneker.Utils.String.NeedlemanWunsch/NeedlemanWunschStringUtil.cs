using System.Numerics;
using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Diagnostics.Contracts;

namespace Soenneker.Utils.String.NeedlemanWunsch;

/// <summary>
/// Compares strings using unit-cost global sequence alignment.
/// </summary>
public static class NeedlemanWunschStringUtil
{
    /// <summary>
    /// Calculates the similarity percentage between two strings using the Needleman-Wunsch algorithm.
    /// </summary>
    /// <param name="s1">The first string.</param>
    /// <param name="s2">The second string.</param>
    /// <returns>The similarity percentage between the two strings.</returns>
    [Pure]
    public static double CalculateSimilarityPercentage(string s1, string s2)
    {
        if (s1 == s2)
            return 100;

        int similarityScore = CalculateSimilarity(s1, s2);

        double maxPossibleScore = Math.Max(s1.Length, s2.Length);
        double similarityPercentage = (1 - similarityScore / maxPossibleScore) * 100;

        return similarityPercentage;
    }

    /// <summary>
    /// Calculates the unit-cost insertion, deletion, and substitution distance between two strings using global sequence alignment.
    /// </summary>
    /// <param name="s1">The first string.</param>
    /// <param name="s2">The second string.</param>
    /// <returns>The edit distance between the two strings. Lower values indicate greater similarity.</returns>
    [Pure]
    public static int CalculateSimilarity(string s1, string s2)
    {
        ReadOnlySpan<char> rows = s1;
        ReadOnlySpan<char> columns = s2;

        int prefixLength = rows.CommonPrefixLength(columns);
        rows = rows[prefixLength..];
        columns = columns[prefixLength..];
        if (!rows.IsEmpty && !columns.IsEmpty && rows[^1] == columns[^1])
        {
            // The common prefix has already been removed, so only the first character differs.
            if (rows.Length == columns.Length && rows.Length >= 8 && rows[1..].SequenceEqual(columns[1..]))
                return 1;

            int suffix = CommonSuffix(rows, columns);
            rows = rows[..^suffix];
            columns = columns[..^suffix];
        }

        if (rows.IsEmpty)
            return columns.Length;
        if (columns.IsEmpty)
            return rows.Length;

        // The row buffers are proportional to the shorter input.
        if (columns.Length > rows.Length)
        {
            ReadOnlySpan<char> temp = rows;
            rows = columns;
            columns = temp;
        }

        // A single remaining character either matches once or needs one substitution.
        if (columns.Length == 1)
            return rows.Length - (rows.Contains(columns[0]) ? 1 : 0);

        if (columns.Length > 128 && rows.Length > columns.Length && IsSubsequence(rows, columns))
            return rows.Length - columns.Length;

        if (columns.Length <= 3 && rows.Length <= 16)
            return RowDistance(rows, columns);

        if (columns.Length <= 64)
        {
            if (!Vector128.IsHardwareAccelerated && !System.Text.Ascii.IsValid(columns))
                return columns.Length < 16 ? RowDistance(rows, columns) : BlockDistance(rows, columns, false);

            return ShortDistance(rows, columns);
        }

        if (columns.Length >= 256)
        {
            if (columns[0] == columns[^1] && !columns.ContainsAnyExcept(columns[0]))
                return rows.Length - Math.Min(columns.Length, rows.Count(columns[0]));

            if (rows[0] == rows[^1] && !rows.ContainsAnyExcept(rows[0]))
                return rows.Length - columns.Count(rows[0]);

            if (rows.Length == columns.Length)
            {
                // Both ends differ after trimming, so a one-place shift needs exactly two edits.
                if ((rows[1] == columns[0] && rows[1..].SequenceEqual(columns[..^1])) ||
                    (columns[1] == rows[0] && columns[1..].SequenceEqual(rows[..^1])))
                    return 2;

                int substitutions = TrySubstitutions(rows, columns);
                if (substitutions >= 0)
                    return substitutions;
            }
        }

        // Bound the quadratic search by input length and cap stack use at 259 integers.
        int limit = Math.Min(128, rows.Length / 16);
        if (columns.Length >= 256 && rows.Length - columns.Length <= limit)
        {
            int distance = TrySmallDistance(rows, columns, limit);
            if (distance >= 0)
                return distance;
        }

        return BlockDistance(rows, columns, System.Text.Ascii.IsValid(columns));
    }

    // If removed and introduced characters are disjoint, the total count of removed
    // characters must drop by the mismatch count. One edit drops it by at most one,
    // so direct substitutions are optimal. Mask collisions only force a fallback.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int TrySubstitutions(ReadOnlySpan<char> rows, ReadOnlySpan<char> columns)
    {
        UInt128 removed = 0;
        UInt128 introduced = 0;
        int count = 0;
        int index = 0;
        while (index < columns.Length)
        {
            removed |= UInt128.One << rows[index];
            introduced |= UInt128.One << columns[index];
            if ((removed & introduced) != 0)
                return -1;

            count++;
            index++;
            if (index < columns.Length && rows[index] == columns[index])
                index += rows[index..].CommonPrefixLength(columns[index..]);
        }

        return count;
    }

    // Track the furthest row reached on each diagonal with exactly d edits.
    // The common prefix has already been removed, so diagonal zero starts at row zero.
    private static int TrySmallDistance(ReadOnlySpan<char> rows, ReadOnlySpan<char> columns, int limit)
    {
        int center = limit + 1;
        Span<int> furthest = stackalloc int[2 * center + 1];
        furthest.Fill(-1);
        furthest[center] = 0;
        int target = center + rows.Length - columns.Length;

        int previous = 0;
        for (int d = 1; d <= limit; d++)
        {
            // A diagonal must be reachable from both ends within the edit budget.
            int remaining = limit - d;
            int start = Math.Max(center - d, target - remaining);
            int end = Math.Min(center + d, target + remaining);
            int left = furthest[start - 1];
            for (int k = start; k <= end; k++)
            {
                // Deletion and substitution consume a row. Insertion only consumes a column.
                int row = Math.Max(Math.Max(left, furthest[k]) + 1, furthest[k + 1]);
                left = furthest[k];
                int column = row - (k - center);
                if (row < rows.Length && column < columns.Length && rows[row] == columns[column])
                    row += rows[row..].CommonPrefixLength(columns[column..]);

                if (k == target && row >= rows.Length)
                    return d;

                furthest[k] = row;
            }

            // Avoid exploring more diagonals on unrelated strings.
            if (d == 3 || (d & 7) == 0)
            {
                int best = 0;
                for (int k = start; k <= end; k++)
                    best = Math.Max(best, furthest[k]);

                if (best - previous < (d == 3 ? 16 : 48) || (d >= 8 && best < (d - 1) * 16))
                    break;

                previous = best;
            }
        }

        return -1;
    }

    // Myers' recurrence uses one bit per UTF-16 code unit for patterns of up to 64 units.
    private static int ShortDistance(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        ulong positive = ulong.MaxValue;
        ulong negative = 0;
        ulong last = 1UL << (pattern.Length - 1);
        int distance = pattern.Length;

        void Advance(ulong equal)
        {
            ulong vertical = equal | negative;
            ulong horizontal = (unchecked((equal & positive) + positive) ^ positive) | equal;
            ulong increase = negative | ~(horizontal | positive);
            ulong decrease = positive & horizontal;
            if ((increase & last) != 0)
                distance++;
            else if ((decrease & last) != 0)
                distance--;

            increase = (increase << 1) | 1;
            decrease <<= 1;
            positive = decrease | ~(vertical | increase);
            negative = increase & vertical;
        }

        if (Vector256.IsHardwareAccelerated && pattern.Length <= Vector256<ushort>.Count)
        {
            Span<char> buffer = stackalloc char[Vector256<ushort>.Count];
            buffer.Clear();
            pattern.CopyTo(buffer);
            var units = Vector256.Create(MemoryMarshal.Cast<char, ushort>(buffer));
            uint valid = (1u << pattern.Length) - 1;
            foreach (char character in text)
            {
                var equal = Vector256.Equals(units, Vector256.Create((ushort)character));
                Advance(equal.ExtractMostSignificantBits() & valid);
            }
        }
        else if (Vector512.IsHardwareAccelerated && pattern.Length <= Vector512<ushort>.Count)
        {
            Span<char> buffer = stackalloc char[Vector512<ushort>.Count];
            buffer.Clear();
            pattern.CopyTo(buffer);
            var units = Vector512.Create(MemoryMarshal.Cast<char, ushort>(buffer));
            ulong valid = (1UL << pattern.Length) - 1;
            foreach (char character in text)
            {
                var equal = Vector512.Equals(units, Vector512.Create((ushort)character));
                Advance(equal.ExtractMostSignificantBits() & valid);
            }
        }
        else if (System.Text.Ascii.IsValid(pattern))
        {
            Span<ulong> matches = stackalloc ulong[128];
            matches.Clear();
            for (int i = 0; i < pattern.Length; i++)
                matches[pattern[i]] |= 1UL << i;

            foreach (char character in text)
                Advance(character < matches.Length ? matches[character] : 0);
        }
        else
        {
            Span<char> tail = stackalloc char[64];
            tail.Clear();
            pattern.CopyTo(tail);
            if (Vector512.IsHardwareAccelerated)
            {
                var lower = Vector512.Create(MemoryMarshal.Cast<char, ushort>(tail));
                var upper = Vector512.Create(MemoryMarshal.Cast<char, ushort>(tail[32..]));
                ulong valid = ulong.MaxValue >> (64 - pattern.Length);
                foreach (char character in text)
                {
                    Vector512<ushort> target = Vector512.Create((ushort)character);
                    ulong lo = Vector512.Equals(lower, target).ExtractMostSignificantBits();
                    ulong hi = Vector512.Equals(upper, target).ExtractMostSignificantBits();
                    Advance((lo | (hi << 32)) & valid);
                }
            }
            else
            {
                foreach (char character in text)
                    Advance(MatchBlock(pattern, tail, 0, character));
            }
        }

        return distance;
    }

    private static int RowDistance(ReadOnlySpan<char> rows, ReadOnlySpan<char> columns)
    {
        int width = columns.Length + 1;
        Span<int> row = stackalloc int[width];
        for (int j = 0; j < width; j++)
            row[j] = j;

        for (int i = 1; i <= rows.Length; i++)
        {
            int diagonal = i - 1;
            int left = i;
            char character = rows[i - 1];
            for (int j = 1; j < width; j++)
            {
                int above = row[j];
                left = character == columns[j - 1] ? diagonal : 1 + Math.Min(diagonal, Math.Min(left, above));
                row[j] = left;
                diagonal = above;
            }
        }

        return row[^1];
    }

    // Extend the same recurrence across words. Addition and both shifts carry into the next word.
    private static int BlockDistance(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern, bool ascii)
    {
        int blocks = (pattern.Length + 63) / 64;
        if (blocks == 2)
            return TwoBlockDistance(text, pattern, ascii);

        // Use one mask row per distinct code unit. Fall back to direct comparisons
        // if probing fails or the pattern exceeds 1024 blocks.
        Span<int> symbols = stackalloc int[128];
        Span<int> offsets = stackalloc int[128];
        int alphabetSize = !ascii && blocks is >= 3 and <= 1024 ? MapSymbols(pattern, symbols, offsets, blocks) : 0;
        bool mapped = alphabetSize != 0;
        if (ascii && blocks <= 1024)
        {
            offsets.Fill(-1);
            foreach (char c in pattern)
            {
                if (offsets[c] < 0)
                    offsets[c] = alphabetSize++ * blocks;
            }
        }

        int maskLength = alphabetSize * blocks;
        int length = maskLength + 2 * blocks;
        ulong[]? rented = null;
        Span<ulong> buffer = length <= 256 ? stackalloc ulong[length] : (rented = ArrayPool<ulong>.Shared.Rent(length));
        try
        {
            Span<ulong> masks = buffer.Slice(0, maskLength);
            Span<char> tail = stackalloc char[64];
            if (!masks.IsEmpty)
            {
                masks.Clear();
                for (int i = 0; i < pattern.Length; i++)
                {
                    int slot = mapped ? SymbolSlot(pattern[i], symbols) : pattern[i];
                    masks[offsets[slot] + (i >> 6)] |= 1UL << (i & 63);
                }
            }
            else if ((pattern.Length & 63) != 0)
            {
                tail.Clear();
                pattern[(pattern.Length & ~63)..].CopyTo(tail);
            }

            Span<ulong> positive = buffer.Slice(maskLength, blocks);
            Span<ulong> negative = buffer.Slice(maskLength + blocks, blocks);
            positive.Fill(ulong.MaxValue);
            negative.Clear();
            ulong last = 1UL << ((pattern.Length - 1) & 63);
            int distance = pattern.Length;
            foreach (char character in text)
            {
                ulong carry = 0, increaseCarry = 1, decreaseCarry = 0;
                ulong increase = 0, decrease = 0;
                int offset = -1;
                if (mapped)
                {
                    int slot = SymbolSlot(character, symbols);
                    if (symbols[slot] == character + 1)
                        offset = offsets[slot];
                }
                else if (!masks.IsEmpty && character < 128)
                    offset = offsets[character];

                ReadOnlySpan<ulong> matches = offset < 0 ? default : masks.Slice(offset, blocks);
                for (int block = 0; block < blocks; block++)
                {
                    ulong equal = !matches.IsEmpty ? matches[block] :
                        masks.IsEmpty ? MatchBlock(pattern, tail, block, character) : 0;
                    ulong p = positive[block];
                    ulong n = negative[block];
                    ulong vertical = equal | n;
                    UInt128 sum = (UInt128)(equal & p) + p + carry;
                    carry = (ulong)(sum >> 64);
                    ulong horizontal = (unchecked((ulong)sum) ^ p) | equal;
                    increase = n | ~(horizontal | p);
                    decrease = p & horizontal;
                    ulong shiftedIncrease = (increase << 1) | increaseCarry;
                    ulong shiftedDecrease = (decrease << 1) | decreaseCarry;
                    increaseCarry = increase >> 63;
                    decreaseCarry = decrease >> 63;
                    positive[block] = shiftedDecrease | ~(vertical | shiftedIncrease);
                    negative[block] = shiftedIncrease & vertical;
                }
                if ((increase & last) != 0)
                    distance++;
                else if ((decrease & last) != 0)
                    distance--;
            }
            return distance;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<ulong>.Shared.Return(rented, clearArray: true);
        }
    }

    private static int TwoBlockDistance(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern, bool ascii)
    {
        Span<UInt128> masks = stackalloc UInt128[128];
        Span<char> tail = stackalloc char[64];
        if (ascii)
        {
            masks.Clear();
            for (int i = 0; i < pattern.Length; i++)
                masks[pattern[i]] |= (UInt128)1 << i;
        }
        else if (pattern.Length < 128)
        {
            tail.Clear();
            pattern[64..].CopyTo(tail);
        }

        UInt128 positive = UInt128.MaxValue;
        UInt128 negative = 0;
        UInt128 last = (UInt128)1 << (pattern.Length - 1);
        int distance = pattern.Length;
        foreach (char character in text)
        {
            UInt128 equal = ascii
                ? character < 128 ? masks[character] : 0
                : ((UInt128)MatchBlock(pattern, tail, 1, character) << 64) | MatchBlock(pattern, tail, 0, character);
            UInt128 vertical = equal | negative;
            UInt128 horizontal = (unchecked((equal & positive) + positive) ^ positive) | equal;
            UInt128 increase = negative | ~(horizontal | positive);
            UInt128 decrease = positive & horizontal;
            if ((increase & last) != 0)
                distance++;
            else if ((decrease & last) != 0)
                distance--;

            increase = (increase << 1) | 1;
            decrease <<= 1;
            positive = decrease | ~(vertical | increase);
            negative = increase & vertical;
        }

        return distance;
    }

    // Greedily consume matching runs. A hit beyond the remaining length difference
    // would leave too few characters for the rest of the pattern.
    private static bool IsSubsequence(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        for (int attempt = 0; attempt < 4 && !pattern.IsEmpty; attempt++)
        {
            int skip = text[..(text.Length - pattern.Length + 1)].IndexOf(pattern[0]);
            if (skip < 0)
                return false;

            text = text[(skip + 1)..];
            pattern = pattern[1..];
            int run = text.CommonPrefixLength(pattern);
            text = text[run..];
            pattern = pattern[run..];
        }
        // For many small gaps a simple scan costs less than repeated vector searches.
        int matched = 0;
        int slack = text.Length - pattern.Length;
        for (int i = 0; matched < pattern.Length; i++)
        {
            if (text[i] == pattern[matched])
                matched++;
            else if (--slack < 0)
                return false;
        }

        return true;
    }

    private static int SymbolSlot(char value, ReadOnlySpan<int> symbols)
    {
        // Store value + 1 so NUL stays distinct from an empty slot.
        int slot = (value ^ (value >> 7)) & 127;
        for (int probe = 0; probe < 3 && symbols[slot] != 0 && symbols[slot] != value + 1; probe++)
            slot = (slot + 1) & 127;

        return slot;
    }

    private static int MapSymbols(ReadOnlySpan<char> pattern, Span<int> symbols, Span<int> offsets, int blocks)
    {
        // Assign consecutive mask rows so a small alphabet rents only the rows it uses.
        int count = 0;
        symbols.Clear();
        foreach (char value in pattern)
        {
            int slot = SymbolSlot(value, symbols);
            if (symbols[slot] == value + 1)
                continue;
            if (symbols[slot] != 0)
                return 0;

            symbols[slot] = value + 1;
            offsets[slot] = count++ * blocks;
        }

        return count;
    }

    private static int CommonSuffix(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        int length = Math.Min(left.Length, right.Length);
        int matched = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            while (length - matched >= 32)
            {
                var a = Vector512.Create(MemoryMarshal.Cast<char, ushort>(left[^(matched + 32)..]));
                var b = Vector512.Create(MemoryMarshal.Cast<char, ushort>(right[^(matched + 32)..]));
                uint different = ~(uint)Vector512.Equals(a, b).ExtractMostSignificantBits();
                if (different != 0)
                    return matched + BitOperations.LeadingZeroCount(different);

                matched += 32;
            }
        }

        if (Vector256.IsHardwareAccelerated)
        {
            while (length - matched >= 16)
            {
                var a = Vector256.Create(MemoryMarshal.Cast<char, ushort>(left[^(matched + 16)..]));
                var b = Vector256.Create(MemoryMarshal.Cast<char, ushort>(right[^(matched + 16)..]));
                uint different = Vector256.Equals(a, b).ExtractMostSignificantBits() ^ 0xffffu;
                if (different != 0)
                    return matched + BitOperations.LeadingZeroCount(different) - 16;

                matched += 16;
            }
        }

        if (Vector128.IsHardwareAccelerated && length - matched >= 8)
        {
            var a = Vector128.Create(MemoryMarshal.Cast<char, ushort>(left[^(matched + 8)..]));
            var b = Vector128.Create(MemoryMarshal.Cast<char, ushort>(right[^(matched + 8)..]));
            uint different = Vector128.Equals(a, b).ExtractMostSignificantBits() ^ 0xffu;
            if (different != 0)
                return matched + BitOperations.LeadingZeroCount(different) - 24;

            matched += 8;
        }

        while (matched < length && left[^(matched + 1)] == right[^(matched + 1)])
            matched++;

        return matched;
    }

    private static ulong MatchBlock(ReadOnlySpan<char> pattern, ReadOnlySpan<char> tail, int block, char character)
    {
        int offset = block * 64;
        int remaining = pattern.Length - offset;
        ReadOnlySpan<ushort> units = MemoryMarshal.Cast<char, ushort>(remaining < 64 ? tail : pattern[offset..]);
        ulong matches = 0;
        if (!Vector128.IsHardwareAccelerated)
        {
            for (int i = 0; i < Math.Min(remaining, 64); i++)
                matches |= (units[i] == character ? 1UL : 0UL) << i;
            return matches;
        }

        Vector512<ushort> target = Vector512.Create((ushort)character);
        ulong lower = Vector512.Equals(Vector512.Create(units), target).ExtractMostSignificantBits();
        ulong upper = Vector512.Equals(Vector512.Create(units[32..]), target).ExtractMostSignificantBits();
        matches = lower | (upper << 32);

        // Padding cannot match, even when the input contains a null character.
        return remaining < 64 ? matches & (ulong.MaxValue >> (64 - remaining)) : matches;
    }
}
