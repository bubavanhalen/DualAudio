using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DualAudio.Audio.MacOS;

/// <summary>
/// Enumerates active macOS CoreAudio output devices (AirPods, Pixel Buds, BlackHole, Built-in Speakers)
/// and registers native CoreAudio property listeners for hot-plug/disconnect notifications.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed unsafe class MacOsDeviceService : IAudioDeviceService
{
    private static MacOsDeviceService? s_listenerInstance;

    private readonly Lock _sync = new();
    private Timer? _debounceTimer;
    private bool _listenerRegistered;
    private bool _disposed;

    public event Action? DevicesChanged;

    public MacOsDeviceService()
    {
        if (!CoreAudioNative.IsAvailable())
        {
            return;
        }

        s_listenerInstance = this;
        var devicesAddr = new CoreAudioNative.AudioObjectPropertyAddress(
            CoreAudioNative.KAudioHardwarePropertyDevices,
            CoreAudioNative.KAudioObjectPropertyScopeGlobal,
            CoreAudioNative.KAudioObjectPropertyElementMain);

        if (CoreAudioNative.AudioObjectAddPropertyListener(
            CoreAudioNative.KAudioObjectSystemObject,
            &devicesAddr,
            &OnCoreAudioPropertyChanged,
            0) == 0)
        {
            _listenerRegistered = true;
        }
    }

    public IReadOnlyList<AudioDeviceInfo> GetActiveRenderDevices()
    {
        if (!CoreAudioNative.IsAvailable())
        {
            return [];
        }

        uint defaultDeviceId = GetDefaultOutputDeviceId();
        uint[] deviceIds = GetAllAudioDeviceIds();
        if (deviceIds.Length == 0)
        {
            return [];
        }

        var results = new List<AudioDeviceInfo>(deviceIds.Length);
        for (int i = 0; i < deviceIds.Length; i++)
        {
            uint devId = deviceIds[i];
            int outChannels = CoreAudioNative.GetChannelCount(devId, CoreAudioNative.KAudioDevicePropertyScopeOutput);
            if (outChannels <= 0)
            {
                continue;
            }

            string? uid = GetStringProperty(devId, CoreAudioNative.KAudioDevicePropertyDeviceUid);
            if (string.IsNullOrWhiteSpace(uid))
            {
                continue;
            }

            string name = GetStringProperty(devId, CoreAudioNative.KAudioObjectPropertyName) ?? uid;
            int sampleRate = GetNominalSampleRate(devId);

            results.Add(new AudioDeviceInfo(
                Id: uid,
                FriendlyName: name.Trim(),
                SampleRate: sampleRate,
                Channels: outChannels,
                IsDefault: devId == defaultDeviceId));
        }

        results.Sort(static (left, right) =>
        {
            int defaultCompare = right.IsDefault.CompareTo(left.IsDefault);
            return defaultCompare != 0
                ? defaultCompare
                : StringComparer.OrdinalIgnoreCase.Compare(left.FriendlyName, right.FriendlyName);
        });

        return results.ToArray();
    }

    internal static uint FindDeviceIdByUid(string uid)
    {
        uint[] ids = GetAllAudioDeviceIds();
        for (int i = 0; i < ids.Length; i++)
        {
            string? devUid = GetStringProperty(ids[i], CoreAudioNative.KAudioDevicePropertyDeviceUid);
            if (string.Equals(devUid, uid, StringComparison.Ordinal))
            {
                return ids[i];
            }
        }

        return 0;
    }

    private static uint[] GetAllAudioDeviceIds()
    {
        var addr = new CoreAudioNative.AudioObjectPropertyAddress(
            CoreAudioNative.KAudioHardwarePropertyDevices,
            CoreAudioNative.KAudioObjectPropertyScopeGlobal,
            CoreAudioNative.KAudioObjectPropertyElementMain);

        uint size = 0;
        if (CoreAudioNative.AudioObjectGetPropertyDataSize(CoreAudioNative.KAudioObjectSystemObject, &addr, 0, 0, &size) != 0
            || size < sizeof(uint))
        {
            return [];
        }

        int count = (int)(size / sizeof(uint));
        var ids = new uint[count];
        fixed (uint* ptr = ids)
        {
            if (CoreAudioNative.AudioObjectGetPropertyData(CoreAudioNative.KAudioObjectSystemObject, &addr, 0, 0, &size, ptr) != 0)
            {
                return [];
            }
        }

        return ids;
    }

    private static uint GetDefaultOutputDeviceId()
    {
        var addr = new CoreAudioNative.AudioObjectPropertyAddress(
            CoreAudioNative.KAudioHardwarePropertyDefaultOutputDevice,
            CoreAudioNative.KAudioObjectPropertyScopeGlobal,
            CoreAudioNative.KAudioObjectPropertyElementMain);

        uint id = 0;
        uint size = sizeof(uint);
        return CoreAudioNative.AudioObjectGetPropertyData(CoreAudioNative.KAudioObjectSystemObject, &addr, 0, 0, &size, &id) == 0
            ? id
            : 0;
    }

    private static string? GetStringProperty(uint deviceId, uint selector)
    {
        var addr = new CoreAudioNative.AudioObjectPropertyAddress(
            selector,
            CoreAudioNative.KAudioObjectPropertyScopeGlobal,
            CoreAudioNative.KAudioObjectPropertyElementMain);

        nint cfStr = 0;
        uint size = (uint)sizeof(nint);
        if (CoreAudioNative.AudioObjectGetPropertyData(deviceId, &addr, 0, 0, &size, &cfStr) != 0)
        {
            return null;
        }

        return CoreAudioNative.ReadAndReleaseCfString(cfStr);
    }

    private static int GetNominalSampleRate(uint deviceId)
    {
        var addr = new CoreAudioNative.AudioObjectPropertyAddress(
            CoreAudioNative.KAudioDevicePropertyNominalSampleRate,
            CoreAudioNative.KAudioObjectPropertyScopeGlobal,
            CoreAudioNative.KAudioObjectPropertyElementMain);

        double rate = 48000.0;
        uint size = sizeof(double);
        if (CoreAudioNative.AudioObjectGetPropertyData(deviceId, &addr, 0, 0, &size, &rate) == 0 && rate > 0)
        {
            return (int)Math.Round(rate);
        }

        return 48000;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnCoreAudioPropertyChanged(
        uint objectId,
        uint numberAddresses,
        CoreAudioNative.AudioObjectPropertyAddress* addresses,
        nint clientData)
    {
        s_listenerInstance?.ScheduleDevicesChanged();
        return 0;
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

            if (_listenerRegistered && CoreAudioNative.IsAvailable())
            {
                var devicesAddr = new CoreAudioNative.AudioObjectPropertyAddress(
                    CoreAudioNative.KAudioHardwarePropertyDevices,
                    CoreAudioNative.KAudioObjectPropertyScopeGlobal,
                    CoreAudioNative.KAudioObjectPropertyElementMain);

                CoreAudioNative.AudioObjectRemovePropertyListener(
                    CoreAudioNative.KAudioObjectSystemObject,
                    &devicesAddr,
                    &OnCoreAudioPropertyChanged,
                    0);
                _listenerRegistered = false;
            }

            if (ReferenceEquals(s_listenerInstance, this))
            {
                s_listenerInstance = null;
            }
        }
    }
}
