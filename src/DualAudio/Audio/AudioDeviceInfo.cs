namespace DualAudio.Audio;

/// <summary>
/// Immutable description of an active Windows audio render endpoint.
/// </summary>
public sealed record AudioDeviceInfo(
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
public enum OutputPipelineState
{
    Idle,
    Disabled,
    Active,
    Muted,
    Disconnected,
    Error,
}

/// <summary>
/// Thread-safe snapshot of the audio router's current state for UI rendering.
/// </summary>
public sealed record RouterStatusSnapshot(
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
