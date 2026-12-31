using System.Runtime.Versioning;
using NAudio.Wave;

namespace DualAudio.Audio;

/// <summary>
/// Thin Windows <see cref="IWaveProvider"/> adapter forwarding WASAPI render callbacks directly
/// into a zero-dependency <see cref="BufferedOutputPipeline"/> with zero allocations.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiOutputProvider : IWaveProvider
{
    private readonly BufferedOutputPipeline _pipeline;

    public WasapiOutputProvider(BufferedOutputPipeline pipeline)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(pipeline.OutputSampleRate, pipeline.OutputChannels);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<byte> buffer) => _pipeline.Read(buffer);
}
