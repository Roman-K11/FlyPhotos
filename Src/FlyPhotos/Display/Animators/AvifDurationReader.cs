using System;
using System.Buffers.Binary;

namespace FlyPhotos.Display.Animators;

/// <summary>
/// Lightweight reader for the total animation duration of an AVIF file.
/// Parses only the ISOBMFF box structure (no frame decoding) and reads the duration
/// declared in the Movie Header box (<c>moov/mvhd</c>).
///
/// Returns <c>null</c> when:
/// <list type="bullet">
///   <item>the file is not a valid ISOBMFF container (no <c>ftyp</c>);</item>
///   <item>no <c>moov/mvhd</c> is present (still AVIF, or fragmented stream);</item>
///   <item><c>mvhd.timescale == 0</c> or <c>mvhd.duration == 0</c> (fMP4 with duration in fragments);</item>
///   <item>the file is malformed and parsing fails.</item>
/// </list>
/// Fragmented AVIF (<c>moof/traf/trun</c>) is not handled — returning null makes the caller
/// fall back to the standard behaviour, which is correct.
/// </summary>
internal static class AvifDurationReader
{
    private static ReadOnlySpan<byte> FtypTag => "ftyp"u8;
    private static ReadOnlySpan<byte> MoovTag => "moov"u8;
    private static ReadOnlySpan<byte> MvhdTag => "mvhd"u8;

    /// <summary>
    /// Reads the total animation duration from an AVIF file, or returns <c>null</c> when it
    /// cannot be determined.
    /// </summary>
    public static TimeSpan? Read(byte[] fileData)
    {
        if (fileData is null || fileData.Length < 16) return null;

        try
        {
            // The first top-level box in a valid ISOBMFF file is 'ftyp'.
            if (!fileData.AsSpan(4, 4).SequenceEqual(FtypTag)) return null;

            int offset = 0;
            while (offset + 8 <= fileData.Length)
            {
                if (!TryReadBoxHeader(fileData, offset, out var boxSize, out var headerSize, out var boxType))
                    return null;

                if (boxSize < (uint)headerSize || (long)offset + boxSize > fileData.Length) return null;

                if (boxType.SequenceEqual(MoovTag))
                    return ReadMvhd(fileData, offset + headerSize, offset + (int)boxSize);

                offset += (int)boxSize;
            }
        }
        catch
        {
            // Any malformed structure -> fall back to null.
        }

        return null;
    }

    private static TimeSpan? ReadMvhd(byte[] data, int start, int end)
    {
        int offset = start;
        while (offset + 8 <= end)
        {
            if (!TryReadBoxHeader(data, offset, out var boxSize, out var headerSize, out var boxType))
                return null;
            if (boxSize < (uint)headerSize || (long)offset + boxSize > end) return null;

            if (boxType.SequenceEqual(MvhdTag))
            {
                var dataStart = offset + headerSize;
                var dataSize = (int)boxSize - headerSize;
                if (dataSize < 4) return null;

                byte version = data[dataStart];

                // mvhd layout (after size+type):
                //   [0]      version
                //   [1..3]   flags
                //   v0: [4..7] creation, [8..11] modification, [12..15] timescale(u32), [16..19] duration(u32)
                //   v1: [4..11] creation, [12..19] modification, [20..23] timescale(u32), [24..31] duration(u64)
                if (version == 0)
                {
                    if (dataSize < 20) return null;
                    uint timescale = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(dataStart + 12, 4));
                    uint duration = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(dataStart + 16, 4));
                    if (timescale == 0 || duration == 0) return null;
                    return TimeSpan.FromSeconds((double)duration / timescale);
                }

                if (version == 1)
                {
                    if (dataSize < 32) return null;
                    uint timescale = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(dataStart + 20, 4));
                    ulong duration = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(dataStart + 24, 8));
                    if (timescale == 0 || duration == 0) return null;
                    return TimeSpan.FromSeconds((double)duration / timescale);
                }

                return null; // Unknown version -> conservative.
            }

            offset += (int)boxSize;
        }
        return null;
    }

    private static bool TryReadBoxHeader(byte[] data, int offset,
        out uint boxSize, out int headerSize, out ReadOnlySpan<byte> boxType)
    {
        boxSize = 0;
        headerSize = 0;
        boxType = default;
        if (offset + 8 > data.Length) return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        boxType = data.AsSpan(offset + 4, 4);

        if (size32 == 0)
        {
            // Box extends to end of file.
            boxSize = (uint)(data.Length - offset);
            headerSize = 8;
            return true;
        }

        if (size32 == 1)
        {
            // Extended size: size=1, then 64-bit large size at offset+8..+15.
            if (offset + 16 > data.Length) return false;
            ulong largeSize = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset + 8, 8));
            if (largeSize > int.MaxValue) return false;
            boxSize = (uint)largeSize;
            headerSize = 16;
            return true;
        }

        if (size32 < 8) return false;
        boxSize = size32;
        headerSize = 8;
        return true;
    }
}