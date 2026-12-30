using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace DualAudio.Audio;

/// <summary>
/// Zero-allocation, SIMD-vectorized polyphase Kaiser-windowed sinc audio resampler.
/// Uses contiguous de-interleaved per-channel history buffers and 256-phase precomputed
/// filter banks for high-quality, ultra-low-latency sample-rate conversion (e.g., 48 kHz ↔ 44.1 kHz,
/// 48 kHz → 16 kHz Bluetooth HFP) with 0 B steady-state heap allocations.
/// </summary>
public sealed class SimdSincResampler
{
    private const int PhaseCount = 256;
    private const double KaiserBeta = 6.0;

    private readonly int _channels;
    private readonly int _taps;
    private readonly double _step; // input frames consumed per output frame (sourceRate / outputRate)
    private readonly float[] _phaseTable; // PhaseCount * _taps contiguous coefficients

    // De-interleaved per-channel contiguous history buffers: [history (_taps) | new input frames].
    private float[][] _channelBuffers;
    private int _channelCapacity;

    // Reusable interleaved scratch buffer for pulling frames from the ring buffer.
    private float[] _interleavedScratch;

    private double _fractionalPos;

    public SimdSincResampler(int sourceSampleRate, int outputSampleRate, int channels, int initialMaxOutputFrames = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);

        SourceSampleRate = sourceSampleRate;
        OutputSampleRate = outputSampleRate;
        _channels = channels;
        _step = (double)sourceSampleRate / outputSampleRate;

        // 16 taps (4x Vector128) for standard rates like 48k <-> 44.1k (~0.17 ms latency);
        // 32 taps (8x Vector128) for steeper downsampling like 48k -> 16k HFP.
        _taps = _step > 1.5 ? 32 : 16;

        _phaseTable = BuildPolyphaseKaiserTable(_taps, PhaseCount, _step);

        int maxInputFrames = ComputeRequiredInputFrames(Math.Max(1024, initialMaxOutputFrames)) + 16;
        _channelCapacity = _taps + maxInputFrames;
        _channelBuffers = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            _channelBuffers[ch] = new float[_channelCapacity];
        }

        _interleavedScratch = new float[maxInputFrames * channels];
        _fractionalPos = 0.0;
    }

    public int SourceSampleRate { get; }

    public int OutputSampleRate { get; }

    public int Channels => _channels;

    public int TapCount => _taps;

    /// <summary>
    /// Clears filter history and fractional phase without allocating.
    /// </summary>
    public void Reset()
    {
        for (int ch = 0; ch < _channels; ch++)
        {
            Array.Clear(_channelBuffers[ch], 0, _taps);
        }

        _fractionalPos = 0.0;
    }

    /// <summary>
    /// Returns the exact number of new input frames required to produce <paramref name="outputFrames"/>
    /// output frames from the current fractional phase, and provides a pre-allocated interleaved scratch buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PrepareInput(int outputFrames, out Span<float> interleavedInputBuffer)
    {
        int neededInputFrames = ComputeRequiredInputFrames(outputFrames);
        int requiredHistoryCap = _taps + neededInputFrames;
        if (requiredHistoryCap > _channelCapacity)
        {
            GrowBuffers(requiredHistoryCap, neededInputFrames);
        }

        int requiredInterleaved = neededInputFrames * _channels;
        if (requiredInterleaved > _interleavedScratch.Length)
        {
            _interleavedScratch = new float[requiredInterleaved];
        }

        interleavedInputBuffer = _interleavedScratch.AsSpan(0, requiredInterleaved);
        return neededInputFrames;
    }

    /// <summary>
    /// Resamples <paramref name="inputFrames"/> interleaved input frames from the scratch buffer returned by
    /// <see cref="PrepareInput"/> into <paramref name="outputInterleaved"/> (<paramref name="outputFrames"/> frames).
    /// Zero heap allocations in steady state.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Process(int inputFrames, Span<float> outputInterleaved, int outputFrames)
    {
        if (outputFrames <= 0)
        {
            return;
        }

        int historyLen = _taps;
        DeinterleaveIntoChannelBuffers(inputFrames, historyLen);

        double pos = _fractionalPos;
        double step = _step;
        int taps = _taps;
        ref float coeffBase = ref MemoryMarshal.GetArrayDataReference(_phaseTable);

        if (_channels == 2)
        {
            ProcessStereo(
                ref MemoryMarshal.GetArrayDataReference(_channelBuffers[0]),
                ref MemoryMarshal.GetArrayDataReference(_channelBuffers[1]),
                ref coeffBase,
                ref MemoryMarshal.GetReference(outputInterleaved),
                outputFrames,
                taps,
                ref pos,
                step);
        }
        else if (_channels == 1)
        {
            ProcessMono(
                ref MemoryMarshal.GetArrayDataReference(_channelBuffers[0]),
                ref coeffBase,
                ref MemoryMarshal.GetReference(outputInterleaved),
                outputFrames,
                taps,
                ref pos,
                step);
        }
        else
        {
            ProcessMultiChannel(
                ref coeffBase,
                ref MemoryMarshal.GetReference(outputInterleaved),
                outputFrames,
                taps,
                ref pos,
                step);
        }

        // Preserve trailing _taps samples as overlap history for the next block without dropping a single input frame.
        int consumedWhole = (int)pos;
        if (consumedWhole > inputFrames)
        {
            consumedWhole = inputFrames;
        }

        for (int ch = 0; ch < _channels; ch++)
        {
            float[] buf = _channelBuffers[ch];
            buf.AsSpan(consumedWhole, historyLen).CopyTo(buf.AsSpan(0, historyLen));
        }

        _fractionalPos = pos - consumedWhole;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ComputeRequiredInputFrames(int outputFrames)
    {
        if (outputFrames <= 0)
        {
            return 0;
        }

        return (int)Math.Floor(_fractionalPos + (outputFrames * _step));
    }

    private void GrowBuffers(int newChannelCapacity, int neededInputFrames)
    {
        int historyLen = _taps;
        int grownCap = Math.Max(newChannelCapacity, _channelCapacity * 2);
        for (int ch = 0; ch < _channels; ch++)
        {
            var next = new float[grownCap];
            _channelBuffers[ch].AsSpan(0, historyLen).CopyTo(next);
            _channelBuffers[ch] = next;
        }

        _channelCapacity = grownCap;
        int interleavedLen = Math.Max(neededInputFrames * _channels, _interleavedScratch.Length * 2);
        _interleavedScratch = new float[interleavedLen];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DeinterleaveIntoChannelBuffers(int inputFrames, int historyLen)
    {
        if (inputFrames <= 0)
        {
            return;
        }

        ref float src = ref MemoryMarshal.GetArrayDataReference(_interleavedScratch);

        if (_channels == 2)
        {
            ref float dstL = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_channelBuffers[0]), historyLen);
            ref float dstR = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_channelBuffers[1]), historyLen);

            int i = 0;
            for (; i < inputFrames; i++)
            {
                int pair = i * 2;
                Unsafe.Add(ref dstL, i) = Unsafe.Add(ref src, pair);
                Unsafe.Add(ref dstR, i) = Unsafe.Add(ref src, pair + 1);
            }

            return;
        }

        if (_channels == 1)
        {
            _interleavedScratch.AsSpan(0, inputFrames).CopyTo(_channelBuffers[0].AsSpan(historyLen, inputFrames));
            return;
        }

        int channels = _channels;
        for (int f = 0; f < inputFrames; f++)
        {
            int frameBase = f * channels;
            int dstIndex = historyLen + f;
            for (int ch = 0; ch < channels; ch++)
            {
                _channelBuffers[ch][dstIndex] = Unsafe.Add(ref src, frameBase + ch);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ProcessStereo(
        ref float leftHist,
        ref float rightHist,
        ref float coeffBase,
        ref float output,
        int outputFrames,
        int taps,
        ref double pos,
        double step)
    {
        double localPos = pos;

        if (taps == 16)
        {
            for (int f = 0; f < outputFrames; f++)
            {
                int intPos = (int)localPos;
                int phase = (int)((localPos - intPos) * PhaseCount);
                if ((uint)phase >= PhaseCount)
                {
                    phase = PhaseCount - 1;
                }

                ref float c = ref Unsafe.Add(ref coeffBase, phase * 16);
                ref float l = ref Unsafe.Add(ref leftHist, intPos);
                ref float r = ref Unsafe.Add(ref rightHist, intPos);

                Dot16Stereo(ref l, ref r, ref c, out float outL, out float outR);

                int outIdx = f * 2;
                Unsafe.Add(ref output, outIdx) = outL;
                Unsafe.Add(ref output, outIdx + 1) = outR;
                localPos += step;
            }
        }
        else
        {
            for (int f = 0; f < outputFrames; f++)
            {
                int intPos = (int)localPos;
                int phase = (int)((localPos - intPos) * PhaseCount);
                if ((uint)phase >= PhaseCount)
                {
                    phase = PhaseCount - 1;
                }

                ref float c = ref Unsafe.Add(ref coeffBase, phase * taps);
                ref float l = ref Unsafe.Add(ref leftHist, intPos);
                ref float r = ref Unsafe.Add(ref rightHist, intPos);

                int outIdx = f * 2;
                Unsafe.Add(ref output, outIdx) = DotSimd(ref l, ref c, taps);
                Unsafe.Add(ref output, outIdx + 1) = DotSimd(ref r, ref c, taps);
                localPos += step;
            }
        }

        pos = localPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ProcessMono(
        ref float hist,
        ref float coeffBase,
        ref float output,
        int outputFrames,
        int taps,
        ref double pos,
        double step)
    {
        double localPos = pos;

        for (int f = 0; f < outputFrames; f++)
        {
            int intPos = (int)localPos;
            int phase = (int)((localPos - intPos) * PhaseCount);
            if ((uint)phase >= PhaseCount)
            {
                phase = PhaseCount - 1;
            }

            ref float c = ref Unsafe.Add(ref coeffBase, phase * taps);
            ref float h = ref Unsafe.Add(ref hist, intPos);
            Unsafe.Add(ref output, f) = DotSimd(ref h, ref c, taps);
            localPos += step;
        }

        pos = localPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ProcessMultiChannel(
        ref float coeffBase,
        ref float output,
        int outputFrames,
        int taps,
        ref double pos,
        double step)
    {
        double localPos = pos;
        int channels = _channels;

        for (int f = 0; f < outputFrames; f++)
        {
            int intPos = (int)localPos;
            int phase = (int)((localPos - intPos) * PhaseCount);
            if ((uint)phase >= PhaseCount)
            {
                phase = PhaseCount - 1;
            }

            ref float c = ref Unsafe.Add(ref coeffBase, phase * taps);
            int outBase = f * channels;
            for (int ch = 0; ch < channels; ch++)
            {
                ref float h = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_channelBuffers[ch]), intPos);
                Unsafe.Add(ref output, outBase + ch) = DotSimd(ref h, ref c, taps);
            }

            localPos += step;
        }

        pos = localPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dot16Stereo(
        ref float left,
        ref float right,
        ref float coeffs,
        out float sumLeft,
        out float sumRight)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<float> c0 = Vector256.LoadUnsafe(ref coeffs, 0);
            Vector256<float> c1 = Vector256.LoadUnsafe(ref coeffs, 8);

            Vector256<float> l = (Vector256.LoadUnsafe(ref left, 0) * c0) + (Vector256.LoadUnsafe(ref left, 8) * c1);
            Vector256<float> r = (Vector256.LoadUnsafe(ref right, 0) * c0) + (Vector256.LoadUnsafe(ref right, 8) * c1);

            sumLeft = Vector256.Sum(l);
            sumRight = Vector256.Sum(r);
            return;
        }

        Vector128<float> k0 = Vector128.LoadUnsafe(ref coeffs, 0);
        Vector128<float> k1 = Vector128.LoadUnsafe(ref coeffs, 4);
        Vector128<float> k2 = Vector128.LoadUnsafe(ref coeffs, 8);
        Vector128<float> k3 = Vector128.LoadUnsafe(ref coeffs, 12);

        Vector128<float> accL0 = (Vector128.LoadUnsafe(ref left, 0) * k0) + (Vector128.LoadUnsafe(ref left, 4) * k1);
        Vector128<float> accL1 = (Vector128.LoadUnsafe(ref left, 8) * k2) + (Vector128.LoadUnsafe(ref left, 12) * k3);

        Vector128<float> accR0 = (Vector128.LoadUnsafe(ref right, 0) * k0) + (Vector128.LoadUnsafe(ref right, 4) * k1);
        Vector128<float> accR1 = (Vector128.LoadUnsafe(ref right, 8) * k2) + (Vector128.LoadUnsafe(ref right, 12) * k3);

        sumLeft = Vector128.Sum(accL0 + accL1);
        sumRight = Vector128.Sum(accR0 + accR1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DotSimd(ref float samples, ref float coeffs, int taps)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<float> acc = Vector256<float>.Zero;
            for (int i = 0; i < taps; i += 8)
            {
                acc += Vector256.LoadUnsafe(ref samples, (nuint)i) * Vector256.LoadUnsafe(ref coeffs, (nuint)i);
            }

            return Vector256.Sum(acc);
        }

        Vector128<float> sum0 = Vector128<float>.Zero;
        Vector128<float> sum1 = Vector128<float>.Zero;
        for (int i = 0; i < taps; i += 8)
        {
            sum0 += Vector128.LoadUnsafe(ref samples, (nuint)i) * Vector128.LoadUnsafe(ref coeffs, (nuint)i);
            sum1 += Vector128.LoadUnsafe(ref samples, (nuint)(i + 4)) * Vector128.LoadUnsafe(ref coeffs, (nuint)(i + 4));
        }

        return Vector128.Sum(sum0 + sum1);
    }

    private static float[] BuildPolyphaseKaiserTable(int taps, int phases, double step)
    {
        var table = new float[phases * taps];
        double half = (taps - 1) * 0.5;
        // Cutoff strictly below Nyquist of the lower sample rate to prevent aliasing.
        double cutoff = step > 1.0 ? (0.45 / step) : 0.45;
        double invI0Beta = 1.0 / BesselI0(KaiserBeta);

        for (int p = 0; p < phases; p++)
        {
            double frac = (double)p / phases;
            double sum = 0.0;
            int rowBase = p * taps;

            for (int t = 0; t < taps; t++)
            {
                // Distance from filter center shifted by fractional phase.
                double x = (t - half) - frac;
                double normalized = x / (half + 1.0);
                double window = Math.Abs(normalized) < 1.0
                    ? BesselI0(KaiserBeta * Math.Sqrt(1.0 - (normalized * normalized))) * invI0Beta
                    : 0.0;

                double sincArg = 2.0 * cutoff * x;
                double sinc = Math.Abs(sincArg) < 1e-12
                    ? 1.0
                    : Math.Sin(Math.PI * sincArg) / (Math.PI * sincArg);

                double weight = 2.0 * cutoff * sinc * window;
                table[rowBase + t] = (float)weight;
                sum += weight;
            }

            // Normalize phase weights to exact unity DC gain (0.00 dB).
            if (Math.Abs(sum) > 1e-12)
            {
                double invSum = 1.0 / sum;
                for (int t = 0; t < taps; t++)
                {
                    table[rowBase + t] = (float)(table[rowBase + t] * invSum);
                }
            }
        }

        return table;
    }

    // Zeroth-order modified Bessel function of the first kind for Kaiser window construction.
    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double term = 1.0;
        double halfX = x * 0.5;

        for (int k = 1; k <= 25; k++)
        {
            term *= (halfX / k) * (halfX / k);
            sum += term;
            if (term < 1e-15 * sum)
            {
                break;
            }
        }

        return sum;
    }
}
