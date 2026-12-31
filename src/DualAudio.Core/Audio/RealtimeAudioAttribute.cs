namespace DualAudio.Audio;

/// <summary>
/// Marks steady-state real-time DSP kernels that must never allocate managed heap memory
/// (verified by IL inspection and runtime allocation tests).
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class RealtimeAudioAttribute : Attribute
{
}

/// <summary>
/// Non-throwing status code for bounded real-time audio processing entry points.
/// </summary>
public enum AudioProcessResult : byte
{
    Success = 0,
    InvalidFrameCount = 1,
    CapacityExceeded = 2,
    SessionStopped = 3,
}
