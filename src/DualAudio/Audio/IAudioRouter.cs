namespace DualAudio.Audio;

/// <summary>
/// Decoupled contract for routing WASAPI loopback audio to two independent outputs.
/// </summary>
public interface IAudioRouter : IDisposable
{
    /// <summary>
    /// Current immutable router status snapshot.
    /// </summary>
    RouterStatusSnapshot Status { get; }

    /// <summary>
    /// Raised whenever routing state, active sample rates, or error/disconnect status changes.
    /// </summary>
    event Action<RouterStatusSnapshot>? StatusChanged;

    /// <summary>
    /// Starts loopback capture on <paramref name="sourceDeviceId"/> and routes to the configured outputs.
    /// Returns true if routing started, or false if validation or device initialization failed.
    /// </summary>
    bool Start(string sourceDeviceId, OutputChannelSettings outputA, OutputChannelSettings outputB);

    /// <summary>
    /// Stops all capture and playback streams and releases active WASAPI resources.
    /// </summary>
    void Stop();

    /// <summary>
    /// Live-updates Output A gain (0.0 to 1.5), sync delay (0 to 300 ms), and mute state.
    /// </summary>
    void UpdateOutputA(float gain, int delayMs, bool isMuted);

    /// <summary>
    /// Live-updates Output B gain (0.0 to 1.5), sync delay (0 to 300 ms), and mute state.
    /// </summary>
    void UpdateOutputB(float gain, int delayMs, bool isMuted);

    /// <summary>
    /// Notifies the router that Windows audio endpoint states changed so disconnected outputs can recover.
    /// </summary>
    void NotifyDevicesChanged();

    /// <summary>
    /// Reads current lock-free normalized peak audio levels [0..1] for live UI metering (0 B allocated).
    /// </summary>
    AudioLevels ReadLevels();
}
