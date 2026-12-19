using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Hardware
{
    public class VolumeManager
    {
        public event Action? DrivesChanged;

        private Thread? _listenerThread;
        private WndProcDelegate? _wndProcDelegate;

        private readonly StateManager _stateManager;
        private readonly object _dbLock = new();
        private List<VolumeEntity> _savedDatabase;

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

        private void StartDeviceListener()
        {
            _listenerThread = new Thread(() =>
            {
                _wndProcDelegate = WndProc;
                var wndClass = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                    lpszClassName = "FilmrauschVolumeWatcherClass",
                    hInstance = GetModuleHandle(null)
                };

                RegisterClassEx(ref wndClass);

                IntPtr hwnd = CreateWindowEx(
                    0,
                    "FilmrauschVolumeWatcherClass",
                    "VolumeWatcher",
                    0,
                    0, 0, 0, 0,
                    new IntPtr(-3), // HWND_MESSAGE (message-only window)
                    IntPtr.Zero,
                    wndClass.hInstance,
                    IntPtr.Zero);
                if (hwnd == IntPtr.Zero) return;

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

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == 0x0219)
                {
                    long eventType = wParam.ToInt64();
                    if (eventType == 0x8000 || eventType == 0x8004)
                    {
                        var handler = DrivesChanged;
                        if (handler != null)
                            ThreadPool.QueueUserWorkItem(_ => { try { handler.Invoke(); } catch { } });
                    }
                }
            }
            catch { }
            return DefWindowProc(hWnd, msg, wParam, lParam);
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

                    double totalGB = 0, freeGB = 0, usedPct = 0;
                    try
                    {
                        totalGB = d.TotalSize / 1073741824.0;
                        freeGB = d.AvailableFreeSpace / 1073741824.0;
                        usedPct = totalGB > 0 ? ((totalGB - freeGB) / totalGB) * 100 : 0;
                    }
                    catch { }

                    // 1. Exact (UniqueId + DriveLetter) match
                    var match = _savedDatabase.FirstOrDefault(db =>
                        string.Equals(db.Serial, liveUniqueId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(db.LastKnownLetter, d.Name, StringComparison.OrdinalIgnoreCase));

                    if (match != null)
                    {
                        if (match.HardwareName != liveVolName)
                        {
                            match.HardwareName = liveVolName;
                            databaseChanged = true;
                        }
                    }
                    else
                    {
                        // 2. Remap Heuristics: ONLY match entries whose LastKnownLetter is currently OFFLINE!
                        // Never overwrite another drive that is simultaneously mounted!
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

                    match.IsVirtualDrive = isVirtual;
                    match.IsEjectable = isEjectable;
                    match.TotalSpaceGB = totalGB;
                    match.FreeSpaceGB = freeGB;
                    match.UsedPercentage = usedPct;

                    activeEntities.Add(match);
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
                string.Equals(d.Serial, savedSerial, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(d.LastKnownLetter));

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
