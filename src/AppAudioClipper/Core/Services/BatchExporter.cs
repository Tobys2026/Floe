using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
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

public enum ExportFormat
{
    Wav16,
    Wav24,
    Flac,
    Mp3
}

public class BatchExporter
{
    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Flac => ".flac",
        ExportFormat.Mp3 => ".mp3",
        _ => ".wav"
    };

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
        foreach (var extension in new[] { ".wav", ".mp3", ".flac" })
        {
            if (result.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                result = result[..^extension.Length];
                break;
            }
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

    public static BatchExportResult ExportClips(IEnumerable<CapturedClip> clips, string targetDirectory,
        ExportFormat format = ExportFormat.Wav16)
    {
        string ext = Extension(format);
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
            int maxBase = 255 - Path.GetFullPath(targetDirectory).Length - 1 - ext.Length - 4;
            if (maxBase < 8)
            {
                result.Errors.Add($"Export folder path is too long to write '{clip.DefaultName}'.");
                continue;
            }
            if (baseName.Length > maxBase) baseName = baseName[..maxBase].TrimEnd('.', ' ');

            string finalFileName = $"{baseName}{ext}";
            int collisionIndex = 1;

            while (usedNames.Contains(finalFileName) || File.Exists(Path.Combine(targetDirectory, finalFileName)))
            {
                finalFileName = $"{baseName}_{collisionIndex}{ext}";
                collisionIndex++;
            }

            usedNames.Add(finalFileName);
            string destPath = Path.Combine(targetDirectory, finalFileName);

            try
            {
                WriteAs(clip.TempFilePath, destPath, format, clip.EffectiveName);
                result.ExportedFiles.Add(destPath);
                result.ExportedCount++;
                result.ExportedClipIds.Add(clip.Id);

                // Lets crash recovery skip clips that are already safe in the export folder
                try { File.WriteAllText(ClipRecovery.ExportedMarkerPath(clip.TempFilePath), destPath); } catch { }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Failed to export '{clip.DefaultName}' to '{finalFileName}': {ex.Message}");
                App.Log($"Export of '{finalFileName}' failed: {ex}");
            }
        }

        return result;
    }

    private static void WriteAs(string source, string destination, ExportFormat format, string name)
    {
        if (format == ExportFormat.Wav24)
        {
            File.Copy(source, destination, overwrite: false);
            return;
        }

        try
        {
            if (format == ExportFormat.Wav16)
            {
                if (IsWav24(source)) WavEdit.ConvertTo16Bit(source, destination);
                else File.Copy(source, destination, overwrite: false);
            }
            else
            {
                // Task.Run: waiting on the UI thread for work that resumes on the UI thread would deadlock
                Task.Run(() => TranscodeAsync(source, destination, format, name)).GetAwaiter().GetResult();
            }
        }
        catch
        {
            // Never leave a half-written file that looks like a finished export
            try { File.Delete(destination); } catch { }
            throw;
        }
    }

    private static bool IsWav24(string path)
    {
        try { return WavEdit.ReadFormat(path).Bits == 24; }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { return false; }
    }

    /// <summary>MP3 / FLAC through the encoders built into Windows, then artist and title tags.</summary>
    private static async Task TranscodeAsync(string source, string destination, ExportFormat format, string name)
    {
        var input = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(source));
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        var output = await folder.CreateFileAsync(Path.GetFileName(destination), CreationCollisionOption.FailIfExists);

        MediaEncodingProfile profile;
        if (format == ExportFormat.Mp3)
        {
            profile = MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High);
        }
        else
        {
            var wav = WavEdit.ReadFormat(source);
            profile = MediaEncodingProfile.CreateFlac(AudioEncodingQuality.High);
            profile.Audio.SampleRate = (uint)wav.SampleRate;
            profile.Audio.ChannelCount = (uint)wav.Channels;
            profile.Audio.BitsPerSample = (uint)wav.Bits;
        }

        var prepared = await new MediaTranscoder().PrepareFileTranscodeAsync(input, output, profile);
        if (!prepared.CanTranscode)
        {
            throw new InvalidOperationException($"Windows could not encode this file ({prepared.FailureReason}).");
        }
        await prepared.TranscodeAsync();

        try
        {
            var tags = await output.Properties.GetMusicPropertiesAsync();
            var (artist, title) = SplitArtistTitle(name);
            tags.Title = title;
            if (artist.Length > 0) tags.Artist = artist;
            await tags.SavePropertiesAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Tagging '{destination}' failed (audio is fine): {ex.Message}");
        }
    }

    public static (string Artist, string Title) SplitArtistTitle(string name)
    {
        int dash = name.IndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 ? (name[..dash].Trim(), name[(dash + 3)..].Trim()) : ("", name);
    }

    public static void CleanupSessionDirectory(string sessionTempDir)
    {
        if (string.IsNullOrEmpty(sessionTempDir) || !Directory.Exists(sessionTempDir)) return;

        try
        {
            // Audio first: the media player lets go of a file a moment late. If one can't be deleted, keep the
            // folder and mark that file, so recovery doesn't offer it again and removes it next launch.
            bool locked = false;
            foreach (var wav in Directory.GetFiles(sessionTempDir, "*.wav"))
            {
                try
                {
                    File.Delete(wav);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    locked = true;
                    File.WriteAllText(ClipRecovery.DeletedMarkerPath(wav), string.Empty);
                }
            }
            if (!locked) Directory.Delete(sessionTempDir, recursive: true);
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
