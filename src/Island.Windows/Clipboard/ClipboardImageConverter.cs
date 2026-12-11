using System.Buffers.Binary;

namespace Island.Windows.Clipboard;

/// <summary>
/// Converts between packed DIB clipboard data (CF_DIB / CF_DIBV5, no file header) and BMP files.
/// WPF can decode the BMP form, and it is the form SetImage accepts, so the two stay symmetric.
/// </summary>
internal static class ClipboardImageConverter
{
    internal const int BitmapFileHeaderSize = 14;
    internal const int MaxImageBytes = 25 * 1024 * 1024;
    private const int BitmapInfoHeaderSize = 40;
    private const int PngSignatureSize = 8;
    private const uint BI_BITFIELDS = 3;
    private const uint BI_ALPHABITFIELDS = 6;

    /// <summary>
    /// Wraps a packed DIB in a BITMAPFILEHEADER. bfOffBits = 14 + header size + bitfield masks + colour table.
    /// Returns null when the DIB header is malformed or uses a compression this converter does not handle (JPEG/PNG).
    /// </summary>
    public static byte[]? DibToBmp(byte[] dib)
    {
        if (dib is null || dib.Length < BitmapInfoHeaderSize) return null;

        long headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0));
        // BITMAPCOREHEADER (12 bytes, 3-byte palette) is not supported; everything from BITMAPINFOHEADER up is.
        if (headerSize < BitmapInfoHeaderSize || headerSize > dib.Length) return null;

        int bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
        uint colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(32));

        // BI_RGB, BI_RLE8, BI_RLE4, BI_BITFIELDS, BI_ALPHABITFIELDS are fine. BI_JPEG (4) and BI_PNG (5) payloads
        // and unknown values are rejected rather than wrapped into a BMP that no decoder would read.
        if (compression is 4 or 5 or > 6) return null;

        // A 40-byte header with BI_BITFIELDS/BI_ALPHABITFIELDS has the masks after it. V2+ headers carry them inside.
        long bitfieldBytes = 0;
        if (headerSize == BitmapInfoHeaderSize)
        {
            if (compression == BI_BITFIELDS) bitfieldBytes = 12;
            else if (compression == BI_ALPHABITFIELDS) bitfieldBytes = 16;
        }

        long colorCount = colorsUsed != 0 ? colorsUsed : bitCount <= 8 ? 1L << bitCount : 0;
        long colorTableBytes = colorCount * 4;   // RGBQUAD

        long bfOffBits = BitmapFileHeaderSize + headerSize + bitfieldBytes + colorTableBytes;
        if (bfOffBits > BitmapFileHeaderSize + (long)dib.Length) return null;
        if (bfOffBits > int.MaxValue - 1024) return null;

        var bmp = new byte[BitmapFileHeaderSize + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2), (uint)bmp.Length);   // bfSize
        // bytes 6..9: bfReserved1 and bfReserved2, both zero
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10), (uint)bfOffBits);
        dib.CopyTo(bmp, BitmapFileHeaderSize);
        return bmp;
    }

    /// <summary>True when the bytes start with a BMP file header and a plausible info header.</summary>
    public static bool IsBmp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= BitmapFileHeaderSize + BitmapInfoHeaderSize && bytes[0] == (byte)'B' && bytes[1] == (byte)'M';

    /// <summary>Drops the 14-byte BITMAPFILEHEADER so the rest can be placed on the clipboard as CF_DIB.</summary>
    public static byte[] BmpToDib(byte[] bmp) => bmp[BitmapFileHeaderSize..];

    public static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    /// <summary>
    /// Returns a bounded, structurally valid PNG directly. If it is absent or unsafe, lazily reads and converts the
    /// DIB fallback. The callback keeps us from copying an unused DIB when a PNG is available.
    /// </summary>
    public static byte[]? SelectPngOrDib(byte[]? png, Func<byte[]?> readDib)
    {
        ArgumentNullException.ThrowIfNull(readDib);
        if (png is { Length: > 0 and <= MaxImageBytes } && IsSafePng(png)) return png;

        byte[]? dib = readDib();
        return dib is { Length: > 0 and <= MaxImageBytes } ? DibToBmp(dib) : null;
    }

    private static bool IsSafePng(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < PngSignatureSize + 25 + 12 || bytes[0] != 0x89 || bytes[1] != 0x50 ||
            bytes[2] != 0x4E || bytes[3] != 0x47 || bytes[4] != 0x0D || bytes[5] != 0x0A ||
            bytes[6] != 0x1A || bytes[7] != 0x0A)
            return false;

        int offset = PngSignatureSize;
        bool hasHeader = false;
        bool hasPalette = false;
        bool hasData = false;
        bool dataEnded = false;
        byte colorType = 0;

        while (offset <= bytes.Length - 12)
        {
            uint chunkLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            long chunkEnd = (long)offset + 12 + chunkLength;
            if (chunkEnd > bytes.Length) return false;

            ReadOnlySpan<byte> chunkType = bytes.Slice(offset + 4, 4);
            ReadOnlySpan<byte> chunk = bytes.Slice(offset + 8, (int)chunkLength);
            bool isPalette = chunkType.SequenceEqual("PLTE"u8);
            bool isData = chunkType.SequenceEqual("IDAT"u8);
            bool isEnd = chunkType.SequenceEqual("IEND"u8);

            if (isPalette)
            {
                if (hasData || hasPalette || chunkLength is < 3 or > 768 || chunkLength % 3 != 0) return false;
                hasPalette = true;
            }

            if (!hasHeader)
            {
                if (!chunkType.SequenceEqual("IHDR"u8) || chunkLength != 13) return false;
                uint width = BinaryPrimitives.ReadUInt32BigEndian(chunk[..4]);
                uint height = BinaryPrimitives.ReadUInt32BigEndian(chunk.Slice(4, 4));
                byte bitDepth = chunk[8];
                colorType = chunk[9];
                if (width == 0 || height == 0 || !IsValidPngFormat(bitDepth, colorType) ||
                    chunk[10] != 0 || chunk[11] != 0 || chunk[12] > 1 ||
                    !FitsDecodedBitmap(width, height, bitDepth, colorType))
                    return false;
                hasHeader = true;
            }
            else if (chunkType.SequenceEqual("IHDR"u8))
            {
                return false;
            }

            if (isData)
            {
                if (dataEnded || chunkLength == 0 || (colorType == 3 && !hasPalette)) return false;
                hasData = true;
            }
            else if (hasData && !isEnd)
            {
                dataEnded = true;
            }

            bool knownCriticalChunk = chunkType.SequenceEqual("IHDR"u8) || isPalette || isData || isEnd;
            if (!knownCriticalChunk && chunkType[0] is >= (byte)'A' and <= (byte)'Z') return false;

            if (isEnd)
                return chunkLength == 0 && hasData && chunkEnd == bytes.Length;

            offset = (int)chunkEnd;
        }

        return false;
    }

    private static bool IsValidPngFormat(byte bitDepth, byte colorType) => colorType switch
    {
        0 => bitDepth is 1 or 2 or 4 or 8 or 16,
        2 => bitDepth is 8 or 16,
        3 => bitDepth is 1 or 2 or 4 or 8,
        4 => bitDepth is 8 or 16,
        6 => bitDepth is 8 or 16,
        _ => false,
    };

    private static bool FitsDecodedBitmap(uint width, uint height, byte bitDepth, byte colorType)
    {
        int bitsPerPixel = colorType switch
        {
            0 => bitDepth,
            2 => bitDepth * 3,
            3 => 8,  // Indexed PNGs are expanded to at least one byte per pixel by WPF.
            4 => bitDepth * 2,
            6 => bitDepth * 4,
            _ => int.MaxValue,
        };

        ulong rowBits = (ulong)width * (uint)bitsPerPixel;
        ulong rowBytes = (rowBits + 7) / 8;
        ulong paddedRowBytes = (rowBytes + 3) & ~3UL;
        ulong paletteBytes = colorType == 3 ? 1024UL : 0UL; // worst-case BMP palette
        ulong availablePixelBytes = (ulong)MaxImageBytes - 54 - paletteBytes;
        return paddedRowBytes <= availablePixelBytes / height;
    }
}
