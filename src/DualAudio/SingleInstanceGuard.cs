using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DualAudio.Tray;

namespace DualAudio;

/// <summary>
/// Enforces a single running desktop instance of DualAudio per user session.
/// On Windows, acquires a session-local kernel <see cref="Mutex"/> and activates (unhides and focuses)
/// the already-running instance when a second launch is attempted. On Linux/macOS, acquires an exclusive
/// kernel-managed lock file in the user's runtime/temp directory.
/// </summary>
public sealed partial class SingleInstanceGuard : IDisposable
{
    public const string DefaultInstanceName = "DualAudio.SingleInstance.v1";

    private Mutex? _windowsMutex;
    private FileStream? _unixLockFile;
    private bool _disposed;

    private SingleInstanceGuard(Mutex? windowsMutex, FileStream? unixLockFile)
    {
        _windowsMutex = windowsMutex;
        _unixLockFile = unixLockFile;
    }

    /// <summary>
    /// Attempts to claim ownership of the single-instance lock for <paramref name="instanceName"/>.
    /// Returns a disposable guard when this process is the primary instance, or <c>null</c> when another
    /// instance is already running.
    /// </summary>
    public static SingleInstanceGuard? TryAcquire(string instanceName = DefaultInstanceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);

        if (OperatingSystem.IsWindows())
        {
            return TryAcquireWindows(instanceName);
        }

        return TryAcquireUnix(instanceName);
    }

    /// <summary>
    /// Signals the already-running DualAudio instance to restore and focus its window (including from tray).
    /// </summary>
    public static void ActivateExistingInstance()
    {
        if (OperatingSystem.IsWindows())
        {
            ActivateExistingWindowsInstance();
        }
    }

    [SupportedOSPlatform("windows")]
    private static SingleInstanceGuard? TryAcquireWindows(string instanceName)
    {
        string mutexName = $@"Local\{instanceName}";
        Mutex? mutex = null;

        try
        {
            mutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
            if (createdNew)
            {
                return new SingleInstanceGuard(mutex, unixLockFile: null);
            }

            mutex.Dispose();
            return null;
        }
        catch
        {
            mutex?.Dispose();
            return null;
        }
    }

    private static SingleInstanceGuard? TryAcquireUnix(string instanceName)
    {
        string baseDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtimeDir
            && Directory.Exists(runtimeDir)
                ? runtimeDir
                : Path.GetTempPath();

        string safeName = SanitizeFileName(instanceName);
        string lockPath = Path.Combine(baseDir, $"{safeName}.lock");

        try
        {
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);

            return new SingleInstanceGuard(windowsMutex: null, unixLockFile: stream);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ActivateExistingWindowsInstance()
    {
        try
        {
            nint trayHwnd = FindWindowW(WindowsTrayIcon.TrayWindowClassName, null);
            if (trayHwnd != 0)
            {
                _ = GetWindowThreadProcessId(trayHwnd, out uint existingPid);
                if (existingPid != 0)
                {
                    AllowSetForegroundWindow(existingPid);
                }

                uint activateMsg = RegisterWindowMessageW(WindowsTrayIcon.ActivateInstanceMessageName);
                if (activateMsg != 0)
                {
                    PostMessageW(trayHwnd, activateMsg, 0, 0);
                    return;
                }
            }

            // Fallback if tray message window is unavailable: bring visible top-level window to front.
            nint mainHwnd = FindWindowW(null, "DualAudio");
            if (mainHwnd != 0)
            {
                _ = GetWindowThreadProcessId(mainHwnd, out uint pid);
                if (pid != 0)
                {
                    AllowSetForegroundWindow(pid);
                }

                ShowWindow(mainHwnd, IsIconic(mainHwnd) ? 9 : 5);
                SetForegroundWindow(mainHwnd);
            }
        }
        catch
        {
            // Never fail exit if activation signaling cannot reach the existing process.
        }
    }

    private static string SanitizeFileName(string value)
    {
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 96)];
        int written = 0;
        for (int i = 0; i < value.Length && written < buffer.Length; i++)
        {
            char c = value[i];
            buffer[written++] = char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_';
        }

        return new string(buffer[..written]);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Mutex? mutex = Interlocked.Exchange(ref _windowsMutex, null);
        if (mutex != null)
        {
            try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
        }

        FileStream? lockFile = Interlocked.Exchange(ref _unixLockFile, null);
        if (lockFile != null)
        {
            try { lockFile.Dispose(); } catch { }
        }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string? lpClassName, string? lpWindowName);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint dwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int cmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);
}
