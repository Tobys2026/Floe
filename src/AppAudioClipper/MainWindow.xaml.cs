using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AppAudioClipper.ViewModels;

namespace AppAudioClipper;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Blend the title bar into the dark window (dark mode: Windows 10 20H1+; colours: Windows 11). Ignored if unsupported.
        SourceInitialized += (s, e) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));   // DWMWA_USE_IMMERSIVE_DARK_MODE
            int caption = 0x201710;                                    // COLORREF (BGR) for #101720
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
            int text = 0xFAF1E8;                                       // #E8F1FA
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));    // DWMWA_TEXT_COLOR
            int border = 0x372A1E;                                     // #1E2A37
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));  // DWMWA_BORDER_COLOR
        };

        // Fit small screens (1080p at 150% scaling leaves about 670 units of height)
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        SetUpShell(); // tray icon and global hotkeys

        // Red dot over the taskbar icon while a recording is running, so it's visible when minimised
        DataContextChanged += (s, e) => HookRecordingOverlay();
        HookRecordingOverlay();

        Loaded += (s, e) =>
        {
            App.Log($"MainWindow Loaded event fired. Size: {ActualWidth}x{ActualHeight}, Visibility: {Visibility}");
        };

        ContentRendered += (s, e) =>
        {
            App.Log("MainWindow ContentRendered event fired - UI is visually presented on screen.");

            // Offer back anything a previous crash left behind (runs once; ContentRendered can fire again on restore)
            if (!_recoveryChecked && DataContext is MainViewModel vm)
            {
                _recoveryChecked = true;
                _ = vm.RecoverOrphanedSessionsAsync();
            }
        };

        Closing += (s, e) =>
        {
            if (DataContext is MainViewModel vm)
            {
                if (!vm.ConfirmClose())
                {
                    e.Cancel = true;
                    return;
                }

                App.Log("MainWindow Closing event fired - cleaning up resources.");
                vm.Cleanup();
            }
        };
    }

    private bool _recoveryChecked;
    private MainViewModel? _overlayVm;

    private void HookRecordingOverlay()
    {
        if (_overlayVm != null) _overlayVm.PropertyChanged -= OnViewModelPropertyChanged;
        _overlayVm = DataContext as MainViewModel;
        if (_overlayVm != null) _overlayVm.PropertyChanged += OnViewModelPropertyChanged;
        UpdateRecordingOverlay();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsSessionActive)) UpdateRecordingOverlay();
    }

    private void UpdateRecordingOverlay()
    {
        if (TaskbarItemInfo == null) return;
        bool recording = _overlayVm?.IsSessionActive == true;
        TaskbarItemInfo.Overlay = recording ? (ImageSource)FindResource("RecordingOverlay") : null;
        TaskbarItemInfo.Description = recording ? "Floe: recording" : "Floe";
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void ClipNameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox currentBox) return;

        if (e.Key == Key.Enter || e.Key == Key.Down)
        {
            e.Handled = true;
            // Commit binding
            var binding = currentBox.GetBindingExpression(TextBox.TextProperty);
            binding?.UpdateSource();

            var allTextBoxes = FindVisualChildren<TextBox>(this);
            var list = new List<TextBox>();
            foreach (var tb in allTextBoxes)
            {
                if (tb.Name == "ClipNameBox")
                {
                    list.Add(tb);
                }
            }

            int index = list.IndexOf(currentBox);
            if (index >= 0 && index < list.Count - 1)
            {
                var nextBox = list[index + 1];
                nextBox.Focus();
                nextBox.SelectAll();

                // Auto-audition the next clip for rapid review workflow
                if (nextBox.DataContext is CapturedClipViewModel nextVm)
                {
                    nextVm.Play();
                }
            }
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            var binding = currentBox.GetBindingExpression(TextBox.TextProperty);
            binding?.UpdateSource();

            var allTextBoxes = FindVisualChildren<TextBox>(this);
            var list = new List<TextBox>();
            foreach (var tb in allTextBoxes)
            {
                if (tb.Name == "ClipNameBox")
                {
                    list.Add(tb);
                }
            }

            int index = list.IndexOf(currentBox);
            if (index > 0)
            {
                var prevBox = list[index - 1];
                prevBox.Focus();
                prevBox.SelectAll();

                if (prevBox.DataContext is CapturedClipViewModel prevVm)
                {
                    prevVm.Play();
                }
            }
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject depObj) where T : DependencyObject
    {
        if (depObj == null) yield break;

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(depObj); i++)
        {
            var child = VisualTreeHelper.GetChild(depObj, i);
            if (child is T t)
            {
                yield return t;
            }

            foreach (var childOfChild in FindVisualChildren<T>(child))
            {
                yield return childOfChild;
            }
        }
    }
}