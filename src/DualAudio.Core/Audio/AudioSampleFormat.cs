using System.Numerics;
using System.Runtime.CompilerServices;

namespace DualAudio.Audio;

/// <summary>
/// Platform-independent PCM / IEEE float audio sample encoding.
/// </summary>
public enum AudioSampleEncoding : byte
{
    Unsupported = 0,
    Float32 = 1,
    Pcm8 = 2,
    Pcm16 = 3,
    Pcm24 = 4,
    Pcm32 = 5,
}

/// <summary>
/// Zero-dependency, immutable audio stream format descriptor used by <see cref="AudioFormatNormalizer"/>.
/// </summary>
public readonly record struct AudioSampleFormat(
    int SampleRate,
    int Channels,
    int BlockAlign,
    AudioSampleEncoding Encoding)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AudioSampleFormat CreateIeeeFloat32(int sampleRate, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        return new AudioSampleFormat(sampleRate, channels, checked(channels * sizeof(float)), AudioSampleEncoding.Float32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AudioSampleFormat CreatePcm(int sampleRate, int bitsPerSample, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        AudioSampleEncoding encoding = bitsPerSample switch
        {
            8 => AudioSampleEncoding.Pcm8,
            16 => AudioSampleEncoding.Pcm16,
            24 => AudioSampleEncoding.Pcm24,
            32 => AudioSampleEncoding.Pcm32,
            _ => AudioSampleEncoding.Unsupported,
        };
        int blockAlign = bitsPerSample > 0 ? checked(channels * (bitsPerSample / 8)) : 0;
        return new AudioSampleFormat(sampleRate, channels, blockAlign, encoding);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public AudioDecoderPlan CreateDecoderPlan() => new(this);
}

/// <summary>
/// Precomputed, zero-allocation decoder dispatch plan caching power-of-2 channel/block shifts
/// so real-time audio callbacks avoid repeated format inspection and runtime divisions.
/// </summary>
public readonly struct AudioDecoderPlan
{
    public readonly AudioSampleEncoding Encoding;
    public readonly int Channels;
    public readonly int BlockAlign;
    public readonly int ChannelShift;
    public readonly int BlockAlignShift;
    public readonly int BytesPerSample;
    public readonly bool IsValid;

    public AudioDecoderPlan(AudioSampleFormat format)
    {
        Encoding = format.Encoding;
        Channels = format.Channels;
        BlockAlign = format.BlockAlign;
        BytesPerSample = format.Encoding switch
        {
            AudioSampleEncoding.Float32 => sizeof(float),
            AudioSampleEncoding.Pcm8 => 1,
            AudioSampleEncoding.Pcm16 => sizeof(short),
            AudioSampleEncoding.Pcm24 => 3,
            AudioSampleEncoding.Pcm32 => sizeof(int),
            _ => 0,
        };

        bool blockAlignValid = format.Encoding == AudioSampleEncoding.Unsupported
            ? format.BlockAlign > 0
            : (BytesPerSample > 0
                && format.Channels > 0
                && (long)format.Channels * BytesPerSample == format.BlockAlign);

        if (format.SampleRate > 0 && format.Channels > 0 && blockAlignValid)
        {
            ChannelShift = BitOperations.IsPow2((uint)format.Channels)
                ? BitOperations.TrailingZeroCount((uint)format.Channels)
                : -1;
            BlockAlignShift = BitOperations.IsPow2((uint)format.BlockAlign)
                ? BitOperations.TrailingZeroCount((uint)format.BlockAlign)
                : -1;
            IsValid = true;
        }
        else
        {
            ChannelShift = -1;
            BlockAlignShift = -1;
            IsValid = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ComputeMaxFrames(int sourceByteLength, int destinationFloatLength)
    {
        int srcFrames = BlockAlignShift >= 0
            ? sourceByteLength >> BlockAlignShift
            : sourceByteLength / BlockAlign;
        int dstFrames = ChannelShift >= 0
            ? destinationFloatLength >> ChannelShift
            : destinationFloatLength / Channels;
        return Math.Min(srcFrames, dstFrames);
    }
}
