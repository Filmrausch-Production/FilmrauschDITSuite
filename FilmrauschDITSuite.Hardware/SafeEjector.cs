using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FilmrauschDITSuite.Hardware
{
    public record EjectResult(bool Success, string Message);

    public class SafeEjector
    {
        private static readonly Regex DriveLetterRegex = new(@"^[A-Za-z]:\\?$", RegexOptions.Compiled);
        private static Guid GUID_DEVINTERFACE_DISK = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

        // Win32 File / IOCTL Constants
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const int FILE_SHARE_READ = 0x1;
        private const int FILE_SHARE_WRITE = 0x2;
        private const int OPEN_EXISTING = 3;

        private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        private const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x002D4804;
        private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;
        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;

        // SetupAPI & CfgMgr32 Constants
        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        private const uint CM_DRP_CAPABILITIES = 0x00000010;
        private const uint CM_DEVCAP_REMOVABLE = 0x00000004;
        private const int CR_SUCCESS = 0;

        // Storage Bus Types (STORAGE_BUS_TYPE)
        private const int BusType1394 = 4;
        private const int BusTypeUsb = 7;
        private const int BusTypeSd = 12;
        private const int BusTypeMmc = 13;

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_DEVICE_NUMBER
        {
            public int DeviceType;
            public int DeviceNumber;
            public int PartitionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_PROPERTY_QUERY
        {
            public int PropertyId;
            public int QueryType;
            public byte AdditionalParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_DEVICE_DESCRIPTOR_HEAD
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
            public int BusType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PREVENT_MEDIA_REMOVAL
        {
            [MarshalAs(UnmanagedType.U1)] public bool PreventMediaRemoval;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName, uint dwDesiredAccess, int dwShareMode,
            IntPtr lpSecurityAttributes, int dwCreationDisposition,
            int dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize,
            IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize,
            out STORAGE_DEVICE_NUMBER lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode, ref STORAGE_PROPERTY_QUERY lpInBuffer, int nInBufferSize,
            IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode, ref PREVENT_MEDIA_REMOVAL lpInBuffer, int nInBufferSize,
            IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SetupDiGetClassDevs(
            ref Guid ClassGuid, IntPtr Enumerator, IntPtr hwndParent, uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid,
            uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(
            IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData,
            IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize,
            out uint RequiredSize, ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CM_Get_DevNode_Registry_PropertyW(
            uint dnDevInst, uint ulProperty, out uint pulRegDataType,
            out uint Buffer, ref uint pulLength, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CM_Request_Device_EjectW(
            uint dnDevInst, out int pVetoType, StringBuilder pszVetoName, int ulNameLength, uint ulFlags);

        /// <summary>
        /// Inspects hardware bus &amp; PnP capabilities without requiring Administrator privileges
        /// to determine whether a volume can actually be ejected.
        /// </summary>
        public static bool CanVolumeBeEjected(string driveRoot, DriveType driveType, bool isVirtualDrive)
        {
            if (!OperatingSystem.IsWindows() || isVirtualDrive) return false;
            if (driveType == DriveType.Network || driveType == DriveType.NoRootDirectory || driveType == DriveType.Ram)
                return false;

            string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
            string normalized = driveRoot.Trim().TrimEnd('\\').ToUpperInvariant() + "\\";
            if (!string.IsNullOrEmpty(sysRoot) &&
                string.Equals(normalized, sysRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (driveType == DriveType.Removable) return true;

            string devPath = $@"\\.\{normalized.TrimEnd('\\')}";
            using SafeFileHandle handle = CreateFile(
                devPath,
                0, // Zero access queries storage descriptor without requiring Admin
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid) return false;

            if (TryGetStorageBusInfo(handle, out int busType, out bool removableMedia))
            {
                if (removableMedia ||
                    busType == BusTypeUsb ||
                    busType == BusTypeSd ||
                    busType == BusTypeMmc ||
                    busType == BusType1394)
                {
                    return true;
                }
            }

            // Check PnP Removable capability (catches hot-plug Thunderbolt PCIe NVMe enclosures)
            if (TryGetDiskNumber(handle, out int diskNumber) &&
                TryFindRemovableDevInstForDisk(diskNumber, out _))
            {
                return true;
            }

            return false;
        }

        public bool DismountVolume(string driveLetter) => EjectVolume(driveLetter).Success;

        /// <summary>
        /// Safely flushes caches and takes an external USB/Thunderbolt drive or removable card offline
        /// using Windows Configuration Manager PnP Eject (works without Administrator rights).
        /// </summary>
        public EjectResult EjectVolume(string driveLetter)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new EjectResult(false, "Volume ejection is only supported on Windows.");
            }

            if (string.IsNullOrWhiteSpace(driveLetter) || !DriveLetterRegex.IsMatch(driveLetter.Trim()))
            {
                Console.WriteLine($"[Error] Invalid drive letter format '{driveLetter}'.");
                return new EjectResult(false, $"Invalid drive format '{driveLetter}'.");
            }

            string normalizedRoot = driveLetter.Trim().TrimEnd('\\').ToUpperInvariant() + "\\";
            string? systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrEmpty(systemRoot) &&
                string.Equals(normalizedRoot, systemRoot, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("[Error] Refusing to dismount the operating system boot volume.");
                return new EjectResult(false, "Refusing to eject the operating system boot drive.");
            }

            string devicePath = $@"\\.\{normalizedRoot.TrimEnd('\\')}";
            int diskNumber = -1;
            bool removableMedia = false;

            using (SafeFileHandle queryHandle = CreateFile(
                devicePath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (queryHandle.IsInvalid)
                {
                    return new EjectResult(false, $"Could not access {normalizedRoot} (Win32 Error {Marshal.GetLastWin32Error()}).");
                }

                TryGetDiskNumber(queryHandle, out diskNumber);
                TryGetStorageBusInfo(queryHandle, out _, out removableMedia);
            }

            // Path A: For removable-slot cards (SD / CFexpress in multi-slot reader), try media-slot eject first
            if (removableMedia && TryEjectRemovableSlotMedia(devicePath, normalizedRoot))
            {
                return new EjectResult(true, $"Safely ejected card media in {normalizedRoot} — safe to remove.");
            }

            // Path B: Standard Windows PnP Safe Removal (CM_Request_Device_EjectW) — takes USB SSDs/HDDs truly offline!
            // Guard: Never eject a shared multi-slot USB card reader parent if another slot on the same reader is currently mounted!
            if (diskNumber >= 0 &&
                TryFindRemovableDevInstForDisk(diskNumber, out uint removableDevInst) &&
                !DoesParentDevInstOwnOtherMountedDisk(removableDevInst, diskNumber, normalizedRoot))
            {
                var vetoName = new StringBuilder(512);
                int cr = CM_Request_Device_EjectW(removableDevInst, out int vetoType, vetoName, vetoName.Capacity, 0);

                if (cr == CR_SUCCESS && vetoType == 0)
                {
                    return new EjectResult(true, $"Safely removed {normalizedRoot} — volume is offline and safe to unplug.");
                }

                string blocker = vetoName.Length > 0 ? $" ({vetoName})" : string.Empty;
                return new EjectResult(
                    false,
                    $"Windows could not eject {normalizedRoot} because files or folders on it are still open in another program{blocker}.");
            }

            return new EjectResult(false, $"{normalizedRoot} is an internal or virtual volume that cannot be hardware-ejected.");
        }

        private static bool TryEjectRemovableSlotMedia(string devicePath, string normalizedRoot)
        {
            using SafeFileHandle handle = CreateFile(
                devicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

            if (handle.IsInvalid) return false;

            if (!DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                return false;

            if (!DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                return false;

            var allowRemoval = new PREVENT_MEDIA_REMOVAL { PreventMediaRemoval = false };
            DeviceIoControl(handle, IOCTL_STORAGE_MEDIA_REMOVAL, ref allowRemoval, Marshal.SizeOf<PREVENT_MEDIA_REMOVAL>(), IntPtr.Zero, 0, out _, IntPtr.Zero);
            bool ejected = DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            handle.Dispose();

            if (!ejected) return false;
            for (int i = 0; i < 8; i++)
            {
                if (!new DriveInfo(normalizedRoot).IsReady) return true;
                System.Threading.Thread.Sleep(50);
            }
            return true;
        }

        private static bool DoesParentDevInstOwnOtherMountedDisk(uint targetRemovableDevInst, int targetDiskNumber, string targetRoot)
        {
            try
            {
                foreach (var drv in DriveInfo.GetDrives())
                {
                    if (string.Equals(drv.Name, targetRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!drv.IsReady) continue;
                    char otherLetter = char.ToUpperInvariant(drv.Name[0]);
                    using var otherHandle = CreateFile($@"\\.\{otherLetter}:", 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (otherHandle.IsInvalid) continue;
                    if (TryGetDiskNumber(otherHandle, out int otherDisk) &&
                        otherDisk >= 0 &&
                        otherDisk != targetDiskNumber &&
                        TryFindRemovableDevInstForDisk(otherDisk, out uint otherParent) &&
                        otherParent == targetRemovableDevInst)
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TryGetDiskNumber(SafeFileHandle handle, out int diskNumber)
        {
            diskNumber = -1;
            if (DeviceIoControl(handle, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0,
                out STORAGE_DEVICE_NUMBER sdn, Marshal.SizeOf<STORAGE_DEVICE_NUMBER>(), out _, IntPtr.Zero))
            {
                diskNumber = sdn.DeviceNumber;
                return true;
            }
            return false;
        }

        private static bool TryGetStorageBusInfo(SafeFileHandle handle, out int busType, out bool removableMedia)
        {
            busType = 0;
            removableMedia = false;
            var query = new STORAGE_PROPERTY_QUERY { PropertyId = 0, QueryType = 0 };
            IntPtr buffer = Marshal.AllocHGlobal(512);
            try
            {
                if (DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, ref query, Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
                    buffer, 512, out _, IntPtr.Zero))
                {
                    var desc = Marshal.PtrToStructure<STORAGE_DEVICE_DESCRIPTOR_HEAD>(buffer);
                    busType = desc.BusType;
                    removableMedia = desc.RemovableMedia;
                    return true;
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool TryFindRemovableDevInstForDisk(int targetDiskNumber, out uint removableDevInst)
        {
            removableDevInst = 0;
            IntPtr hDevInfo = SetupDiGetClassDevs(ref GUID_DEVINTERFACE_DISK, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
                return false;

            try
            {
                uint index = 0;
                var interfaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };

                while (SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref GUID_DEVINTERFACE_DISK, index, ref interfaceData))
                {
                    index++;
                    var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref interfaceData, IntPtr.Zero, 0, out uint requiredSize, ref devInfoData);
                    if (requiredSize == 0) continue;

                    IntPtr detailBuffer = Marshal.AllocHGlobal((int)requiredSize);
                    try
                    {
                        // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W is 8 on 64-bit Windows, 6 on 32-bit Windows
                        Marshal.WriteInt32(detailBuffer, IntPtr.Size == 8 ? 8 : 6);

                        if (SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref interfaceData, detailBuffer, requiredSize, out _, ref devInfoData))
                        {
                            string diskPath = Marshal.PtrToStringUni(IntPtr.Add(detailBuffer, 4)) ?? string.Empty;
                            using SafeFileHandle diskHandle = CreateFile(
                                diskPath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

                            if (!diskHandle.IsInvalid &&
                                TryGetDiskNumber(diskHandle, out int diskNum) &&
                                diskNum == targetDiskNumber)
                            {
                                // Walk up PnP tree (Disk -> USB Bridge / Thunderbolt Port) to find the Removable DevNode
                                uint current = devInfoData.DevInst;
                                for (int depth = 0; depth < 6; depth++)
                                {
                                    uint len = sizeof(uint);
                                    if (CM_Get_DevNode_Registry_PropertyW(current, CM_DRP_CAPABILITIES, out _, out uint caps, ref len, 0) == CR_SUCCESS &&
                                        (caps & CM_DEVCAP_REMOVABLE) != 0)
                                    {
                                        removableDevInst = current;
                                        return true;
                                    }

                                    if (CM_Get_Parent(out uint parent, current, 0) != CR_SUCCESS || parent == 0)
                                        break;

                                    current = parent;
                                }

                                return false;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailBuffer);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(hDevInfo);
            }

            return false;
        }
    }
}
