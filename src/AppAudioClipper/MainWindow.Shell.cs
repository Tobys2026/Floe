using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AppAudioClipper.ViewModels;
using Forms = System.Windows.Forms;

namespace AppAudioClipper;

/// <summary>Tray icon, global hotkeys and the window's mouse and keyboard handlers.</summary>
public partial class MainWindow
{
    private const int WM_HOTKEY = 0x0312;
    // Function keys on purpose: Ctrl+Alt+letter is AltGr on many keyboards and would block typing characters
    private const uint MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    private const uint VK_F9 = 0x78, VK_F10 = 0x79;
    private const int RecordHotkey = 1, SplitHotkey = 2;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private Forms.NotifyIcon? _tray;

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void SetUpShell()
    {
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(OnWindowMessage);
            bool ok = RegisterHotKey(hwnd, RecordHotkey, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_F9);
            ok &= RegisterHotKey(hwnd, SplitHotkey, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_F10);
            if (!ok)
            {
                App.Log("A global hotkey is already used by another program.");
                if (Vm is { } vm) vm.AlertText = "Another program is using Ctrl+Shift+F9 or F10, so that hotkey won't work in Floe.";
            }
            CreateTrayIcon();
        };

        Closed += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            UnregisterHotKey(hwnd, RecordHotkey);
            UnregisterHotKey(hwnd, SplitHotkey);
            _tray?.Dispose();
            _tray = null;
        };

        PreviewKeyDown += OnShortcutKey;
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_HOTKEY) return IntPtr.Zero;
        handled = true;
        if (wParam == RecordHotkey) ToggleRecordingFromOutside();
        else if (wParam == SplitHotkey) Vm?.SplitNow();
        return IntPtr.Zero;
    }

    private void ToggleRecordingFromOutside()
    {
        if (Vm is not { } vm || MainViewModel.IsShowingDialog) return;
        // Starting may need to ask about unexported clips: the question has to be visible
        if (!vm.IsSessionActive && vm.UnexportedCount > 0) ShowFromTray();
        vm.ToggleRecording();
    }

    private void ShowFromTray()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    private void CreateTrayIcon()
    {
        try
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Floe;component/Assets/Floe.ico")).Stream;
            var menu = new Forms.ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false };
            menu.Items.Add("Open Floe", null, (_, _) => ShowFromTray());
            AddMenuItem(menu, "Start / stop recording", "Ctrl+Shift+F9", ToggleRecordingFromOutside);
            AddMenuItem(menu, "Split clip now", "Ctrl+Shift+F10", () => Vm?.SplitNow());
            menu.Items.Add("Exit", null, (_, _) =>
            {
                if (MainViewModel.IsShowingDialog) return;
                ShowFromTray(); // so the "unexported clips" question is visible
                Close();
            });

            _tray = new Forms.NotifyIcon
            {
                Icon = new System.Drawing.Icon(stream),
                Text = "Floe",
                ContextMenuStrip = menu,
                Visible = true
            };
            _tray.DoubleClick += (_, _) => ShowFromTray();

            if (Vm is { } vm)
            {
                vm.PropertyChanged += (_, e) =>
                {
                    if (_tray == null) return;
                    if (e.PropertyName == nameof(MainViewModel.IsSessionActive))
                    {
                        _tray.Text = vm.IsSessionActive ? "Floe: recording" : "Floe";
                        // Hotkeys work while another app has focus, so confirm out loud
                        if (!IsActive) Notify(vm.IsSessionActive ? "Recording started" : "Recording stopped");
                    }
                    else if (e.PropertyName == nameof(MainViewModel.AlertText) && vm.AlertText.Length > 0 && !IsActive)
                    {
                        Notify(vm.AlertText);
                    }
                };
            }
        }
        catch (Exception ex)
        {
            App.Log($"Tray icon unavailable: {ex}");
        }
    }

    private static void AddMenuItem(Forms.ContextMenuStrip menu, string text, string shortcut, Action click) =>
        menu.Items.Add(new Forms.ToolStripMenuItem(text, null, (_, _) => click()) { ShortcutKeyDisplayString = shortcut });

    /// <summary>The Theme.xaml menu colours for the WinForms tray menu.</summary>
    private sealed class DarkMenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new Colors()) => RoundedEdges = false;

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = System.Drawing.Color.FromArgb(0xE8, 0xF1, 0xFA);
            base.OnRenderItemText(e);
        }

        // Drawn here: the stock renderer ignores the colour table for the highlight and uses a light blue
        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected)
            {
                base.OnRenderMenuItemBackground(e);
                return;
            }
            using var brush = new System.Drawing.SolidBrush(Colors.Hover);
            e.Graphics.FillRectangle(brush, 2, 0, e.Item.Width - 4, e.Item.Height);
        }

        private sealed class Colors : Forms.ProfessionalColorTable
        {
            private static readonly System.Drawing.Color Back = System.Drawing.Color.FromArgb(0x14, 0x1E, 0x29);
            public static readonly System.Drawing.Color Hover = System.Drawing.Color.FromArgb(0x26, 0x37, 0x4A);
            private static readonly System.Drawing.Color Edge = System.Drawing.Color.FromArgb(0x2B, 0x3A, 0x4B);

            public override System.Drawing.Color ToolStripDropDownBackground => Back;
            public override System.Drawing.Color MenuBorder => Edge;
        }
    }

    private void Notify(string text) =>
        _tray?.ShowBalloonTip(3000, "Floe", text.Length > 250 ? text[..250] : text, Forms.ToolTipIcon.None);

    private void OnShortcutKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            ShowAbout();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.Control || Vm is not { IsReviewing: true }) return;
        // The focused clip, else the one in the editor
        if (((e.OriginalSource as FrameworkElement)?.DataContext as CapturedClipViewModel ?? Vm.SelectedClip) is not { } clip) return;

        if (e.Key == Key.Space)
        {
            clip.TogglePlay();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && e.OriginalSource is not TextBox)
        {
            clip.Delete();
            e.Handled = true;
        }
    }

    private void AppList_DropDownOpened(object? sender, EventArgs e) => _ = Vm?.RefreshProcesses();

    private void Waveform_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CapturedClipViewModel clip, ActualWidth: > 0 } element)
        {
            clip.SeekAndPlay(e.GetPosition(element).X / element.ActualWidth);
        }
    }

    // Selection follows focus and clicks anywhere in a row
    private void ClipRow_Selected(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CapturedClipViewModel clip } && Vm is { } vm) vm.SelectedClip = clip;
    }

    /// <summary>
    /// Keeps the selected row on screen. When an edit or undo moves the selection, focus in the list goes with it,
    /// so it is never lost with a removed row or left on a different clip from the editor's.
    /// </summary>
    private void RevealSelectedClip()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (Vm is not { IsReviewing: true, SelectedClip: { } clip }) return;
            if (ClipList.ItemContainerGenerator.ContainerFromItem(clip) is not FrameworkElement row) return;
            // Not mid-click: scrolling would move the button out from under the pointer
            if (Mouse.LeftButton != MouseButtonState.Pressed) row.BringIntoView();

            var focused = Keyboard.FocusedElement;
            if (focused is null || focused == this || (ClipList.IsKeyboardFocusWithin && !row.IsKeyboardFocusWithin))
            {
                FindVisualChildren<Button>(row).FirstOrDefault()?.Focus();
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void About_Click(object sender, RoutedEventArgs e) => ShowAbout();

    private void ShowAbout() => new AboutWindow { Owner = this }.ShowDialog();
}
