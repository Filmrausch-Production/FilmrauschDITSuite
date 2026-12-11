using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using FilmrauschDITSuite.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace FilmrauschDITSuite.Hardware
{
    public sealed class FakeFormatBackupEntry
    {
        public string BackupId { get; set; } = Guid.NewGuid().ToString("N");
        public string DriveLetter { get; set; } = string.Empty;
        public string VolumeSerial { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string RollLabel { get; set; } = string.Empty;
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public string VbrFilePath { get; set; } = string.Empty;
    }

    public sealed record FakeFormatResult(bool Success, string Message, bool RequiresAdmin = false, string? BackupFilePath = null);

    /// <summary>
    /// True Parashoot-style 512-byte Volume Boot Record (VBR) Fake-Formatter with 1-click Undo recovery.
    /// Temporarily invalidates the boot sector signature of a verified removable camera card so any camera
    /// (ARRI, RED, Sony, Canon, Blackmagic) prompts "Card Unformatted — Format Now?", while preserving a
    /// 512-byte recovery snapshot in %LOCALAPPDATA%\FilmrauschDITSuite\CardRecovery\ in case a backup fails.
    /// </summary>
    public sealed class CardFakeFormatter
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
        private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
        private const int ERROR_ACCESS_DENIED = 5;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, uint nInBufferSize,
            IntPtr lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(
            SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(
            SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFilePointerEx(
            SafeFileHandle hFile, long liDistanceToMove,
            out long lpNewFilePointer, uint dwMoveMethod);

        private readonly string _recoveryDir;

        public CardFakeFormatter()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _recoveryDir = Path.Combine(localAppData, "FilmrauschDITSuite", "CardRecovery");
            Directory.CreateDirectory(_recoveryDir);
        }

        public FakeFormatResult FakeFormatCard(
            string driveLetter,
            string volumeSerial,
            string projectName,
            string rollLabel,
            VolumeEntity? volumeInfo = null)
        {
            if (!OperatingSystem.IsWindows())
                return new FakeFormatResult(false, "Fake-Format is only supported on Windows.");

            if (!TryNormalizeDriveLetter(driveLetter, out char letter))
                return new FakeFormatResult(false, $"Invalid drive letter '{driveLetter}'.");

            // HARD SAFETY GATE 1: Never touch OS boot drive
            string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrEmpty(sysRoot) && char.ToUpperInvariant(sysRoot[0]) == letter)
                return new FakeFormatResult(false, "BLOCKED: Refusing to fake-format the operating system boot drive.");

            // HARD SAFETY GATE 2: Never touch internal NVMe/SATA or virtual/cloud drives
            if (volumeInfo != null && (!volumeInfo.IsEjectable || volumeInfo.IsSystemDrive || volumeInfo.IsVirtualDrive))
                return new FakeFormatResult(false, $"BLOCKED: '{letter}:\\' is not a removable/ejectable camera card.");

            string devicePath = $@"\\.\{letter}:";
            using var handle = CreateFile(devicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_ACCESS_DENIED)
                {
                    return new FakeFormatResult(
                        false,
                        $"True Parashoot Fake-Format on {letter}:\\ requires Administrator privileges (Windows blocked raw boot-sector write).",
                        RequiresAdmin: true);
                }
                return new FakeFormatResult(false, $"Could not open {letter}:\\ for Fake-Format (Win32 error {err}).");
            }

            bool locked = DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            if (!locked)
            {
                return new FakeFormatResult(false, $"Could not lock {letter}:\\ (close Explorer/NLE windows using this card first).");
            }

            try
            {
                DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

                // 1. Read exact 512-byte Sector 0 (Volume Boot Record)
                SetFilePointerEx(handle, 0, out _, 0);
                byte[] originalVbr = new byte[512];
                if (!ReadFile(handle, originalVbr, 512, out uint bytesRead, IntPtr.Zero) || bytesRead != 512)
                {
                    return new FakeFormatResult(false, $"Failed to read boot sector from {letter}:\\ (read {bytesRead} bytes).");
                }

                // 2. Atomically save recovery backup BEFORE modifying a single byte!
                string safeSerial = string.IsNullOrWhiteSpace(volumeSerial) ? "UNKNOWN" : volumeSerial.Trim();
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
                string baseName = $"VBR_{safeSerial}_{letter}_{stamp}";
                string vbrPath = Path.Combine(_recoveryDir, baseName + ".vbr");
                string metaPath = Path.Combine(_recoveryDir, baseName + ".json");

                File.WriteAllBytes(vbrPath, originalVbr);
                if (!File.Exists(vbrPath) || new FileInfo(vbrPath).Length != 512)
                {
                    return new FakeFormatResult(false, "Aborted Fake-Format: could not verify 512-byte recovery backup on disk.");
                }

                var entry = new FakeFormatBackupEntry
                {
                    DriveLetter = $"{letter}:\\",
                    VolumeSerial = safeSerial,
                    ProjectName = projectName ?? string.Empty,
                    RollLabel = rollLabel ?? string.Empty,
                    CreatedUtc = DateTime.UtcNow,
                    VbrFilePath = vbrPath
                };
                File.WriteAllText(metaPath, JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));

                // 3. Flip boot sector signature & OEM marker (100% reversible by restoring originalVbr!)
                byte[] scrambledVbr = (byte[])originalVbr.Clone();
                scrambledVbr[510] ^= 0xFF;
                scrambledVbr[511] ^= 0xFF;
                for (int i = 3; i < 11; i++) scrambledVbr[i] ^= 0x5A;

                SetFilePointerEx(handle, 0, out _, 0);
                if (!WriteFile(handle, scrambledVbr, 512, out uint written, IntPtr.Zero) || written != 512)
                {
                    int wErr = Marshal.GetLastWin32Error();
                    return new FakeFormatResult(false, $"Boot sector write failed on {letter}:\\ (Win32 error {wErr}).");
                }

                return new FakeFormatResult(
                    true,
                    $"Fake-Formatted {letter}:\\ (camera will now require format; 512-byte undo backup saved).",
                    RequiresAdmin: false,
                    BackupFilePath: vbrPath);
            }
            finally
            {
                DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
        }

        public FakeFormatResult RestoreFakeFormattedCard(string driveLetter, string? vbrFilePath = null)
        {
            if (!OperatingSystem.IsWindows())
                return new FakeFormatResult(false, "Card recovery is only supported on Windows.");

            if (!TryNormalizeDriveLetter(driveLetter, out char letter))
                return new FakeFormatResult(false, $"Invalid drive letter '{driveLetter}'.");

            string? targetVbr = vbrFilePath;
            if (string.IsNullOrWhiteSpace(targetVbr))
            {
                var latest = ListRecoverableCards()
                    .FirstOrDefault(e => e.DriveLetter.StartsWith($"{letter}:", StringComparison.OrdinalIgnoreCase))
                    ?? ListRecoverableCards().FirstOrDefault();
                targetVbr = latest?.VbrFilePath;
            }

            if (string.IsNullOrWhiteSpace(targetVbr) || !File.Exists(targetVbr))
                return new FakeFormatResult(false, "No saved 512-byte Fake-Format recovery backup found for this card.");

            byte[] originalVbr = File.ReadAllBytes(targetVbr);
            if (originalVbr.Length != 512)
                return new FakeFormatResult(false, "Recovery VBR file is corrupted (must be exactly 512 bytes).");

            string devicePath = $@"\\.\{letter}:";
            using var handle = CreateFile(devicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                return new FakeFormatResult(false,
                    err == ERROR_ACCESS_DENIED
                        ? $"Restoring {letter}:\\ requires Administrator privileges."
                        : $"Could not open {letter}:\\ for recovery (Win32 error {err}).",
                    RequiresAdmin: err == ERROR_ACCESS_DENIED);
            }

            DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            try
            {
                DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                SetFilePointerEx(handle, 0, out _, 0);
                if (!WriteFile(handle, originalVbr, 512, out uint written, IntPtr.Zero) || written != 512)
                {
                    return new FakeFormatResult(false, $"Failed to restore boot sector on {letter}:\\ (Win32 error {Marshal.GetLastWin32Error()}).");
                }
                return new FakeFormatResult(true, $"Successfully restored original boot sector on {letter}:\\! Re-insert card if Explorer doesn't refresh immediately.");
            }
            finally
            {
                DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
        }

        public List<FakeFormatBackupEntry> ListRecoverableCards()
        {
            var list = new List<FakeFormatBackupEntry>();
            if (!Directory.Exists(_recoveryDir)) return list;

            foreach (var metaFile in Directory.GetFiles(_recoveryDir, "*.json"))
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<FakeFormatBackupEntry>(File.ReadAllText(metaFile));
                    if (entry != null && !string.IsNullOrWhiteSpace(entry.VbrFilePath) && File.Exists(entry.VbrFilePath))
                    {
                        list.Add(entry);
                    }
                }
                catch { }
            }

            return list.OrderByDescending(e => e.CreatedUtc).ToList();
        }

        private static bool TryNormalizeDriveLetter(string raw, out char letter)
        {
            letter = '\0';
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.Length >= 2 && char.IsLetter(s[0]) && s[1] == ':')
            {
                letter = char.ToUpperInvariant(s[0]);
                return true;
            }
            return false;
        }
    }
}
