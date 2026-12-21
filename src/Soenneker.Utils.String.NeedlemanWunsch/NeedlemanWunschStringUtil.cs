using System;
using System.Buffers;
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
        while (!rows.IsEmpty && !columns.IsEmpty && rows[^1] == columns[^1])
        {
            rows = rows[..^1];
            columns = columns[..^1];
        }

        if (rows.IsEmpty)
            return columns.Length;
        if (columns.IsEmpty)
            return rows.Length;

        if (columns.Length > rows.Length)
        {
            ReadOnlySpan<char> temp = rows;
            rows = columns;
            columns = temp;
        }

        // A single remaining character either matches once or needs one substitution.
        if (columns.Length == 1)
            return rows.Length - (rows.Contains(columns[0]) ? 1 : 0);

        if (columns.Length <= 3 && rows.Length <= 16)
            return RowDistance(rows, columns);

        if (columns.Length <= 64)
        {
            if (!Vector128.IsHardwareAccelerated && !System.Text.Ascii.IsValid(columns))
                return columns.Length < 16 ? RowDistance(rows, columns) : BlockDistance(rows, columns, false);

            return ShortDistance(rows, columns);
        }

        return BlockDistance(rows, columns, System.Text.Ascii.IsValid(columns));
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
            foreach (char character in text)
                Advance(MatchBlock(pattern, tail, 0, character));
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
        // Bound the lookup table to 1 MiB. For Unicode or very long patterns, compare
        // UTF-16 code units directly instead of allocating a mask per possible character.
        int maskLength = ascii && blocks <= 1024 ? 128 * blocks : 0;
        ulong[] rented = ArrayPool<ulong>.Shared.Rent(maskLength + 2 * blocks);
        try
        {
            Span<ulong> masks = rented.AsSpan(0, maskLength);
            Span<char> tail = stackalloc char[64];
            if (!masks.IsEmpty)
            {
                masks.Clear();
                for (int i = 0; i < pattern.Length; i++)
                    masks[pattern[i] * blocks + (i >> 6)] |= 1UL << (i & 63);
            }
            else if ((pattern.Length & 63) != 0)
            {
                tail.Clear();
                pattern[(pattern.Length & ~63)..].CopyTo(tail);
            }

            Span<ulong> positive = rented.AsSpan(maskLength, blocks);
            Span<ulong> negative = rented.AsSpan(maskLength + blocks, blocks);
            positive.Fill(ulong.MaxValue);
            negative.Clear();
            ulong last = 1UL << ((pattern.Length - 1) & 63);
            int distance = pattern.Length;
            foreach (char character in text)
            {
                ulong carry = 0, increaseCarry = 1, decreaseCarry = 0;
                ulong increase = 0, decrease = 0;
                int start = character * blocks;
                for (int block = 0; block < blocks; block++)
                {
                    ulong equal = masks.IsEmpty
                        ? MatchBlock(pattern, tail, block, character)
                        : character < 128 ? masks[start + block] : 0;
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
            ArrayPool<ulong>.Shared.Return(rented, clearArray: true);
        }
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

        Vector256<ushort> target = Vector256.Create((ushort)character);
        for (int i = 0; i < 64; i += Vector256<ushort>.Count)
        {
            Vector256<ushort> equal = Vector256.Equals(Vector256.Create(units[i..]), target);
            matches |= (ulong)equal.ExtractMostSignificantBits() << i;
        }

        // Padding cannot match, even when the input contains a null character.
        return remaining < 64 ? matches & (ulong.MaxValue >> (64 - remaining)) : matches;
    }
}
