using System;
using System.IO;
using System.Text.Json;

namespace AppAudioClipper.Core.Services;

/// <summary>User preferences kept between launches.</summary>
public sealed class AppSettings
{
    public float SilenceThresholdDb { get; set; } = -45.0f;
    public float MaxSilenceDurationSeconds { get; set; } = 2.0f;
    public string? ExportDirectory { get; set; }
    public bool UseTrackDetection { get; set; } = true;
    public string PrefixText { get; set; } = "Clip_";
    public ExportFormat ExportFormat { get; set; } = ExportFormat.Wav16;
}

/// <summary>Reads/writes <see cref="AppSettings"/> as JSON in %LocalAppData%\AppAudioClipper.</summary>
public static class SettingsStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppAudioClipper", "settings.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Returns defaults if the file is missing or unreadable.</summary>
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
            }
        }
        catch { }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, FilePath, overwrite: true); // never leave a half-written settings file
        }
        catch { }
    }
}
