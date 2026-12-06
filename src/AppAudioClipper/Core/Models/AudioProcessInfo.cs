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

    private string _friendlyName = string.Empty;
    public string FriendlyName
    {
        get => _friendlyName.Length > 0 ? _friendlyName : ProcessName;
        set => _friendlyName = value;
    }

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
            return string.IsNullOrWhiteSpace(WindowTitle) ? FriendlyName : $"{FriendlyName}: {WindowTitle}";
        }
    }

    public override string ToString() => DisplayName;
}
