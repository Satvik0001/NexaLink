using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using NexaLink.WindowsHost.ViewModels;
using WinForms = System.Windows.Forms;

namespace NexaLink.WindowsHost;

public partial class MainWindow : Window
{
    private const int EmergencyHotkeyId = 0x9001;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint VK_F12 = 0x7B;
    private const int WM_HOTKEY = 0x0312;

    private WinForms.NotifyIcon? _trayIcon;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(handle);
        source?.AddHook(WndProc);
        RegisterHotKey(handle, EmergencyHotkeyId, MOD_CONTROL | MOD_ALT, VK_F12);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == EmergencyHotkeyId)
        {
            if (DataContext is MainViewModel vm)
                vm.TriggerEmergencyHotkey();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        _trayIcon ??= CreateTrayIcon();
        _trayIcon.Visible = true;
        Hide();
    }

    private WinForms.NotifyIcon CreateTrayIcon()
    {
        var icon = new WinForms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Shield,
            Text = "NexaLink Host (Active)",
            Visible = false
        };
        icon.DoubleClick += (_, _) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };
        return icon;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        UnregisterHotKey(handle, EmergencyHotkeyId);
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        if (DataContext is IDisposable disp)
            disp.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
