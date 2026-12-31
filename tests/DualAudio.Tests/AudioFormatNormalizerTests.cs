using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DualAudio.Audio;
using NAudio.Wave;
using Xunit;

namespace DualAudio.Tests;

public sealed class AudioFormatNormalizerTests
{
    [Fact]
    public void ConvertsIeeeFloat32ZeroCopy()
    {
        WaveFormat waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        AudioSampleFormat coreFormat = AudioSampleFormat.CreateIeeeFloat32(48000, 2);
        AudioDecoderPlan plan = coreFormat.CreateDecoderPlan();
        float[] expected = [0.5f, -0.5f, 0.25f, -0.75f];
        byte[] bytes = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        float[] dest = new float[4];

        int framesAdapter = WindowsWaveFormatAdapter.ConvertToFloat32(bytes, waveFormat, dest);
        Assert.Equal(2, framesAdapter);
        Assert.Equal(expected, dest);

        Array.Clear(dest);
        int framesCore = AudioFormatNormalizer.ConvertToFloat32(bytes, coreFormat, dest);
        Assert.Equal(2, framesCore);
        Assert.Equal(expected, dest);

        Array.Clear(dest);
        int framesPlan = AudioFormatNormalizer.ConvertToFloat32(bytes, plan, dest);
        Assert.Equal(2, framesPlan);
        Assert.Equal(expected, dest);
    }

    [Fact]
    public void ConvertsPcm16ToNormalizedFloat()
    {
        var waveFormat = new WaveFormat(44100, 16, 2);
        AudioSampleFormat coreFormat = AudioSampleFormat.CreatePcm(44100, 16, 2);
        short[] pcm = [16384, -16384, 32767, -32768];
        byte[] bytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
        float[] dest = new float[4];

        int frames = WindowsWaveFormatAdapter.ConvertToFloat32(bytes, waveFormat, dest);
        Assert.Equal(2, frames);
        Assert.Equal(0.5f, dest[0], precision: 4);
        Assert.Equal(-0.5f, dest[1], precision: 4);
        Assert.InRange(dest[2], 0.9999f, 1.0f);
        Assert.Equal(-1.0f, dest[3], precision: 4);

        Array.Clear(dest);
        int coreFrames = AudioFormatNormalizer.ConvertToFloat32(bytes, coreFormat, dest);
        Assert.Equal(2, coreFrames);
        Assert.Equal(0.5f, dest[0], precision: 4);
        Assert.Equal(-0.5f, dest[1], precision: 4);
        Assert.InRange(dest[2], 0.9999f, 1.0f);
        Assert.Equal(-1.0f, dest[3], precision: 4);
    }

    [Fact]
    public void ConvertsPcm24AndPcm32ToNormalizedFloat()
    {
        var format24 = new WaveFormat(48000, 24, 1);
        byte[] bytes24 = [0x00, 0x00, 0x40, 0x00, 0x00, 0xC0]; // +0.5 and -0.5
        float[] dest24 = new float[2];

        int frames24 = WindowsWaveFormatAdapter.ConvertToFloat32(bytes24, format24, dest24);
        Assert.Equal(2, frames24);
        Assert.Equal(0.5f, dest24[0], precision: 4);
        Assert.Equal(-0.5f, dest24[1], precision: 4);

        Array.Clear(dest24);
        int coreFrames24 = AudioFormatNormalizer.ConvertToFloat32(bytes24, AudioSampleFormat.CreatePcm(48000, 24, 1), dest24);
        Assert.Equal(2, coreFrames24);
        Assert.Equal(0.5f, dest24[0], precision: 4);
        Assert.Equal(-0.5f, dest24[1], precision: 4);

        var format32 = new WaveFormat(48000, 32, 1);
        byte[] bytes32 = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(bytes32.AsSpan(0, 4), 1073741824); // +0.5
        BinaryPrimitives.WriteInt32LittleEndian(bytes32.AsSpan(4, 4), -1073741824); // -0.5
        float[] dest32 = new float[2];

        int frames32 = WindowsWaveFormatAdapter.ConvertToFloat32(bytes32, format32, dest32);
        Assert.Equal(2, frames32);
        Assert.Equal(0.5f, dest32[0], precision: 4);
        Assert.Equal(-0.5f, dest32[1], precision: 4);

        Array.Clear(dest32);
        int coreFrames32 = AudioFormatNormalizer.ConvertToFloat32(bytes32, AudioSampleFormat.CreatePcm(48000, 32, 1), dest32);
        Assert.Equal(2, coreFrames32);
        Assert.Equal(0.5f, dest32[0], precision: 4);
        Assert.Equal(-0.5f, dest32[1], precision: 4);
    }

    [Fact]
    public void RemapsMonoToStereoAndSurroundToStereo()
    {
        float[] mono = [0.25f, -0.5f];
        float[] stereo = new float[4];
        AudioFormatNormalizer.RemapChannels(mono, 1, stereo, 2, frameCount: 2);
        Assert.Equal([0.25f, 0.25f, -0.5f, -0.5f], stereo);

        // 5.1 frame: FL=0.5, FR=0.0, FC=0.5, LFE=0.0, BL=0.0, BR=0.5
        float[] surround51 = [0.5f, 0.0f, 0.5f, 0.0f, 0.0f, 0.5f];
        float[] downmixed = new float[2];
        AudioFormatNormalizer.RemapChannels(surround51, 6, downmixed, 2, frameCount: 1);

        Assert.True(downmixed[0] > 0.4f && downmixed[0] <= 1.0f);
        Assert.True(downmixed[1] > 0.4f && downmixed[1] <= 1.0f);

        // Stereo to mono downmix.
        float[] stereoIn = [0.8f, 0.2f];
        float[] monoOut = new float[1];
        AudioFormatNormalizer.RemapChannels(stereoIn, 2, monoOut, 1, frameCount: 1);
        Assert.Equal(0.5f, monoOut[0], precision: 4);
    }
}
