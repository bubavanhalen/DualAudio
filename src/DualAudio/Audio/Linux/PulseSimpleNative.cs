using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DualAudio.Audio.Linux;

/// <summary>
/// Dynamic P/Invoke bindings for <c>libpulse-simple.so.0</c>, which works seamlessly on both
/// PipeWire (<c>pipewire-pulse</c>) and PulseAudio Linux desktops with zero compile-time native
/// link requirements and full Native AOT compatibility.
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe class PulseSimpleNative
{
    public const int PaStreamPlayback = 1;
    public const int PaStreamRecord = 2;
    public const int PaSampleFloat32Le = 5;

    private static bool s_checked;
    private static bool s_available;

    private static delegate* unmanaged[Cdecl]<
        byte*, byte*, int, byte*, byte*, PaSampleSpec*, nint, PaBufferAttr*, int*, nint> s_new;
    private static delegate* unmanaged[Cdecl]<nint, byte*, nuint, int*, int> s_read;
    private static delegate* unmanaged[Cdecl]<nint, byte*, nuint, int*, int> s_write;
    private static delegate* unmanaged[Cdecl]<nint, int*, int> s_flush;
    private static delegate* unmanaged[Cdecl]<nint, void> s_free;
    private static delegate* unmanaged[Cdecl]<int, byte*> s_strerror;

    public static bool IsAvailable()
    {
        if (s_checked)
        {
            return s_available;
        }

        s_checked = true;
        if (!NativeLibrary.TryLoad("libpulse-simple.so.0", out nint pulseSimple)
            || !NativeLibrary.TryLoad("libpulse.so.0", out nint pulse))
        {
            s_available = false;
            return false;
        }

        s_new = (delegate* unmanaged[Cdecl]<
            byte*, byte*, int, byte*, byte*, PaSampleSpec*, nint, PaBufferAttr*, int*, nint>)
            NativeLibrary.GetExport(pulseSimple, "pa_simple_new");
        s_read = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, int*, int>)
            NativeLibrary.GetExport(pulseSimple, "pa_simple_read");
        s_write = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, int*, int>)
            NativeLibrary.GetExport(pulseSimple, "pa_simple_write");
        s_flush = (delegate* unmanaged[Cdecl]<nint, int*, int>)
            NativeLibrary.GetExport(pulseSimple, "pa_simple_flush");
        s_free = (delegate* unmanaged[Cdecl]<nint, void>)
            NativeLibrary.GetExport(pulseSimple, "pa_simple_free");
        s_strerror = (delegate* unmanaged[Cdecl]<int, byte*>)
            NativeLibrary.GetExport(pulse, "pa_strerror");

        s_available = true;
        return true;
    }

    public static nint OpenStream(
        string appName,
        int direction,
        string deviceName,
        string streamName,
        int sampleRate,
        int channels,
        int latencyMs,
        out string? error)
    {
        error = null;
        if (!IsAvailable())
        {
            error = "libpulse-simple.so.0 was not found. Install pipewire-pulse or libpulse0.";
            return 0;
        }

        var spec = new PaSampleSpec
        {
            Format = PaSampleFloat32Le,
            Rate = (uint)sampleRate,
            Channels = (byte)channels,
        };

        uint bytesPerSec = (uint)(sampleRate * channels * sizeof(float));
        uint targetBytes = Math.Max((uint)(channels * sizeof(float) * 64), (uint)(bytesPerSec * latencyMs / 1000));

        var attr = new PaBufferAttr
        {
            MaxLength = uint.MaxValue,
            TLength = direction == PaStreamPlayback ? targetBytes : uint.MaxValue,
            PreBuf = uint.MaxValue,
            MinReq = uint.MaxValue,
            FragSize = direction == PaStreamRecord ? targetBytes : uint.MaxValue,
        };

        byte[] appBytes = Encoding.UTF8.GetBytes(appName + "\0");
        byte[] devBytes = Encoding.UTF8.GetBytes(deviceName + "\0");
        byte[] streamBytes = Encoding.UTF8.GetBytes(streamName + "\0");

        int err = 0;
        fixed (byte* appPtr = appBytes)
        fixed (byte* devPtr = devBytes)
        fixed (byte* streamPtr = streamBytes)
        {
            nint handle = s_new(null, appPtr, direction, devPtr, streamPtr, &spec, 0, &attr, &err);
            if (handle == 0)
            {
                error = GetErrorString(err);
            }

            return handle;
        }
    }

    public static bool Read(nint handle, Span<byte> buffer, out int errorCode)
    {
        errorCode = 0;
        fixed (byte* ptr = buffer)
        {
            int err = 0;
            int rc = s_read(handle, ptr, (nuint)buffer.Length, &err);
            errorCode = err;
            return rc >= 0;
        }
    }

    public static bool Write(nint handle, ReadOnlySpan<byte> buffer, out int errorCode)
    {
        errorCode = 0;
        fixed (byte* ptr = buffer)
        {
            int err = 0;
            int rc = s_write(handle, ptr, (nuint)buffer.Length, &err);
            errorCode = err;
            return rc >= 0;
        }
    }

    public static void FlushAndFree(nint handle)
    {
        if (handle == 0 || !s_available)
        {
            return;
        }

        int err = 0;
        try { s_flush(handle, &err); } catch { }
        try { s_free(handle); } catch { }
    }

    public static string GetErrorString(int errorCode)
    {
        if (!s_available || s_strerror == null)
        {
            return $"PulseAudio error {errorCode}";
        }

        byte* msg = s_strerror(errorCode);
        return msg != null ? (Marshal.PtrToStringUTF8((nint)msg) ?? $"PulseAudio error {errorCode}") : $"PulseAudio error {errorCode}";
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PaBufferAttr
    {
        public uint MaxLength;
        public uint TLength;
        public uint PreBuf;
        public uint MinReq;
        public uint FragSize;
    }
}
