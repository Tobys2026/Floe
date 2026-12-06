using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using AppAudioClipper.Core.Services;

namespace AppAudioClipper;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        ThemedDialog.ApplyDarkTitleBar(this);
        MaxHeight = SystemParameters.WorkArea.Height;
        VersionText.Text = $"Version {App.Version}";
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"Floe-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            Filter = "Zip archive|*.zip"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            Diagnostics.Export(dialog.FileName, App.LogDir);
            ThemedDialog.Show(this, $"Saved to {dialog.FileName}", "Floe");
        }
        catch (Exception ex)
        {
            App.Log($"Diagnostics export failed: {ex}");
            ThemedDialog.Show(this, $"Couldn't save diagnostics: {ex.Message}", "Floe", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Legal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Legal")) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ThemedDialog.Show(this, $"Couldn't open the folder: {ex.Message}", "Floe", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
