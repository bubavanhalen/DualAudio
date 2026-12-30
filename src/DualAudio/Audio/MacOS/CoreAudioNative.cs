using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DualAudio.Audio.MacOS;

/// <summary>
/// Dynamic P/Invoke bindings for macOS <c>CoreAudio.framework</c>, <c>AudioToolbox.framework</c>,
/// and <c>CoreFoundation.framework</c>. Zero reflection, zero compile-time native dependencies,
/// 100% Native AOT compatible on Apple Silicon and Intel Macs.
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe class CoreAudioNative
{
    public const uint KAudioObjectSystemObject = 1;
    public const uint KAudioObjectPropertyScopeGlobal = 0x676C6F62; // 'glob'
    public const uint KAudioDevicePropertyScopeInput = 0x696E7074;  // 'inpt'
    public const uint KAudioDevicePropertyScopeOutput = 0x6F757470; // 'outp'
    public const uint KAudioObjectPropertyElementMain = 0;

    public const uint KAudioHardwarePropertyDevices = 0x64657623;               // 'dev#'
    public const uint KAudioHardwarePropertyDefaultOutputDevice = 0x644F7574;   // 'dOut'
    public const uint KAudioObjectPropertyName = 0x6C6E616D;                    // 'lnam'
    public const uint KAudioDevicePropertyDeviceUid = 0x75696420;               // 'uid '
    public const uint KAudioDevicePropertyNominalSampleRate = 0x6E737274;       // 'nsrt'
    public const uint KAudioDevicePropertyStreamConfiguration = 0x736C6179;     // 'slay'

    public const uint KAudioFormatLinearPcm = 0x6C70636D;                       // 'lpcm'
    public const uint KAudioFormatFlagIsFloat = 1u << 0;
    public const uint KAudioFormatFlagIsPacked = 1u << 3;
    public const uint KAudioQueuePropertyCurrentDevice = 0x61716364;            // 'aqcd'

    private const uint KCfStringEncodingUtf8 = 0x08000100;

    private static bool s_checked;
    private static bool s_available;

    public static delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, uint, nint, uint*, int> AudioObjectGetPropertyDataSize;
    public static delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, uint, nint, uint*, void*, int> AudioObjectGetPropertyData;
    public static delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, delegate* unmanaged[Cdecl]<uint, uint, AudioObjectPropertyAddress*, nint, int>, nint, int> AudioObjectAddPropertyListener;
    public static delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, delegate* unmanaged[Cdecl]<uint, uint, AudioObjectPropertyAddress*, nint, int>, nint, int> AudioObjectRemovePropertyListener;

    public static delegate* unmanaged[Cdecl]<
        AudioStreamBasicDescription*,
        delegate* unmanaged[Cdecl]<nint, nint, AudioQueueBuffer*, nint, uint, nint, void>,
        nint, nint, nint, uint, nint*, int> AudioQueueNewInput;

    public static delegate* unmanaged[Cdecl]<
        AudioStreamBasicDescription*,
        delegate* unmanaged[Cdecl]<nint, nint, AudioQueueBuffer*, void>,
        nint, nint, nint, uint, nint*, int> AudioQueueNewOutput;

    public static delegate* unmanaged[Cdecl]<nint, uint, AudioQueueBuffer**, int> AudioQueueAllocateBuffer;
    public static delegate* unmanaged[Cdecl]<nint, AudioQueueBuffer*, uint, nint, int> AudioQueueEnqueueBuffer;
    public static delegate* unmanaged[Cdecl]<nint, uint, void*, uint, int> AudioQueueSetProperty;
    public static delegate* unmanaged[Cdecl]<nint, nint, int> AudioQueueStart;
    public static delegate* unmanaged[Cdecl]<nint, byte, int> AudioQueueStop;
    public static delegate* unmanaged[Cdecl]<nint, byte, int> AudioQueueDispose;

    private static delegate* unmanaged[Cdecl]<nint, byte*, uint, nint> s_cfStringCreateWithCString;
    private static delegate* unmanaged[Cdecl]<nint, byte*, nint, uint, byte> s_cfStringGetCString;
    private static delegate* unmanaged[Cdecl]<nint, void> s_cfRelease;

    public static bool IsAvailable()
    {
        if (s_checked)
        {
            return s_available;
        }

        s_checked = true;
        if (!NativeLibrary.TryLoad("/System/Library/Frameworks/CoreAudio.framework/CoreAudio", out nint coreAudio)
            || !NativeLibrary.TryLoad("/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox", out nint audioToolbox)
            || !NativeLibrary.TryLoad("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", out nint cf))
        {
            s_available = false;
            return false;
        }

        AudioObjectGetPropertyDataSize = (delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, uint, nint, uint*, int>)
            NativeLibrary.GetExport(coreAudio, "AudioObjectGetPropertyDataSize");
        AudioObjectGetPropertyData = (delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, uint, nint, uint*, void*, int>)
            NativeLibrary.GetExport(coreAudio, "AudioObjectGetPropertyData");
        AudioObjectAddPropertyListener = (delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, delegate* unmanaged[Cdecl]<uint, uint, AudioObjectPropertyAddress*, nint, int>, nint, int>)
            NativeLibrary.GetExport(coreAudio, "AudioObjectAddPropertyListener");
        AudioObjectRemovePropertyListener = (delegate* unmanaged[Cdecl]<uint, AudioObjectPropertyAddress*, delegate* unmanaged[Cdecl]<uint, uint, AudioObjectPropertyAddress*, nint, int>, nint, int>)
            NativeLibrary.GetExport(coreAudio, "AudioObjectRemovePropertyListener");

        AudioQueueNewInput = (delegate* unmanaged[Cdecl]<
            AudioStreamBasicDescription*,
            delegate* unmanaged[Cdecl]<nint, nint, AudioQueueBuffer*, nint, uint, nint, void>,
            nint, nint, nint, uint, nint*, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueNewInput");
        AudioQueueNewOutput = (delegate* unmanaged[Cdecl]<
            AudioStreamBasicDescription*,
            delegate* unmanaged[Cdecl]<nint, nint, AudioQueueBuffer*, void>,
            nint, nint, nint, uint, nint*, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueNewOutput");
        AudioQueueAllocateBuffer = (delegate* unmanaged[Cdecl]<nint, uint, AudioQueueBuffer**, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueAllocateBuffer");
        AudioQueueEnqueueBuffer = (delegate* unmanaged[Cdecl]<nint, AudioQueueBuffer*, uint, nint, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueEnqueueBuffer");
        AudioQueueSetProperty = (delegate* unmanaged[Cdecl]<nint, uint, void*, uint, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueSetProperty");
        AudioQueueStart = (delegate* unmanaged[Cdecl]<nint, nint, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueStart");
        AudioQueueStop = (delegate* unmanaged[Cdecl]<nint, byte, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueStop");
        AudioQueueDispose = (delegate* unmanaged[Cdecl]<nint, byte, int>)
            NativeLibrary.GetExport(audioToolbox, "AudioQueueDispose");

        s_cfStringCreateWithCString = (delegate* unmanaged[Cdecl]<nint, byte*, uint, nint>)
            NativeLibrary.GetExport(cf, "CFStringCreateWithCString");
        s_cfStringGetCString = (delegate* unmanaged[Cdecl]<nint, byte*, nint, uint, byte>)
            NativeLibrary.GetExport(cf, "CFStringGetCString");
        s_cfRelease = (delegate* unmanaged[Cdecl]<nint, void>)
            NativeLibrary.GetExport(cf, "CFRelease");

        s_available = true;
        return true;
    }

    public static nint CreateCfString(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* ptr = bytes)
        {
            return s_cfStringCreateWithCString(0, ptr, KCfStringEncodingUtf8);
        }
    }

    public static string? ReadAndReleaseCfString(nint cfStr)
    {
        if (cfStr == 0)
        {
            return null;
        }

        try
        {
            Span<byte> buffer = stackalloc byte[512];
            fixed (byte* ptr = buffer)
            {
                if (s_cfStringGetCString(cfStr, ptr, buffer.Length, KCfStringEncodingUtf8) != 0)
                {
                    return Marshal.PtrToStringUTF8((nint)ptr);
                }
            }

            return null;
        }
        finally
        {
            s_cfRelease(cfStr);
        }
    }

    public static void CfRelease(nint obj)
    {
        if (obj != 0)
        {
            s_cfRelease(obj);
        }
    }

    public static int GetChannelCount(uint deviceId, uint scope)
    {
        var addr = new AudioObjectPropertyAddress(KAudioDevicePropertyStreamConfiguration, scope, KAudioObjectPropertyElementMain);
        uint size = 0;
        if (AudioObjectGetPropertyDataSize(deviceId, &addr, 0, 0, &size) != 0 || size < 4)
        {
            return 0;
        }

        byte[] raw = new byte[size];
        fixed (byte* ptr = raw)
        {
            if (AudioObjectGetPropertyData(deviceId, &addr, 0, 0, &size, ptr) != 0)
            {
                return 0;
            }

            uint numBuffers = *(uint*)ptr;
            // On 64-bit macOS, AudioBufferList has 4-byte uint mNumberBuffers + 4-byte pad before AudioBuffer[0] (16 bytes each).
            int offset = 8;
            int totalChannels = 0;
            for (uint i = 0; i < numBuffers && offset + 16 <= raw.Length; i++)
            {
                totalChannels += (int)(*(uint*)(ptr + offset));
                offset += 16;
            }

            return totalChannels;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioObjectPropertyAddress(uint selector, uint scope, uint element)
    {
        public uint Selector = selector;
        public uint Scope = scope;
        public uint Element = element;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;

        public static AudioStreamBasicDescription CreateFloat32(int sampleRate, int channels)
        {
            uint bytesPerFrame = (uint)(channels * sizeof(float));
            return new AudioStreamBasicDescription
            {
                SampleRate = sampleRate,
                FormatId = KAudioFormatLinearPcm,
                FormatFlags = KAudioFormatFlagIsFloat | KAudioFormatFlagIsPacked,
                BytesPerPacket = bytesPerFrame,
                FramesPerPacket = 1,
                BytesPerFrame = bytesPerFrame,
                ChannelsPerFrame = (uint)channels,
                BitsPerChannel = 32,
                Reserved = 0,
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioQueueBuffer
    {
        public uint AudioDataBytesCapacity;
        public void* AudioData;
        public uint AudioDataByteSize;
        public void* UserData;
        public uint PacketDescriptionCapacity;
        public void* PacketDescriptions;
        public uint PacketDescriptionCount;
    }
}
