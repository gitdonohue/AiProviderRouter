using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AiProviderRouter.App.Services;

/// <summary>
/// Win32 notification-area icon hosted by a hidden top-level window. Owns a native popup menu
/// and forwards user actions back to the app on the UI thread.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const uint WmNull = 0x0000;
    private const uint WmContextMenu = 0x007B;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmTrayIcon = 0x8001; // WM_APP + 1

    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;

    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmReturnCmd = 0x0100;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;

    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private const uint ShowCommand = 101;
    private const uint ToggleCommand = 102;
    private const uint CopyEndpointCommand = 103;
    private const uint OpenDataCommand = 104;
    private const uint ExitCommand = 105;

    private const string ShowMessageName = "AiProviderRouter.ShowWindow";

    private readonly IntPtr _hwnd;
    private readonly string _className;
    private readonly WndProcDelegate _wndProc;
    private readonly uint _taskbarCreatedMessage;
    private readonly uint _showMessage;
    private readonly IntPtr _iconRunning;
    private readonly IntPtr _iconStopped;
    private readonly bool _ownsRunningIcon;
    private readonly bool _ownsStoppedIcon;

    private bool _iconAdded;
    private bool _disposed;
    private bool _isRunning;
    private int _port;
    private string _providerName = string.Empty;
    private bool _hiddenBalloonShown;

    public TrayIcon(string runningIconPath, string stoppedIconPath)
    {
        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
        _showMessage = RegisterWindowMessageW(ShowMessageName);
        _className = "AiProviderRouter.TrayWindow." + Guid.NewGuid().ToString("N");
        _wndProc = WindowProc;

        var hInstance = GetModuleHandleW(null);
        var windowClass = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = _className,
        };

        if (RegisterClassExW(ref windowClass) == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not register the tray window class.");
        }

        _hwnd = CreateWindowExW(
            0,
            _className,
            "AiProviderRouter Tray",
            0,
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            UnregisterClassW(_className, hInstance);
            throw new Win32Exception(error, "Could not create the tray window.");
        }

        _iconRunning = LoadTrayIcon(runningIconPath, out _ownsRunningIcon);
        _iconStopped = LoadTrayIcon(stoppedIconPath, out _ownsStoppedIcon);

        var initialData = CreateData(NifMessage | NifIcon | NifTip);
        _iconAdded = ShellNotify(NimAdd, ref initialData);
        if (!_iconAdded)
        {
            AppLog.Write($"Initial tray icon registration failed: Win32 error {Marshal.GetLastWin32Error()}.");
        }
    }

    public bool IsAttached => _iconAdded;

    public Action? ShowRequested { get; set; }
    public Action? ToggleRouterRequested { get; set; }
    public Action? CopyEndpointRequested { get; set; }
    public Action? OpenDataFolderRequested { get; set; }
    public Action? ExitRequested { get; set; }

    public static void BroadcastShowRequest()
    {
        var message = RegisterWindowMessageW(ShowMessageName);
        PostMessageW(new IntPtr(0xFFFF), message, IntPtr.Zero, IntPtr.Zero);
    }

    public void SetRouterState(bool isRunning, int port, string? providerName)
    {
        if (_disposed)
        {
            return;
        }

        _isRunning = isRunning;
        _port = port;
        _providerName = providerName ?? string.Empty;

        if (_iconAdded)
        {
            var data = CreateData(NifIcon | NifTip);
            if (!ShellNotify(NimModify, ref data))
            {
                ReAddIcon();
            }
        }
        else
        {
            ReAddIcon();
        }
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed || !_iconAdded)
        {
            return;
        }

        var data = CreateData(NifInfo);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        ShellNotify(NimModify, ref data);
    }

    public void NotifyHiddenToTray()
    {
        if (_hiddenBalloonShown)
        {
            return;
        }

        _hiddenBalloonShown = true;
        ShowBalloon(
            "AiProvider Router is still running",
            "Requests keep flowing through your local endpoint. Left-click the tray icon to reopen, or right-click for the menu.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_iconAdded)
        {
            var data = CreateData(0);
            ShellNotify(NimDelete, ref data);
            _iconAdded = false;
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
        }

        if (_ownsRunningIcon && _iconRunning != IntPtr.Zero)
        {
            DestroyIcon(_iconRunning);
        }

        if (_ownsStoppedIcon && _iconStopped != IntPtr.Zero)
        {
            DestroyIcon(_iconStopped);
        }

        try
        {
            UnregisterClassW(_className, GetModuleHandleW(null));
        }
        catch
        {
            // best effort
        }
    }

    private void ReAddIcon()
    {
        if (_disposed)
        {
            return;
        }

        var flags = NifMessage | NifIcon | NifTip;
        var data = CreateData(flags);
        _iconAdded = ShellNotify(NimAdd, ref data);
        if (!_iconAdded)
        {
            AppLog.Write($"Tray icon registration failed: Win32 error {Marshal.GetLastWin32Error()}.");
        }
    }

    private NOTIFYICONDATAW CreateData(uint flags)
    {
        return new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = WmTrayIcon,
            hIcon = _isRunning ? _iconRunning : _iconStopped,
            szTip = BuildTooltip(),
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
            guidItem = Guid.Empty,
        };
    }

    private string BuildTooltip()
    {
        var state = _isRunning ? $"Running on 127.0.0.1:{_port}" : "Stopped";
        var text = string.IsNullOrEmpty(_providerName)
            ? $"AiProvider Router · {state}"
            : $"AiProvider Router · {state} · {_providerName}";
        return Truncate(text, 120);
    }

    private bool ShellNotify(uint message, ref NOTIFYICONDATAW data) => Shell_NotifyIconW(message, ref data);

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == _taskbarCreatedMessage && _taskbarCreatedMessage != 0)
        {
            // Explorer restarted; the notification icon has to be registered again.
            _iconAdded = false;
            ReAddIcon();
            return IntPtr.Zero;
        }

        if (msg == _showMessage && _showMessage != 0)
        {
            ShowRequested?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WmTrayIcon)
        {
            var mouseMessage = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMessage is WmRButtonUp or WmContextMenu)
            {
                ShowContextMenu();
            }
            else if (mouseMessage == WmLButtonUp)
            {
                ShowRequested?.Invoke();
            }

            return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenuW(menu, MfString, (UIntPtr)ShowCommand, "Open AiProvider Router");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString | MfGrayed, UIntPtr.Zero,
                _isRunning ? $"Router running · 127.0.0.1:{_port}" : "Router stopped");
            AppendMenuW(menu, MfString, (UIntPtr)ToggleCommand, _isRunning ? "Stop router" : "Start router");
            AppendMenuW(menu, MfString, (UIntPtr)CopyEndpointCommand, "Copy endpoint URL");
            AppendMenuW(menu, MfString, (UIntPtr)OpenDataCommand, "Open data folder");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)ExitCommand, "Exit");

            if (!GetCursorPos(out var point))
            {
                point = new POINT { X = 0, Y = 0 };
            }

            var previousForeground = GetForegroundWindow();
            SetForegroundWindow(_hwnd);
            var command = TrackPopupMenuEx(
                menu,
                TpmReturnCmd | TpmRightButton | TpmBottomAlign,
                point.X,
                point.Y,
                _hwnd,
                IntPtr.Zero);
            PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
            if (previousForeground != IntPtr.Zero && previousForeground != _hwnd)
            {
                SetForegroundWindow(previousForeground);
            }

            switch (command)
            {
                case ShowCommand:
                    ShowRequested?.Invoke();
                    break;
                case ToggleCommand:
                    ToggleRouterRequested?.Invoke();
                    break;
                case CopyEndpointCommand:
                    CopyEndpointRequested?.Invoke();
                    break;
                case OpenDataCommand:
                    OpenDataFolderRequested?.Invoke();
                    break;
                case ExitCommand:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static IntPtr LoadTrayIcon(string path, out bool ownsHandle)
    {
        ownsHandle = false;
        try
        {
            if (File.Exists(path))
            {
                var cx = GetSystemMetrics(SmCxSmIcon);
                var cy = GetSystemMetrics(SmCySmIcon);
                var handle = LoadImageW(IntPtr.Zero, path, ImageIcon, cx, cy, LrLoadFromFile);
                if (handle != IntPtr.Zero)
                {
                    ownsHandle = true;
                    return handle;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Could not load tray icon '{path}'.", ex);
        }

        return LoadIconW(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION fallback
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
