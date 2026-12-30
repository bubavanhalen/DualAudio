namespace DualAudio.Audio;

/// <summary>
/// Immutable value-type description of an active Windows audio render endpoint.
/// </summary>
public readonly record struct AudioDeviceInfo(
    string Id,
    string FriendlyName,
    int SampleRate,
    int Channels,
    bool IsDefault);

/// <summary>
/// Configuration for a single routed output channel (Output A or Output B).
/// </summary>
public readonly record struct OutputChannelSettings(
    string? DeviceId,
    float Gain,
    int DelayMs,
    bool IsMuted);

/// <summary>
/// Runtime health state of an individual output pipeline.
/// </summary>
public enum OutputPipelineState : byte
{
    Idle,
    Disabled,
    Active,
    Muted,
    Disconnected,
    Error,
}

/// <summary>
/// Zero-allocation value-type snapshot of the audio router's current state for UI rendering.
/// </summary>
public readonly record struct RouterStatusSnapshot(
    bool IsRunning,
    int SourceSampleRate,
    int SourceChannels,
    string StatusText,
    string? ErrorMessage,
    OutputPipelineState OutputAState,
    int OutputASampleRate,
    OutputPipelineState OutputBState,
    int OutputBSampleRate)
{
    public static RouterStatusSnapshot Stopped { get; } = new(
        IsRunning: false,
        SourceSampleRate: 0,
        SourceChannels: 0,
        StatusText: "Stopped",
        ErrorMessage: null,
        OutputAState: OutputPipelineState.Idle,
        OutputASampleRate: 0,
        OutputBState: OutputPipelineState.Idle,
        OutputBSampleRate: 0);
}

/// <summary>
/// Lock-free normalized peak audio levels in [0, 1] for live studio VU meter animation.
/// </summary>
public readonly record struct AudioLevels(
    float SourcePeak,
    float OutputAPeak,
    float OutputBPeak)
{
    public static AudioLevels Zero { get; } = new(0f, 0f, 0f);
}
