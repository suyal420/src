using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Serilog;

namespace PharmaDocShare.Services;

/// <summary>
/// Native Windows System Tray service using Shell_NotifyIcon.
/// Keeps PharmaDocShare running silently in the background when the window is closed,
/// ensuring network users can always connect and collaborate.
/// </summary>
public class TrayService : IDisposable
{
    private const int WM_USER = 0x0400;
    public const int WM_TRAYICON = WM_USER + 101;

    private const int NIM_ADD = 0x00000000;
    private const int NIM_MODIFY = 0x00000001;
    private const int NIM_DELETE = 0x00000002;
    private const int NIM_SETVERSION = 0x00000004;
    private const int NOTIFYICON_VERSION_4 = 4;

    private const int NIF_MESSAGE = 0x00000001;
    private const int NIF_ICON = 0x00000002;
    private const int NIF_TIP = 0x00000004;
    private const int NIF_INFO = 0x00000010;

    private const int NIIF_INFO = 0x00000001;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    // With NOTIFYICON_VERSION_4, lParam LOWORD = event, HIWORD = icon ID
    private const int NIN_SELECT = 0x0400;       // single left click (VERSION_4)
    private const int NIN_KEYSELECT = 0x0401;    // keyboard select (VERSION_4)

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    private static readonly IntPtr IDI_APPLICATION = new IntPtr(32512);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly Window _window;
    private readonly Action _onRestore;
    private readonly Action _onExit;
    private readonly Func<string> _statusProvider;
    private IntPtr _hWnd;
    private IntPtr _hIcon;
    private bool _isAdded;
    private ContextMenu? _trayContextMenu;

    public TrayService(Window window, Action onRestore, Action onExit, Func<string> statusProvider)
    {
        _window = window;
        _onRestore = onRestore;
        _onExit = onExit;
        _statusProvider = statusProvider;
    }

    public void Initialize()
    {
        try
        {
            var helper = new WindowInteropHelper(_window);
            _hWnd = helper.EnsureHandle();

            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && System.IO.File.Exists(exePath))
            {
                _hIcon = ExtractIcon(IntPtr.Zero, exePath, 0);
            }
            if (_hIcon == IntPtr.Zero)
            {
                try
                {
                    _hIcon = LoadIcon(IntPtr.Zero, IDI_APPLICATION);
                }
                catch { }
            }

            var source = HwndSource.FromHwnd(_hWnd);
            source?.AddHook(WndProc);

            var data = CreateData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
            data.szTip = "DocShare Server \u2014 Running in Background";
            _isAdded = Shell_NotifyIcon(NIM_ADD, ref data);
            if (_isAdded)
            {
                var vData = CreateData(0);
                vData.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
                Shell_NotifyIcon(NIM_SETVERSION, ref vData);
            }

            BuildContextMenu();
            Log.Information("System Tray service initialized successfully.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to initialize System Tray service");
        }
    }

    public void ShowBalloon(string title, string message)
    {
        if (!_isAdded || _hWnd == IntPtr.Zero) return;

        try
        {
            var data = CreateData(NIF_INFO);
            data.szInfoTitle = string.IsNullOrWhiteSpace(title)
                ? "DocShare"
                : (title.Length > 63 ? title.Substring(0, 60) + "..." : title);
            data.szInfo = string.IsNullOrWhiteSpace(message)
                ? "Notification from DocShare"
                : (message.Length > 255 ? message.Substring(0, 252) + "..." : message);
            data.dwInfoFlags = NIIF_INFO;
            data.uTimeoutOrVersion = 4000;
            Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to display tray balloon");
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_isAdded || _hWnd == IntPtr.Zero) return;

        try
        {
            var data = CreateData(NIF_TIP);
            data.szTip = tooltip.Length > 127 ? tooltip.Substring(0, 127) : tooltip;
            Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
        catch { }
    }

    private NOTIFYICONDATA CreateData(int flags)
    {
        return new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hWnd,
            uID = 1001,
            uFlags = flags,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            // With NOTIFYICON_VERSION_4: LOWORD(lParam) = notification event, HIWORD(lParam) = icon ID
            // Must mask with 0xFFFF to get the actual event — full lParam won't match the constants.
            int eventId = lParam.ToInt32() & 0xFFFF;

            if (eventId == WM_LBUTTONDBLCLK ||
                eventId == WM_LBUTTONUP ||
                eventId == NIN_SELECT ||
                eventId == NIN_KEYSELECT)
            {
                _onRestore();
                handled = true;
            }
            else if (eventId == WM_RBUTTONUP || eventId == WM_CONTEXTMENU)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void BuildContextMenu()
    {
        _trayContextMenu = new ContextMenu
        {
            Background = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xE8, 0xF0)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4)
        };

        var headerItem = new MenuItem
        {
            Header = "\uD83C\uDFE5 DocShare Enterprise Vault",
            FontWeight = FontWeights.Bold,
            IsEnabled = false,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x78, 0xD4)),
            Padding = new Thickness(10, 6, 10, 6)
        };
        _trayContextMenu.Items.Add(headerItem);

        var statusItem = new MenuItem
        {
            Header = "\uD83D\uDFE2 Server Status: Active",
            IsEnabled = false,
            FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x05, 0x96, 0x69)),
            Padding = new Thickness(10, 4, 10, 4)
        };
        _trayContextMenu.Items.Add(statusItem);

        _trayContextMenu.Items.Add(new Separator { Margin = new Thickness(0, 4, 0, 4) });

        var openItem = new MenuItem
        {
            Header = "\uD83D\uDDA5\uFE0F Open Server Dashboard",
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(10, 6, 10, 6)
        };
        openItem.Click += (_, _) => _onRestore();
        _trayContextMenu.Items.Add(openItem);

        _trayContextMenu.Items.Add(new Separator { Margin = new Thickness(0, 4, 0, 4) });

        var exitItem = new MenuItem
        {
            Header = "\u23F9 Stop Server & Exit Application",
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDC, 0x26, 0x26)),
            Padding = new Thickness(10, 6, 10, 6)
        };
        exitItem.Click += (_, _) => _onExit();
        _trayContextMenu.Items.Add(exitItem);

        // Update status text dynamically when menu opens
        _trayContextMenu.Opened += (_, _) =>
        {
            try
            {
                statusItem.Header = _statusProvider();
            }
            catch { }
        };
    }

    private void ShowContextMenu()
    {
        if (_trayContextMenu == null) return;

        SetForegroundWindow(_hWnd);
        _trayContextMenu.IsOpen = true;
    }

    public void Dispose()
    {
        if (_isAdded && _hWnd != IntPtr.Zero)
        {
            try
            {
                var data = CreateData(0);
                Shell_NotifyIcon(NIM_DELETE, ref data);
                _isAdded = false;
            }
            catch { }
        }

        if (_hIcon != IntPtr.Zero)
        {
            try
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
            }
            catch { }
        }
    }
}
