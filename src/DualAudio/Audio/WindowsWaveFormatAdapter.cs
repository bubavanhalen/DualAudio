using System.Runtime.CompilerServices;
using NAudio.Wave;

namespace DualAudio.Audio;

/// <summary>
/// Thin Windows/NAudio adapter translating <see cref="WaveFormat"/> descriptors into
/// zero-dependency <see cref="AudioSampleFormat"/> and <see cref="AudioDecoderPlan"/> values.
/// </summary>
public static class WindowsWaveFormatAdapter
{
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AudioSampleFormat ToSampleFormat(WaveFormat format)
    {
        AudioSampleEncoding encoding;
        if (IsIeeeFloat(format))
        {
            encoding = AudioSampleEncoding.Float32;
        }
        else if (IsPcm(format))
        {
            encoding = format.BitsPerSample switch
            {
                8 => AudioSampleEncoding.Pcm8,
                16 => AudioSampleEncoding.Pcm16,
                24 => AudioSampleEncoding.Pcm24,
                32 => AudioSampleEncoding.Pcm32,
                _ => AudioSampleEncoding.Unsupported,
            };
        }
        else
        {
            encoding = AudioSampleEncoding.Unsupported;
        }

        return new AudioSampleFormat(format.SampleRate, format.Channels, format.BlockAlign, encoding);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static AudioDecoderPlan CreateDecoderPlan(WaveFormat format) =>
        new(ToSampleFormat(format));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ConvertToFloat32(
        ReadOnlySpan<byte> sourceBytes,
        WaveFormat sourceFormat,
        Span<float> destination) =>
        AudioFormatNormalizer.ConvertToFloat32(sourceBytes, ToSampleFormat(sourceFormat), destination);
}
