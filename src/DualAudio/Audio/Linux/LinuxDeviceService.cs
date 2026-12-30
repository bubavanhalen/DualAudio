using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;

namespace DualAudio.Audio.Linux;

/// <summary>
/// Enumerates active PipeWire/PulseAudio output sinks via <c>pactl</c> and watches live
/// hot-plug/Bluetooth sink events via <c>pactl subscribe</c> with zero reflection.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxDeviceService : IAudioDeviceService
{
    private readonly Lock _sync = new();
    private Process? _subscribeProcess;
    private Thread? _watcherThread;
    private Timer? _debounceTimer;
    private bool _disposed;

    public event Action? DevicesChanged;

    public LinuxDeviceService()
    {
        StartWatcher();
    }

    public IReadOnlyList<AudioDeviceInfo> GetActiveRenderDevices()
    {
        string? defaultSink = RunPactl("get-default-sink")?.Trim();
        string? sinksText = RunPactl("list sinks");
        if (string.IsNullOrWhiteSpace(sinksText))
        {
            return [];
        }

        return ParsePactlSinks(sinksText, defaultSink);
    }

    /// <summary>
    /// Parses <c>pactl list sinks</c> output cleanly without regex backtracking or reflection.
    /// </summary>
    internal static AudioDeviceInfo[] ParsePactlSinks(string output, string? defaultSinkName)
    {
        var results = new List<AudioDeviceInfo>();
        string? currentName = null;
        string? currentDescription = null;
        int currentRate = 48000;
        int currentChannels = 2;

        void FlushCurrent()
        {
            if (string.IsNullOrWhiteSpace(currentName))
            {
                return;
            }

            results.Add(new AudioDeviceInfo(
                Id: currentName,
                FriendlyName: string.IsNullOrWhiteSpace(currentDescription) ? currentName : currentDescription,
                SampleRate: currentRate > 0 ? currentRate : 48000,
                Channels: currentChannels > 0 ? currentChannels : 2,
                IsDefault: string.Equals(currentName, defaultSinkName, StringComparison.Ordinal)));

            currentName = null;
            currentDescription = null;
            currentRate = 48000;
            currentChannels = 2;
        }

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            ReadOnlySpan<char> trimmed = line.AsSpan().Trim();
            if (trimmed.StartsWith("Sink #", StringComparison.Ordinal))
            {
                FlushCurrent();
                continue;
            }

            if (trimmed.StartsWith("Name:", StringComparison.Ordinal))
            {
                currentName = trimmed["Name:".Length..].Trim().ToString();
            }
            else if (trimmed.StartsWith("Description:", StringComparison.Ordinal))
            {
                currentDescription = trimmed["Description:".Length..].Trim().ToString();
            }
            else if (trimmed.StartsWith("Sample Specification:", StringComparison.Ordinal))
            {
                ParseSampleSpec(trimmed["Sample Specification:".Length..], out currentRate, out currentChannels);
            }
        }

        FlushCurrent();

        results.Sort(static (left, right) =>
        {
            int defaultCompare = right.IsDefault.CompareTo(left.IsDefault);
            return defaultCompare != 0
                ? defaultCompare
                : StringComparer.OrdinalIgnoreCase.Compare(left.FriendlyName, right.FriendlyName);
        });

        return results.ToArray();
    }

    private static void ParseSampleSpec(ReadOnlySpan<char> spec, out int sampleRate, out int channels)
    {
        sampleRate = 48000;
        channels = 2;

        // Example: "float32le 2ch 48000Hz" or "s16le 2ch 44100Hz"
        int i = 0;
        while (i < spec.Length)
        {
            while (i < spec.Length && char.IsWhiteSpace(spec[i]))
            {
                i++;
            }

            int start = i;
            while (i < spec.Length && !char.IsWhiteSpace(spec[i]))
            {
                i++;
            }

            ReadOnlySpan<char> token = spec[start..i];
            if (token.EndsWith("Hz", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(token[..^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rate)
                && rate > 0)
            {
                sampleRate = rate;
            }
            else if (token.EndsWith("ch", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(token[..^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ch)
                && ch > 0)
            {
                channels = ch;
            }
        }
    }

    private void StartWatcher()
    {
        _watcherThread = new Thread(WatchEvents)
        {
            IsBackground = true,
            Name = "DualAudio Linux Device Watcher",
        };
        _watcherThread.Start();
    }

    private void WatchEvents()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "pactl",
                Arguments = "subscribe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.Environment["LC_ALL"] = "C";

            var proc = Process.Start(startInfo);
            if (proc == null)
            {
                return;
            }

            using (_sync.EnterScope())
            {
                if (_disposed)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                    return;
                }

                _subscribeProcess = proc;
            }

            while (!Volatile.Read(ref _disposed))
            {
                string? line = proc.StandardOutput.ReadLine();
                if (line == null)
                {
                    break;
                }

                if (line.Contains("on sink", StringComparison.Ordinal)
                    || line.Contains("on server", StringComparison.Ordinal))
                {
                    ScheduleDevicesChanged();
                }
            }
        }
        catch
        {
            // pactl unavailable — manual Refresh still works gracefully.
        }
    }

    private void ScheduleDevicesChanged()
    {
        using (_sync.EnterScope())
        {
            if (_disposed)
            {
                return;
            }

            if (_debounceTimer == null)
            {
                _debounceTimer = new Timer(OnDebounceElapsed, null, 250, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(250, Timeout.Infinite);
            }
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        if (!Volatile.Read(ref _disposed))
        {
            DevicesChanged?.Invoke();
        }
    }

    private static string? RunPactl(string arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "pactl",
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.Environment["LC_ALL"] = "C";

            using Process? proc = Process.Start(startInfo);
            if (proc == null)
            {
                return null;
            }

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return proc.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        Process? proc;
        using (_sync.EnterScope())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            proc = _subscribeProcess;
            _subscribeProcess = null;
        }

        if (proc != null)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.Dispose(); } catch { }
        }
    }
}
