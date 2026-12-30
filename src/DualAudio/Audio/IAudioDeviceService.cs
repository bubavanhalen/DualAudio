namespace DualAudio.Audio;

/// <summary>
/// Enumerates active audio render endpoints and emits notifications when endpoints change.
/// </summary>
public interface IAudioDeviceService : IDisposable
{
    /// <summary>
    /// Raised when audio endpoints are added, removed, or change state.
    /// Subscribers should dispatch UI updates to the UI thread.
    /// </summary>
    event Action? DevicesChanged;

    /// <summary>
    /// Returns all currently active audio render endpoints.
    /// </summary>
    IReadOnlyList<AudioDeviceInfo> GetActiveRenderDevices();
}
