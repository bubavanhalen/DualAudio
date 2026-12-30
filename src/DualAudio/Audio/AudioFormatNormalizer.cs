using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace DualAudio.Audio;

/// <summary>
/// Zero-allocation, SIMD-accelerated audio sample decoding and channel remapping helpers
/// for normalizing arbitrary WASAPI loopback capture formats into 32-bit IEEE float frames.
/// </summary>
public static class AudioFormatNormalizer
{
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private const float InvSqrt2 = 0.70710678f;

    /// <summary>
    /// Returns true if <paramref name="format"/> carries 32-bit IEEE floating-point samples.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsIeeeFloat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return format.BitsPerSample == 32;
        }

        if (format is WaveFormatExtensible extensible)
        {
            return extensible.SubFormat == SubtypeIeeeFloat && format.BitsPerSample == 32;
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="format"/> carries linear integer PCM samples.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsPcm(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.Pcm)
        {
            return true;
        }

        if (format is WaveFormatExtensible extensible)
        {
            return extensible.SubFormat == SubtypePcm;
        }

        return false;
    }

    /// <summary>
    /// Converts interleaved raw bytes in <paramref name="sourceFormat"/> into interleaved 32-bit
    /// floating-point samples in <paramref name="destination"/> without allocating.
    /// Returns the number of frames written.
    /// </summary>
    public static int ConvertToFloat32(
        ReadOnlySpan<byte> sourceBytes,
        WaveFormat sourceFormat,
        Span<float> destination)
    {
        int channels = sourceFormat.Channels;
        int blockAlign = sourceFormat.BlockAlign;
        if (channels <= 0 || blockAlign <= 0 || sourceBytes.IsEmpty)
        {
            return 0;
        }

        int maxFrames = Math.Min(sourceBytes.Length / blockAlign, destination.Length / channels);
        if (maxFrames <= 0)
        {
            return 0;
        }

        int sampleCount = maxFrames * channels;

        if (IsIeeeFloat(sourceFormat))
        {
            ReadOnlySpan<float> sourceFloats = MemoryMarshal.Cast<byte, float>(sourceBytes[..(sampleCount * 4)]);
            sourceFloats.CopyTo(destination);
            return maxFrames;
        }

        if (!IsPcm(sourceFormat))
        {
            destination[..sampleCount].Clear();
            return maxFrames;
        }

        switch (sourceFormat.BitsPerSample)
        {
            case 16:
                ConvertPcm16ToFloat32(
                    MemoryMarshal.Cast<byte, short>(sourceBytes[..(sampleCount * 2)]),
                    destination[..sampleCount]);
                return maxFrames;

            case 24:
                ConvertPcm24ToFloat32(sourceBytes[..(sampleCount * 3)], destination[..sampleCount]);
                return maxFrames;

            case 32:
                ConvertPcm32ToFloat32(
                    MemoryMarshal.Cast<byte, int>(sourceBytes[..(sampleCount * 4)]),
                    destination[..sampleCount]);
                return maxFrames;

            case 8:
            {
                const float scale = 1.0f / 128.0f;
                for (int i = 0; i < sampleCount; i++)
                {
                    destination[i] = (sourceBytes[i] - 128) * scale;
                }

                return maxFrames;
            }

            default:
                destination[..sampleCount].Clear();
                return maxFrames;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertPcm16ToFloat32(ReadOnlySpan<short> pcm16, Span<float> destination)
    {
        const float scale = 1.0f / 32768.0f;
        int i = 0;
        int length = pcm16.Length;

        if (Vector.IsHardwareAccelerated && length >= Vector<short>.Count)
        {
            int shortWidth = Vector<short>.Count;
            int floatWidth = Vector<float>.Count;
            var scaleVec = new Vector<float>(scale);
            int vectorLimit = length - shortWidth;

            while (i <= vectorLimit)
            {
                var raw = new Vector<short>(pcm16.Slice(i, shortWidth));
                Vector.Widen(raw, out Vector<int> lowInt, out Vector<int> highInt);
                (Vector.ConvertToSingle(lowInt) * scaleVec).CopyTo(destination.Slice(i, floatWidth));
                (Vector.ConvertToSingle(highInt) * scaleVec).CopyTo(destination.Slice(i + floatWidth, floatWidth));
                i += shortWidth;
            }
        }

        for (; i < length; i++)
        {
            destination[i] = pcm16[i] * scale;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertPcm24ToFloat32(ReadOnlySpan<byte> sourceBytes, Span<float> destination)
    {
        const float scale = 1.0f / 8388608.0f;
        int byteIndex = 0;
        for (int i = 0; i < destination.Length; i++)
        {
            int raw = sourceBytes[byteIndex]
                | (sourceBytes[byteIndex + 1] << 8)
                | ((sbyte)sourceBytes[byteIndex + 2] << 16);
            destination[i] = raw * scale;
            byteIndex += 3;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertPcm32ToFloat32(ReadOnlySpan<int> pcm32, Span<float> destination)
    {
        const float scale = 1.0f / 2147483648.0f;
        int i = 0;
        int length = pcm32.Length;

        if (BitConverter.IsLittleEndian && Vector.IsHardwareAccelerated && length >= Vector<int>.Count)
        {
            int width = Vector<int>.Count;
            var scaleVec = new Vector<float>(scale);
            int vectorLimit = length - width;

            while (i <= vectorLimit)
            {
                var raw = new Vector<int>(pcm32.Slice(i, width));
                (Vector.ConvertToSingle(raw) * scaleVec).CopyTo(destination.Slice(i, width));
                i += width;
            }
        }

        if (BitConverter.IsLittleEndian)
        {
            for (; i < length; i++)
            {
                destination[i] = pcm32[i] * scale;
            }
        }
        else
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(pcm32);
            for (; i < length; i++)
            {
                destination[i] = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i * 4, 4)) * scale;
            }
        }
    }

    /// <summary>
    /// Remaps interleaved float32 frames from <paramref name="sourceChannels"/> to
    /// <paramref name="targetChannels"/> without allocating.
    /// Supports mono-to-stereo upmix, stereo-to-mono downmix, 5.1/7.1 surround downmix to stereo,
    /// and arbitrary N-channel normalization.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void RemapChannels(
        ReadOnlySpan<float> source,
        int sourceChannels,
        Span<float> destination,
        int targetChannels,
        int frameCount)
    {
        if (frameCount <= 0 || sourceChannels <= 0 || targetChannels <= 0)
        {
            return;
        }

        source = source[..(frameCount * sourceChannels)];
        destination = destination[..(frameCount * targetChannels)];

        if (sourceChannels == targetChannels)
        {
            source.CopyTo(destination);
            return;
        }

        if (sourceChannels == 1 && targetChannels == 2)
        {
            for (int frame = 0; frame < frameCount; frame++)
            {
                float mono = source[frame];
                int dst = frame * 2;
                destination[dst] = mono;
                destination[dst + 1] = mono;
            }

            return;
        }

        if (sourceChannels == 2 && targetChannels == 1)
        {
            for (int frame = 0; frame < frameCount; frame++)
            {
                int src = frame * 2;
                destination[frame] = (source[src] + source[src + 1]) * 0.5f;
            }

            return;
        }

        if (targetChannels == 1)
        {
            float invChannels = 1.0f / sourceChannels;
            for (int frame = 0; frame < frameCount; frame++)
            {
                int src = frame * sourceChannels;
                float sum = 0f;
                for (int ch = 0; ch < sourceChannels; ch++)
                {
                    sum += source[src + ch];
                }

                destination[frame] = sum * invChannels;
            }

            return;
        }

        if (targetChannels == 2 && sourceChannels >= 6)
        {
            // Standard Windows WAVE_FORMAT_EXTENSIBLE channel order:
            // 0=FL, 1=FR, 2=FC, 3=LFE, 4=BL, 5=BR, (6=SL, 7=SR for 7.1).
            bool hasSide = sourceChannels >= 8;
            const float surroundScale = 0.65f;
            ref float srcRef = ref MemoryMarshal.GetReference(source);
            ref float dstRef = ref MemoryMarshal.GetReference(destination);

            for (int frame = 0; frame < frameCount; frame++)
            {
                int src = frame * sourceChannels;
                float fl = Unsafe.Add(ref srcRef, src);
                float fr = Unsafe.Add(ref srcRef, src + 1);
                float fc = Unsafe.Add(ref srcRef, src + 2);
                float bl = Unsafe.Add(ref srcRef, src + 4);
                float br = Unsafe.Add(ref srcRef, src + 5);

                float left = fl + (InvSqrt2 * fc) + (InvSqrt2 * bl);
                float right = fr + (InvSqrt2 * fc) + (InvSqrt2 * br);

                if (hasSide)
                {
                    left += InvSqrt2 * Unsafe.Add(ref srcRef, src + 6);
                    right += InvSqrt2 * Unsafe.Add(ref srcRef, src + 7);
                }

                int dst = frame * 2;
                Unsafe.Add(ref dstRef, dst) = Math.Clamp(left * surroundScale, -1.0f, 1.0f);
                Unsafe.Add(ref dstRef, dst + 1) = Math.Clamp(right * surroundScale, -1.0f, 1.0f);
            }

            return;
        }

        int copyChannels = Math.Min(sourceChannels, targetChannels);
        for (int frame = 0; frame < frameCount; frame++)
        {
            int src = frame * sourceChannels;
            int dst = frame * targetChannels;

            if (sourceChannels == 1)
            {
                float mono = source[src];
                destination[dst] = mono;
                if (targetChannels > 1)
                {
                    destination[dst + 1] = mono;
                }

                for (int ch = 2; ch < targetChannels; ch++)
                {
                    destination[dst + ch] = 0f;
                }
            }
            else
            {
                for (int ch = 0; ch < copyChannels; ch++)
                {
                    destination[dst + ch] = source[src + ch];
                }

                for (int ch = copyChannels; ch < targetChannels; ch++)
                {
                    destination[dst + ch] = 0f;
                }
            }
        }
    }
}
