using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DualAudio.Tray;

/// <summary>
/// Native Windows taskbar notification area (System Tray) icon and context menu built with pure
/// Win32 P/Invoke (<c>Shell_NotifyIconW</c>, <c>TrackPopupMenuEx</c>). Zero reflection, zero external
/// dependencies, 100% Native AOT compatible, and handles Explorer taskbar restarts automatically.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WindowsTrayIcon : ITrayService
{
    internal const string TrayWindowClassName = "DualAudioTrayMessageWindow";
    internal const string ActivateInstanceMessageName = "DualAudio.ActivateExistingInstance";

    private const uint WmAppTrayCallback = 0x8000 + 1;
    private const uint WmAppUpdateState = 0x8000 + 2;
    private const uint WmClose = 0x0010;
    private const uint WmDestroy = 0x0002;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint NinSelect = 0x0400;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetVersion = 0x00000004;
    private const uint NotifyIconVersion4 = 4;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifShowTip = 0x00000080;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint MfGrayed = 0x00000001;
    private const uint MfChecked = 0x00000008;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmBottomAlign = 0x0020;

    private const int SwHide = 0;
    private const int SwRestore = 9;
    private const int SwShow = 5;

    private const uint CmdToggleWindow = 1001;
    private const uint CmdToggleRouting = 1002;
    private const uint CmdToggleMuteA = 1003;
    private const uint CmdToggleMuteB = 1004;
    private const uint CmdRefreshDevices = 1005;
    private const uint CmdQuit = 1006;

    private static WindowsTrayIcon? s_instance;

    private readonly Lock _stateSync = new();
    private TrayState _state;
    private Thread? _thread;
    private nint _msgHwnd;
    private nint _idleIcon;
    private nint _liveIcon;
    private uint _taskbarCreatedMsg;
    private uint _activateInstanceMsg;
    private bool _iconAdded;
    private bool _active;
    private bool _disposed;

    public bool IsActive => Volatile.Read(ref _active);

    public event Action<TrayCommand>? CommandInvoked;

    public void Start(NativeSurface windowSurface, TrayState initialState)
    {
        if (Volatile.Read(ref _disposed) || _thread != null)
        {
            return;
        }

        using (_stateSync.EnterScope())
        {
            _state = initialState;
        }

        s_instance = this;
        using var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() => RunMessageLoop(ready))
        {
            IsBackground = true,
            Name = "DualAudio Windows Tray",
        };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
    }

    public void UpdateState(TrayState state)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        using (_stateSync.EnterScope())
        {
            _state = state;
        }

        nint hwnd = Volatile.Read(ref _msgHwnd);
        if (hwnd != 0)
        {
            PostMessageW(hwnd, WmAppUpdateState, 0, 0);
        }
    }

    public bool SetWindowVisible(NativeSurface windowSurface, bool visible)
    {
        nint hwnd = windowSurface.Window;
        if (windowSurface.Kind != NativeSurfaceKind.Win32 || hwnd == 0)
        {
            return false;
        }

        if (visible)
        {
            ShowWindow(hwnd, IsIconic(hwnd) ? SwRestore : SwShow);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        else
        {
            ShowWindow(hwnd, SwHide);
        }

        return true;
    }

    private void RunMessageLoop(ManualResetEventSlim ready)
    {
        nint hInstance = GetModuleHandleW(null);
        const string className = TrayWindowClassName;

        try
        {
            _idleIcon = CreateBgraIcon(isLive: false);
            _liveIcon = CreateBgraIcon(isLive: true);
            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            _activateInstanceMsg = RegisterWindowMessageW(ActivateInstanceMessageName);

            fixed (char* classNamePtr = className)
            {
                var wc = new WndClassExW
                {
                    CbSize = (uint)sizeof(WndClassExW),
                    LpfnWndProc = &WndProc,
                    HInstance = hInstance,
                    LpszClassName = classNamePtr,
                };

                RegisterClassExW(ref wc);

                _msgHwnd = CreateWindowExW(
                    exStyle: 0,
                    className: classNamePtr,
                    windowName: classNamePtr,
                    style: 0,
                    x: 0,
                    y: 0,
                    width: 0,
                    height: 0,
                    parent: 0,
                    menu: 0,
                    instance: hInstance,
                    param: 0);
            }

            if (_msgHwnd != 0)
            {
                AddOrUpdateNotifyIcon(isAdd: true);
                Volatile.Write(ref _active, _iconAdded);
            }
        }
        catch
        {
            Volatile.Write(ref _active, false);
        }
        finally
        {
            ready.Set();
        }

        if (_msgHwnd == 0)
        {
            CleanupIcons();
            return;
        }

        while (GetMessageW(out Msg msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        RemoveNotifyIcon();
        CleanupIcons();
        Volatile.Write(ref _msgHwnd, 0);
        Volatile.Write(ref _active, false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        WindowsTrayIcon? self = s_instance;
        if (self != null)
        {
            if (msg == WmAppTrayCallback)
            {
                uint trayEvent = (uint)(lParam & 0xFFFF);
                if (trayEvent is WmLButtonUp or WmLButtonDblClk or NinSelect)
                {
                    self.RaiseCommand(TrayCommand.ToggleWindow);
                }
                else if (trayEvent is WmRButtonUp or WmContextMenu)
                {
                    self.ShowContextMenu(hwnd);
                }

                return 0;
            }

            if (msg == WmAppUpdateState)
            {
                self.AddOrUpdateNotifyIcon(isAdd: !self._iconAdded);
                return 0;
            }

            if (self._taskbarCreatedMsg != 0 && msg == self._taskbarCreatedMsg)
            {
                self._iconAdded = false;
                self.AddOrUpdateNotifyIcon(isAdd: true);
                return 0;
            }

            if (self._activateInstanceMsg != 0 && msg == self._activateInstanceMsg)
            {
                self.RaiseCommand(TrayCommand.ShowWindow);
                return 0;
            }

            if (msg == WmClose)
            {
                DestroyWindow(hwnd);
                return 0;
            }

            if (msg == WmDestroy)
            {
                PostQuitMessage(0);
                return 0;
            }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(nint hwnd)
    {
        TrayState current = ReadState();
        nint menu = CreatePopupMenu();
        if (menu == 0)
        {
            return;
        }

        try
        {
            string toggleWindowText = current.IsWindowVisible ? "Hide DualAudio to Tray" : "Open DualAudio";
            string statusLine = $"Status: {current.StatusText}";
            string routingText = current.IsRunning ? "Stop Routing" : "Start Routing";

            AppendMenuW(menu, MfString, CmdToggleWindow, toggleWindowText);
            SetMenuDefaultItem(menu, CmdToggleWindow, 0);
            AppendMenuW(menu, MfString | MfGrayed, 0, statusLine);
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdToggleRouting, routingText);
            AppendMenuW(menu, MfString | (current.IsOutputAMuted ? MfChecked : 0), CmdToggleMuteA, "Mute Output A");
            AppendMenuW(menu, MfString | (current.IsOutputBMuted ? MfChecked : 0), CmdToggleMuteB, "Mute Output B");
            AppendMenuW(menu, MfString, CmdRefreshDevices, "Refresh Devices");
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdQuit, "Quit DualAudio");

            GetCursorPos(out Point pt);
            SetForegroundWindow(hwnd);

            uint chosen = TrackPopupMenuEx(
                menu,
                TpmReturnCmd | TpmRightButton | TpmNoNotify | TpmBottomAlign,
                pt.X,
                pt.Y,
                hwnd,
                0);

            PostMessageW(hwnd, 0, 0, 0);

            switch (chosen)
            {
                case CmdToggleWindow:
                    RaiseCommand(TrayCommand.ToggleWindow);
                    break;
                case CmdToggleRouting:
                    RaiseCommand(TrayCommand.ToggleRouting);
                    break;
                case CmdToggleMuteA:
                    RaiseCommand(TrayCommand.ToggleMuteA);
                    break;
                case CmdToggleMuteB:
                    RaiseCommand(TrayCommand.ToggleMuteB);
                    break;
                case CmdRefreshDevices:
                    RaiseCommand(TrayCommand.RefreshDevices);
                    break;
                case CmdQuit:
                    RaiseCommand(TrayCommand.Quit);
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void AddOrUpdateNotifyIcon(bool isAdd)
    {
        if (_msgHwnd == 0)
        {
            return;
        }

        TrayState current = ReadState();
        var data = new NotifyIconDataW
        {
            CbSize = (uint)sizeof(NotifyIconDataW),
            HWnd = _msgHwnd,
            UId = 1,
            UFlags = NifMessage | NifIcon | NifTip | NifShowTip,
            UCallbackMessage = WmAppTrayCallback,
            HIcon = current.IsRunning ? _liveIcon : _idleIcon,
            UVersion = NotifyIconVersion4,
        };

        string tip = $"DualAudio — {current.StatusText}";
        int copyLen = Math.Min(tip.Length, 127);
        for (int i = 0; i < copyLen; i++)
        {
            data.SzTip[i] = tip[i];
        }

        data.SzTip[copyLen] = '\0';

        if (isAdd)
        {
            if (Shell_NotifyIconW(NimAdd, ref data))
            {
                _iconAdded = true;
                Shell_NotifyIconW(NimSetVersion, ref data);
            }
        }
        else if (_iconAdded)
        {
            Shell_NotifyIconW(NimModify, ref data);
        }
    }

    private void RemoveNotifyIcon()
    {
        if (!_iconAdded || _msgHwnd == 0)
        {
            return;
        }

        var data = new NotifyIconDataW
        {
            CbSize = (uint)sizeof(NotifyIconDataW),
            HWnd = _msgHwnd,
            UId = 1,
        };

        Shell_NotifyIconW(NimDelete, ref data);
        _iconAdded = false;
    }

    private static nint CreateBgraIcon(bool isLive)
    {
        const int size = TrayIconBitmap.IconSize;
        byte[] bgra = TrayIconBitmap.RenderBgra(isLive, size);

        var bi = new BitmapV5Header
        {
            BSize = (uint)sizeof(BitmapV5Header),
            BWidth = size,
            BHeight = -size, // top-down DIB
            BPlanes = 1,
            BBitCount = 32,
            BCompression = 3, // BI_BITFIELDS
            BRedMask = 0x00FF0000,
            BGreenMask = 0x0000FF00,
            BBlueMask = 0x000000FF,
            BAlphaMask = 0xFF000000,
        };

        nint colorBmp = CreateDIBSection(0, ref bi, 0, out nint bits, 0, 0);
        if (colorBmp == 0 || bits == 0)
        {
            if (colorBmp != 0)
            {
                DeleteObject(colorBmp);
            }

            return 0;
        }

        Marshal.Copy(bgra, 0, bits, bgra.Length);
        nint maskBmp = CreateBitmap(size, size, 1, 1, 0);

        var iconInfo = new IconInfo
        {
            FIcon = 1,
            HbmMask = maskBmp,
            HbmColor = colorBmp,
        };

        nint hIcon = CreateIconIndirect(ref iconInfo);
        DeleteObject(colorBmp);
        if (maskBmp != 0)
        {
            DeleteObject(maskBmp);
        }

        return hIcon;
    }

    private void CleanupIcons()
    {
        if (_idleIcon != 0)
        {
            DestroyIcon(_idleIcon);
            _idleIcon = 0;
        }

        if (_liveIcon != 0)
        {
            DestroyIcon(_liveIcon);
            _liveIcon = 0;
        }
    }

    private TrayState ReadState()
    {
        using (_stateSync.EnterScope())
        {
            return _state;
        }
    }

    private void RaiseCommand(TrayCommand command) => CommandInvoked?.Invoke(command);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        nint hwnd = Volatile.Read(ref _msgHwnd);
        if (hwnd != 0)
        {
            PostMessageW(hwnd, WmClose, 0, 0);
        }

        Thread? thread = _thread;
        _thread = null;
        if (thread != null && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        if (ReferenceEquals(s_instance, this))
        {
            s_instance = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint HWnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Pt;
        public uint LPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint CbSize;
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public nint HInstance;
        public nint HIcon;
        public nint HCursor;
        public nint HbrBackground;
        public char* LpszMenuName;
        public char* LpszClassName;
        public nint HIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuidStruct
    {
        public uint Data1;
        public ushort Data2;
        public ushort Data3;
        public fixed byte Data4[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconDataW
    {
        public uint CbSize;
        public nint HWnd;
        public uint UId;
        public uint UFlags;
        public uint UCallbackMessage;
        public nint HIcon;
        public fixed char SzTip[128];
        public uint DwState;
        public uint DwStateMask;
        public fixed char SzInfo[256];
        public uint UVersion;
        public fixed char SzInfoTitle[64];
        public uint DwInfoFlags;
        public GuidStruct GuidItem;
        public nint HBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapV5Header
    {
        public uint BSize;
        public int BWidth;
        public int BHeight;
        public ushort BPlanes;
        public ushort BBitCount;
        public uint BCompression;
        public uint BSizeImage;
        public int BXPelsPerMeter;
        public int BYPelsPerMeter;
        public uint BClrUsed;
        public uint BClrImportant;
        public uint BRedMask;
        public uint BGreenMask;
        public uint BBlueMask;
        public uint BAlphaMask;
        public uint BCSType;
        public fixed int BEndpoints[9];
        public uint BGammaRed;
        public uint BGammaGreen;
        public uint BGammaBlue;
        public uint BIntent;
        public uint BProfileData;
        public uint BProfileSize;
        public uint BReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int FIcon;
        public int XHotspot;
        public int YHotspot;
        public nint HbmMask;
        public nint HbmColor;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(ref WndClassExW lpwcx);

    [LibraryImport("user32.dll")]
    private static partial nint CreateWindowExW(
        uint exStyle,
        char* className,
        char* windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        nint parent,
        nint menu,
        nint instance,
        nint param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int exitCode);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out Msg lpMsg, nint hwnd, uint filterMin, uint filterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(ref Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(ref Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int cmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(nint hMenu, uint uFlags, nuint uIdNewItem, string? lpNewItem);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMenuDefaultItem(nint hMenu, uint uItem, uint fByPos);

    [LibraryImport("user32.dll")]
    private static partial uint TrackPopupMenuEx(nint hMenu, uint flags, int x, int y, nint hwnd, nint lptpm);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint hMenu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point lpPoint);

    [LibraryImport("user32.dll")]
    private static partial nint CreateIconIndirect(ref IconInfo pIconInfo);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint hdc, ref BitmapV5Header pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateBitmap(int width, int height, uint planes, uint bitCount, nint bits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint hObject);

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);
}
