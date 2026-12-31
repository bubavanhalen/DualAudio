using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DualAudio.Audio;

/// <summary>
/// Zero-allocation, SIMD-accelerated audio sample decoding and channel remapping helpers
/// for normalizing arbitrary loopback capture formats into 32-bit IEEE float frames.
/// </summary>
public static class AudioFormatNormalizer
{
    private const float InvSqrt2 = 0.70710678f;
    private const float SurroundScale = 0.65f;

    /// <summary>
    /// Converts interleaved raw bytes in <paramref name="sourceFormat"/> into interleaved 32-bit
    /// floating-point samples in <paramref name="destination"/> without allocating.
    /// Returns the number of frames written.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ConvertToFloat32(
        ReadOnlySpan<byte> sourceBytes,
        AudioSampleFormat sourceFormat,
        Span<float> destination)
    {
        AudioDecoderPlan plan = new(sourceFormat);
        return ConvertToFloat32(sourceBytes, in plan, destination);
    }

    /// <summary>
    /// Converts interleaved raw bytes using a precomputed <see cref="AudioDecoderPlan"/> into
    /// interleaved 32-bit floating-point samples in <paramref name="destination"/> without allocating.
    /// Returns the number of frames written.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ConvertToFloat32(
        ReadOnlySpan<byte> sourceBytes,
        in AudioDecoderPlan plan,
        Span<float> destination)
    {
        if (!plan.IsValid || sourceBytes.IsEmpty)
        {
            return 0;
        }

        int maxFrames = plan.ComputeMaxFrames(sourceBytes.Length, destination.Length);
        if (maxFrames <= 0)
        {
            return 0;
        }

        int sampleCount = plan.ChannelShift >= 0
            ? maxFrames << plan.ChannelShift
            : maxFrames * plan.Channels;

        switch (plan.Encoding)
        {
            case AudioSampleEncoding.Float32:
            {
                nuint byteCount = (nuint)(uint)sampleCount * sizeof(float);
                if (byteCount > (nuint)(uint)sourceBytes.Length)
                {
                    ThrowSourceOutOfRange();
                }

                ref byte srcRef = ref MemoryMarshal.GetReference(sourceBytes);
                ref float dstRef = ref MemoryMarshal.GetReference(destination);
                ref byte dstByteRef = ref Unsafe.As<float, byte>(ref dstRef);

                if (BitConverter.IsLittleEndian)
                {
                    if (!OverlapsFast(ref srcRef, byteCount, ref dstByteRef, byteCount))
                    {
                        CopyFloatsNonOverlapping(
                            ref Unsafe.As<byte, float>(ref srcRef),
                            ref dstRef,
                            sampleCount);
                    }
                    else
                    {
                        sourceBytes[..(int)byteCount].CopyTo(MemoryMarshal.AsBytes(destination[..sampleCount]));
                    }
                }
                else
                {
                    ConvertFloat32BigEndian(sourceBytes[..(int)byteCount], destination[..sampleCount]);
                }

                return maxFrames;
            }

            case AudioSampleEncoding.Pcm16:
            {
                nuint srcByteCount = (nuint)(uint)sampleCount * sizeof(short);
                if (srcByteCount > (nuint)(uint)sourceBytes.Length)
                {
                    ThrowSourceOutOfRange();
                }

                ref byte srcRef = ref MemoryMarshal.GetReference(sourceBytes);
                ref float dstRef = ref MemoryMarshal.GetReference(destination);
                ref byte dstByteRef = ref Unsafe.As<float, byte>(ref dstRef);

                if (!OverlapsFast(ref srcRef, srcByteCount, ref dstByteRef, (nuint)(uint)sampleCount * sizeof(float)))
                {
                    ConvertPcm16ToFloat32(
                        ref Unsafe.As<byte, short>(ref srcRef),
                        ref dstRef,
                        sampleCount);
                }
                else
                {
                    ReadOnlySpan<byte> srcSlice = sourceBytes[..(int)srcByteCount];
                    ConvertPcm16Overlapping(srcSlice, MemoryMarshal.AsBytes(destination[..sampleCount]), destination[..sampleCount]);
                }

                return maxFrames;
            }

            case AudioSampleEncoding.Pcm32:
            {
                nuint byteCount = (nuint)(uint)sampleCount * sizeof(int);
                if (byteCount > (nuint)(uint)sourceBytes.Length)
                {
                    ThrowSourceOutOfRange();
                }

                ref byte srcRef = ref MemoryMarshal.GetReference(sourceBytes);
                ref float dstRef = ref MemoryMarshal.GetReference(destination);
                ref byte dstByteRef = ref Unsafe.As<float, byte>(ref dstRef);

                if (!OverlapsFast(ref srcRef, byteCount, ref dstByteRef, byteCount))
                {
                    ConvertPcm32ToFloat32(
                        ref Unsafe.As<byte, int>(ref srcRef),
                        ref dstRef,
                        sampleCount);
                }
                else
                {
                    ReadOnlySpan<byte> srcSlice = sourceBytes[..(int)byteCount];
                    ConvertPcm32Overlapping(srcSlice, MemoryMarshal.AsBytes(destination[..sampleCount]), destination[..sampleCount]);
                }

                return maxFrames;
            }

            case AudioSampleEncoding.Pcm24:
            {
                nuint srcByteCount = (nuint)(uint)sampleCount * 3;
                if (srcByteCount > (nuint)(uint)sourceBytes.Length)
                {
                    ThrowSourceOutOfRange();
                }

                ref byte srcRef = ref MemoryMarshal.GetReference(sourceBytes);
                ref float dstRef = ref MemoryMarshal.GetReference(destination);
                ref byte dstByteRef = ref Unsafe.As<float, byte>(ref dstRef);

                if (!OverlapsFast(ref srcRef, srcByteCount, ref dstByteRef, (nuint)(uint)sampleCount * sizeof(float)))
                {
                    ConvertPcm24ToFloat32(sourceBytes[..(int)srcByteCount], destination[..sampleCount]);
                }
                else
                {
                    ReadOnlySpan<byte> srcSlice = sourceBytes[..(int)srcByteCount];
                    ConvertPcm24Overlapping(srcSlice, MemoryMarshal.AsBytes(destination[..sampleCount]), destination[..sampleCount]);
                }

                return maxFrames;
            }

            case AudioSampleEncoding.Pcm8:
            {
                nuint srcByteCount = (uint)sampleCount;
                if (srcByteCount > (nuint)(uint)sourceBytes.Length)
                {
                    ThrowSourceOutOfRange();
                }

                ref byte srcRef = ref MemoryMarshal.GetReference(sourceBytes);
                ref float dstRef = ref MemoryMarshal.GetReference(destination);
                ref byte dstByteRef = ref Unsafe.As<float, byte>(ref dstRef);
                const float scale = 1.0f / 128.0f;

                if (!OverlapsFast(ref srcRef, srcByteCount, ref dstByteRef, (nuint)(uint)sampleCount * sizeof(float)))
                {
                    for (int i = 0; i < sampleCount; i++)
                    {
                        Unsafe.Add(ref dstRef, i) = (Unsafe.Add(ref srcRef, i) - 128) * scale;
                    }
                }
                else
                {
                    ReadOnlySpan<byte> srcSlice = sourceBytes[..(int)srcByteCount];
                    ConvertPcm8Overlapping(srcSlice, MemoryMarshal.AsBytes(destination[..sampleCount]), destination[..sampleCount]);
                }

                return maxFrames;
            }

            default:
                destination[..sampleCount].Clear();
                return maxFrames;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool OverlapsFast(ref byte first, nuint firstBytes, ref byte second, nuint secondBytes)
    {
        nuint offset = (nuint)Unsafe.ByteOffset(ref first, ref second);
        return offset < firstBytes || (nuint)(0 - offset) < secondBytes;
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void CopyFloatsNonOverlapping(ref float src, ref float dst, int count)
    {
        nuint i = 0;
        nuint len = (nuint)count;

        if (Avx.IsSupported)
        {
            while (i + 32 <= len)
            {
                Vector256<float> v0 = Vector256.LoadUnsafe(ref src, i);
                Vector256<float> v1 = Vector256.LoadUnsafe(ref src, i + 8);
                Vector256<float> v2 = Vector256.LoadUnsafe(ref src, i + 16);
                Vector256<float> v3 = Vector256.LoadUnsafe(ref src, i + 24);
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 8);
                v2.StoreUnsafe(ref dst, i + 16);
                v3.StoreUnsafe(ref dst, i + 24);
                i += 32;
            }

            while (i + 8 <= len)
            {
                Vector256.LoadUnsafe(ref src, i).StoreUnsafe(ref dst, i);
                i += 8;
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            while (i + 16 <= len)
            {
                Vector128<float> v0 = Vector128.LoadUnsafe(ref src, i);
                Vector128<float> v1 = Vector128.LoadUnsafe(ref src, i + 4);
                Vector128<float> v2 = Vector128.LoadUnsafe(ref src, i + 8);
                Vector128<float> v3 = Vector128.LoadUnsafe(ref src, i + 12);
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 4);
                v2.StoreUnsafe(ref dst, i + 8);
                v3.StoreUnsafe(ref dst, i + 12);
                i += 16;
            }

            while (i + 4 <= len)
            {
                Vector128.LoadUnsafe(ref src, i).StoreUnsafe(ref dst, i);
                i += 4;
            }
        }

        for (; i < len; i++)
        {
            Unsafe.Add(ref dst, i) = Unsafe.Add(ref src, i);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertFloat32BigEndian(ReadOnlySpan<byte> sourceBytes, Span<float> destination)
    {
        Span<byte> dstBytes = MemoryMarshal.AsBytes(destination);
        if (sourceBytes.Overlaps(dstBytes, out int byteOffset) && byteOffset > 0)
        {
            for (int i = destination.Length - 1; i >= 0; i--)
            {
                destination[i] = BinaryPrimitives.ReadSingleLittleEndian(sourceBytes.Slice(i * 4, 4));
            }
        }
        else
        {
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = BinaryPrimitives.ReadSingleLittleEndian(sourceBytes.Slice(i * 4, 4));
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertPcm16Overlapping(ReadOnlySpan<byte> srcSlice, Span<byte> dstBytes, Span<float> destination)
    {
        srcSlice.Overlaps(dstBytes, out int byteOffset);
        if (byteOffset < 0)
        {
            ThrowPartialOverlap();
        }

        const float scale = 1.0f / 32768.0f;
        for (int i = destination.Length - 1; i >= 0; i--)
        {
            destination[i] = BinaryPrimitives.ReadInt16LittleEndian(srcSlice.Slice(i * 2, 2)) * scale;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertPcm24Overlapping(ReadOnlySpan<byte> srcSlice, Span<byte> dstBytes, Span<float> destination)
    {
        srcSlice.Overlaps(dstBytes, out int byteOffset);
        if (byteOffset < 0)
        {
            ThrowPartialOverlap();
        }

        const float scale = 1.0f / 8388608.0f;
        for (int i = destination.Length - 1; i >= 0; i--)
        {
            int byteIndex = i * 3;
            int raw = srcSlice[byteIndex]
                | (srcSlice[byteIndex + 1] << 8)
                | ((sbyte)srcSlice[byteIndex + 2] << 16);
            destination[i] = raw * scale;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertPcm32Overlapping(ReadOnlySpan<byte> srcSlice, Span<byte> dstBytes, Span<float> destination)
    {
        const float scale = 1.0f / 2147483648.0f;
        srcSlice.Overlaps(dstBytes, out int byteOffset);
        if (byteOffset >= 0)
        {
            for (int i = destination.Length - 1; i >= 0; i--)
            {
                destination[i] = BinaryPrimitives.ReadInt32LittleEndian(srcSlice.Slice(i * 4, 4)) * scale;
            }
        }
        else
        {
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = BinaryPrimitives.ReadInt32LittleEndian(srcSlice.Slice(i * 4, 4)) * scale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConvertPcm8Overlapping(ReadOnlySpan<byte> srcSlice, Span<byte> dstBytes, Span<float> destination)
    {
        srcSlice.Overlaps(dstBytes, out int byteOffset);
        if (byteOffset < 0)
        {
            ThrowPartialOverlap();
        }

        const float scale = 1.0f / 128.0f;
        for (int i = destination.Length - 1; i >= 0; i--)
        {
            destination[i] = (srcSlice[i] - 128) * scale;
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertPcm16ToFloat32(ref short srcRef, ref float dstRef, int length)
    {
        const float scale16 = 1.0f / 32768.0f;
        nuint i = 0;
        nuint len = (nuint)length;

        if (BitConverter.IsLittleEndian)
        {
            if (Avx2.IsSupported)
            {
                Vector256<float> scaleVec = Vector256.Create(scale16);

                while (i + 32 <= len)
                {
                    Vector256<int> lo0 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i));
                    (Avx.ConvertToVector256Single(lo0) * scaleVec).StoreUnsafe(ref dstRef, i);

                    Vector256<int> hi0 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i + 8));
                    (Avx.ConvertToVector256Single(hi0) * scaleVec).StoreUnsafe(ref dstRef, i + 8);

                    Vector256<int> lo1 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i + 16));
                    (Avx.ConvertToVector256Single(lo1) * scaleVec).StoreUnsafe(ref dstRef, i + 16);

                    Vector256<int> hi1 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i + 24));
                    (Avx.ConvertToVector256Single(hi1) * scaleVec).StoreUnsafe(ref dstRef, i + 24);
                    i += 32;
                }

                while (i + 8 <= len)
                {
                    Vector256<int> v = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i));
                    (Avx.ConvertToVector256Single(v) * scaleVec).StoreUnsafe(ref dstRef, i);
                    i += 8;
                }
            }
            else if (Sse2.IsSupported)
            {
                // Placing each signed 16-bit sample into the upper 16 bits of int32 (s << 16)
                // preserves all 16 bits (including sign) exactly in float32's 24-bit mantissa;
                // multiplying by 2^-31 is bit-for-bit identical to (float)s * 2^-15 without psrad.
                Vector128<short> zero = Vector128<short>.Zero;
                Vector128<float> scaleVec = Vector128.Create(1.0f / 2147483648.0f);

                while (i + 16 <= len)
                {
                    Vector128<short> v0 = Vector128.LoadUnsafe(ref srcRef, i);
                    Vector128<short> v1 = Vector128.LoadUnsafe(ref srcRef, i + 8);

                    Vector128<int> lo0 = Sse2.UnpackLow(zero, v0).AsInt32();
                    Vector128<int> hi0 = Sse2.UnpackHigh(zero, v0).AsInt32();
                    Vector128<int> lo1 = Sse2.UnpackLow(zero, v1).AsInt32();
                    Vector128<int> hi1 = Sse2.UnpackHigh(zero, v1).AsInt32();

                    (Sse2.ConvertToVector128Single(lo0) * scaleVec).StoreUnsafe(ref dstRef, i);
                    (Sse2.ConvertToVector128Single(hi0) * scaleVec).StoreUnsafe(ref dstRef, i + 4);
                    (Sse2.ConvertToVector128Single(lo1) * scaleVec).StoreUnsafe(ref dstRef, i + 8);
                    (Sse2.ConvertToVector128Single(hi1) * scaleVec).StoreUnsafe(ref dstRef, i + 12);
                    i += 16;
                }

                while (i + 8 <= len)
                {
                    Vector128<short> v = Vector128.LoadUnsafe(ref srcRef, i);
                    Vector128<int> lo = Sse2.UnpackLow(zero, v).AsInt32();
                    Vector128<int> hi = Sse2.UnpackHigh(zero, v).AsInt32();

                    (Sse2.ConvertToVector128Single(lo) * scaleVec).StoreUnsafe(ref dstRef, i);
                    (Sse2.ConvertToVector128Single(hi) * scaleVec).StoreUnsafe(ref dstRef, i + 4);
                    i += 8;
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> scaleVec = Vector128.Create(scale16);
                while (i + 8 <= len)
                {
                    Vector128<short> raw = Vector128.LoadUnsafe(ref srcRef, i);
                    (Vector128<int> lo, Vector128<int> hi) = Vector128.Widen(raw);
                    (Vector128.ConvertToSingle(lo) * scaleVec).StoreUnsafe(ref dstRef, i);
                    (Vector128.ConvertToSingle(hi) * scaleVec).StoreUnsafe(ref dstRef, i + 4);
                    i += 8;
                }
            }

            for (; i < len; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i) * scale16;
            }
        }
        else
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<short, byte>(ref srcRef),
                length * sizeof(short));
            for (int idx = 0; idx < length; idx++)
            {
                Unsafe.Add(ref dstRef, idx) = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(idx * 2, 2)) * scale16;
            }
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertPcm24ToFloat32(ReadOnlySpan<byte> sourceBytes, Span<float> destination)
    {
        const float scale = 1.0f / 8388608.0f;
        ref byte srcRef = ref MemoryMarshal.GetReference(sourceBytes);
        ref float dstRef = ref MemoryMarshal.GetReference(destination);
        int length = destination.Length;
        int byteIndex = 0;
        for (int i = 0; i < length; i++)
        {
            int raw = Unsafe.Add(ref srcRef, byteIndex)
                | (Unsafe.Add(ref srcRef, byteIndex + 1) << 8)
                | ((sbyte)Unsafe.Add(ref srcRef, byteIndex + 2) << 16);
            Unsafe.Add(ref dstRef, i) = raw * scale;
            byteIndex += 3;
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertPcm32ToFloat32(ref int srcRef, ref float dstRef, int length)
    {
        const float scale = 1.0f / 2147483648.0f;
        nuint i = 0;
        nuint len = (nuint)length;

        if (BitConverter.IsLittleEndian)
        {
            if (Avx.IsSupported)
            {
                Vector256<float> scaleVec = Vector256.Create(scale);

                // Direct load-to-convert lets RyuJIT fold memory operands into vcvtdq2ps ymm, [mem].
                while (i + 32 <= len)
                {
                    (Avx.ConvertToVector256Single(Vector256.LoadUnsafe(ref srcRef, i)) * scaleVec).StoreUnsafe(ref dstRef, i);
                    (Avx.ConvertToVector256Single(Vector256.LoadUnsafe(ref srcRef, i + 8)) * scaleVec).StoreUnsafe(ref dstRef, i + 8);
                    (Avx.ConvertToVector256Single(Vector256.LoadUnsafe(ref srcRef, i + 16)) * scaleVec).StoreUnsafe(ref dstRef, i + 16);
                    (Avx.ConvertToVector256Single(Vector256.LoadUnsafe(ref srcRef, i + 24)) * scaleVec).StoreUnsafe(ref dstRef, i + 24);
                    i += 32;
                }

                while (i + 8 <= len)
                {
                    (Avx.ConvertToVector256Single(Vector256.LoadUnsafe(ref srcRef, i)) * scaleVec).StoreUnsafe(ref dstRef, i);
                    i += 8;
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> scaleVec = Vector128.Create(scale);

                while (i + 8 <= len)
                {
                    (Vector128.ConvertToSingle(Vector128.LoadUnsafe(ref srcRef, i)) * scaleVec).StoreUnsafe(ref dstRef, i);
                    (Vector128.ConvertToSingle(Vector128.LoadUnsafe(ref srcRef, i + 4)) * scaleVec).StoreUnsafe(ref dstRef, i + 4);
                    i += 8;
                }

                while (i + 4 <= len)
                {
                    (Vector128.ConvertToSingle(Vector128.LoadUnsafe(ref srcRef, i)) * scaleVec).StoreUnsafe(ref dstRef, i);
                    i += 4;
                }
            }

            for (; i < len; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i) * scale;
            }
        }
        else
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<int, byte>(ref srcRef),
                length * sizeof(int));
            for (int idx = 0; idx < length; idx++)
            {
                Unsafe.Add(ref dstRef, idx) = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(idx * 4, 4)) * scale;
            }
        }
    }

    /// <summary>
    /// Remaps interleaved float32 frames from <paramref name="sourceChannels"/> to
    /// <paramref name="targetChannels"/> without allocating.
    /// Supports mono-to-stereo upmix, stereo-to-mono downmix, 5.1/7.1 surround downmix to stereo,
    /// and arbitrary N-channel normalization.
    /// </summary>
    [RealtimeAudio]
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

        ulong requiredSrc = (ulong)(uint)frameCount * (uint)sourceChannels;
        ulong requiredDst = (ulong)(uint)frameCount * (uint)targetChannels;
        if (requiredSrc > (ulong)(uint)source.Length || requiredDst > (ulong)(uint)destination.Length)
        {
            ThrowFrameCountOutOfRange();
        }

        ref float srcRef = ref MemoryMarshal.GetReference(source);
        ref float dstRef = ref MemoryMarshal.GetReference(destination);
        ref byte srcBytes = ref Unsafe.As<float, byte>(ref srcRef);
        ref byte dstBytes = ref Unsafe.As<float, byte>(ref dstRef);
        nuint srcByteLen = (nuint)requiredSrc * sizeof(float);
        nuint dstByteLen = (nuint)requiredDst * sizeof(float);

        if (sourceChannels == targetChannels)
        {
            if (!OverlapsFast(ref srcBytes, srcByteLen, ref dstBytes, dstByteLen))
            {
                CopyFloatsNonOverlapping(ref srcRef, ref dstRef, (int)requiredSrc);
            }
            else
            {
                source[..(int)requiredSrc].CopyTo(destination[..(int)requiredDst]);
            }

            return;
        }

        if (OverlapsFast(ref srcBytes, srcByteLen, ref dstBytes, dstByteLen))
        {
            RemapChannelsOverlapping(
                source[..(int)requiredSrc],
                sourceChannels,
                destination[..(int)requiredDst],
                targetChannels,
                frameCount);
            return;
        }

        if (sourceChannels == 1 && targetChannels == 2)
        {
            RemapMonoToStereo(ref srcRef, ref dstRef, frameCount);
            return;
        }

        if (sourceChannels == 2 && targetChannels == 1)
        {
            RemapStereoToMono(ref srcRef, ref dstRef, frameCount);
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
                    sum += Unsafe.Add(ref srcRef, src + ch);
                }

                Unsafe.Add(ref dstRef, frame) = sum * invChannels;
            }

            return;
        }

        if (targetChannels == 2 && sourceChannels >= 6)
        {
            // Standard WAVE_FORMAT_EXTENSIBLE channel order:
            // 0=FL, 1=FR, 2=FC, 3=LFE, 4=BL, 5=BR, (6=SL, 7=SR for 7.1).
            if (sourceChannels == 6)
            {
                Remap51ToStereo(ref srcRef, ref dstRef, frameCount);
            }
            else if (sourceChannels == 8)
            {
                Remap71ToStereo(ref srcRef, ref dstRef, frameCount);
            }
            else
            {
                RemapSurroundGeneric(ref srcRef, sourceChannels, ref dstRef, frameCount);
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
                float mono = Unsafe.Add(ref srcRef, src);
                Unsafe.Add(ref dstRef, dst) = mono;
                if (targetChannels > 1)
                {
                    Unsafe.Add(ref dstRef, dst + 1) = mono;
                }

                for (int ch = 2; ch < targetChannels; ch++)
                {
                    Unsafe.Add(ref dstRef, dst + ch) = 0f;
                }
            }
            else
            {
                for (int ch = 0; ch < copyChannels; ch++)
                {
                    Unsafe.Add(ref dstRef, dst + ch) = Unsafe.Add(ref srcRef, src + ch);
                }

                for (int ch = copyChannels; ch < targetChannels; ch++)
                {
                    Unsafe.Add(ref dstRef, dst + ch) = 0f;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RemapChannelsOverlapping(
        ReadOnlySpan<float> source,
        int sourceChannels,
        Span<float> destination,
        int targetChannels,
        int frameCount)
    {
        source.Overlaps(destination, out int elementOffset);

        // Expanding in-place (dst >= src) is safe backwards; shrinking in-place (dst <= src) is safe forwards.
        bool backwards;
        if (targetChannels >= sourceChannels && elementOffset >= 0)
        {
            backwards = true;
        }
        else if (targetChannels <= sourceChannels && elementOffset <= 0)
        {
            backwards = false;
        }
        else
        {
            ThrowPartialOverlap();
            return;
        }

        int start = backwards ? frameCount - 1 : 0;
        int end = backwards ? -1 : frameCount;
        int step = backwards ? -1 : 1;

        if (sourceChannels == 1 && targetChannels == 2)
        {
            for (int f = start; f != end; f += step)
            {
                float mono = source[f];
                int dst = f * 2;
                destination[dst] = mono;
                destination[dst + 1] = mono;
            }

            return;
        }

        if (sourceChannels == 2 && targetChannels == 1)
        {
            for (int f = start; f != end; f += step)
            {
                int src = f * 2;
                destination[f] = (source[src] + source[src + 1]) * 0.5f;
            }

            return;
        }

        if (targetChannels == 1)
        {
            float invChannels = 1.0f / sourceChannels;
            for (int f = start; f != end; f += step)
            {
                int src = f * sourceChannels;
                float sum = 0f;
                for (int ch = 0; ch < sourceChannels; ch++)
                {
                    sum += source[src + ch];
                }

                destination[f] = sum * invChannels;
            }

            return;
        }

        if (targetChannels == 2 && sourceChannels >= 6)
        {
            bool hasSide = sourceChannels >= 8;
            for (int f = start; f != end; f += step)
            {
                int src = f * sourceChannels;
                float fl = source[src];
                float fr = source[src + 1];
                float fc = source[src + 2];
                float bl = source[src + 4];
                float br = source[src + 5];

                float left = fl + (InvSqrt2 * fc) + (InvSqrt2 * bl);
                float right = fr + (InvSqrt2 * fc) + (InvSqrt2 * br);

                if (hasSide)
                {
                    left += InvSqrt2 * source[src + 6];
                    right += InvSqrt2 * source[src + 7];
                }

                int dst = f * 2;
                destination[dst] = ClampFiniteSample(left * SurroundScale);
                destination[dst + 1] = ClampFiniteSample(right * SurroundScale);
            }

            return;
        }

        int copyChannels = Math.Min(sourceChannels, targetChannels);
        for (int f = start; f != end; f += step)
        {
            int src = f * sourceChannels;
            int dst = f * targetChannels;

            if (sourceChannels == 1)
            {
                float mono = source[src];
                for (int ch = targetChannels - 1; ch >= 2; ch--)
                {
                    destination[dst + ch] = 0f;
                }

                if (targetChannels > 1)
                {
                    destination[dst + 1] = mono;
                }

                destination[dst] = mono;
            }
            else if (backwards)
            {
                for (int ch = targetChannels - 1; ch >= copyChannels; ch--)
                {
                    destination[dst + ch] = 0f;
                }

                for (int ch = copyChannels - 1; ch >= 0; ch--)
                {
                    destination[dst + ch] = source[src + ch];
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float ClampFiniteSample(float value)
    {
        if (value > 1.0f) return 1.0f;
        if (value < -1.0f) return -1.0f;
        return float.IsNaN(value) ? 0.0f : value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<float> ClampFiniteAvx(
        Vector256<float> value,
        Vector256<float> minV,
        Vector256<float> maxV)
    {
        Vector256<float> clamped = Avx.Min(Avx.Max(value, minV), maxV);
        return Avx.And(clamped, Avx.Compare(value, value, FloatComparisonMode.OrderedEqualNonSignaling));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<float> ClampFiniteSse(
        Vector128<float> value,
        Vector128<float> minV,
        Vector128<float> maxV)
    {
        Vector128<float> clamped = Sse.Min(Sse.Max(value, minV), maxV);
        return Sse.And(clamped, Sse.CompareEqual(value, value));
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RemapMonoToStereo(ref float srcRef, ref float dstRef, int frameCount)
    {
        nuint f = 0;
        nuint count = (nuint)frameCount;

        if (Sse.IsSupported)
        {
            while (f + 4 <= count)
            {
                Vector128<float> v = Vector128.LoadUnsafe(ref srcRef, f);
                Sse.UnpackLow(v, v).StoreUnsafe(ref dstRef, f * 2);
                Sse.UnpackHigh(v, v).StoreUnsafe(ref dstRef, (f * 2) + 4);
                f += 4;
            }
        }

        for (; f < count; f++)
        {
            float mono = Unsafe.Add(ref srcRef, f);
            nuint dst = f * 2;
            Unsafe.Add(ref dstRef, dst) = mono;
            Unsafe.Add(ref dstRef, dst + 1) = mono;
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RemapStereoToMono(ref float srcRef, ref float dstRef, int frameCount)
    {
        nuint f = 0;
        nuint count = (nuint)frameCount;

        if (Sse.IsSupported)
        {
            Vector128<float> half = Vector128.Create(0.5f);
            while (f + 4 <= count)
            {
                Vector128<float> a = Vector128.LoadUnsafe(ref srcRef, f * 2);
                Vector128<float> b = Vector128.LoadUnsafe(ref srcRef, (f * 2) + 4);
                Vector128<float> left = Sse.Shuffle(a, b, 0x88);
                Vector128<float> right = Sse.Shuffle(a, b, 0xDD);
                ((left + right) * half).StoreUnsafe(ref dstRef, f);
                f += 4;
            }
        }

        for (; f < count; f++)
        {
            nuint src = f * 2;
            Unsafe.Add(ref dstRef, f) = (Unsafe.Add(ref srcRef, src) + Unsafe.Add(ref srcRef, src + 1)) * 0.5f;
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Remap51ToStereo(ref float srcRef, ref float dstRef, int frameCount)
    {
        int remaining = frameCount;
        ref float src = ref srcRef;
        ref float dst = ref dstRef;

        if (Avx.IsSupported)
        {
            Vector256<float> scale = Vector256.Create(SurroundScale);
            Vector256<float> invSqrt2Scale = Vector256.Create(InvSqrt2 * SurroundScale);
            Vector256<float> minV = Vector256.Create(-1.0f);
            Vector256<float> maxV = Vector256.Create(1.0f);

            // 2x unrolled AVX+FMA using memory-folded vinsertf128 with interleaved half-pair
            // scheduling so FP arithmetic on frames 0..3 overlaps shuffles/loads on frames 4..7.
            while (remaining >= 8)
            {
                Vector256<float> a0 = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 0).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 12),
                    1);
                Vector256<float> b0 = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 4).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 16),
                    1);
                Vector256<float> c0 = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 8).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 20),
                    1);

                Vector256<float> flFr0 = Avx.Blend(a0, b0, 0b1100_1100);
                Vector256<float> blBr0 = Avx.Blend(b0, c0, 0b1100_1100);
                Vector256<float> fc0 = Avx.Shuffle(a0, c0, 0x0A);

                Vector256<float> a1 = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 24).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 36),
                    1);
                Vector256<float> b1 = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 28).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 40),
                    1);
                Vector256<float> c1 = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 32).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 44),
                    1);

                Vector256<float> flFr1 = Avx.Blend(a1, b1, 0b1100_1100);
                Vector256<float> blBr1 = Avx.Blend(b1, c1, 0b1100_1100);
                Vector256<float> fc1 = Avx.Shuffle(a1, c1, 0x0A);

                Vector256<float> sur0 = fc0 + blBr0;
                Vector256<float> sur1 = fc1 + blBr1;

                Vector256<float> scaled0 = Fma.IsSupported
                    ? Fma.MultiplyAdd(invSqrt2Scale, sur0, flFr0 * scale)
                    : (flFr0 * scale) + (invSqrt2Scale * sur0);
                Vector256<float> scaled1 = Fma.IsSupported
                    ? Fma.MultiplyAdd(invSqrt2Scale, sur1, flFr1 * scale)
                    : (flFr1 * scale) + (invSqrt2Scale * sur1);

                ClampFiniteAvx(scaled0, minV, maxV).StoreUnsafe(ref dst, 0);
                ClampFiniteAvx(scaled1, minV, maxV).StoreUnsafe(ref dst, 8);

                src = ref Unsafe.Add(ref src, 48);
                dst = ref Unsafe.Add(ref dst, 16);
                remaining -= 8;
            }

            if (remaining >= 4)
            {
                Vector256<float> a = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 0).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 12),
                    1);
                Vector256<float> b = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 4).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 16),
                    1);
                Vector256<float> c = Avx.InsertVector128(
                    Vector128.LoadUnsafe(ref src, 8).ToVector256Unsafe(),
                    Vector128.LoadUnsafe(ref src, 20),
                    1);

                Vector256<float> flFr = Avx.Blend(a, b, 0b1100_1100);
                Vector256<float> blBr = Avx.Blend(b, c, 0b1100_1100);
                Vector256<float> fc = Avx.Shuffle(a, c, 0x0A);

                Vector256<float> sur = fc + blBr;
                Vector256<float> scaled = Fma.IsSupported
                    ? Fma.MultiplyAdd(invSqrt2Scale, sur, flFr * scale)
                    : (flFr * scale) + (invSqrt2Scale * sur);

                ClampFiniteAvx(scaled, minV, maxV).StoreUnsafe(ref dst, 0);
                src = ref Unsafe.Add(ref src, 24);
                dst = ref Unsafe.Add(ref dst, 8);
                remaining -= 4;
            }

            if (remaining == 0)
            {
                return;
            }
        }
        else if (Sse.IsSupported)
        {
            Vector128<float> scale = Vector128.Create(SurroundScale);
            Vector128<float> invSqrt2Scale = Vector128.Create(InvSqrt2 * SurroundScale);
            Vector128<float> minV = Vector128.Create(-1.0f);
            Vector128<float> maxV = Vector128.Create(1.0f);

            while (remaining >= 4)
            {
                Vector128<float> a0 = Vector128.LoadUnsafe(ref src, 0);
                Vector128<float> b0 = Vector128.LoadUnsafe(ref src, 4);
                Vector128<float> c0 = Vector128.LoadUnsafe(ref src, 8);

                Vector128<float> flFr0 = Sse41.IsSupported ? Sse41.Blend(a0, b0, 0b1100) : Sse.Shuffle(a0, b0, 0xE4);
                Vector128<float> blBr0 = Sse41.IsSupported ? Sse41.Blend(b0, c0, 0b1100) : Sse.Shuffle(b0, c0, 0xE4);
                Vector128<float> fc0 = Sse.Shuffle(a0, c0, 0x0A);

                Vector128<float> a1 = Vector128.LoadUnsafe(ref src, 12);
                Vector128<float> b1 = Vector128.LoadUnsafe(ref src, 16);
                Vector128<float> c1 = Vector128.LoadUnsafe(ref src, 20);

                Vector128<float> flFr1 = Sse41.IsSupported ? Sse41.Blend(a1, b1, 0b1100) : Sse.Shuffle(a1, b1, 0xE4);
                Vector128<float> blBr1 = Sse41.IsSupported ? Sse41.Blend(b1, c1, 0b1100) : Sse.Shuffle(b1, c1, 0xE4);
                Vector128<float> fc1 = Sse.Shuffle(a1, c1, 0x0A);

                Vector128<float> scaled0 = (flFr0 * scale) + (invSqrt2Scale * (fc0 + blBr0));
                Vector128<float> scaled1 = (flFr1 * scale) + (invSqrt2Scale * (fc1 + blBr1));

                ClampFiniteSse(scaled0, minV, maxV).StoreUnsafe(ref dst, 0);
                ClampFiniteSse(scaled1, minV, maxV).StoreUnsafe(ref dst, 4);

                src = ref Unsafe.Add(ref src, 24);
                dst = ref Unsafe.Add(ref dst, 8);
                remaining -= 4;
            }

            if (remaining >= 2)
            {
                Vector128<float> a = Vector128.LoadUnsafe(ref src, 0);
                Vector128<float> b = Vector128.LoadUnsafe(ref src, 4);
                Vector128<float> c = Vector128.LoadUnsafe(ref src, 8);

                Vector128<float> flFr = Sse41.IsSupported ? Sse41.Blend(a, b, 0b1100) : Sse.Shuffle(a, b, 0xE4);
                Vector128<float> blBr = Sse41.IsSupported ? Sse41.Blend(b, c, 0b1100) : Sse.Shuffle(b, c, 0xE4);
                Vector128<float> fc = Sse.Shuffle(a, c, 0x0A);

                Vector128<float> scaled = (flFr * scale) + (invSqrt2Scale * (fc + blBr));
                ClampFiniteSse(scaled, minV, maxV).StoreUnsafe(ref dst, 0);

                src = ref Unsafe.Add(ref src, 12);
                dst = ref Unsafe.Add(ref dst, 4);
                remaining -= 2;
            }

            if (remaining == 0)
            {
                return;
            }
        }

        while (remaining > 0)
        {
            float fl = src;
            float fr = Unsafe.Add(ref src, 1);
            float fc = Unsafe.Add(ref src, 2);
            float bl = Unsafe.Add(ref src, 4);
            float br = Unsafe.Add(ref src, 5);

            float left = fl + (InvSqrt2 * (fc + bl));
            float right = fr + (InvSqrt2 * (fc + br));

            dst = ClampFiniteSample(left * SurroundScale);
            Unsafe.Add(ref dst, 1) = ClampFiniteSample(right * SurroundScale);

            src = ref Unsafe.Add(ref src, 6);
            dst = ref Unsafe.Add(ref dst, 2);
            remaining--;
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Remap71ToStereo(ref float srcRef, ref float dstRef, int frameCount)
    {
        nuint f = 0;
        nuint count = (nuint)frameCount;

        if (Sse.IsSupported)
        {
            Vector128<float> invSqrt2 = Vector128.Create(InvSqrt2);
            Vector128<float> scale = Vector128.Create(SurroundScale);
            Vector128<float> minV = Vector128.Create(-1.0f);
            Vector128<float> maxV = Vector128.Create(1.0f);

            while (f + 2 <= count)
            {
                nuint src = f * 8;
                Vector128<float> v0 = Vector128.LoadUnsafe(ref srcRef, src);      // [fl0, fr0, fc0, lfe0]
                Vector128<float> v1 = Vector128.LoadUnsafe(ref srcRef, src + 4);  // [bl0, br0, sl0, sr0]
                Vector128<float> v2 = Vector128.LoadUnsafe(ref srcRef, src + 8);  // [fl1, fr1, fc1, lfe1]
                Vector128<float> v3 = Vector128.LoadUnsafe(ref srcRef, src + 12); // [bl1, br1, sl1, sr1]

                Vector128<float> flFr = Sse.MoveLowToHigh(v0, v2);
                Vector128<float> fcLfe = Sse.MoveHighToLow(v2, v0);
                Vector128<float> fc = Sse.Shuffle(fcLfe, fcLfe, 0xA0);
                Vector128<float> blBr = Sse.MoveLowToHigh(v1, v3);
                Vector128<float> slSr = Sse.MoveHighToLow(v3, v1);

                Vector128<float> sur = (fc + blBr) + slSr;
                Vector128<float> acc = Fma.IsSupported
                    ? Fma.MultiplyAdd(invSqrt2, sur, flFr)
                    : flFr + (invSqrt2 * sur);

                ClampFiniteSse(acc * scale, minV, maxV).StoreUnsafe(ref dstRef, f * 2);
                f += 2;
            }
        }

        for (; f < count; f++)
        {
            nuint src = f * 8;
            float fl = Unsafe.Add(ref srcRef, src);
            float fr = Unsafe.Add(ref srcRef, src + 1);
            float fc = Unsafe.Add(ref srcRef, src + 2);
            float bl = Unsafe.Add(ref srcRef, src + 4);
            float br = Unsafe.Add(ref srcRef, src + 5);
            float sl = Unsafe.Add(ref srcRef, src + 6);
            float sr = Unsafe.Add(ref srcRef, src + 7);

            float left = fl + (InvSqrt2 * (fc + bl + sl));
            float right = fr + (InvSqrt2 * (fc + br + sr));

            nuint dst = f * 2;
            Unsafe.Add(ref dstRef, dst) = ClampFiniteSample(left * SurroundScale);
            Unsafe.Add(ref dstRef, dst + 1) = ClampFiniteSample(right * SurroundScale);
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RemapSurroundGeneric(
        ref float srcRef,
        int sourceChannels,
        ref float dstRef,
        int frameCount)
    {
        bool hasSide = sourceChannels >= 8;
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
            Unsafe.Add(ref dstRef, dst) = ClampFiniteSample(left * SurroundScale);
            Unsafe.Add(ref dstRef, dst + 1) = ClampFiniteSample(right * SurroundScale);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowSourceOutOfRange() =>
        throw new ArgumentOutOfRangeException("sourceBytes");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFrameCountOutOfRange() =>
        throw new ArgumentOutOfRangeException("frameCount");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowPartialOverlap() =>
        throw new ArgumentException("Source and destination spans must not partially overlap.", "destination");
}
