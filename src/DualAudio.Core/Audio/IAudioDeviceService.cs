namespace DualAudio.Audio;

/// <summary>
/// Enumerates active audio render endpoints and raises notifications when devices change.
/// </summary>
public interface IAudioDeviceService : IDisposable
{
    /// <summary>
    /// Raised on endpoint add/remove/state/default changes.
    /// </summary>
    event Action? DevicesChanged;

    /// <summary>
    /// Returns a snapshot of currently active render endpoints.
    /// </summary>
    IReadOnlyList<AudioDeviceInfo> GetActiveRenderDevices();
}
