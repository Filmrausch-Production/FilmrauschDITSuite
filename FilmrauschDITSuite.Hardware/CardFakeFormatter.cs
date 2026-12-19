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
        public long DiskSizeBytes { get; set; }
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
        private const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
        private const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
        private const int ERROR_ACCESS_DENIED = 5;
        private static readonly byte[] FakeFormatMarker = System.Text.Encoding.ASCII.GetBytes("FILMRAUSCH_FAKEFMT");

        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        private static extern bool DeviceIoControlLongOut(
            SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, uint nInBufferSize,
            out long lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GetVolumeInformation(
            string lpRootPathName,
            System.Text.StringBuilder? lpVolumeNameBuffer, int nVolumeNameSize,
            out uint lpVolumeSerialNumber,
            out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            System.Text.StringBuilder? lpFileSystemNameBuffer, int nFileSystemNameSize);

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

        private const int BackupSectorCount = 16; // 16 * 512 = 8,192 bytes (covers Main VBR [0], FAT32 Backup [6], exFAT Backup [12])
        private const int BackupByteLength = BackupSectorCount * 512;

        private readonly string _recoveryDir;

        public string RecoveryDirectory => _recoveryDir;

        public CardFakeFormatter(string? explicitRecoveryDir = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitRecoveryDir))
            {
                string full = Path.GetFullPath(explicitRecoveryDir);
                var di = new DirectoryInfo(full);
                if (!di.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    full.EndsWith(Path.Combine("FilmrauschDITSuite", "CardRecovery"), StringComparison.OrdinalIgnoreCase))
                {
                    _recoveryDir = full;
                    Directory.CreateDirectory(_recoveryDir);
                    return;
                }
            }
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

            // HARD SAFETY GATE 2: Kernel-level removable/ejectable check (enforced EVEN when volumeInfo == null under UAC!)
            if (volumeInfo != null && (!volumeInfo.IsEjectable || volumeInfo.IsSystemDrive || volumeInfo.IsVirtualDrive))
                return new FakeFormatResult(false, $"BLOCKED: '{letter}:\\' is not a removable/ejectable camera card.");
            DriveType liveDriveType;
            try { liveDriveType = new DriveInfo($"{letter}:\\").DriveType; }
            catch { liveDriveType = DriveType.Unknown; }
            if (!SafeEjector.CanVolumeBeEjected($"{letter}:\\", liveDriveType, isVirtualDrive: volumeInfo?.IsVirtualDrive == true))
                return new FakeFormatResult(false, $"BLOCKED: '{letter}:\\' is an internal or virtual volume and cannot be Fake-Formatted.");

            // HARD SAFETY GATE 3: Verify live filesystem (FAT32 / exFAT / FAT only — NEVER NTFS/BitLocker/ReFS shuttle drives!)
            // and verify live volume serial matches caller's expected serial (prevents UAC drive-letter TOCTOU swap!).
            var fsNameBuf = new System.Text.StringBuilder(64);
            if (GetVolumeInformation($"{letter}:\\", null, 0, out uint liveSerialNum, out _, out _, fsNameBuf, fsNameBuf.Capacity))
            {
                string fsName = fsNameBuf.ToString().Trim();
                if (!fsName.Equals("exFAT", StringComparison.OrdinalIgnoreCase) &&
                    !fsName.Equals("FAT32", StringComparison.OrdinalIgnoreCase) &&
                    !fsName.Equals("FAT", StringComparison.OrdinalIgnoreCase))
                {
                    return new FakeFormatResult(false, $"BLOCKED: Fake-Format only allows camera card filesystems (exFAT/FAT32), refusing '{fsName}' on {letter}:\\.");
                }

                string liveHex = liveSerialNum.ToString("X8");
                if (!string.IsNullOrWhiteSpace(volumeSerial) &&
                    !volumeSerial.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase) &&
                    !volumeSerial.Equals("00000000", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(volumeSerial.Trim(), liveHex, StringComparison.OrdinalIgnoreCase))
                {
                    return new FakeFormatResult(false, $"BLOCKED: Volume serial on {letter}:\\ changed ({liveHex} != {volumeSerial}) — aborting Fake-Format for safety.");
                }
                volumeSerial = liveHex;
            }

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

            // Retry FSCTL_LOCK_VOLUME briefly (Windows Explorer / Defender may hold a transient handle right after offload)
            bool locked = false;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                locked = DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                if (locked) break;
                System.Threading.Thread.Sleep(250);
            }

            try
            {
                // Dismount invalidates cached filesystem handles even when Explorer had an open read handle
                bool dismounted = DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                if (!locked && !dismounted)
                {
                    return new FakeFormatResult(false, $"Could not lock or dismount {letter}:\\ (close Explorer/NLE windows using this card first).");
                }

                // 1. Read first 16 sectors (8,192 bytes: Sector 0 Main VBR + Sector 6 FAT32 Backup + Sector 12 exFAT Backup!)
                SetFilePointerEx(handle, 0, out _, 0);
                byte[] originalSectors = new byte[BackupByteLength];
                if (!ReadFile(handle, originalSectors, (uint)BackupByteLength, out uint bytesRead, IntPtr.Zero) || bytesRead < 512)
                {
                    return new FakeFormatResult(false, $"Failed to read boot sectors from {letter}:\\ (read {bytesRead} bytes, Win32 error {Marshal.GetLastWin32Error()}).");
                }
                if (bytesRead < BackupByteLength)
                {
                    Array.Resize(ref originalSectors, (int)(bytesRead - (bytesRead % 512)));
                }

                // Prevent double-fake-formatting an already invalidated card (would save scrambled bytes as backup!)
                if (IsAlreadyFakeFormatted(originalSectors))
                {
                    return new FakeFormatResult(
                        false,
                        $"Drive {letter}:\\ is ALREADY Fake-Formatted! Use Right-Click -> 'Restore Fake-Formatted Card' to undo.");
                }

                // 2. Atomically save recovery backup BEFORE modifying a single byte!
                string rawSerial = string.IsNullOrWhiteSpace(volumeSerial) ? "UNKNOWN" : volumeSerial.Trim();
                string safeSerial = new string(rawSerial.Where(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-').ToArray());
                if (string.IsNullOrWhiteSpace(safeSerial)) safeSerial = "UNKNOWN";

                string backupId = Guid.NewGuid().ToString("N");
                long diskSizeBytes = TryGetDiskLengthBytes(handle);
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
                string baseName = $"VBR_{safeSerial}_{letter}_{stamp}";
                string vbrPath = Path.Combine(_recoveryDir, baseName + ".vbr");
                string metaPath = Path.Combine(_recoveryDir, baseName + ".json");

                File.WriteAllBytes(vbrPath, originalSectors);
                if (!File.Exists(vbrPath) || new FileInfo(vbrPath).Length != originalSectors.Length)
                {
                    return new FakeFormatResult(false, "Aborted Fake-Format: could not verify boot-sector recovery backup on disk.");
                }

                var entry = new FakeFormatBackupEntry
                {
                    BackupId = backupId,
                    DriveLetter = $"{letter}:\\",
                    VolumeSerial = safeSerial,
                    ProjectName = projectName ?? string.Empty,
                    RollLabel = rollLabel ?? string.Empty,
                    CreatedUtc = DateTime.UtcNow,
                    VbrFilePath = vbrPath,
                    DiskSizeBytes = diskSizeBytes
                };
                File.WriteAllText(metaPath, JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));

                // 3. Fully invalidate ALL 512 bytes of Main VBR (Sector 0) AND FAT32 Backup VBR (Sector 6)
                //    AND exFAT Backup VBR (Sector 12), embedding the exact 32-char BackupId in Sector 0!
                byte[] scrambled = (byte[])originalSectors.Clone();
                bool isFat12Or16 = originalSectors.Length >= 62 &&
                                   System.Text.Encoding.ASCII.GetString(originalSectors, 54, 5).StartsWith("FAT1", StringComparison.OrdinalIgnoreCase);
                ScrambleFullBootSector(scrambled, sectorIndex: 0, writeMarker: true, backupIdAscii: backupId);
                if (!isFat12Or16)
                {
                    if (HasBootSignature(scrambled, sectorIndex: 6)) ScrambleFullBootSector(scrambled, sectorIndex: 6, writeMarker: false);   // FAT32 backup VBR
                    if (HasBootSignature(scrambled, sectorIndex: 12)) ScrambleFullBootSector(scrambled, sectorIndex: 12, writeMarker: false); // exFAT backup VBR
                }

                SetFilePointerEx(handle, 0, out _, 0);
                if (!WriteFile(handle, scrambled, (uint)scrambled.Length, out uint written, IntPtr.Zero) || written != scrambled.Length)
                {
                    int wErr = Marshal.GetLastWin32Error();
                    return new FakeFormatResult(false, $"Boot sector write failed on {letter}:\\ (Win32 error {wErr}).");
                }

                // Force Windows to drop its cached filesystem view & refresh volume properties immediately
                DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                DeviceIoControl(handle, IOCTL_DISK_UPDATE_PROPERTIES, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

                return new FakeFormatResult(
                    true,
                    $"Fake-Formatted {letter}:\\ (camera & Windows will now require format; reversible {originalSectors.Length}-byte backup saved).",
                    RequiresAdmin: false,
                    BackupFilePath: vbrPath);
            }
            finally
            {
                if (locked)
                {
                    DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                }
            }
        }

        public FakeFormatResult RestoreFakeFormattedCard(string driveLetter, string? vbrFilePath = null)
        {
            if (!OperatingSystem.IsWindows())
                return new FakeFormatResult(false, "Card recovery is only supported on Windows.");

            if (!TryNormalizeDriveLetter(driveLetter, out char letter))
                return new FakeFormatResult(false, $"Invalid drive letter '{driveLetter}'.");

            // HARD SAFETY GATE 1: Never touch OS boot drive
            string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrEmpty(sysRoot) && char.ToUpperInvariant(sysRoot[0]) == letter)
                return new FakeFormatResult(false, "BLOCKED: Refusing to modify the operating system boot drive.");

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

            // HARD SAFETY GATE 2: Read Sector 0 FIRST and REQUIRE the exact FILMRAUSCH_FAKEFMT marker!
            // Never overwrite BitLocker, macOS APFS/HFS+, or unrelated drives!
            SetFilePointerEx(handle, 0, out _, 0);
            byte[] currentSector0 = new byte[512];
            if (!ReadFile(handle, currentSector0, 512, out uint readBytes, IntPtr.Zero) || readBytes < 512)
                return new FakeFormatResult(false, $"Could not read Sector 0 from {letter}:\\ (Win32 error {Marshal.GetLastWin32Error()}).");

            if (!IsAlreadyFakeFormatted(currentSector0))
                return new FakeFormatResult(false, $"BLOCKED: {letter}:\\ does NOT contain a Filmrausch Fake-Format signature (refusing to overwrite non-fake-formatted volume).");

            string? embeddedBackupId = TryExtractEmbeddedBackupId(currentSector0);
            long liveDiskSize = TryGetDiskLengthBytes(handle);

            string? targetVbr = vbrFilePath;
            if (string.IsNullOrWhiteSpace(targetVbr))
            {
                var allBackups = ListRecoverableCards();
                FakeFormatBackupEntry? matchedEntry = null;

                if (!string.IsNullOrEmpty(embeddedBackupId))
                {
                    matchedEntry = allBackups.FirstOrDefault(e =>
                        string.Equals(e.BackupId, embeddedBackupId, StringComparison.OrdinalIgnoreCase) &&
                        IsGenuineBootBackupFile(e.VbrFilePath));
                }

                // Legacy fallback: ONLY match backups recorded for THIS exact drive letter (never cross-drive!)
                matchedEntry ??= allBackups
                    .Where(e => e.DriveLetter.StartsWith($"{letter}:", StringComparison.OrdinalIgnoreCase) &&
                                IsGenuineBootBackupFile(e.VbrFilePath) &&
                                (e.DiskSizeBytes <= 0 || liveDiskSize <= 0 || e.DiskSizeBytes == liveDiskSize))
                    .FirstOrDefault();

                if (matchedEntry != null && matchedEntry.DiskSizeBytes > 0 && liveDiskSize > 0 && matchedEntry.DiskSizeBytes != liveDiskSize)
                {
                    return new FakeFormatResult(false, $"BLOCKED: Backup capacity ({matchedEntry.DiskSizeBytes} bytes) does not match live card ({liveDiskSize} bytes).");
                }

                targetVbr = matchedEntry?.VbrFilePath;
            }

            if (string.IsNullOrWhiteSpace(targetVbr) || !File.Exists(targetVbr) || !IsGenuineBootBackupFile(targetVbr))
                return new FakeFormatResult(false, $"No matching genuine Fake-Format recovery backup found for {letter}:\\.");

            byte[] originalVbr = File.ReadAllBytes(targetVbr);
            if (originalVbr.Length < 512 || (originalVbr.Length % 512) != 0)
                return new FakeFormatResult(false, "Recovery VBR file is corrupted (must be a multiple of 512 bytes).");

            bool locked = DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            try
            {
                DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                SetFilePointerEx(handle, 0, out _, 0);
                if (!WriteFile(handle, originalVbr, (uint)originalVbr.Length, out uint written, IntPtr.Zero) || written != originalVbr.Length)
                {
                    return new FakeFormatResult(false, $"Failed to restore boot sector on {letter}:\\ (Win32 error {Marshal.GetLastWin32Error()}).");
                }
                DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                DeviceIoControl(handle, IOCTL_DISK_UPDATE_PROPERTIES, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                return new FakeFormatResult(true, $"Successfully restored original boot sector on {letter}:\\! Re-insert card if Explorer doesn't refresh immediately.");
            }
            finally
            {
                if (locked)
                {
                    DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                }
            }
        }

        public bool HasSavedBackupForDrive(string driveLetter)
        {
            if (!TryNormalizeDriveLetter(driveLetter, out char letter)) return false;
            return ListRecoverableCards().Any(e =>
                e.DriveLetter.StartsWith($"{letter}:", StringComparison.OrdinalIgnoreCase) &&
                IsGenuineBootBackupFile(e.VbrFilePath));
        }

        public static bool IsDriveFakeFormatted(string driveLetter)
        {
            if (!OperatingSystem.IsWindows() || !TryNormalizeDriveLetter(driveLetter, out char letter))
                return false;

            try
            {
                string devicePath = $@"\\.\{letter}:";
                using var handle = CreateFile(devicePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle.IsInvalid) return false;

                byte[] sector0 = new byte[512];
                if (!ReadFile(handle, sector0, 512, out uint read, IntPtr.Zero) || read < FakeFormatMarker.Length)
                    return false;

                return IsAlreadyFakeFormatted(sector0);
            }
            catch
            {
                return false;
            }
        }

        private static bool HasBootSignature(byte[] buffer, int sectorIndex)
        {
            int offset = sectorIndex * 512;
            return buffer.Length >= offset + 512 && buffer[offset + 510] == 0x55 && buffer[offset + 511] == 0xAA;
        }

        private static bool IsAlreadyFakeFormatted(byte[] buffer)
        {
            if (buffer.Length < FakeFormatMarker.Length) return false;
            for (int i = 0; i < FakeFormatMarker.Length; i++)
            {
                if (buffer[i] != FakeFormatMarker[i]) return false;
            }
            return true;
        }

        private static bool IsGenuineBootBackupFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                byte[] bytes = File.ReadAllBytes(path);
                return bytes.Length >= 512 && !IsAlreadyFakeFormatted(bytes) && HasBootSignature(bytes, 0);
            }
            catch
            {
                return false;
            }
        }

        private static long TryGetDiskLengthBytes(SafeFileHandle handle)
        {
            try
            {
                if (DeviceIoControlLongOut(handle, IOCTL_DISK_GET_LENGTH_INFO, IntPtr.Zero, 0, out long length, sizeof(long), out _, IntPtr.Zero) && length > 0)
                    return length;
            }
            catch { }
            return 0;
        }

        private static string? TryExtractEmbeddedBackupId(byte[] sector0)
        {
            int idOffset = FakeFormatMarker.Length + 1; // "FILMRAUSCH_FAKEFMT:" + 32 hex chars
            if (sector0.Length < idOffset + 32 || sector0[FakeFormatMarker.Length] != (byte)':')
                return null;
            string candidate = System.Text.Encoding.ASCII.GetString(sector0, idOffset, 32);
            return candidate.All(Uri.IsHexDigit) ? candidate : null;
        }

        private static void ScrambleFullBootSector(byte[] buffer, int sectorIndex, bool writeMarker, string? backupIdAscii = null)
        {
            int offset = sectorIndex * 512;
            if (buffer.Length < offset + 512) return;
            for (int i = 0; i < 512; i++)
            {
                buffer[offset + i] ^= 0xA5;
            }
            if (writeMarker)
            {
                Buffer.BlockCopy(FakeFormatMarker, 0, buffer, offset, FakeFormatMarker.Length);
                if (!string.IsNullOrEmpty(backupIdAscii) && backupIdAscii.Length == 32)
                {
                    buffer[offset + FakeFormatMarker.Length] = (byte)':';
                    byte[] idBytes = System.Text.Encoding.ASCII.GetBytes(backupIdAscii);
                    Buffer.BlockCopy(idBytes, 0, buffer, offset + FakeFormatMarker.Length + 1, 32);
                }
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
