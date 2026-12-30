// Follows Wabbajack.Compression.BSA/DirectXTexUtil.cs.
// ------------------------------------------------------------------------
// DirectXTex Utility - A simple class for generating DDS Headers
// Copyright(c) 2018 Philip/Scobalula
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.
// ------------------------------------------------------------------------
using System.Buffers.Binary;
using System.Text;

namespace SilverModManager.Games.Bethesda.Archives;

/// <summary>
/// Builds the DDS header that goes in front of a BA2 texture's mip data. The BA2 keeps no header, and an
/// extracted texture is hashed and compared against what the modlist recorded, so the bytes follow the
/// header rules Wabbajack writes (the DirectXTex ones): the legacy pixel format when DDS has one for the
/// DXGI format and a DX10 extension header otherwise.
/// </summary>
internal static class DdsHeader
{
    private const uint HeaderSize = 124;
    private const uint PixelFormatSize = 32;

    private const uint FlagCaps = 0x1, FlagHeight = 0x2, FlagWidth = 0x4, FlagPitch = 0x8, FlagPixelFormat = 0x1000;
    private const uint FlagMipCount = 0x20000, FlagLinearSize = 0x80000;

    private const uint PfAlphaPixels = 0x1, PfAlpha = 0x2, PfFourCc = 0x4, PfRgb = 0x40, PfLuminance = 0x20000, PfBump = 0x80000;

    // DDS_SURFACE_FLAGS_MIPMAP: the MIPMAP caps bit together with COMPLEX.
    private const uint CapsTexture = 0x1000, CapsMipmap = 0x400008;

    private const uint Dx10Texture2D = 3, Dx10MiscCube = 0x4;

    private readonly record struct PixelFormat(uint Flags, uint FourCc, uint Bits, uint R, uint G, uint B, uint A);

    private static uint FourCc(string text) => BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes(text));

    private static PixelFormat Legacy(uint fourCc) => new(PfFourCc, fourCc, 0, 0, 0, 0, 0);

    public static byte[] Build(int width, int height, int mipLevels, uint dxgiFormat, bool isCubeMap)
    {
        var pixelFormat = LegacyPixelFormat(dxgiFormat);
        var (rowPitch, slicePitch, compressed) = Pitch(dxgiFormat, (uint)width, (uint)height);

        var flags = FlagCaps | FlagHeight | FlagWidth | FlagPixelFormat;
        var caps = CapsTexture;
        if (mipLevels > 0) flags |= FlagMipCount;
        if (mipLevels > 1) caps |= CapsMipmap;
        flags |= compressed ? FlagLinearSize : FlagPitch;

        var dx10 = pixelFormat is null;
        var buffer = new byte[4 + HeaderSize + (dx10 ? 20 : 0)];
        "DDS "u8.CopyTo(buffer);

        void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);

        Put(4, HeaderSize);
        Put(8, flags);
        Put(12, (uint)height);
        Put(16, (uint)width);
        Put(20, PitchField(compressed ? slicePitch : rowPitch, compressed, width, height));
        Put(24, 1); // depth
        Put(28, (uint)mipLevels);
        // Eleven reserved words, then the pixel format.
        var pf = pixelFormat ?? Legacy(FourCc("DX10"));
        Put(76, PixelFormatSize);
        Put(80, pf.Flags);
        Put(84, pf.FourCc);
        Put(88, pf.Bits);
        Put(92, pf.R);
        Put(96, pf.G);
        Put(100, pf.B);
        Put(104, pf.A);
        Put(108, caps);

        if (dx10)
        {
            Put(128, dxgiFormat);
            Put(132, Dx10Texture2D);
            Put(136, isCubeMap ? Dx10MiscCube : 0);
            Put(140, 1); // array size: a cube map's six faces count as one
            Put(144, 0);
        }

        return buffer;
    }

    /// <summary>What a DDS header says about the texture that follows it.</summary>
    internal readonly record struct Description(int Width, int Height, int MipLevels, uint DxgiFormat, bool IsCubeMap, int DataOffset);

    private const int LegacyHeaderLength = 128, Dx10HeaderLength = 148;
    private const uint CapsCubeMap = 0x200, CapsAllCubeFaces = 0xFC00, CapsVolume = 0x200000;

    // Names some writers use for formats DirectXTex spells differently.
    private static readonly Dictionary<string, uint> FourCcAliases = new()
    {
        ["ATI1"] = 80,
        ["ATI2"] = 83,
        ["DXT2"] = 74,
        ["DXT4"] = 77,
    };

    /// <summary>
    /// Reads the size, mip count and format a BA2 texture entry records from the start of a DDS file. Fails with the
    /// reason when the bytes are not a DDS this reader understands: a 3D texture, an array, a cube map missing faces,
    /// a pixel format with no DXGI equivalent, or a size a BA2 record cannot hold.
    /// </summary>
    public static bool TryDescribe(ReadOnlySpan<byte> dds, long totalLength, out Description description, out string problem)
    {
        description = default;
        if (dds.Length < LegacyHeaderLength || !dds[..4].SequenceEqual("DDS "u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(dds[4..]) != HeaderSize
            || BinaryPrimitives.ReadUInt32LittleEndian(dds[76..]) != PixelFormatSize)
        {
            problem = "it does not start with a DDS header";
            return false;
        }

        var height = At(dds, 12);
        var width = At(dds, 16);
        var mips = Math.Max(1u, At(dds, 28));
        var caps2 = At(dds, 112);
        if (width is 0 or > ushort.MaxValue || height is 0 or > ushort.MaxValue)
        {
            problem = $"its size is {width} x {height}, which a BA2 record cannot hold";
            return false;
        }

        if (mips > byte.MaxValue)
        {
            problem = $"it has {mips} mip levels, more than a BA2 record can count";
            return false;
        }

        var pixelFormat = new PixelFormat(At(dds, 80), At(dds, 84), At(dds, 88), At(dds, 92), At(dds, 96), At(dds, 100), At(dds, 104));
        uint format;
        bool cube;
        int dataOffset;
        var isDx10 = pixelFormat.Flags == PfFourCc && pixelFormat.FourCc == FourCc("DX10");
        if (isDx10)
        {
            if (dds.Length < Dx10HeaderLength)
            {
                problem = "it ends inside its DX10 header";
                return false;
            }

            format = At(dds, 128);
            if (At(dds, 132) != Dx10Texture2D || At(dds, 140) != 1)
            {
                problem = $"it is not a single 2D texture or cube map (dimension {At(dds, 132)}, array size {At(dds, 140)})";
                return false;
            }

            cube = (At(dds, 136) & Dx10MiscCube) != 0;
            dataOffset = Dx10HeaderLength;
        }
        else
        {
            if ((caps2 & CapsVolume) != 0)
            {
                problem = "it is a 3D texture";
                return false;
            }

            cube = (caps2 & CapsCubeMap) != 0;
            if (cube && (caps2 & CapsAllCubeFaces) != CapsAllCubeFaces)
            {
                problem = "it is a cube map with missing faces";
                return false;
            }

            format = LegacyFormat(pixelFormat);
            dataOffset = LegacyHeaderLength;
        }

        if (format is 0 or > byte.MaxValue)
        {
            problem = format == 0 ? "its pixel format has no DXGI equivalent" : $"its DXGI format {format} does not fit a BA2 record";
            return false;
        }

        // Legacy DDS headers built from a BA2 leave dwCaps2 zero to preserve Wabbajack extraction hashes,
        // so detect an unmarked legacy cube map from its exact six-face payload length.
        if (!isDx10 && !cube && caps2 == 0 && width == height)
            cube = HasSixFacePayload(format, width, height, mips, totalLength - dataOffset);

        description = new Description((int)width, (int)height, (int)mips, format, cube, dataOffset);
        problem = "";
        return true;
    }

    private static bool HasSixFacePayload(uint format, uint width, uint height, uint mipLevels, long pixelBytes)
    {
        if (pixelBytes <= 0 || pixelBytes % 6 != 0) return false;
        var faceBytes = FaceSize(format, width, height, mipLevels);
        return faceBytes > 0 && (ulong)(pixelBytes / 6) == faceBytes;
    }

    private static ulong FaceSize(uint format, uint width, uint height, uint mipLevels)
    {
        ulong total = 0;
        var w = width;
        var h = height;
        for (uint level = 0; level < mipLevels; level++)
        {
            total += Pitch(format, w, h).SlicePitch;
            w = Math.Max(1u, w >> 1);
            h = Math.Max(1u, h >> 1);
        }

        return total;
    }

    private static uint At(ReadOnlySpan<byte> dds, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(dds[offset..]);

    // The inverse of LegacyPixelFormat, so what Build writes reads back as the format it was built for.
    private static uint LegacyFormat(PixelFormat pixelFormat)
    {
        if (pixelFormat.Flags == PfFourCc)
        {
            var name = Encoding.ASCII.GetString(BitConverter.GetBytes(pixelFormat.FourCc));
            if (FourCcAliases.TryGetValue(name, out var alias)) return alias;
        }

        for (uint format = 1; format <= 132; format++)
        {
            if (LegacyPixelFormat(format) is { } candidate && candidate == pixelFormat) return format;
        }

        return 0;
    }

    // The header's pitch/linear-size word is 32 bits. Pitch() works in 64 bits so a larger value is seen here
    // instead of silently wrapping into a smaller, wrong one.
    private static uint PitchField(ulong value, bool linearSize, int width, int height) =>
        value <= uint.MaxValue
            ? (uint)value
            : throw new BethesdaArchiveException(
                $"A {width} x {height} texture is too large for a DDS header: its {(linearSize ? "top-level size" : "row pitch")} is {value} bytes, " +
                "and the header can record at most 4 GiB less one byte.");

    private static PixelFormat? LegacyPixelFormat(uint format) => format switch
    {
        28 => new(PfRgb | PfAlphaPixels, 0, 32, 0xff, 0xff00, 0xff0000, 0xff000000),
        35 => new(PfRgb, 0, 32, 0xffff, 0xffff0000, 0, 0),
        49 => new(PfLuminance | PfAlphaPixels, 0, 16, 0xff, 0, 0, 0xff00),
        56 => new(PfLuminance, 0, 16, 0xffff, 0, 0, 0),
        61 => new(PfLuminance, 0, 8, 0xff, 0, 0, 0),
        65 => new(PfAlpha, 0, 8, 0, 0, 0, 0xff),
        68 => Legacy(FourCc("RGBG")),
        69 => Legacy(FourCc("GRGB")),
        71 => Legacy(FourCc("DXT1")),
        74 => Legacy(FourCc("DXT3")),
        77 => Legacy(FourCc("DXT5")),
        80 => Legacy(FourCc("BC4U")),
        81 => Legacy(FourCc("BC4S")),
        83 => Legacy(FourCc("BC5U")),
        84 => Legacy(FourCc("BC5S")),
        85 => new(PfRgb, 0, 16, 0xf800, 0x7e0, 0x1f, 0),
        86 => new(PfRgb | PfAlphaPixels, 0, 16, 0x7c00, 0x3e0, 0x1f, 0x8000),
        51 => new(PfBump, 0, 16, 0xff, 0xff00, 0, 0),
        31 => new(PfBump, 0, 32, 0xff, 0xff00, 0xff0000, 0xff000000),
        37 => new(PfBump, 0, 32, 0xffff, 0xffff0000, 0, 0),
        87 => new(PfRgb | PfAlphaPixels, 0, 32, 0xff0000, 0xff00, 0xff, 0xff000000),
        88 => new(PfRgb, 0, 32, 0xff0000, 0xff00, 0xff, 0),
        115 => new(PfRgb | PfAlphaPixels, 0, 16, 0xf00, 0xf0, 0xf, 0xf000),
        107 => Legacy(FourCc("YUY2")),
        _ => null,
    };

    // Mirrors DirectXTex ComputePitch. A format it has no rule for gets a pitch of zero, as upstream
    // writes it, rather than failing the whole archive.
    private static (ulong RowPitch, ulong SlicePitch, bool Compressed) Pitch(uint format, uint width, uint height)
    {
        // BC1 and BC4 blocks are 8 bytes, the other BCn blocks 16.
        if (format is >= 70 and <= 84 or >= 94 and <= 99)
        {
            var blockBytes = format is >= 70 and <= 72 or >= 79 and <= 81 ? 8UL : 16UL;
            var row = Math.Max(1UL, (width + 3UL) / 4) * blockBytes;
            return (row, row * Math.Max(1UL, (height + 3UL) / 4), true);
        }

        // Packed YUV: two pixels share a block.
        if (format is 68 or 69 or 107)
        {
            var row = ((width + 1UL) >> 1) * 4;
            return (row, row * height, false);
        }

        if (format is 108 or 109)
        {
            var row = ((width + 1UL) >> 1) * 8;
            return (row, row * height, false);
        }

        // Planar video: the chroma plane follows the luma plane, so the slice is taller than the image.
        if (format is 103 or 106)
        {
            var row = ((width + 1UL) >> 1) * 2;
            return (row, row * (height + ((height + 1UL) >> 1)), false);
        }

        if (format is 104 or 105)
        {
            var row = ((width + 1UL) >> 1) * 4;
            return (row, row * (height + ((height + 1UL) >> 1)), false);
        }

        if (format == 110)
        {
            var row = ((width + 3UL) >> 2) * 4;
            return (row, row * height * 2, false);
        }

        var rowBytes = (width * BitsPerPixel(format) + 7) / 8;
        return (rowBytes, rowBytes * height, false);
    }

    private static ulong BitsPerPixel(uint format) => format switch
    {
        >= 1 and <= 4 => 128,
        >= 5 and <= 8 => 96,
        >= 9 and <= 22 or 102 => 64,
        >= 23 and <= 47 or 67 or >= 87 and <= 93 or 100 or 101 => 32,
        >= 48 and <= 59 or 85 or 86 or 114 or 115 => 16,
        >= 60 and <= 65 or >= 111 and <= 113 => 8,
        66 => 1,
        _ => 0,
    };
}
