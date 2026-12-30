using System.Text.Json;
using System.Text.Json.Serialization;

namespace DualAudio;

/// <summary>
/// Persisted user preferences saved atomically to <c>%APPDATA%\DualAudio\settings.json</c>
/// (or <c>$DUALAUDIO_CONFIG_DIR/settings.json</c>) using Native AOT source-generated JSON.
/// </summary>
public sealed record DualAudioSettings
{
    public string? SourceDeviceId { get; init; }
    public string? OutputADeviceId { get; init; }
    public string? OutputBDeviceId { get; init; }
    public int VolumeA { get; init; } = 100;
    public int VolumeB { get; init; } = 100;
    public int DelayMsA { get; init; }
    public int DelayMsB { get; init; }
    public bool MutedA { get; init; }
    public bool MutedB { get; init; }
    public string ThemePreference { get; init; } = "system";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DualAudioSettings))]
internal sealed partial class DualAudioJsonContext : JsonSerializerContext;

/// <summary>
/// Zero-reflection, Native AOT-safe persistence helper for <see cref="DualAudioSettings"/>.
/// </summary>
public static class AppSettingsStore
{
    public const string ConfigDirEnvVar = "DUALAUDIO_CONFIG_DIR";
    private const string SettingsFileName = "settings.json";

    public static string GetSettingsPath(string? directoryOverride = null)
    {
        string dir;
        if (!string.IsNullOrWhiteSpace(directoryOverride))
        {
            dir = directoryOverride;
        }
        else if (Environment.GetEnvironmentVariable(ConfigDirEnvVar) is { Length: > 0 } envDir)
        {
            dir = envDir;
        }
        else
        {
            dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DualAudio");
        }

        return Path.Combine(dir, SettingsFileName);
    }

    public static DualAudioSettings? TryLoad(string? directoryOverride = null)
    {
        try
        {
            string path = GetSettingsPath(directoryOverride);
            if (!File.Exists(path))
            {
                return null;
            }

            string json = File.ReadAllText(path);
            DualAudioSettings? loaded = JsonSerializer.Deserialize(json, DualAudioJsonContext.Default.DualAudioSettings);
            if (loaded == null)
            {
                return null;
            }

            return loaded with
            {
                VolumeA = Math.Clamp(loaded.VolumeA, 0, 150),
                VolumeB = Math.Clamp(loaded.VolumeB, 0, 150),
                DelayMsA = Math.Clamp(loaded.DelayMsA, 0, 300),
                DelayMsB = Math.Clamp(loaded.DelayMsB, 0, 300),
                ThemePreference = loaded.ThemePreference is "dark" or "light" or "system"
                    ? loaded.ThemePreference
                    : "system",
            };
        }
        catch
        {
            return null;
        }
    }

    public static bool TrySave(DualAudioSettings settings, string? directoryOverride = null)
    {
        try
        {
            string path = GetSettingsPath(directoryOverride);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(settings, DualAudioJsonContext.Default.DualAudioSettings);
            string tmpPath = $"{path}.tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
