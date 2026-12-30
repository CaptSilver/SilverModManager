using System;
using System.Runtime.CompilerServices;
using System.Text;
using System.Runtime.Intrinsics;

namespace SilverModManager.MnemonicDB.Abstractions.ElementComparers;

public static unsafe class Utf8Comparer
{
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static int Utf8CaseInsensitiveCompare(byte* ptrA, int lenA, byte* ptrB, int lenB)
    {
        int i = 0;
        int minLength = Math.Min(lenA, lenB);

        // byte-by-byte fast path: only skip pure ASCII
        while (i < minLength)
        {
            byte a = ptrA[i], b = ptrB[i];

            // both ASCII?
            if (a < 0x80 && b < 0x80)
            {
                if (a == b)
                {
                    i++;
                    continue;
                }

                // case-insensitive ASCII compare
                byte aUp = FoldAsciiToLower(a);
                byte bUp = FoldAsciiToLower(b);
                if (aUp != bUp)
                    return aUp < bUp ? -1 : 1;

                i++;
                continue;
            }

            // as soon as we hit ANY non-ASCII, stop here and
            // let the full code-point decoder handle it
            break;
        }

        // fallback: decode full code points from i onward
        int indexA = i, indexB = i;
        while (indexA < lenA && indexB < lenB)
        {
            uint cpA = DecodeUtf8CodePoint(ptrA, lenA, ref indexA);
            uint cpB = DecodeUtf8CodePoint(ptrB, lenB, ref indexB);

            int foldedA = FoldCodePoint(cpA);
            int foldedB = FoldCodePoint(cpB);
            if (foldedA != foldedB)
                return foldedA < foldedB ? -1 : 1;
        }

        if (indexA < lenA) return 1;
        if (indexB < lenB) return -1;
        return 0;
    }

    // Fold every code point through one consistent function so ASCII and non-ASCII
    // comparisons form a strict weak order (e.g., U+017F 'ſ' -> 'S' -> 's' orders
    // consistently after ASCII punctuation [ \ ] ^ _ ` just like ASCII 's').
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FoldCodePoint(uint cp)
    {
        if (cp < 0x80)
            return FoldAsciiToLower((byte)cp);

        var upper = Rune.ToUpperInvariant(new Rune(cp)).Value;
        return upper < 0x80 ? FoldAsciiToLower((byte)upper) : upper;
    }
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte FoldAsciiToLower(byte b)
    {
        // compute a mask = 0x20 if b ∈ ['A'..'Z'], else 0
        //   x = (b - 'A') | ('Z' - b)
        //   if b<'A' or b>'Z' then either term is negative → high bit set → x>>31 == -1 → ~(-1)==0
        //   if 'A'<=b<='Z' then both terms>=0 → x>>31 == 0 → ~(0)==-1 → &0x20 == 0x20
        int bb = b;
        int x  = (bb - 'A') | ('Z' - bb);
        int m  = ~(x >> 31) & 0x20;
        return (byte)(bb + m);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint DecodeUtf8CodePoint(byte* ptr, int len, ref int index)
    {
        byte firstByte = ptr[index];
        uint codePoint;
        int additionalBytes;

        if ((firstByte & 0b1000_0000) == 0)
        {
            codePoint = firstByte;
            additionalBytes = 0;
        }
        else if ((firstByte & 0b1110_0000) == 0b1100_0000)
        {
            codePoint = (uint)(firstByte & 0b0001_1111);
            additionalBytes = 1;
        }
        else if ((firstByte & 0b1111_0000) == 0b1110_0000)
        {
            codePoint = (uint)(firstByte & 0b0000_1111);
            additionalBytes = 2;
        }
        else if ((firstByte & 0b1111_1000) == 0b1111_0000)
        {
            codePoint = (uint)(firstByte & 0b0000_0111);
            additionalBytes = 3;
        }
        else
        {
            ThrowInvalidUTF8Sequence();
            return 0;
        }

        if (index + additionalBytes >= len)
            ThrowInvalidUTF8Sequence();

        for (int i = 1; i <= additionalBytes; i++)
        {
            index++;
            byte nextByte = ptr[index];
            if ((nextByte & 0b1100_0000) != 0b1000_0000)
                ThrowInvalidUTF8Sequence();

            codePoint = (codePoint << 6) | (uint)(nextByte & 0b0011_1111);
        }

        index++;
        return codePoint;
    }

    private static void ThrowInvalidUTF8Sequence()
    {
        throw new InvalidOperationException("Invalid UTF-8 sequence.");
    }
}
