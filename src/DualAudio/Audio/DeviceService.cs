using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using CoreAudioRole = NAudio.CoreAudioApi.Role;

namespace DualAudio.Audio;

/// <summary>
/// Enumerates active Windows WASAPI render endpoints and watches for hot-plug / Bluetooth
/// connect and disconnect events with deterministic COM disposal.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DeviceService : IAudioDeviceService
{
    private readonly Lock _sync = new();
    private MMDeviceEnumerator? _enumerator;
    private MMDeviceNotificationClient? _notificationClient;
    private Timer? _debounceTimer;
    private bool _disposed;

    public event Action? DevicesChanged;

    public DeviceService()
    {
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _notificationClient = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notificationClient.DeviceAdded += OnDeviceEvent;
            _notificationClient.DeviceRemoved += OnDeviceEvent;
            _notificationClient.DeviceStateChanged += OnDeviceStateChanged;
            _notificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;
        }
        catch
        {
            // If Core Audio notification registration fails on a constrained system,
            // manual Refresh Devices still works cleanly via on-demand enumeration.
            DisposeNotificationsLocked();
        }
    }

    public IReadOnlyList<AudioDeviceInfo> GetActiveRenderDevices()
    {
        var results = new List<AudioDeviceInfo>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = TryGetDefaultRenderDeviceId(enumerator);

            using MMDeviceCollection endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            int count = endpoints.Count;

            for (int i = 0; i < count; i++)
            {
                try
                {
                    using MMDevice device = endpoints[i];
                    string id = device.ID;
                    string friendlyName = SafeGetFriendlyName(device, id);
                    (int sampleRate, int channels) = SafeGetMixFormat(device);

                    results.Add(new AudioDeviceInfo(
                        Id: id,
                        FriendlyName: friendlyName,
                        SampleRate: sampleRate,
                        Channels: channels,
                        IsDefault: string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)));
                }
                catch
                {
                    // Skip endpoints that disconnect or invalidate mid-enumeration.
                }
            }
        }
        catch
        {
            // Return whatever devices were safely enumerated without crashing the UI.
        }

        // Present the system default endpoint first, then sort alphabetically for predictable dropdown order.
        results.Sort(static (left, right) =>
        {
            int defaultCompare = right.IsDefault.CompareTo(left.IsDefault);
            return defaultCompare != 0
                ? defaultCompare
                : StringComparer.OrdinalIgnoreCase.Compare(left.FriendlyName, right.FriendlyName);
        });

        return results;
    }

    private static string? TryGetDefaultRenderDeviceId(MMDeviceEnumerator enumerator)
    {
        try
        {
            if (enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, CoreAudioRole.Multimedia, out MMDevice? multimedia))
            {
                using (multimedia)
                {
                    return multimedia.ID;
                }
            }

            if (enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, CoreAudioRole.Console, out MMDevice? console))
            {
                using (console)
                {
                    return console.ID;
                }
            }
        }
        catch
        {
            // No default render device is currently available.
        }

        return null;
    }

    private static string SafeGetFriendlyName(MMDevice device, string fallbackId)
    {
        try
        {
            string name = device.FriendlyName;
            if (!IsMissingOrUnknownName(name))
            {
                return name.Trim();
            }
        }
        catch
        {
            // Fall through to explicit property-store lookup below.
        }

        try
        {
            PropertyStore? props = device.Properties;
            if (props != null)
            {
                if (props.TryGetValue(PropertyKeys.PKEY_Device_FriendlyName, out string? friendly)
                    && !IsMissingOrUnknownName(friendly))
                {
                    return friendly!.Trim();
                }

                props.TryGetValue(PropertyKeys.PKEY_Device_DeviceDesc, out string? desc);
                props.TryGetValue(PropertyKeys.PKEY_DeviceInterface_FriendlyName, out string? iface);

                bool hasDesc = !IsMissingOrUnknownName(desc);
                bool hasIface = !IsMissingOrUnknownName(iface);

                if (hasDesc && hasIface)
                {
                    return $"{desc!.Trim()} ({iface!.Trim()})";
                }

                if (hasDesc)
                {
                    return desc!.Trim();
                }

                if (hasIface)
                {
                    return iface!.Trim();
                }
            }
        }
        catch
        {
            // Property store access can fail on virtual or restricted endpoints.
        }

        try
        {
            string deviceName = device.DeviceFriendlyName;
            if (!IsMissingOrUnknownName(deviceName))
            {
                return deviceName.Trim();
            }
        }
        catch
        {
            // Fall back to sanitized endpoint identifier.
        }

        return FormatFallbackEndpointName(fallbackId);
    }

    private static bool IsMissingOrUnknownName(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || string.Equals(value.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase);

    private static string FormatFallbackEndpointName(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return "Audio Device";
        }

        int lastDot = endpointId.LastIndexOf('.');
        string tail = lastDot >= 0 && lastDot + 1 < endpointId.Length
            ? endpointId[(lastDot + 1)..]
            : endpointId;
        if (tail.Length > 12)
        {
            tail = tail[^8..];
        }

        return $"Audio Endpoint ({tail})";
    }

    private static (int SampleRate, int Channels) SafeGetMixFormat(MMDevice device)
    {
        try
        {
            using AudioClient client = device.CreateAudioClient();
            WaveFormat mix = client.MixFormat;
            return (mix.SampleRate, mix.Channels);
        }
        catch
        {
            return (48000, 2);
        }
    }

    private void OnDeviceEvent(object? sender, DeviceNotificationEventArgs e) => ScheduleDevicesChanged();

    private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e) => ScheduleDevicesChanged();

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
    {
        if (e.Flow == DataFlow.Render)
        {
            ScheduleDevicesChanged();
        }
    }

    private void ScheduleDevicesChanged()
    {
        // Never invoke Core Audio calls directly on the COM notification thread; debounce onto thread pool.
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
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        DevicesChanged?.Invoke();
    }

    private void DisposeNotificationsLocked()
    {
        if (_notificationClient != null)
        {
            _notificationClient.DeviceAdded -= OnDeviceEvent;
            _notificationClient.DeviceRemoved -= OnDeviceEvent;
            _notificationClient.DeviceStateChanged -= OnDeviceStateChanged;
            _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged;
            try { _notificationClient.Dispose(); } catch { }
            _notificationClient = null;
        }

        if (_enumerator != null)
        {
            try { _enumerator.Dispose(); } catch { }
            _enumerator = null;
        }
    }

    public void Dispose()
    {
        using (_sync.EnterScope())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            DisposeNotificationsLocked();
        }
    }
}
