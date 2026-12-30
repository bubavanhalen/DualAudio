using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DualAudio.UI;

/// <summary>
/// Reads the user's active Windows 11 system accent color using pure Win32 P/Invoke
/// (zero WinRT dependencies, 100% Native AOT compatible) so DualAudio matches native
/// Windows 11 Settings controls automatically.
/// </summary>
public static partial class WindowsAccentColor
{
    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private const uint KeyRead = 0x20019;
    private const uint RegDword = 4;

    /// <summary>
    /// Attempts to read the active Windows 11 system accent color, normalized for readable Fluent UI usage.
    /// Returns <c>null</c> on non-Windows platforms or if the system color cannot be queried.
    /// </summary>
    public static ColorF? TryReadSystemAccent()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return TryReadWindowsAccentCore();
    }

    /// <summary>
    /// Parses a Windows Registry DWM <c>AccentColor</c> DWORD (0xAABBGGRR, little-endian ABGR)
    /// into a usable <see cref="ColorF"/>. Exposed internally for cross-platform unit testing.
    /// </summary>
    internal static bool TryParseRegistryAbgr(uint abgr, out ColorF color)
    {
        byte r = (byte)(abgr & 0xFF);
        byte g = (byte)((abgr >> 8) & 0xFF);
        byte b = (byte)((abgr >> 16) & 0xFF);

        return TryNormalizeAccent(r, g, b, out color);
    }

    /// <summary>
    /// Parses a <c>DwmGetColorizationColor</c> DWORD (0xAARRGGBB, ARGB) into a usable <see cref="ColorF"/>.
    /// </summary>
    internal static bool TryParseDwmArgb(uint argb, out ColorF color)
    {
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);

        return TryNormalizeAccent(r, g, b, out color);
    }

    private static bool TryNormalizeAccent(byte r, byte g, byte b, out ColorF color)
    {
        // Guard against degenerate near-black / near-white / invisible values.
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        if (max < 24 || min > 240)
        {
            color = default;
            return false;
        }

        uint rgb = ((uint)r << 16) | ((uint)g << 8) | b;
        color = ColorF.FromRgb(rgb);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static ColorF? TryReadWindowsAccentCore()
    {
        // 1. Primary source: HKCU\Software\Microsoft\Windows\DWM\AccentColor (0xAABBGGRR — exact Settings accent).
        if (TryReadRegistryDword(@"Software\Microsoft\Windows\DWM", "AccentColor", out uint abgr)
            && TryParseRegistryAbgr(abgr, out ColorF regAccent))
        {
            return regAccent;
        }

        // 2. Fallback: DwmGetColorizationColor (0xAARRGGBB).
        try
        {
            if (DwmGetColorizationColor(out uint argb, out _) == 0
                && TryParseDwmArgb(argb, out ColorF dwmAccent))
            {
                return dwmAccent;
            }
        }
        catch
        {
            // DWM unavailable (e.g. headless CI server session).
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static bool TryReadRegistryDword(string subKey, string valueName, out uint value)
    {
        value = 0;
        nint hKey = 0;

        try
        {
            if (RegOpenKeyExW(HkeyCurrentUser, subKey, 0, KeyRead, out hKey) != 0 || hKey == 0)
            {
                return false;
            }

            uint type = 0;
            uint data = 0;
            uint size = sizeof(uint);
            if (RegQueryValueExW(hKey, valueName, 0, ref type, ref data, ref size) != 0 || type != RegDword)
            {
                return false;
            }

            value = data;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hKey != 0)
            {
                RegCloseKey(hKey);
            }
        }
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueExW(nint hKey, string lpValueName, nint lpReserved, ref uint lpType, ref uint lpData, ref uint lpcbData);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint hKey);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetColorizationColor(out uint pcrColorization, [MarshalAs(UnmanagedType.Bool)] out bool pfOpaqueBlend);
}
