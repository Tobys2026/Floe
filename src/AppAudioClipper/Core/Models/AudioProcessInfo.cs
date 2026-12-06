using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AppAudioClipper.Core.Models;

public class AudioProcessInfo : ObservableObject
{
    private string _windowTitle = string.Empty;

    public uint Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public bool HasActiveAudio { get; set; }
    public ImageSource? Icon { get; set; }

    /// <summary>Updated periodically so apps that show the song in their title (e.g. Spotify) don't go stale.</summary>
    public string WindowTitle
    {
        get => _windowTitle;
        set
        {
            if (SetProperty(ref _windowTitle, value))
            {
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(WindowTitle))
            {
                return $"{WindowTitle} ({ProcessName} - PID {Pid})";
            }
            return $"{ProcessName} (PID {Pid})";
        }
    }

    public override string ToString() => DisplayName;
}
