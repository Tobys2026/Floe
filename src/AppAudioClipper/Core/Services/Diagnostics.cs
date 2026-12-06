using System;
using System.IO;
using System.IO.Compression;

namespace AppAudioClipper.Core.Services;

/// <summary>Bundles the logs and basic system facts into a zip the user can attach to a support request.</summary>
public static class Diagnostics
{
    public static void Export(string zipPath, string logDir)
    {
        File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        using (var writer = new StreamWriter(zip.CreateEntry("system.txt").Open()))
        {
            writer.WriteLine($"Floe {App.Version}");
            writer.WriteLine(Environment.OSVersion.VersionString);
            writer.WriteLine($".NET {Environment.Version}, 64-bit: {Environment.Is64BitProcess}");
        }

        if (!Directory.Exists(logDir)) return;
        foreach (var file in Directory.GetFiles(logDir))
        {
            // Read shared: the app may be logging right now
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var target = zip.CreateEntry($"logs/{Path.GetFileName(file)}").Open();
            source.CopyTo(target);
        }
    }
}
