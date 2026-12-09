using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FilmrauschDITSuite.Hardware
{
    public class SafeEjector
    {
        private static readonly Regex DriveLetterRegex = new(@"^[A-Za-z]:\\?$", RegexOptions.Compiled);

        // Win32 API Constants
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const int FILE_SHARE_READ = 0x1;
        private const int FILE_SHARE_WRITE = 0x2;
        private const int OPEN_EXISTING = 3;

        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
        private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName, uint dwDesiredAccess, int dwShareMode,
            IntPtr lpSecurityAttributes, int dwCreationDisposition,
            int dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize,
            IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        public bool DismountVolume(string driveLetter)
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(driveLetter) || !DriveLetterRegex.IsMatch(driveLetter.Trim()))
            {
                Console.WriteLine($"[Error] Invalid drive letter format '{driveLetter}'.");
                return false;
            }

            string normalizedRoot = driveLetter.Trim().TrimEnd('\\').ToUpperInvariant() + "\\";
            string? systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrEmpty(systemRoot) &&
                string.Equals(normalizedRoot, systemRoot, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("[Error] Refusing to dismount the operating system boot volume.");
                return false;
            }

            string devicePath = $@"\\.\{normalizedRoot.TrimEnd('\\')}";

            using SafeFileHandle handle = CreateFile(
                devicePath,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                Console.WriteLine($"[Error] Could not get OS handle to {devicePath} (Win32 Error {Marshal.GetLastWin32Error()}).");
                return false;
            }

            // 1. Lock the volume FIRST — if files are open/busy, abort safely rather than forcing a corrupt dismount!
            if (!DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                Console.WriteLine($"[Warning] Volume {normalizedRoot} is currently in use and cannot be safely locked.");
                return false;
            }

            // 2. Dismount the locked volume (flushes OS RAM write cache cleanly)
            bool dismounted = DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

            // 3. Eject media / spin down controller if supported by hardware
            DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

            if (dismounted)
            {
                Console.WriteLine($"[Success] Volume {normalizedRoot} safely locked, buffers flushed, and dismounted.");
                return true;
            }

            return false;
        }
    }
}
