using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FilmrauschDITSuite.IO.Media
{
    /// <summary>
    /// Attaches spawned child tools (ffmpeg, ffprobe, rclone) to a Windows Job Object configured with
    /// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so orphaned child processes never survive an unexpected exit or crash.
    /// </summary>
    public static class ChildProcessJobTracker
    {
        private static readonly IntPtr JobHandle = CreateKillOnCloseJob();

        public static void Attach(Process? process)
        {
            if (process == null || !OperatingSystem.IsWindows() || JobHandle == IntPtr.Zero)
                return;

            try
            {
                if (!process.HasExited)
                {
                    AssignProcessToJobObject(JobHandle, process.Handle);
                }
            }
            catch
            {
                // Non-fatal if OS/sandbox already placed the process in a non-nested job on older Windows builds
            }
        }

        private static IntPtr CreateKillOnCloseJob()
        {
            if (!OperatingSystem.IsWindows()) return IntPtr.Zero;

            try
            {
                IntPtr hJob = CreateJobObject(IntPtr.Zero, null);
                if (hJob == IntPtr.Zero) return IntPtr.Zero;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    }
                };

                int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ref info, (uint)size))
                {
                    CloseHandle(hJob);
                    return IntPtr.Zero;
                }

                return hJob;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob,
            int infoType,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
