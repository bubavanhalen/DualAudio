using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DualAudio.Tray;

/// <summary>
/// Native Linux System Tray icon and context menu dynamically loaded via
/// <c>libayatana-appindicator3</c> / <c>libappindicator3</c> (GNOME AppIndicator, KDE Plasma,
/// Waybar, XFCE, Cinnamon) with automatic fallback to <c>GtkStatusIcon</c> (<c>libgtk-3</c>).
/// Zero compile-time native link dependencies, zero reflection, 100% Native AOT compatible.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe class LinuxTrayIcon : ITrayService
{
    private const int AppIndicatorCategoryApplicationStatus = 0;
    private const int AppIndicatorStatusActive = 1;

    private static LinuxTrayIcon? s_instance;

    private readonly Lock _stateSync = new();
    private TrayState _state;
    private Thread? _thread;
    private string? _iconDir;
    private string? _idleIconPath;
    private string? _liveIconPath;

    private nint _indicator;
    private nint _statusIcon;
    private nint _menu;
    private nint _itemToggleWindow;
    private nint _itemStatus;
    private nint _itemToggleRouting;
    private nint _itemMuteA;
    private nint _itemMuteB;
    private bool _suppressToggleSignals;
    private bool _active;
    private bool _disposed;

    // Dynamically resolved GTK3 / GLib / AppIndicator / X11 function pointers.
    private static bool s_gtkLoaded;
    private static bool s_hasAppIndicator;
    private static delegate* unmanaged[Cdecl]<int*, nint*, int> s_gtkInitCheck;
    private static delegate* unmanaged[Cdecl]<void> s_gtkMain;
    private static delegate* unmanaged[Cdecl]<void> s_gtkMainQuit;
    private static delegate* unmanaged[Cdecl]<nint> s_gtkMenuNew;
    private static delegate* unmanaged[Cdecl]<byte*, nint> s_gtkMenuItemNewWithLabel;
    private static delegate* unmanaged[Cdecl]<byte*, nint> s_gtkCheckMenuItemNewWithLabel;
    private static delegate* unmanaged[Cdecl]<nint> s_gtkSeparatorMenuItemNew;
    private static delegate* unmanaged[Cdecl]<nint, nint, void> s_gtkMenuShellAppend;
    private static delegate* unmanaged[Cdecl]<nint, byte*, void> s_gtkMenuItemSetLabel;
    private static delegate* unmanaged[Cdecl]<nint, int, void> s_gtkCheckMenuItemSetActive;
    private static delegate* unmanaged[Cdecl]<nint, int, void> s_gtkWidgetSetSensitive;
    private static delegate* unmanaged[Cdecl]<nint, void> s_gtkWidgetShowAll;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, uint, uint, void> s_gtkMenuPopup;
    private static delegate* unmanaged[Cdecl]<byte*, nint> s_gtkStatusIconNewFromFile;
    private static delegate* unmanaged[Cdecl]<nint, byte*, void> s_gtkStatusIconSetFromFile;
    private static delegate* unmanaged[Cdecl]<nint, byte*, void> s_gtkStatusIconSetTooltipText;
    private static delegate* unmanaged[Cdecl]<nint, int, void> s_gtkStatusIconSetVisible;

    private static delegate* unmanaged[Cdecl]<nint, byte*, nint, nint, nint, int, ulong> s_gSignalConnectData;
    private static delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<nint, int>, nint, uint> s_gIdleAdd;

    private static delegate* unmanaged[Cdecl]<byte*, byte*, int, nint> s_appIndicatorNew;
    private static delegate* unmanaged[Cdecl]<nint, byte*, void> s_appIndicatorSetIconThemePath;
    private static delegate* unmanaged[Cdecl]<nint, byte*, byte*, void> s_appIndicatorSetIconFull;
    private static delegate* unmanaged[Cdecl]<nint, int, void> s_appIndicatorSetStatus;
    private static delegate* unmanaged[Cdecl]<nint, nint, void> s_appIndicatorSetMenu;

    private static bool s_x11Checked;
    private static delegate* unmanaged[Cdecl]<nint, nint, int> s_xUnmapWindow;
    private static delegate* unmanaged[Cdecl]<nint, nint, int> s_xMapRaised;
    private static delegate* unmanaged[Cdecl]<nint, int> s_xFlush;

    public bool IsActive => Volatile.Read(ref _active);

    public event Action<TrayCommand>? CommandInvoked;

    public void Start(NativeSurface windowSurface, TrayState initialState)
    {
        if (Volatile.Read(ref _disposed) || _thread != null)
        {
            return;
        }

        // Skip tray startup cleanly if no Linux desktop session is present.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            return;
        }

        if (!EnsureGtkLoaded())
        {
            return;
        }

        using (_stateSync.EnterScope())
        {
            _state = initialState;
        }

        PrepareIconFiles();
        s_instance = this;

        using var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() => RunGtkLoop(ready))
        {
            IsBackground = true,
            Name = "DualAudio Linux Tray",
        };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
    }

    public void UpdateState(TrayState state)
    {
        if (Volatile.Read(ref _disposed) || !Volatile.Read(ref _active))
        {
            return;
        }

        using (_stateSync.EnterScope())
        {
            _state = state;
        }

        s_gIdleAdd(&UpdateOnGtkThread, 0);
    }

    public bool SetWindowVisible(NativeSurface windowSurface, bool visible)
    {
        if (windowSurface.Kind != NativeSurfaceKind.Xlib
            || windowSurface.Display == 0
            || windowSurface.Window == 0
            || !EnsureX11Loaded())
        {
            return false;
        }

        if (visible)
        {
            s_xMapRaised(windowSurface.Display, windowSurface.Window);
        }
        else
        {
            s_xUnmapWindow(windowSurface.Display, windowSurface.Window);
        }

        s_xFlush(windowSurface.Display);
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        if (Volatile.Read(ref _active) && s_gtkLoaded)
        {
            s_gIdleAdd(&QuitOnGtkThread, 0);
        }

        Thread? thread = _thread;
        _thread = null;
        if (thread != null && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        CleanupIconFiles();
        if (ReferenceEquals(s_instance, this))
        {
            s_instance = null;
        }

        Volatile.Write(ref _active, false);
    }

    private void RunGtkLoop(ManualResetEventSlim ready)
    {
        bool initialized = false;
        try
        {
            int argc = 0;
            nint argv = 0;
            if (s_gtkInitCheck(&argc, &argv) == 0)
            {
                return;
            }

            BuildMenuOnGtkThread();

            if (s_hasAppIndicator && _iconDir != null)
            {
                _indicator = CallAppIndicatorNew("dualaudio-tray", "dualaudio-idle", AppIndicatorCategoryApplicationStatus);
                if (_indicator != 0)
                {
                    CallSetIconThemePath(_indicator, _iconDir);
                    s_appIndicatorSetMenu(_indicator, _menu);
                    s_appIndicatorSetStatus(_indicator, AppIndicatorStatusActive);
                    initialized = true;
                }
            }

            if (!initialized && _idleIconPath != null && s_gtkStatusIconNewFromFile != null)
            {
                _statusIcon = CallStatusIconNew(_idleIconPath);
                if (_statusIcon != 0)
                {
                    ConnectSignal(_statusIcon, "activate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnStatusIconActivate, 0);
                    ConnectSignal(_statusIcon, "popup-menu", (nint)(delegate* unmanaged[Cdecl]<nint, uint, uint, nint, void>)&OnStatusIconPopupMenu, 0);
                    s_gtkStatusIconSetVisible(_statusIcon, 1);
                    initialized = true;
                }
            }

            if (initialized)
            {
                ApplyStateOnGtkThread();
                Volatile.Write(ref _active, true);
            }
        }
        catch
        {
            initialized = false;
        }
        finally
        {
            ready.Set();
        }

        if (initialized)
        {
            s_gtkMain();
        }
    }

    private void BuildMenuOnGtkThread()
    {
        _menu = s_gtkMenuNew();
        _itemToggleWindow = CreateMenuItem("Hide DualAudio to Tray");
        _itemStatus = CreateMenuItem("Status: Stopped");
        s_gtkWidgetSetSensitive(_itemStatus, 0);
        _itemToggleRouting = CreateMenuItem("Start Routing");
        _itemMuteA = CreateCheckMenuItem("Mute Output A");
        _itemMuteB = CreateCheckMenuItem("Mute Output B");
        nint itemRefresh = CreateMenuItem("Refresh Devices");
        nint itemQuit = CreateMenuItem("Quit DualAudio");

        ConnectSignal(_itemToggleWindow, "activate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnMenuActivate, (nint)TrayCommand.ToggleWindow);
        ConnectSignal(_itemToggleRouting, "activate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnMenuActivate, (nint)TrayCommand.ToggleRouting);
        ConnectSignal(_itemMuteA, "toggled", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnCheckToggled, (nint)TrayCommand.ToggleMuteA);
        ConnectSignal(_itemMuteB, "toggled", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnCheckToggled, (nint)TrayCommand.ToggleMuteB);
        ConnectSignal(itemRefresh, "activate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnMenuActivate, (nint)TrayCommand.RefreshDevices);
        ConnectSignal(itemQuit, "activate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnMenuActivate, (nint)TrayCommand.Quit);

        s_gtkMenuShellAppend(_menu, _itemToggleWindow);
        s_gtkMenuShellAppend(_menu, _itemStatus);
        s_gtkMenuShellAppend(_menu, s_gtkSeparatorMenuItemNew());
        s_gtkMenuShellAppend(_menu, _itemToggleRouting);
        s_gtkMenuShellAppend(_menu, _itemMuteA);
        s_gtkMenuShellAppend(_menu, _itemMuteB);
        s_gtkMenuShellAppend(_menu, itemRefresh);
        s_gtkMenuShellAppend(_menu, s_gtkSeparatorMenuItemNew());
        s_gtkMenuShellAppend(_menu, itemQuit);

        s_gtkWidgetShowAll(_menu);
    }

    private void ApplyStateOnGtkThread()
    {
        TrayState current = ReadState();

        SetMenuItemLabel(_itemToggleWindow, current.IsWindowVisible ? "Hide DualAudio to Tray" : "Open DualAudio");
        SetMenuItemLabel(_itemStatus, $"Status: {current.StatusText}");
        SetMenuItemLabel(_itemToggleRouting, current.IsRunning ? "Stop Routing" : "Start Routing");

        _suppressToggleSignals = true;
        s_gtkCheckMenuItemSetActive(_itemMuteA, current.IsOutputAMuted ? 1 : 0);
        s_gtkCheckMenuItemSetActive(_itemMuteB, current.IsOutputBMuted ? 1 : 0);
        _suppressToggleSignals = false;

        string tooltip = $"DualAudio — {current.StatusText}";
        if (_indicator != 0 && s_appIndicatorSetIconFull != null)
        {
            CallSetIconFull(_indicator, current.IsRunning ? "dualaudio-live" : "dualaudio-idle", tooltip);
        }
        else if (_statusIcon != 0)
        {
            string? iconPath = current.IsRunning ? _liveIconPath : _idleIconPath;
            if (iconPath != null)
            {
                CallStatusIconSetFile(_statusIcon, iconPath);
            }

            CallStatusIconSetTooltip(_statusIcon, tooltip);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int UpdateOnGtkThread(nint data)
    {
        s_instance?.ApplyStateOnGtkThread();
        return 0; // G_SOURCE_REMOVE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int QuitOnGtkThread(nint data)
    {
        LinuxTrayIcon? self = s_instance;
        if (self != null && self._statusIcon != 0)
        {
            s_gtkStatusIconSetVisible(self._statusIcon, 0);
        }

        s_gtkMainQuit();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMenuActivate(nint widget, nint userData) =>
        s_instance?.CommandInvoked?.Invoke((TrayCommand)userData);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnCheckToggled(nint widget, nint userData)
    {
        LinuxTrayIcon? self = s_instance;
        if (self == null || self._suppressToggleSignals)
        {
            return;
        }

        self.CommandInvoked?.Invoke((TrayCommand)userData);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStatusIconActivate(nint icon, nint userData) =>
        s_instance?.CommandInvoked?.Invoke(TrayCommand.ToggleWindow);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStatusIconPopupMenu(nint icon, uint button, uint activateTime, nint userData)
    {
        LinuxTrayIcon? self = s_instance;
        if (self != null && self._menu != 0 && s_gtkMenuPopup != null)
        {
            s_gtkMenuPopup(self._menu, 0, 0, 0, 0, button, activateTime);
        }
    }

    private void PrepareIconFiles()
    {
        try
        {
            string baseDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
                ?? Path.GetTempPath();
            _iconDir = Path.Combine(baseDir, $"dualaudio-tray-{Environment.ProcessId}");
            Directory.CreateDirectory(_iconDir);
            _idleIconPath = Path.Combine(_iconDir, "dualaudio-idle.png");
            _liveIconPath = Path.Combine(_iconDir, "dualaudio-live.png");
            File.WriteAllBytes(_idleIconPath, TrayIconBitmap.EncodePng(isLive: false));
            File.WriteAllBytes(_liveIconPath, TrayIconBitmap.EncodePng(isLive: true));
        }
        catch
        {
            _iconDir = null;
        }
    }

    private void CleanupIconFiles()
    {
        if (_iconDir != null)
        {
            try { Directory.Delete(_iconDir, recursive: true); } catch { }
            _iconDir = null;
        }
    }

    private TrayState ReadState()
    {
        using (_stateSync.EnterScope())
        {
            return _state;
        }
    }

    private static bool EnsureGtkLoaded()
    {
        if (s_gtkLoaded)
        {
            return true;
        }

        if (!NativeLibrary.TryLoad("libgtk-3.so.0", out nint gtk)
            || !NativeLibrary.TryLoad("libgobject-2.0.so.0", out nint gobject)
            || !NativeLibrary.TryLoad("libglib-2.0.so.0", out nint glib))
        {
            return false;
        }

        s_gtkInitCheck = (delegate* unmanaged[Cdecl]<int*, nint*, int>)NativeLibrary.GetExport(gtk, "gtk_init_check");
        s_gtkMain = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(gtk, "gtk_main");
        s_gtkMainQuit = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(gtk, "gtk_main_quit");
        s_gtkMenuNew = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(gtk, "gtk_menu_new");
        s_gtkMenuItemNewWithLabel = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(gtk, "gtk_menu_item_new_with_label");
        s_gtkCheckMenuItemNewWithLabel = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(gtk, "gtk_check_menu_item_new_with_label");
        s_gtkSeparatorMenuItemNew = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(gtk, "gtk_separator_menu_item_new");
        s_gtkMenuShellAppend = (delegate* unmanaged[Cdecl]<nint, nint, void>)NativeLibrary.GetExport(gtk, "gtk_menu_shell_append");
        s_gtkMenuItemSetLabel = (delegate* unmanaged[Cdecl]<nint, byte*, void>)NativeLibrary.GetExport(gtk, "gtk_menu_item_set_label");
        s_gtkCheckMenuItemSetActive = (delegate* unmanaged[Cdecl]<nint, int, void>)NativeLibrary.GetExport(gtk, "gtk_check_menu_item_set_active");
        s_gtkWidgetSetSensitive = (delegate* unmanaged[Cdecl]<nint, int, void>)NativeLibrary.GetExport(gtk, "gtk_widget_set_sensitive");
        s_gtkWidgetShowAll = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(gtk, "gtk_widget_show_all");

        if (NativeLibrary.TryGetExport(gtk, "gtk_menu_popup", out nint menuPopup))
        {
            s_gtkMenuPopup = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, uint, uint, void>)menuPopup;
        }

        if (NativeLibrary.TryGetExport(gtk, "gtk_status_icon_new_from_file", out nint statusNew))
        {
            s_gtkStatusIconNewFromFile = (delegate* unmanaged[Cdecl]<byte*, nint>)statusNew;
            s_gtkStatusIconSetFromFile = (delegate* unmanaged[Cdecl]<nint, byte*, void>)NativeLibrary.GetExport(gtk, "gtk_status_icon_set_from_file");
            s_gtkStatusIconSetTooltipText = (delegate* unmanaged[Cdecl]<nint, byte*, void>)NativeLibrary.GetExport(gtk, "gtk_status_icon_set_tooltip_text");
            s_gtkStatusIconSetVisible = (delegate* unmanaged[Cdecl]<nint, int, void>)NativeLibrary.GetExport(gtk, "gtk_status_icon_set_visible");
        }

        s_gSignalConnectData = (delegate* unmanaged[Cdecl]<nint, byte*, nint, nint, nint, int, ulong>)NativeLibrary.GetExport(gobject, "g_signal_connect_data");
        s_gIdleAdd = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<nint, int>, nint, uint>)NativeLibrary.GetExport(glib, "g_idle_add");

        if (NativeLibrary.TryLoad("libayatana-appindicator3.so.1", out nint indicatorLib)
            || NativeLibrary.TryLoad("libappindicator3.so.1", out indicatorLib))
        {
            s_appIndicatorNew = (delegate* unmanaged[Cdecl]<byte*, byte*, int, nint>)NativeLibrary.GetExport(indicatorLib, "app_indicator_new");
            s_appIndicatorSetIconThemePath = (delegate* unmanaged[Cdecl]<nint, byte*, void>)NativeLibrary.GetExport(indicatorLib, "app_indicator_set_icon_theme_path");
            s_appIndicatorSetIconFull = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, void>)NativeLibrary.GetExport(indicatorLib, "app_indicator_set_icon_full");
            s_appIndicatorSetStatus = (delegate* unmanaged[Cdecl]<nint, int, void>)NativeLibrary.GetExport(indicatorLib, "app_indicator_set_status");
            s_appIndicatorSetMenu = (delegate* unmanaged[Cdecl]<nint, nint, void>)NativeLibrary.GetExport(indicatorLib, "app_indicator_set_menu");
            s_hasAppIndicator = true;
        }

        s_gtkLoaded = true;
        return true;
    }

    private static bool EnsureX11Loaded()
    {
        if (s_x11Checked)
        {
            return s_xMapRaised != null;
        }

        s_x11Checked = true;
        if (!NativeLibrary.TryLoad("libX11.so.6", out nint x11))
        {
            return false;
        }

        s_xUnmapWindow = (delegate* unmanaged[Cdecl]<nint, nint, int>)NativeLibrary.GetExport(x11, "XUnmapWindow");
        s_xMapRaised = (delegate* unmanaged[Cdecl]<nint, nint, int>)NativeLibrary.GetExport(x11, "XMapRaised");
        s_xFlush = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(x11, "XFlush");
        return true;
    }

    private static nint CreateMenuItem(string label)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(label + "\0");
        fixed (byte* ptr = bytes)
        {
            return s_gtkMenuItemNewWithLabel(ptr);
        }
    }

    private static nint CreateCheckMenuItem(string label)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(label + "\0");
        fixed (byte* ptr = bytes)
        {
            return s_gtkCheckMenuItemNewWithLabel(ptr);
        }
    }

    private static void SetMenuItemLabel(nint item, string label)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(label + "\0");
        fixed (byte* ptr = bytes)
        {
            s_gtkMenuItemSetLabel(item, ptr);
        }
    }

    private static void ConnectSignal(nint instance, string signal, nint callback, nint userData)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(signal + "\0");
        fixed (byte* ptr = bytes)
        {
            s_gSignalConnectData(instance, ptr, callback, userData, 0, 0);
        }
    }

    private static nint CallAppIndicatorNew(string id, string iconName, int category)
    {
        byte[] idBytes = Encoding.UTF8.GetBytes(id + "\0");
        byte[] iconBytes = Encoding.UTF8.GetBytes(iconName + "\0");
        fixed (byte* idPtr = idBytes)
        fixed (byte* iconPtr = iconBytes)
        {
            return s_appIndicatorNew(idPtr, iconPtr, category);
        }
    }

    private static void CallSetIconThemePath(nint indicator, string path)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* ptr = bytes)
        {
            s_appIndicatorSetIconThemePath(indicator, ptr);
        }
    }

    private static void CallSetIconFull(nint indicator, string iconName, string desc)
    {
        byte[] iconBytes = Encoding.UTF8.GetBytes(iconName + "\0");
        byte[] descBytes = Encoding.UTF8.GetBytes(desc + "\0");
        fixed (byte* iconPtr = iconBytes)
        fixed (byte* descPtr = descBytes)
        {
            s_appIndicatorSetIconFull(indicator, iconPtr, descPtr);
        }
    }

    private static nint CallStatusIconNew(string path)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* ptr = bytes)
        {
            return s_gtkStatusIconNewFromFile(ptr);
        }
    }

    private static void CallStatusIconSetFile(nint icon, string path)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* ptr = bytes)
        {
            s_gtkStatusIconSetFromFile(icon, ptr);
        }
    }

    private static void CallStatusIconSetTooltip(nint icon, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* ptr = bytes)
        {
            s_gtkStatusIconSetTooltipText(icon, ptr);
        }
    }
}
