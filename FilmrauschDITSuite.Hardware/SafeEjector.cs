using System;
using System.Runtime.InteropServices;

namespace FilmrauschDITSuite.Hardware
{
    public class SafeEjector
    {
        // Win32 API Constants
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const int FILE_SHARE_READ = 0x1;
        private const int FILE_SHARE_WRITE = 0x2;
        private const int OPEN_EXISTING = 3;

        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
        private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;

        // P/Invoke kernel hooks
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr CreateFile(
            string lpFileName, uint dwDesiredAccess, int dwShareMode,
            IntPtr lpSecurityAttributes, int dwCreationDisposition,
            int dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize,
            IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        public bool DismountVolume(string driveLetter)
        {
            // Format required by Win32 for volume handles (e.g., "D:\" becomes "\\.\D:")
            string path = $@"\\.\{driveLetter.TrimEnd('\\').ToUpper()}";

            IntPtr handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

            if (handle == IntPtr.Zero || handle.ToInt64() == -1)
            {
                Console.WriteLine($"[Error] Could not get OS handle to {path}");
                return false;
            }

            try
            {
                int bytesReturned;

                // 1. Lock the volume (prevents Windows or other apps from writing to it)
                DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);

                // 2. Dismount the volume (Forces Windows to flush the RAM cache and detach the file system)
                bool dismounted = DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);

                // 3. Eject the media (Spins down the physical drive platter/controller if supported)
                DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);

                if (dismounted)
                {
                    Console.WriteLine($"[Success] Volume {driveLetter} safely locked, buffers flushed, and dismounted.");
                    return true;
                }

                return false;
            }
            finally
            {
                // Always close the OS handle to prevent memory leaks
                CloseHandle(handle);
            }
        }
    }
}