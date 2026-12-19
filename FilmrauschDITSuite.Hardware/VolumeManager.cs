using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace FilmrauschDITSuite.Hardware
{
    public class VolumeManager
    {
        public event Action? DrivesChanged;

        private Thread? _listenerThread;
        private WndProcDelegate? _wndProcDelegate;
        private readonly object _debounceLock = new();
        private Timer? _deviceDebounceTimer;

        private readonly StateManager _stateManager;
        private readonly object _dbLock = new();
        private List<VolumeEntity> _savedDatabase;

        private const uint WM_DEVICECHANGE = 0x0219;
        private const long DBT_DEVNODES_CHANGED = 0x0007;
        private const long DBT_DEVICEARRIVAL = 0x8000;
        private const long DBT_DEVICEREMOVECOMPLETE = 0x8004;
        private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        private const int DBT_DEVTYP_DEVICEINTERFACE = 5;

        private static readonly Guid GUID_DEVINTERFACE_VOLUME = new("53F5630D-B6BF-11D0-94F2-00A0C91EFB8B");
        private static readonly Guid GUID_DEVINTERFACE_DISK = new("53F56307-B6BF-11D0-94F2-00A0C91EFB8B");

        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;

        public VolumeManager()
        {
            _stateManager = new StateManager();
            _savedDatabase = _stateManager.LoadVolumes();

            if (OperatingSystem.IsWindows())
            {
                StartDeviceListener();
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GetVolumeInformation(
            string rootPathName, StringBuilder volumeNameBuffer, int volumeNameSize,
            out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
            StringBuilder fileSystemNameBuffer, int nFileSystemNameSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchMax);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct WNDCLASSEX
        {
            public uint cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra;
            public int cbWndExtra; public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor;
            public IntPtr hbrBackground; public string lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr CreateWindowEx(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, IntPtr notificationFilter, uint flags);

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

        [StructLayout(LayoutKind.Sequential)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public int dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            public short dbcc_name;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_PROPERTY_QUERY
        {
            public uint PropertyId;
            public uint QueryType;
            public byte AdditionalParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_DEVICE_DESCRIPTOR_HEADER
        {
            public uint Version;
            public uint Size;
            public byte DeviceType;
            public byte DeviceTypeModifier;
            [MarshalAs(UnmanagedType.U1)] public bool RemovableMedia;
            [MarshalAs(UnmanagedType.U1)] public bool CommandQueueing;
            public uint VendorIdOffset;
            public uint ProductIdOffset;
            public uint ProductRevisionOffset;
            public uint SerialNumberOffset;
            public uint BusType;
            public uint RawPropertiesLength;
        }

        private void StartDeviceListener()
        {
            _listenerThread = new Thread(() =>
            {
                _wndProcDelegate = WndProc;
                string className = "FilmrauschVolumeWatcher_" + Guid.NewGuid().ToString("N")[..8];
                var wndClass = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                    lpszClassName = className,
                    hInstance = GetModuleHandle(null)
                };

                RegisterClassEx(ref wndClass);

                // CRITICAL (Bug A2 / C8): Do NOT use HWND_MESSAGE (-3) — Windows never delivers
                // broadcast WM_DEVICECHANGE notifications to message-only windows!
                // Use an unshown top-level window (hWndParent = IntPtr.Zero) + RegisterDeviceNotification.
                IntPtr hwnd = CreateWindowEx(
                    0,
                    className,
                    "FilmrauschVolumeWatcher",
                    0,
                    0, 0, 0, 0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    wndClass.hInstance,
                    IntPtr.Zero);
                if (hwnd == IntPtr.Zero) return;

                RegisterInterfaceNotification(hwnd, GUID_DEVINTERFACE_VOLUME);
                RegisterInterfaceNotification(hwnd, GUID_DEVINTERFACE_DISK);

                while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            })
            {
                IsBackground = true,
                Name = "Win32_DeviceListenerThread"
            };
            _listenerThread.Start();
        }

        private static void RegisterInterfaceNotification(IntPtr hwnd, Guid interfaceGuid)
        {
            int size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>();
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                var filter = new DEV_BROADCAST_DEVICEINTERFACE
                {
                    dbcc_size = size,
                    dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                    dbcc_reserved = 0,
                    dbcc_classguid = interfaceGuid,
                    dbcc_name = 0
                };
                Marshal.StructureToPtr(filter, buffer, false);
                RegisterDeviceNotification(hwnd, buffer, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private void ScheduleDebouncedDrivesChanged()
        {
            lock (_debounceLock)
            {
                _deviceDebounceTimer?.Dispose();
                _deviceDebounceTimer = new Timer(_ =>
                {
                    var handler = DrivesChanged;
                    if (handler != null)
                    {
                        try { handler.Invoke(); } catch { }
                    }
                }, null, 350, Timeout.Infinite);
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == WM_DEVICECHANGE)
                {
                    long eventType = wParam.ToInt64();
                    if (eventType == DBT_DEVICEARRIVAL ||
                        eventType == DBT_DEVICEREMOVECOMPLETE ||
                        eventType == DBT_DEVNODES_CHANGED)
                    {
                        ScheduleDebouncedDrivesChanged();
                    }
                }
            }
            catch { }
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        /// <summary>
        /// Queries the physical disk's hardware serial number, model, and bus type via
        /// IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS -> IOCTL_STORAGE_QUERY_PROPERTY.
        /// Unlike GetVolumeInformation's volume serial, the physical disk serial survives formatting!
        /// </summary>
        public static bool TryQueryPhysicalDiskIdentity(
            string rootPath,
            out string physicalSerial,
            out string diskModel,
            out string busTypeDisplay,
            out bool isUsbOrCardBus)
        {
            physicalSerial = string.Empty;
            diskModel = string.Empty;
            busTypeDisplay = string.Empty;
            isUsbOrCardBus = false;

            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(rootPath))
                return false;

            try
            {
                string letter = rootPath.TrimEnd('\\');
                if (letter.Length != 2 || letter[1] != ':') return false;

                int diskNumber = -1;
                using (var volHandle = CreateFile(@"\\.\" + letter, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (volHandle.IsInvalid) return false;
                    int extSize = 512;
                    IntPtr extBuf = Marshal.AllocHGlobal(extSize);
                    try
                    {
                        if (DeviceIoControl(volHandle, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, IntPtr.Zero, 0, extBuf, (uint)extSize, out uint bytesRet, IntPtr.Zero) && bytesRet >= 12)
                        {
                            int count = Marshal.ReadInt32(extBuf, 0);
                            if (count >= 1)
                            {
                                // VOLUME_DISK_EXTENTS: DWORD NumberOfDiskExtents (offset 0), padding (4 bytes on x64), DISK_EXTENT.DiskNumber (offset 8)
                                diskNumber = Marshal.ReadInt32(extBuf, 8);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(extBuf);
                    }
                }

                if (diskNumber < 0) return false;

                using var diskHandle = CreateFile($@"\\.\PhysicalDrive{diskNumber}", 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (diskHandle.IsInvalid) return false;

                var query = new STORAGE_PROPERTY_QUERY { PropertyId = 0, QueryType = 0 }; // StorageDeviceProperty
                int qSize = Marshal.SizeOf<STORAGE_PROPERTY_QUERY>();
                int outSize = 2048;
                IntPtr qPtr = Marshal.AllocHGlobal(qSize);
                IntPtr outPtr = Marshal.AllocHGlobal(outSize);
                try
                {
                    Marshal.StructureToPtr(query, qPtr, false);
                    if (!DeviceIoControl(diskHandle, IOCTL_STORAGE_QUERY_PROPERTY, qPtr, (uint)qSize, outPtr, (uint)outSize, out uint outBytes, IntPtr.Zero))
                        return false;

                    if (outBytes < Marshal.SizeOf<STORAGE_DEVICE_DESCRIPTOR_HEADER>())
                        return false;

                    var hdr = Marshal.PtrToStructure<STORAGE_DEVICE_DESCRIPTOR_HEADER>(outPtr);

                    string vendor = ReadAsciiZ(outPtr, hdr.VendorIdOffset, (int)outBytes);
                    string product = ReadAsciiZ(outPtr, hdr.ProductIdOffset, (int)outBytes);
                    string rawSerial = ReadAsciiZ(outPtr, hdr.SerialNumberOffset, (int)outBytes);

                    diskModel = string.Join(" ", new[] { vendor, product }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
                    physicalSerial = SanitizeHardwareSerial(rawSerial);

                    busTypeDisplay = hdr.BusType switch
                    {
                        7 => hdr.RemovableMedia ? "USB card reader" : "USB",
                        11 => "SATA",
                        12 => "SD",
                        13 => "MMC",
                        17 => "NVMe",
                        10 => "SAS",
                        8 => "RAID",
                        _ => hdr.RemovableMedia ? "Removable" : "Fixed"
                    };
                    isUsbOrCardBus = hdr.BusType is 7 or 12 or 13 || hdr.RemovableMedia;
                    return !string.IsNullOrWhiteSpace(physicalSerial) || !string.IsNullOrWhiteSpace(diskModel);
                }
                finally
                {
                    Marshal.FreeHGlobal(qPtr);
                    Marshal.FreeHGlobal(outPtr);
                }
            }
            catch
            {
                return false;
            }
        }

        private static string ReadAsciiZ(IntPtr basePtr, uint offset, int maxBytes)
        {
            if (offset == 0 || offset >= (uint)maxBytes) return string.Empty;
            var sb = new StringBuilder();
            for (int i = (int)offset; i < maxBytes; i++)
            {
                byte b = Marshal.ReadByte(basePtr, i);
                if (b == 0) break;
                if (b >= 32 && b <= 126) sb.Append((char)b);
            }
            return sb.ToString().Trim();
        }

        public static string SanitizeHardwareSerial(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim().Replace(" ", string.Empty);
            if (s.Length < 4) return string.Empty;
            if (s.All(c => c == '0' || c == 'F' || c == 'f' || c == '_')) return string.Empty;
            if (string.Equals(s, "NONE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "0123456789", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            return s.ToUpperInvariant();
        }

        private void InspectDriveIdentity(DriveInfo drive, out string uniqueId, out string volumeName, out bool isVirtual)
        {
            uniqueId = "UNKNOWN";
            volumeName = "Local Disk";
            isVirtual = drive.DriveType == DriveType.Network;

            string root = drive.Name.EndsWith("\\") ? drive.Name : drive.Name + "\\";

            try
            {
                var volNameBuf = new StringBuilder(261);
                var fsNameBuf = new StringBuilder(261);
                if (GetVolumeInformation(root, volNameBuf, volNameBuf.Capacity, out uint serialNum, out _, out _, fsNameBuf, fsNameBuf.Capacity))
                {
                    uniqueId = serialNum.ToString("X8");
                    if (volNameBuf.Length > 0) volumeName = volNameBuf.ToString();
                }

                // Detect Virtual / Cloud filesystems (such as multiple Google Drive for Desktop mounts
                // which all share synthetic Serial 19831116, but expose unique \Device\Volume{GUID} targets!)
                var dosTargetBuf = new StringBuilder(512);
                if (QueryDosDevice(root.TrimEnd('\\'), dosTargetBuf, dosTargetBuf.Capacity) > 0)
                {
                    string dosTarget = dosTargetBuf.ToString();
                    if (!dosTarget.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                    {
                        isVirtual = true;

                        int braceStart = dosTarget.IndexOf('{');
                        int braceEnd = dosTarget.IndexOf('}');
                        if (braceStart >= 0 && braceEnd > braceStart)
                        {
                            string guidToken = dosTarget.Substring(braceStart + 1, braceEnd - braceStart - 1).ToUpperInvariant();
                            uniqueId = $"V-{guidToken}";
                        }
                        else
                        {
                            uniqueId = $"V-{uniqueId}-{root.TrimEnd('\\', ':').ToUpperInvariant()}";
                        }
                    }
                }
            }
            catch { }

            if (volumeName == "Local Disk" && !string.IsNullOrWhiteSpace(drive.VolumeLabel))
            {
                volumeName = drive.VolumeLabel;
            }
        }

        public List<VolumeEntity> GetActiveDrives()
        {
            var allNonOptical = DriveInfo.GetDrives().Where(d => d.DriveType != DriveType.CDRom).ToList();
            var liveDrives = allNonOptical.Where(d => d.IsReady).ToList();
            var unreadyDrives = allNonOptical.Where(d => !d.IsReady).ToList();
            var liveLetters = new HashSet<string>(liveDrives.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);

            lock (_dbLock)
            {
                bool databaseChanged = false;
                var activeEntities = new List<VolumeEntity>();

                // Surface RAW / Fake-Formatted cards in the Hardware Bay so the DIT can right-click -> Restore anytime!
                CardFakeFormatter? recoveryProbe = unreadyDrives.Count > 0 ? new CardFakeFormatter() : null;
                foreach (var rawDrive in unreadyDrives)
                {
                    try
                    {
                        bool isFakeFormatted = CardFakeFormatter.IsDriveFakeFormatted(rawDrive.Name) ||
                                               (recoveryProbe != null &&
                                                SafeEjector.CanVolumeBeEjected(rawDrive.Name, rawDrive.DriveType, false) &&
                                                recoveryProbe.HasSavedBackupForDrive(rawDrive.Name));
                        if (isFakeFormatted)
                        {
                            activeEntities.Add(new VolumeEntity
                            {
                                Serial = "FAKE-FORMATTED",
                                LastKnownLetter = rawDrive.Name,
                                HardwareName = "Fake-Formatted (Right-Click to Restore)",
                                RoleTag = "FAKE-FORMATTED",
                                TapeColorHex = "#F59E0B",
                                IsEjectable = true,
                                IsVirtualDrive = false,
                                SortOrder = int.MaxValue - 1
                            });
                        }
                    }
                    catch { }
                }

                foreach (var d in liveDrives)
                {
                    InspectDriveIdentity(d, out string liveUniqueId, out string liveVolName, out bool isVirtual);
                    bool isEjectable = SafeEjector.CanVolumeBeEjected(d.Name, d.DriveType, isVirtual);

                    string physSerial = string.Empty;
                    string diskModel = string.Empty;
                    string busDisplay = isVirtual ? "Virtual / Cloud" : "Local";
                    bool isUsbOrCardBus = false;
                    if (!isVirtual)
                    {
                        TryQueryPhysicalDiskIdentity(d.Name, out physSerial, out diskModel, out busDisplay, out isUsbOrCardBus);
                    }

                    long totalBytes = 0;
                    double totalGB = 0, freeGB = 0, usedPct = 0;
                    try
                    {
                        totalBytes = d.TotalSize;
                        totalGB = totalBytes / 1073741824.0;
                        freeGB = d.AvailableFreeSpace / 1073741824.0;
                        usedPct = totalGB > 0 ? ((totalGB - freeGB) / totalGB) * 100 : 0;
                    }
                    catch { }

                    // 1. Hardware-Serial-First Match (C9):
                    //    If the physical disk serial is known & reliable, match by it FIRST so a reformatted
                    //    camera card (whose volume serial changed!) is still recognized immediately.
                    VolumeEntity? match = null;
                    if (!string.IsNullOrWhiteSpace(physSerial))
                    {
                        var hwMatches = _savedDatabase
                            .Where(db => string.Equals(db.PhysicalDiskSerial, physSerial, StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        if (hwMatches.Count == 1 && !hwMatches[0].IsReaderSerialUnreliable)
                        {
                            // Check if this looks like a DIFFERENT card inside a shared-serial USB reader
                            // (different capacity on a removable/card-reader bus = definitively a different card!)
                            var candidate = hwMatches[0];
                            if (isUsbOrCardBus && IsDistinctCardSignature(candidate, liveUniqueId, totalBytes))
                            {
                                candidate.IsReaderSerialUnreliable = true;
                                candidate.SerialSource = DriveSerialSource.ReaderShared;
                                databaseChanged = true;
                            }
                            else
                            {
                                match = candidate;
                                if (!string.Equals(match.Serial, liveUniqueId, StringComparison.OrdinalIgnoreCase))
                                {
                                    match.Serial = liveUniqueId; // Reformatted card — update volume serial seamlessly!
                                    databaseChanged = true;
                                }
                                if (!string.Equals(match.LastKnownLetter, d.Name, StringComparison.OrdinalIgnoreCase))
                                {
                                    match.LastKnownLetter = d.Name;
                                    databaseChanged = true;
                                }
                                if (match.HardwareName != liveVolName)
                                {
                                    match.HardwareName = liveVolName;
                                    databaseChanged = true;
                                }
                            }
                        }
                    }

                    // 2. Exact (VolumeSerial + DriveLetter) match
                    if (match == null)
                    {
                        match = _savedDatabase.FirstOrDefault(db =>
                            string.Equals(db.Serial, liveUniqueId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(db.LastKnownLetter, d.Name, StringComparison.OrdinalIgnoreCase));

                        if (match != null && match.HardwareName != liveVolName)
                        {
                            match.HardwareName = liveVolName;
                            databaseChanged = true;
                        }
                    }

                    // 3. Offline VolumeSerial remap
                    if (match == null)
                    {
                        var offlineMatches = _savedDatabase
                            .Where(db =>
                                string.Equals(db.Serial, liveUniqueId, StringComparison.OrdinalIgnoreCase) &&
                                db.Serial != "UNKNOWN" &&
                                !liveLetters.Contains(db.LastKnownLetter))
                            .ToList();

                        if (offlineMatches.Count == 1)
                        {
                            match = offlineMatches[0];
                            match.LastKnownLetter = d.Name;
                            match.HardwareName = liveVolName;
                            databaseChanged = true;
                        }
                        else
                        {
                            int nextOrder = _savedDatabase.Count == 0
                                ? 0
                                : _savedDatabase.Where(x => x.SortOrder < int.MaxValue).Select(x => x.SortOrder).DefaultIfEmpty(-1).Max() + 1;

                            match = new VolumeEntity
                            {
                                Serial = liveUniqueId,
                                PhysicalDiskSerial = physSerial,
                                DiskModel = diskModel,
                                BusTypeDisplay = busDisplay,
                                SerialSource = !string.IsNullOrWhiteSpace(physSerial) ? DriveSerialSource.CardOrDrive : DriveSerialSource.VolumeOnly,
                                LastKnownLetter = d.Name,
                                HardwareName = liveVolName,
                                IsHidden = string.Equals(d.Name, "C:\\", StringComparison.OrdinalIgnoreCase),
                                SortOrder = nextOrder,
                                FirstSeen = DateTime.UtcNow
                            };
                            _savedDatabase.Add(match);
                            databaseChanged = true;
                        }
                    }

                    // Populate/update physical metadata on existing records
                    if (!string.IsNullOrWhiteSpace(physSerial) && !string.Equals(match.PhysicalDiskSerial, physSerial, StringComparison.OrdinalIgnoreCase))
                    {
                        match.PhysicalDiskSerial = physSerial;
                        if (!match.IsReaderSerialUnreliable) match.SerialSource = DriveSerialSource.CardOrDrive;
                        databaseChanged = true;
                    }
                    else if (string.IsNullOrWhiteSpace(match.PhysicalDiskSerial) && match.SerialSource == DriveSerialSource.Unknown)
                    {
                        match.SerialSource = DriveSerialSource.VolumeOnly;
                    }

                    if (!string.IsNullOrWhiteSpace(diskModel) && match.DiskModel != diskModel)
                    {
                        match.DiskModel = diskModel;
                        databaseChanged = true;
                    }
                    if (!string.IsNullOrWhiteSpace(busDisplay) && match.BusTypeDisplay != busDisplay)
                    {
                        match.BusTypeDisplay = busDisplay;
                        databaseChanged = true;
                    }

                    // Record capacity signature for shared-reader detection
                    string capSig = BuildCardSignature(liveUniqueId, totalBytes);
                    if (!string.IsNullOrEmpty(capSig) && !match.ObservedVolumeSignatures.Contains(capSig, StringComparer.OrdinalIgnoreCase))
                    {
                        match.ObservedVolumeSignatures.Add(capSig);
                        if (match.ObservedVolumeSignatures.Count > 10)
                            match.ObservedVolumeSignatures.RemoveAt(0);
                        databaseChanged = true;
                    }

                    match.IsVirtualDrive = isVirtual;
                    match.IsEjectable = isEjectable;
                    match.TotalSpaceGB = totalGB;
                    match.FreeSpaceGB = freeGB;
                    match.UsedPercentage = usedPct;

                    activeEntities.Add(match);
                }

                // Multi-slot shared reader check: if 2+ simultaneously mounted ejectable drives report
                // the EXACT same PhysicalDiskSerial, flag it as an unreliable reader serial!
                var duplicatePhysSerials = activeEntities
                    .Where(v => !v.IsVirtualDrive && v.IsEjectable && !string.IsNullOrWhiteSpace(v.PhysicalDiskSerial))
                    .GroupBy(v => v.PhysicalDiskSerial, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (duplicatePhysSerials.Count > 0)
                {
                    foreach (var v in activeEntities.Where(x => duplicatePhysSerials.Contains(x.PhysicalDiskSerial)))
                    {
                        if (!v.IsReaderSerialUnreliable)
                        {
                            v.IsReaderSerialUnreliable = true;
                            v.SerialSource = DriveSerialSource.ReaderShared;
                            databaseChanged = true;
                        }
                    }
                }

                if (databaseChanged)
                {
                    _stateManager.SaveVolumes(_savedDatabase);
                }

                return activeEntities
                    .OrderBy(v => v.SortOrder)
                    .ThenBy(v => v.LastKnownLetter, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public void SaveVolumeSortOrder(IList<VolumeEntity> orderedActiveVolumes)
        {
            if (orderedActiveVolumes == null) return;

            lock (_dbLock)
            {
                for (int i = 0; i < orderedActiveVolumes.Count; i++)
                {
                    orderedActiveVolumes[i].SortOrder = i;
                    var dbMatch = _savedDatabase.FirstOrDefault(db =>
                        string.Equals(db.Serial, orderedActiveVolumes[i].Serial, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(db.LastKnownLetter, orderedActiveVolumes[i].LastKnownLetter, StringComparison.OrdinalIgnoreCase));
                    if (dbMatch != null)
                    {
                        dbMatch.SortOrder = i;
                    }
                }
                _stateManager.SaveVolumes(_savedDatabase);
            }
        }

        public void UpdateCustomLabel(VolumeEntity volume, string? newLabel)
        {
            if (volume == null) return;

            lock (_dbLock)
            {
                string trimmed = newLabel?.Trim() ?? string.Empty;
                volume.CustomLabel = trimmed;

                var dbMatch = _savedDatabase.FirstOrDefault(db =>
                    db.Serial == volume.Serial && db.LastKnownLetter == volume.LastKnownLetter);
                if (dbMatch != null && !ReferenceEquals(dbMatch, volume))
                {
                    dbMatch.CustomLabel = trimmed;
                }

                _stateManager.SaveVolumes(_savedDatabase);
            }
        }

        public void UpdateVolumeAppearance(VolumeEntity volume, string? roleTag, string? tapeColorHex)
        {
            if (volume == null) return;

            lock (_dbLock)
            {
                if (roleTag != null) volume.RoleTag = roleTag.Trim();
                if (tapeColorHex != null) volume.TapeColorHex = tapeColorHex.Trim();

                var dbMatch = _savedDatabase.FirstOrDefault(db =>
                    db.Serial == volume.Serial && db.LastKnownLetter == volume.LastKnownLetter);
                if (dbMatch != null && !ReferenceEquals(dbMatch, volume))
                {
                    if (roleTag != null) dbMatch.RoleTag = volume.RoleTag;
                    if (tapeColorHex != null) dbMatch.TapeColorHex = volume.TapeColorHex;
                }

                _stateManager.SaveVolumes(_savedDatabase);
            }
        }

        public string GetSerialForPath(string? folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return string.Empty;

            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(folderPath));
                if (string.IsNullOrWhiteSpace(root)) return string.Empty;
                if (!root.EndsWith("\\")) root += "\\";

                // CRITICAL: Always inspect the LIVE mounted drive first!
                // Checking _savedDatabase first can return a stale serial from a different drive
                // that previously used this drive letter (e.g. F: used to be E:), causing RemapPathRoot
                // to silently remap E:\... to F:\... and sync a drive with itself!
                try
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        InspectDriveIdentity(di, out string liveId, out _, out _);
                        if (!string.IsNullOrWhiteSpace(liveId) && liveId != "UNKNOWN" && liveId != "00000000")
                            return liveId;
                    }
                }
                catch { }

                // Fallback to saved database only when the drive is currently offline/not ready
                lock (_dbLock)
                {
                    var match = _savedDatabase.FirstOrDefault(db =>
                        string.Equals(db.LastKnownLetter, root, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(db.Serial) &&
                        db.Serial != "UNKNOWN" &&
                        db.Serial != "00000000");
                    if (match != null) return match.Serial;
                }
            }
            catch { }

            return string.Empty;
        }

        public string ResolvePathBySerial(string savedPath, string? savedSerial)
        {
            var active = GetActiveDrives();
            return RemapPathRoot(savedPath, savedSerial, active);
        }

        public static string BuildCardSignature(string volumeSerial, long totalBytes)
        {
            if (string.IsNullOrWhiteSpace(volumeSerial) || totalBytes <= 0) return string.Empty;
            long sizeBucketMb = totalBytes / (1024L * 1024L);
            return $"{volumeSerial.Trim().ToUpperInvariant()}|{sizeBucketMb}";
        }

        /// <summary>
        /// Detects when a USB card reader reports its own fixed serial across physically different cards:
        /// different volume serial AND materially different capacity (> 128 MB difference, which cannot happen from formatting the same card).
        /// </summary>
        public static bool IsDistinctCardSignature(VolumeEntity existing, string newVolumeSerial, long newTotalBytes)
        {
            if (existing == null || newTotalBytes <= 0 || existing.ObservedVolumeSignatures.Count == 0)
                return false;

            long newMb = newTotalBytes / (1024L * 1024L);
            foreach (var sig in existing.ObservedVolumeSignatures)
            {
                var parts = sig.Split('|');
                if (parts.Length != 2) continue;
                if (long.TryParse(parts[1], out long prevMb) && prevMb > 0)
                {
                    bool diffVolSerial = !string.Equals(parts[0], newVolumeSerial, StringComparison.OrdinalIgnoreCase);
                    bool diffCapacity = Math.Abs(prevMb - newMb) > 128;
                    if (diffVolSerial && diffCapacity)
                        return true;
                }
            }
            return false;
        }

        public void LinkVolumeToCamera(VolumeEntity volume, string? cameraName)
        {
            if (volume == null) return;
            lock (_dbLock)
            {
                string val = cameraName?.Trim() ?? string.Empty;
                volume.LinkedCameraName = val;
                volume.HasSeenBefore = true;
                var dbMatch = FindSavedMatchLocked(volume);
                if (dbMatch != null && !ReferenceEquals(dbMatch, volume))
                {
                    dbMatch.LinkedCameraName = val;
                    dbMatch.HasSeenBefore = true;
                }
                _stateManager.SaveVolumes(_savedDatabase);
            }
        }

        public void LinkVolumeToPreset(VolumeEntity volume, string? presetId)
        {
            if (volume == null) return;
            lock (_dbLock)
            {
                string val = presetId?.Trim() ?? string.Empty;
                volume.LinkedPresetId = val;
                volume.HasSeenBefore = true;
                var dbMatch = FindSavedMatchLocked(volume);
                if (dbMatch != null && !ReferenceEquals(dbMatch, volume))
                {
                    dbMatch.LinkedPresetId = val;
                    dbMatch.HasSeenBefore = true;
                }
                _stateManager.SaveVolumes(_savedDatabase);
            }
        }

        public void MarkVolumeSeen(VolumeEntity volume)
        {
            if (volume == null) return;
            lock (_dbLock)
            {
                if (volume.HasSeenBefore) return;
                volume.HasSeenBefore = true;
                var dbMatch = FindSavedMatchLocked(volume);
                if (dbMatch != null) dbMatch.HasSeenBefore = true;
                _stateManager.SaveVolumes(_savedDatabase);
            }
        }

        public void ForgetVolumeRecognition(VolumeEntity volume)
        {
            if (volume == null) return;
            lock (_dbLock)
            {
                volume.LinkedCameraName = string.Empty;
                volume.LinkedPresetId = string.Empty;
                volume.HasSeenBefore = false;
                var dbMatch = FindSavedMatchLocked(volume);
                if (dbMatch != null && !ReferenceEquals(dbMatch, volume))
                {
                    dbMatch.LinkedCameraName = string.Empty;
                    dbMatch.LinkedPresetId = string.Empty;
                    dbMatch.HasSeenBefore = false;
                }
                _stateManager.SaveVolumes(_savedDatabase);
            }
        }

        private VolumeEntity? FindSavedMatchLocked(VolumeEntity volume)
        {
            if (!string.IsNullOrWhiteSpace(volume.PhysicalDiskSerial) && !volume.IsReaderSerialUnreliable)
            {
                var hw = _savedDatabase.FirstOrDefault(db =>
                    string.Equals(db.PhysicalDiskSerial, volume.PhysicalDiskSerial, StringComparison.OrdinalIgnoreCase));
                if (hw != null) return hw;
            }
            return _savedDatabase.FirstOrDefault(db =>
                string.Equals(db.Serial, volume.Serial, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(db.LastKnownLetter, volume.LastKnownLetter, StringComparison.OrdinalIgnoreCase));
        }

        public string GetHardwareIdForPath(string? folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return string.Empty;
            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(folderPath));
                if (string.IsNullOrWhiteSpace(root)) return string.Empty;
                if (!root.EndsWith("\\")) root += "\\";

                if (TryQueryPhysicalDiskIdentity(root, out string phys, out _, out _, out _) &&
                    !string.IsNullOrWhiteSpace(phys))
                {
                    lock (_dbLock)
                    {
                        bool unreliable = _savedDatabase.Any(db =>
                            string.Equals(db.PhysicalDiskSerial, phys, StringComparison.OrdinalIgnoreCase) &&
                            db.IsReaderSerialUnreliable);
                        if (!unreliable) return phys;
                    }
                }
            }
            catch { }

            return GetSerialForPath(folderPath);
        }

        public static string RemapPathRoot(string savedPath, string? savedSerial, IEnumerable<VolumeEntity> activeDrives)
        {
            if (string.IsNullOrWhiteSpace(savedPath) ||
                string.IsNullOrWhiteSpace(savedSerial) ||
                string.Equals(savedSerial, "UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(savedSerial, "00000000", StringComparison.OrdinalIgnoreCase))
            {
                return savedPath;
            }

            var match = activeDrives.FirstOrDefault(d =>
                !string.IsNullOrWhiteSpace(d.LastKnownLetter) &&
                ((!d.IsReaderSerialUnreliable && string.Equals(d.PhysicalDiskSerial, savedSerial, StringComparison.OrdinalIgnoreCase)) ||
                 string.Equals(d.Serial, savedSerial, StringComparison.OrdinalIgnoreCase)));

            if (match == null) return savedPath;

            try
            {
                string? oldRoot = Path.GetPathRoot(savedPath);
                if (string.IsNullOrWhiteSpace(oldRoot)) return savedPath;

                string newRoot = match.LastKnownLetter.EndsWith("\\")
                    ? match.LastKnownLetter
                    : match.LastKnownLetter + "\\";

                if (string.Equals(oldRoot.TrimEnd('\\') + "\\", newRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return savedPath;
                }

                string relativeRemainder = savedPath.Substring(oldRoot.Length).TrimStart('\\', '/');
                return string.IsNullOrEmpty(relativeRemainder)
                    ? newRoot
                    : Path.Combine(newRoot, relativeRemainder);
            }
            catch
            {
                return savedPath;
            }
        }
    }
}
