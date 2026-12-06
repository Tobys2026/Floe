using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AppAudioClipper.Core.Models;

namespace AppAudioClipper.Core.Services;

public class BatchExportResult
{
    public int ExportedCount { get; set; }
    public List<string> ExportedFiles { get; } = new();
    public List<string> Errors { get; } = new();
    /// <summary>Ids of the clips that were copied successfully.</summary>
    public List<Guid> ExportedClipIds { get; } = new();
}

public class BatchExporter
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars()
        .Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
        .Distinct()
        .ToArray();

    private const int MaxBaseNameLength = 120;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static string StripIllegal(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c < 0x20 || Array.IndexOf(InvalidChars, c) >= 0) continue;
            sb.Append(c);
        }

        string result = sb.ToString().Trim();
        if (result.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            result = result[..^4];
        }
        // Windows silently drops trailing dots/spaces, which breaks collision checks
        return result.TrimEnd('.', ' ').Trim();
    }

    public static string SanitizeFileName(string name, string fallbackName)
    {
        string sanitized = StripIllegal(string.IsNullOrWhiteSpace(name) ? fallbackName : name);
        if (sanitized.Length == 0) sanitized = StripIllegal(fallbackName);
        if (sanitized.Length == 0) sanitized = "Clip";

        // "CON", "NUL", "COM1"... (with or without extension) can't be used as file names on Windows
        string stem = sanitized.Split('.')[0].Trim();
        if (ReservedNames.Contains(stem))
        {
            sanitized = "_" + sanitized;
        }

        if (sanitized.Length > MaxBaseNameLength)
        {
            sanitized = sanitized[..MaxBaseNameLength].TrimEnd('.', ' ');
        }

        return sanitized;
    }

    public static BatchExportResult ExportClips(IEnumerable<CapturedClip> clips, string targetDirectory)
    {
        var result = new BatchExportResult();

        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            result.Errors.Add("Target directory is empty.");
            return result;
        }

        if (!Directory.Exists(targetDirectory))
        {
            try
            {
                Directory.CreateDirectory(targetDirectory);
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Failed to create directory '{targetDirectory}': {ex.Message}");
                return result;
            }
        }

        var selectedClips = clips.Where(c => c.SelectedForExport).ToList();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var clip in selectedClips)
        {
            if (!File.Exists(clip.TempFilePath))
            {
                result.Errors.Add($"Source temp file not found: {clip.TempFilePath}");
                continue;
            }

            string baseName = SanitizeFileName(clip.EffectiveName, clip.DefaultName);

            // Keep the full path under the classic MAX_PATH limit (leave room for a "_999" collision suffix)
            int maxBase = 255 - Path.GetFullPath(targetDirectory).Length - 1 - ".wav".Length - 4;
            if (maxBase < 8)
            {
                result.Errors.Add($"Export folder path is too long to write '{clip.DefaultName}'.");
                continue;
            }
            if (baseName.Length > maxBase) baseName = baseName[..maxBase].TrimEnd('.', ' ');

            string finalFileName = $"{baseName}.wav";
            int collisionIndex = 1;

            while (usedNames.Contains(finalFileName) || File.Exists(Path.Combine(targetDirectory, finalFileName)))
            {
                finalFileName = $"{baseName}_{collisionIndex}.wav";
                collisionIndex++;
            }

            usedNames.Add(finalFileName);
            string destPath = Path.Combine(targetDirectory, finalFileName);

            try
            {
                File.Copy(clip.TempFilePath, destPath, overwrite: false);
                result.ExportedFiles.Add(destPath);
                result.ExportedCount++;
                result.ExportedClipIds.Add(clip.Id);

                // Lets crash recovery skip clips that are already safe in the export folder
                try { File.WriteAllText(ClipRecovery.ExportedMarkerPath(clip.TempFilePath), destPath); } catch { }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Failed to copy '{clip.DefaultName}' to '{finalFileName}': {ex.Message}");
            }
        }

        return result;
    }

    public static void CleanupSessionDirectory(string sessionTempDir)
    {
        if (string.IsNullOrEmpty(sessionTempDir) || !Directory.Exists(sessionTempDir)) return;

        try
        {
            Directory.Delete(sessionTempDir, recursive: true);
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
