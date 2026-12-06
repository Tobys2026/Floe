using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace AppAudioClipper;

/// <summary>The app's replacement for <see cref="MessageBox"/>. Supports OK and Yes/No questions.</summary>
public partial class ThemedDialog : Window
{
    private MessageBoxResult _result = MessageBoxResult.None;
    private Button? _defaultButton;

    private ThemedDialog(string text, string caption, MessageBoxButton buttons, MessageBoxImage icon,
        string yes, string no, MessageBoxResult defaultResult, MessageBoxResult destructive)
    {
        // WPF makes the first window created the main window, and closing that one shuts the app down
        if (Application.Current?.MainWindow == this) Application.Current.MainWindow = null;

        InitializeComponent();
        ApplyDarkTitleBar(this);
        Title = caption;
        MessageText.Text = text;

        (string glyph, string brush) = icon switch
        {
            MessageBoxImage.Error => ("", "RedBrush"),
            MessageBoxImage.Warning => ("", "WarningTextBrush"),
            MessageBoxImage.Question => ("", "AccentBrush"),
            _ => ("", "AccentBrush")
        };
        IconText.Text = glyph;
        IconText.Foreground = (Brush)FindResource(brush);

        if (buttons == MessageBoxButton.YesNo)
        {
            AddButton(yes, MessageBoxResult.Yes, defaultResult, destructive);
            AddButton(no, MessageBoxResult.No, defaultResult, destructive);
        }
        else
        {
            AddButton("OK", MessageBoxResult.OK, defaultResult, destructive);
        }

        // Screen readers announce the focused button: give them the question along with it
        AutomationProperties.SetHelpText(_defaultButton!, text);
        Loaded += (_, _) => _defaultButton!.Focus();

        // Escape closes without choosing, which is not the same as "No"
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    private void AddButton(string label, MessageBoxResult result, MessageBoxResult defaultResult, MessageBoxResult destructive)
    {
        bool isDefault = result == defaultResult;
        var button = new Button
        {
            Content = label,
            IsDefault = isDefault,
            Style = (Style)FindResource(isDefault ? "AccentButtonStyle" : "GhostButtonStyle"),
            Height = 36,
            MinWidth = 92,
            Margin = new Thickness(10, 0, 0, 0)
        };
        if (result == destructive) button.Foreground = (Brush)FindResource("RedHoverBrush");
        button.Click += (_, _) =>
        {
            _result = result;
            Close();
        };
        ButtonRow.Children.Add(button);
        if (isDefault) _defaultButton = button;
    }

    /// <summary>
    /// Shows a themed question or notice. <paramref name="destructive"/> names the answer that loses data, so the
    /// other one becomes the default. Returns <see cref="MessageBoxResult.None"/> if closed without choosing.
    /// Falls back to the plain Windows box if the themed one can't be shown.
    /// </summary>
    public static MessageBoxResult Show(Window? owner, string text, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.Information,
        string yes = "Yes", string no = "No", MessageBoxResult destructive = MessageBoxResult.None)
    {
        var defaultResult = buttons != MessageBoxButton.YesNo ? MessageBoxResult.OK
            : destructive == MessageBoxResult.Yes ? MessageBoxResult.No
            : MessageBoxResult.Yes;

        ThemedDialog? dialog = null;
        try
        {
            owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
            dialog = new ThemedDialog(text, caption, buttons, icon, yes, no, defaultResult, destructive);
            if (owner is { IsLoaded: true, IsVisible: true })
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dialog.ShowInTaskbar = true; // nothing else to find it by
            }
            dialog.ShowDialog();
            return dialog._result;
        }
        catch (Exception ex)
        {
            App.Log($"Themed dialog failed, using the Windows one: {ex}");
            try { dialog?.Close(); } catch { }
            return owner is { IsLoaded: true, IsVisible: true }
                ? MessageBox.Show(owner, text, caption, buttons, icon, defaultResult)
                : MessageBox.Show(text, caption, buttons, icon, defaultResult);
        }
    }

    /// <summary>
    /// Blends the title bar into the dark window (dark mode: Windows 10 20H1+; colours: Windows 11). Ignored if unsupported.
    /// </summary>
    internal static void ApplyDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));   // DWMWA_USE_IMMERSIVE_DARK_MODE
            int caption = 0x201710;                                    // COLORREF (BGR) for #101720
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
            int text = 0xFAF1E8;                                       // #E8F1FA
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));    // DWMWA_TEXT_COLOR
            int border = 0x372A1E;                                     // #1E2A37
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));  // DWMWA_BORDER_COLOR
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
