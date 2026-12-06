using System;

namespace AppAudioClipper.Core.Models;

public class CapturedClip
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Index { get; set; }
    public string TempFilePath { get; set; } = string.Empty;
    public string DefaultName { get; set; } = string.Empty;
    public string CustomName { get; set; } = string.Empty;
    /// <summary>"Artist - Title" reported by the source app when this clip started, if known.</summary>
    public string? TrackName { get; set; }
    /// <summary>True when the clip began or ended mid-track (recording started/stopped during a song).</summary>
    public bool IsPartial { get; set; }
    public long DurationMs { get; set; }
    public float PeakDb { get; set; }
    public float[] WaveformPeaks { get; set; } = Array.Empty<float>();
    public bool SelectedForExport { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public string EffectiveName => !string.IsNullOrWhiteSpace(CustomName) ? CustomName.Trim() : DefaultName;
    
    public string FormattedDuration
    {
        get
        {
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
        }
    }
}
