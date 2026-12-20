using System;
using System.Collections.Generic;

namespace FilmrauschDITSuite.Core.Models
{
    public sealed record HardwareBayGroups(
        List<VolumeEntity> ProjectVolumes,
        List<VolumeEntity> OtherVolumes,
        List<VolumeEntity> CloudVolumes,
        List<VolumeEntity> SystemVolumes);

    /// <summary>
    /// Guarantees that every physical disk (identified by physical serial / volume serial / hybrid key,
    /// never by drive letter alone) appears AT MOST ONCE across all Hardware Bay groups.
    /// </summary>
    public static class HardwareBayPartitioner
    {
        public static string GetUniqueDiskKey(VolumeEntity v)
        {
            if (v == null) return string.Empty;
            string hw = v.EffectiveHardwareId?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(hw) && !hw.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
                return "HW:" + hw.ToUpperInvariant();

            string ser = v.Serial?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(ser) && !ser.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
                return "SN:" + ser.ToUpperInvariant();

            return "HK:" + (v.HybridKey ?? v.LastKnownLetter ?? string.Empty).Trim().ToUpperInvariant();
        }

        public static HardwareBayGroups Partition(IEnumerable<VolumeEntity> volumes)
        {
            var project = new List<VolumeEntity>();
            var other = new List<VolumeEntity>();
            var cloud = new List<VolumeEntity>();
            var system = new List<VolumeEntity>();

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var v in volumes)
            {
                if (v == null || v.IsHidden) continue;

                string key = GetUniqueDiskKey(v);
                if (!seenKeys.Add(key))
                    continue; // Never list the same physical disk twice!

                if (v.IsUsedInActiveProject && !v.IsVirtualDrive && !v.IsSystemDrive)
                {
                    project.Add(v);
                }
                else if (v.IsVirtualDrive)
                {
                    cloud.Add(v);
                }
                else if (v.IsSystemDrive)
                {
                    system.Add(v);
                }
                else
                {
                    other.Add(v);
                }
            }

            return new HardwareBayGroups(project, other, cloud, system);
        }
    }
}
