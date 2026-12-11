using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FilmrauschDITSuite.Hardware
{
    /// <summary>
    /// Manages Windows Startup registration (HKCU Run key with --background)
    /// and native Windows System Tray balloon notifications.
    /// </summary>
    public static class WindowsStartupManager
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "FilmrauschDITSuite";

        public static bool SetRunOnStartup(bool enable)
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                if (key == null) return false;

                if (enable)
                {
                    string? exePath = Environment.ProcessPath;
                    if (string.IsNullOrWhiteSpace(exePath)) return false;
                    key.SetValue(ValueName, $"\"{exePath}\" --background");
                }
                else
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsRunOnStartupEnabled()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(ValueName) is string val && !string.IsNullOrWhiteSpace(val);
            }
            catch
            {
                return false;
            }
        }

        // --- Native Win32 Tray Balloon Notification (zero WinForms dependency) ---
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        private const uint NIM_ADD = 0x00000000;
        private const uint NIM_DELETE = 0x00000002;
        private const uint NIF_INFO = 0x00000010;
        private const uint NIF_TIP = 0x00000004;
        private const uint NIIF_INFO = 0x00000001;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

        public static void ShowBackgroundNotification(IntPtr ownerHwnd, string title, string message)
        {
            if (!OperatingSystem.IsWindows() || ownerHwnd == IntPtr.Zero) return;
            try
            {
                var data = new NOTIFYICONDATA
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                    hWnd = ownerHwnd,
                    uID = 0x4652, // 'FR'
                    uFlags = NIF_INFO | NIF_TIP,
                    szTip = "Filmrausch DIT Suite",
                    szInfoTitle = title,
                    szInfo = message,
                    dwInfoFlags = NIIF_INFO,
                    uTimeoutOrVersion = 4000
                };
                Shell_NotifyIconW(NIM_ADD, ref data);
                _ = System.Threading.Tasks.Task.Delay(5000).ContinueWith(_ =>
                {
                    try { Shell_NotifyIconW(NIM_DELETE, ref data); } catch { }
                });
            }
            catch { }
        }
    }
}
