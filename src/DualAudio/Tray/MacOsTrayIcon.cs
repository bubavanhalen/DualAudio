using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DualAudio.Tray;

/// <summary>
/// Native macOS Menu Bar status item (<c>NSStatusBar</c> + dynamic <c>NSMenu</c>) built via
/// Objective-C runtime calls (<c>libobjc.A.dylib</c>, AppKit). Zero external dependencies,
/// zero reflection, 100% Native AOT compatible on Apple Silicon and Intel Macs.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed unsafe class MacOsTrayIcon : ITrayService
{
    private const double NsVariableStatusItemLength = -1.0;

    private static MacOsTrayIcon? s_instance;

    private readonly Lock _stateSync = new();
    private TrayState _state;
    private nint _statusItem;
    private nint _menu;
    private nint _target;
    private nint _idleImage;
    private nint _liveImage;
    private bool _active;
    private bool _disposed;

    // Objective-C & GCD runtime function pointers loaded dynamically from system frameworks.
    private static bool s_objcLoaded;
    private static nint s_msgSend;
    private static delegate* unmanaged[Cdecl]<byte*, nint> s_selRegisterName;
    private static delegate* unmanaged[Cdecl]<byte*, nint> s_objcGetClass;
    private static delegate* unmanaged[Cdecl]<nint, byte*, nint, nint> s_objcAllocateClassPair;
    private static delegate* unmanaged[Cdecl]<nint, void> s_objcRegisterClassPair;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte> s_classAddMethod;
    private static delegate* unmanaged[Cdecl]<nint> s_poolPush;
    private static delegate* unmanaged[Cdecl]<nint, void> s_poolPop;
    private static nint s_mainQueue;
    private static delegate* unmanaged[Cdecl]<nint, nint, delegate* unmanaged[Cdecl]<nint, void>, void> s_dispatchAsyncF;
    private static nint s_targetClass;

    public bool IsActive => Volatile.Read(ref _active);

    public event Action<TrayCommand>? CommandInvoked;

    public void Start(NativeSurface windowSurface, TrayState initialState)
    {
        if (Volatile.Read(ref _disposed) || !EnsureObjcLoaded())
        {
            return;
        }

        using (_stateSync.EnterScope())
        {
            _state = initialState;
        }

        s_instance = this;
        DispatchOnMain(&CreateStatusItemOnMain, 0);
    }

    public void UpdateState(TrayState state)
    {
        if (Volatile.Read(ref _disposed) || !s_objcLoaded)
        {
            return;
        }

        using (_stateSync.EnterScope())
        {
            _state = state;
        }

        DispatchOnMain(&UpdateStatusItemOnMain, 0);
    }

    public bool SetWindowVisible(NativeSurface windowSurface, bool visible)
    {
        if (!s_objcLoaded || !Volatile.Read(ref _active))
        {
            return false;
        }

        if (visible)
        {
            DispatchOnMain(&ShowAppOnMain, 0);
        }
        else
        {
            DispatchOnMain(&HideAppOnMain, 0);
        }

        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        if (s_objcLoaded && Volatile.Read(ref _statusItem) != 0)
        {
            DispatchOnMain(&DisposeStatusItemOnMain, 0);
        }

        Volatile.Write(ref _active, false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CreateStatusItemOnMain(nint context)
    {
        MacOsTrayIcon? self = s_instance;
        if (self == null || Volatile.Read(ref self._disposed))
        {
            return;
        }

        nint pool = s_poolPush();
        try
        {
            EnsureTargetClassRegistered();

            nint statusBarCls = GetClass("NSStatusBar");
            nint systemBar = Call0(statusBarCls, Sel("systemStatusBar"));
            nint item = CallDouble(systemBar, Sel("statusItemWithLength:"), NsVariableStatusItemLength);
            if (item == 0)
            {
                return;
            }

            _ = Call0(item, Sel("retain"));
            self._statusItem = item;
            self._idleImage = CreateNsImage(TrayIconBitmap.EncodePng(isLive: false));
            self._liveImage = CreateNsImage(TrayIconBitmap.EncodePng(isLive: true));

            nint target = Call0(Call0(s_targetClass, Sel("alloc")), Sel("init"));
            self._target = target;

            nint menuCls = GetClass("NSMenu");
            nint menu = Call1(Call0(menuCls, Sel("alloc")), Sel("initWithTitle:"), NsString("DualAudio"));
            CallInt(menu, Sel("setAutoenablesItems:"), 0);
            Call1(menu, Sel("setDelegate:"), target);
            self._menu = menu;

            Call1(item, Sel("setMenu:"), menu);
            self.ApplyButtonVisualsOnMain();
            Volatile.Write(ref self._active, true);
        }
        finally
        {
            s_poolPop(pool);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void UpdateStatusItemOnMain(nint context)
    {
        MacOsTrayIcon? self = s_instance;
        if (self == null || self._statusItem == 0 || Volatile.Read(ref self._disposed))
        {
            return;
        }

        nint pool = s_poolPush();
        try
        {
            self.ApplyButtonVisualsOnMain();
        }
        finally
        {
            s_poolPop(pool);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DisposeStatusItemOnMain(nint context)
    {
        MacOsTrayIcon? self = s_instance;
        if (self == null)
        {
            return;
        }

        nint pool = s_poolPush();
        try
        {
            nint item = Interlocked.Exchange(ref self._statusItem, 0);
            if (item != 0)
            {
                nint statusBar = Call0(GetClass("NSStatusBar"), Sel("systemStatusBar"));
                Call1(statusBar, Sel("removeStatusItem:"), item);
                Call0(item, Sel("release"));
            }

            ReleaseObject(ref self._menu);
            ReleaseObject(ref self._target);
            ReleaseObject(ref self._idleImage);
            ReleaseObject(ref self._liveImage);

            if (ReferenceEquals(s_instance, self))
            {
                s_instance = null;
            }
        }
        finally
        {
            s_poolPop(pool);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ShowAppOnMain(nint context)
    {
        nint pool = s_poolPush();
        try
        {
            nint app = Call0(GetClass("NSApplication"), Sel("sharedApplication"));
            Call1(app, Sel("unhide:"), 0);
            CallInt(app, Sel("activateIgnoringOtherApps:"), 1);
        }
        finally
        {
            s_poolPop(pool);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HideAppOnMain(nint context)
    {
        nint pool = s_poolPush();
        try
        {
            nint app = Call0(GetClass("NSApplication"), Sel("sharedApplication"));
            Call1(app, Sel("hide:"), 0);
        }
        finally
        {
            s_poolPop(pool);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void MenuNeedsUpdate(nint selfObj, nint selector, nint menu)
    {
        MacOsTrayIcon? self = s_instance;
        if (self == null || menu == 0)
        {
            return;
        }

        TrayState state = self.ReadState();
        Call0(menu, Sel("removeAllItems"));

        AddMenuItem(menu, state.IsWindowVisible ? "Hide DualAudio" : "Open DualAudio", self._target, (nint)TrayCommand.ToggleWindow, enabled: true, isChecked: false);
        AddMenuItem(menu, $"Status: {state.StatusText}", 0, 0, enabled: false, isChecked: false);
        AddSeparator(menu);
        AddMenuItem(menu, state.IsRunning ? "Stop Routing" : "Start Routing", self._target, (nint)TrayCommand.ToggleRouting, enabled: true, isChecked: false);
        AddMenuItem(menu, "Mute Output A", self._target, (nint)TrayCommand.ToggleMuteA, enabled: true, isChecked: state.IsOutputAMuted);
        AddMenuItem(menu, "Mute Output B", self._target, (nint)TrayCommand.ToggleMuteB, enabled: true, isChecked: state.IsOutputBMuted);
        AddMenuItem(menu, "Refresh Devices", self._target, (nint)TrayCommand.RefreshDevices, enabled: true, isChecked: false);
        AddSeparator(menu);
        AddMenuItem(menu, "Quit DualAudio", self._target, (nint)TrayCommand.Quit, enabled: true, isChecked: false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTrayMenuAction(nint selfObj, nint selector, nint sender)
    {
        MacOsTrayIcon? self = s_instance;
        if (self == null || sender == 0)
        {
            return;
        }

        nint tag = Call0(sender, Sel("tag"));
        self.CommandInvoked?.Invoke((TrayCommand)tag);
    }

    private void ApplyButtonVisualsOnMain()
    {
        TrayState current = ReadState();
        nint button = Call0(_statusItem, Sel("button"));
        if (button == 0)
        {
            return;
        }

        nint image = current.IsRunning ? _liveImage : _idleImage;
        if (image != 0)
        {
            Call1(button, Sel("setImage:"), image);
        }
        else
        {
            Call1(button, Sel("setTitle:"), NsString(current.IsRunning ? "● DA" : "○ DA"));
        }

        Call1(button, Sel("setToolTip:"), NsString($"DualAudio — {current.StatusText}"));
    }

    private static nint CreateNsImage(byte[] pngBytes)
    {
        fixed (byte* ptr = pngBytes)
        {
            nint nsDataCls = GetClass("NSData");
            nint data = CallPtrLen(nsDataCls, Sel("dataWithBytes:length:"), (nint)ptr, (nuint)pngBytes.Length);
            if (data == 0)
            {
                return 0;
            }

            nint nsImageCls = GetClass("NSImage");
            nint image = Call1(Call0(nsImageCls, Sel("alloc")), Sel("initWithData:"), data);
            if (image != 0)
            {
                CallSize(image, Sel("setSize:"), new NsSize(18.0, 18.0));
            }

            return image;
        }
    }

    private static void AddMenuItem(nint menu, string title, nint target, nint tag, bool enabled, bool isChecked)
    {
        nint itemCls = GetClass("NSMenuItem");
        nint action = target != 0 ? Sel("trayAction:") : 0;
        nint item = Call3(Call0(itemCls, Sel("alloc")), Sel("initWithTitle:action:keyEquivalent:"), NsString(title), action, NsString(""));
        if (target != 0)
        {
            Call1(item, Sel("setTarget:"), target);
            Call1(item, Sel("setTag:"), tag);
        }

        CallInt(item, Sel("setEnabled:"), enabled ? 1 : 0);
        Call1(item, Sel("setState:"), isChecked ? 1 : 0);
        Call1(menu, Sel("addItem:"), item);
        Call0(item, Sel("release"));
    }

    private static void AddSeparator(nint menu)
    {
        nint sep = Call0(GetClass("NSMenuItem"), Sel("separatorItem"));
        Call1(menu, Sel("addItem:"), sep);
    }

    private static void EnsureTargetClassRegistered()
    {
        if (s_targetClass != 0)
        {
            return;
        }

        nint existing = GetClass("DualAudioTrayTarget");
        if (existing != 0)
        {
            s_targetClass = existing;
            return;
        }

        nint nsObject = GetClass("NSObject");
        byte[] nameBytes = "DualAudioTrayTarget\0"u8.ToArray();
        fixed (byte* namePtr = nameBytes)
        {
            nint cls = s_objcAllocateClassPair(nsObject, namePtr, 0);
            AddMethod(cls, "menuNeedsUpdate:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&MenuNeedsUpdate, "v@:@");
            AddMethod(cls, "trayAction:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnTrayMenuAction, "v@:@");
            s_objcRegisterClassPair(cls);
            s_targetClass = cls;
        }
    }

    private static void AddMethod(nint cls, string selectorName, nint imp, string typeEncoding)
    {
        byte[] types = Encoding.ASCII.GetBytes(typeEncoding + "\0");
        fixed (byte* typesPtr = types)
        {
            s_classAddMethod(cls, Sel(selectorName), imp, typesPtr);
        }
    }

    private static void ReleaseObject(ref nint obj)
    {
        nint value = Interlocked.Exchange(ref obj, 0);
        if (value != 0)
        {
            Call0(value, Sel("release"));
        }
    }

    private TrayState ReadState()
    {
        using (_stateSync.EnterScope())
        {
            return _state;
        }
    }

    private static bool EnsureObjcLoaded()
    {
        if (s_objcLoaded)
        {
            return true;
        }

        if (!NativeLibrary.TryLoad("/usr/lib/libobjc.A.dylib", out nint objc)
            || !NativeLibrary.TryLoad("/usr/lib/libSystem.B.dylib", out nint libSystem))
        {
            return false;
        }

        NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out _);
        NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _);

        s_msgSend = NativeLibrary.GetExport(objc, "objc_msgSend");
        s_selRegisterName = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(objc, "sel_registerName");
        s_objcGetClass = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(objc, "objc_getClass");
        s_objcAllocateClassPair = (delegate* unmanaged[Cdecl]<nint, byte*, nint, nint>)NativeLibrary.GetExport(objc, "objc_allocateClassPair");
        s_objcRegisterClassPair = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(objc, "objc_registerClassPair");
        s_classAddMethod = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte>)NativeLibrary.GetExport(objc, "class_addMethod");
        s_poolPush = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(objc, "objc_autoreleasePoolPush");
        s_poolPop = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(objc, "objc_autoreleasePoolPop");

        s_mainQueue = NativeLibrary.GetExport(libSystem, "_dispatch_main_q");
        s_dispatchAsyncF = (delegate* unmanaged[Cdecl]<nint, nint, delegate* unmanaged[Cdecl]<nint, void>, void>)NativeLibrary.GetExport(libSystem, "dispatch_async_f");

        s_objcLoaded = true;
        return true;
    }

    private static void DispatchOnMain(delegate* unmanaged[Cdecl]<nint, void> func, nint context) =>
        s_dispatchAsyncF(s_mainQueue, context, func);

    private static nint Sel(string name)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* ptr = bytes)
        {
            return s_selRegisterName(ptr);
        }
    }

    private static nint GetClass(string name)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* ptr = bytes)
        {
            return s_objcGetClass(ptr);
        }
    }

    private static nint NsString(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* ptr = utf8)
        {
            return ((delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)s_msgSend)(
                GetClass("NSString"),
                Sel("stringWithUTF8String:"),
                ptr);
        }
    }

    private static nint Call0(nint receiver, nint sel) =>
        ((delegate* unmanaged[Cdecl]<nint, nint, nint>)s_msgSend)(receiver, sel);

    private static nint Call1(nint receiver, nint sel, nint arg1) =>
        ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)s_msgSend)(receiver, sel, arg1);

    private static nint Call3(nint receiver, nint sel, nint arg1, nint arg2, nint arg3) =>
        ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint>)s_msgSend)(receiver, sel, arg1, arg2, arg3);

    private static void CallInt(nint receiver, nint sel, int value) =>
        ((delegate* unmanaged[Cdecl]<nint, nint, int, void>)s_msgSend)(receiver, sel, value);

    private static nint CallDouble(nint receiver, nint sel, double value) =>
        ((delegate* unmanaged[Cdecl]<nint, nint, double, nint>)s_msgSend)(receiver, sel, value);

    private static nint CallPtrLen(nint receiver, nint sel, nint ptr, nuint len) =>
        ((delegate* unmanaged[Cdecl]<nint, nint, nint, nuint, nint>)s_msgSend)(receiver, sel, ptr, len);

    private static void CallSize(nint receiver, nint sel, NsSize size) =>
        ((delegate* unmanaged[Cdecl]<nint, nint, NsSize, void>)s_msgSend)(receiver, sel, size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NsSize(double width, double height)
    {
        public double Width = width;
        public double Height = height;
    }
}
