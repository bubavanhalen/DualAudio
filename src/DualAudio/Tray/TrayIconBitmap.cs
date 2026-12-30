using System.Buffers.Binary;
using System.IO.Compression;

namespace DualAudio.Tray;

/// <summary>
/// Pure-C# programmatic 32x32 DualAudio tray icon renderer and minimal PNG/BGRA encoder.
/// Zero external assets, zero reflection, 100% Native AOT compatible across Windows, Linux, and macOS.
/// </summary>
internal static class TrayIconBitmap
{
    public const int IconSize = 32;

    /// <summary>
    /// Renders a 32x32 RGBA bitmap representing DualAudio (circular badge with dual Bluetooth/audio arcs).
    /// Green badge when actively routing, slate-blue badge when stopped.
    /// </summary>
    public static byte[] RenderRgba(bool isLive, int size = IconSize)
    {
        var rgba = new byte[size * size * 4];
        float center = (size - 1) * 0.5f;
        float outerR = size * 0.46f;

        // Emerald (#10B981) when live, vivid blue (#2563EB) when idle — high contrast on light & dark panels.
        byte bgR = isLive ? (byte)0x10 : (byte)0x25;
        byte bgG = isLive ? (byte)0xB9 : (byte)0x63;
        byte bgB = isLive ? (byte)0x81 : (byte)0xEB;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - center;
                float dy = y - center;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));

                // Smooth anti-aliased circular badge alpha.
                float badgeAlpha = Math.Clamp(outerR + 0.6f - dist, 0f, 1f);
                if (badgeAlpha <= 0f)
                {
                    continue;
                }

                // Draw crisp white dual-output icon inside the badge:
                // Headphone headband arc + two earcups (left & right) + dual center wave dot.
                float nx = dx / outerR; // -1..1
                float ny = dy / outerR; // -1..1

                bool isGlyph = false;

                // Top headband arc: radius ~0.58, upper half (ny <= 0.10).
                float rNorm = MathF.Sqrt((nx * nx) + (ny * ny));
                if (ny <= 0.12f && MathF.Abs(rNorm - 0.56f) <= 0.11f)
                {
                    isGlyph = true;
                }

                // Left & right earcups (representing Output A & Output B).
                if (MathF.Abs(MathF.Abs(nx) - 0.52f) <= 0.16f && ny >= 0.02f && ny <= 0.54f)
                {
                    isGlyph = true;
                }

                // Center twin audio dots (two simultaneous streams).
                float dotLeft = MathF.Sqrt(((nx + 0.16f) * (nx + 0.16f)) + ((ny - 0.24f) * (ny - 0.24f)));
                float dotRight = MathF.Sqrt(((nx - 0.16f) * (nx - 0.16f)) + ((ny - 0.24f) * (ny - 0.24f)));
                if (dotLeft <= 0.11f || dotRight <= 0.11f)
                {
                    isGlyph = true;
                }

                int idx = ((y * size) + x) * 4;
                if (isGlyph)
                {
                    rgba[idx] = 0xFF;
                    rgba[idx + 1] = 0xFF;
                    rgba[idx + 2] = 0xFF;
                    rgba[idx + 3] = (byte)(badgeAlpha * 255f);
                }
                else
                {
                    rgba[idx] = bgR;
                    rgba[idx + 1] = bgG;
                    rgba[idx + 2] = bgB;
                    rgba[idx + 3] = (byte)(badgeAlpha * 255f);
                }
            }
        }

        return rgba;
    }

    /// <summary>
    /// Converts top-down RGBA pixels into top-down BGRA pixels suitable for Win32 32-bit DIB HICON creation.
    /// </summary>
    public static byte[] RenderBgra(bool isLive, int size = IconSize)
    {
        byte[] rgba = RenderRgba(isLive, size);
        for (int i = 0; i < rgba.Length; i += 4)
        {
            (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
        }

        return rgba;
    }

    /// <summary>
    /// Encodes a 32-bit RGBA bitmap as a valid PNG byte array (used for macOS NSImage and Linux AppIndicator/GTK).
    /// </summary>
    public static byte[] EncodePng(bool isLive, int size = IconSize)
    {
        byte[] rgba = RenderRgba(isLive, size);
        int stride = size * 4;
        byte[] rawScanlines = new byte[(stride + 1) * size];

        for (int y = 0; y < size; y++)
        {
            int dstRow = y * (stride + 1);
            rawScanlines[dstRow] = 0; // Filter type 0 (None)
            Buffer.BlockCopy(rgba, y * stride, rawScanlines, dstRow + 1, stride);
        }

        byte[] compressed;
        using (var zlibOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zlibOut, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(rawScanlines, 0, rawScanlines.Length);
            }

            compressed = zlibOut.ToArray();
        }

        using var png = new MemoryStream(512 + compressed.Length);
        // PNG signature
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // IHDR chunk
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], size);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), size);
        ihdr[8] = 8;  // Bit depth 8
        ihdr[9] = 6;  // Color type 6 (RGBA)
        ihdr[10] = 0; // Compression
        ihdr[11] = 0; // Filter
        ihdr[12] = 0; // Interlace
        WriteChunk(png, "IHDR"u8, ihdr);

        // IDAT chunk
        WriteChunk(png, "IDAT"u8, compressed);

        // IEND chunk
        WriteChunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty);

        return png.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        output.Write(lenBytes);
        output.Write(type);
        output.Write(data);

        uint crc = ComputeCrc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        return crc ^ 0xFFFF_FFFFu;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            crc ^= bytes[i];
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : (crc >> 1);
            }
        }

        return crc;
    }
}
