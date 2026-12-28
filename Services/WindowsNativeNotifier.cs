using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace BKMsystem.Services;

/// <summary>
/// Нативные системные уведомления Windows (трей + balloon/toast Action Center) и лёгкий звуковой сигнал.
/// Работает даже когда окно CutFlow MES свёрнуто или находится в фоне.
/// </summary>
public static class WindowsNativeNotifier
{
    public static bool SoundEnabled { get; set; } = true;

    private static readonly object _lock = new();
    private static Window? _window;
    private static IntPtr _hwnd;
    private static IntPtr _hIcon;
    private static bool _ownsIcon;
    private static bool _trayAdded;
    private static bool _isMinimized;
    private static bool _isActive = true;

    private const uint TrayIconId = 1001;
    private const uint WM_USER_TRAY = 0x0400 + 201;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_NONE = 0x00000000;
    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_WARNING = 0x00000002;
    private const uint NIIF_NOSOUND = 0x00000010;

    private const uint MB_ICONEXCLAMATION = 0x00000030;
    private const uint MB_ICONASTERISK = 0x00000040;

    private static readonly IntPtr IDI_APPLICATION = new(32512);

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint uType);

    public static void AttachWindow(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;

        lock (_lock)
        {
            DetachWindowUnsafe();
            _window = window;
            _isMinimized = window.WindowState == WindowState.Minimized;
            _isActive = window.IsActive;

            window.Activated += OnWindowActivated;
            window.Deactivated += OnWindowDeactivated;
            window.PropertyChanged += OnWindowPropertyChanged;

            var handle = window.TryGetPlatformHandle();
            if (handle == null || handle.Handle == IntPtr.Zero) return;
            _hwnd = handle.Handle;

            LoadAppIcon();

            var data = CreateBaseData();
            data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            data.szTip = "CutFlow MES";
            _trayAdded = Shell_NotifyIconW(NIM_ADD, ref data);
        }
    }

    public static void DetachWindow()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_lock)
        {
            DetachWindowUnsafe();
        }
    }

    private static void DetachWindowUnsafe()
    {
        if (_window != null)
        {
            _window.Activated -= OnWindowActivated;
            _window.Deactivated -= OnWindowDeactivated;
            _window.PropertyChanged -= OnWindowPropertyChanged;
            _window = null;
        }

        if (_trayAdded && _hwnd != IntPtr.Zero)
        {
            var data = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayIconId
            };
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _trayAdded = false;
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _ownsIcon = false;
        }

        _hwnd = IntPtr.Zero;
    }

    private static void OnWindowActivated(object? sender, EventArgs e)
    {
        _isActive = true;
        if (_window != null) _isMinimized = _window.WindowState == WindowState.Minimized;
    }

    private static void OnWindowDeactivated(object? sender, EventArgs e) => _isActive = false;

    private static void OnWindowPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty && sender is Window w)
            _isMinimized = w.WindowState == WindowState.Minimized;
    }

    public static bool IsWindowMinimizedOrInactive() => _isMinimized || !_isActive;

    public static void PlayNotificationSound(string severity)
    {
        if (!OperatingSystem.IsWindows() || !SoundEnabled) return;
        try
        {
            uint beep = severity is "Warning" or "Action" ? MB_ICONEXCLAMATION : MB_ICONASTERISK;
            MessageBeep(beep);
        }
        catch { }
    }

    public static void ShowNativeToast(string title, string message, string severity, bool playSound = true)
    {
        if (!OperatingSystem.IsWindows()) return;

        Dispatcher.UIThread.Post(() =>
        {
            lock (_lock)
            {
                if (_trayAdded && _hwnd != IntPtr.Zero)
                {
                    try
                    {
                        var data = CreateBaseData();
                        data.uFlags = NIF_INFO | NIF_ICON | NIF_TIP;
                        data.szTip = "CutFlow MES";
                        data.szInfoTitle = Truncate(title, 63);
                        data.szInfo = Truncate(message, 255);
                        data.dwInfoFlags = (severity is "Warning" or "Action" ? NIIF_WARNING : NIIF_INFO) | NIIF_NOSOUND;
                        data.uTimeoutOrVersion = 6000;
                        Shell_NotifyIconW(NIM_MODIFY, ref data);
                    }
                    catch { }
                }
            }

            if (playSound)
                PlayNotificationSound(severity);
        });
    }

    private static NOTIFYICONDATAW CreateBaseData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = TrayIconId,
        uCallbackMessage = WM_USER_TRAY,
        hIcon = _hIcon,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
        dwInfoFlags = NIIF_NONE
    };

    private static void LoadAppIcon()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
            {
                if (ExtractIconExW(exe, 0, out IntPtr largeIcon, out IntPtr smallIcon, 1) > 0)
                {
                    if (smallIcon != IntPtr.Zero)
                    {
                        _hIcon = smallIcon;
                        _ownsIcon = true;
                        if (largeIcon != IntPtr.Zero) DestroyIcon(largeIcon);
                        return;
                    }
                    if (largeIcon != IntPtr.Zero)
                    {
                        _hIcon = largeIcon;
                        _ownsIcon = true;
                        return;
                    }
                }
            }
        }
        catch { }

        _hIcon = LoadIconW(IntPtr.Zero, IDI_APPLICATION);
        _ownsIcon = false;
    }

    private static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string clean = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= maxLen ? clean : clean[..(maxLen - 1)] + "…";
    }
}
