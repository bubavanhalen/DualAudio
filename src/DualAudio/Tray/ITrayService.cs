namespace DualAudio.Tray;

/// <summary>
/// Actions triggered from the native OS system tray icon or context menu.
/// </summary>
public enum TrayCommand : byte
{
    ToggleWindow,
    ShowWindow,
    HideWindow,
    ToggleRouting,
    ToggleMuteA,
    ToggleMuteB,
    RefreshDevices,
    Quit,
}

/// <summary>
/// Zero-allocation value-type state snapshot synced to the native system tray icon and menu.
/// </summary>
public readonly record struct TrayState(
    bool IsRunning,
    bool IsWindowVisible,
    bool IsOutputAMuted,
    bool IsOutputBMuted,
    string StatusText);

/// <summary>
/// Platform-neutral contract for the native notification-area / menu-bar icon and context menu.
/// </summary>
public interface ITrayService : IDisposable
{
    /// <summary>
    /// True when the OS tray backend initialized successfully and can show/hide the window to tray.
    /// </summary>
    bool IsActive { get; }

    /// <summary>
    /// Raised on a background/OS UI thread whenever the user clicks the tray icon or selects a menu item.
    /// </summary>
    event Action<TrayCommand>? CommandInvoked;

    /// <summary>
    /// Starts the native tray icon associated with the main window surface.
    /// </summary>
    void Start(NativeSurface windowSurface, TrayState initialState);

    /// <summary>
    /// Updates the tray icon indicator, tooltip, and menu labels/checkmarks.
    /// </summary>
    void UpdateState(TrayState state);

    /// <summary>
    /// Hides or restores the native OS window surface cleanly (returns true if handled natively).
    /// </summary>
    bool SetWindowVisible(NativeSurface windowSurface, bool visible);
}

/// <summary>
/// Zero-allocation no-op tray service used in headless tests and unsupported environments.
/// </summary>
public sealed class NoOpTrayService : ITrayService
{
    public bool IsActive => false;

    public event Action<TrayCommand>? CommandInvoked
    {
        add { }
        remove { }
    }

    public void Start(NativeSurface windowSurface, TrayState initialState)
    {
    }

    public void UpdateState(TrayState state)
    {
    }

    public bool SetWindowVisible(NativeSurface windowSurface, bool visible) => false;

    public void Dispose()
    {
    }
}
