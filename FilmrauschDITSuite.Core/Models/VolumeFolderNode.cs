using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

namespace FilmrauschDITSuite.Core.Models
{
    /// <summary>
    /// Lazy-loaded directory node for the Expandable Hardware Bay Drive &amp; Subfolder Browser.
    /// Never holds open directory handles so Safe Eject always works cleanly.
    /// </summary>
    public sealed class VolumeFolderNode : INotifyPropertyChanged
    {
        private static readonly HashSet<string> SkippedSystemDirs = new(StringComparer.OrdinalIgnoreCase)
        {
            "$RECYCLE.BIN",
            "System Volume Information",
            "Recovery",
            "Config.Msi",
            "MSOCache",
            "PerfLogs",
            "WindowsApps",
            ".Spotlight-V100",
            ".Trashes",
            ".fseventsd"
        };

        private bool _isExpanded;
        private bool _hasLoadedChildren;

        public string Name { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public ObservableCollection<VolumeFolderNode> Children { get; } = new();

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ExpandGlyph));
            }
        }

        public bool HasLoadedChildren
        {
            get => _hasLoadedChildren;
            set
            {
                if (_hasLoadedChildren == value) return;
                _hasLoadedChildren = value;
                OnPropertyChanged();
            }
        }

        public string ExpandGlyph => _isExpanded ? "▾" : "▸";

        public static List<VolumeFolderNode> EnumerateChildFolders(string directoryPath)
        {
            var result = new List<VolumeFolderNode>();
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return result;

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(directoryPath))
                {
                    try
                    {
                        var info = new DirectoryInfo(dir);
                        if (SkippedSystemDirs.Contains(info.Name)) continue;
                        if (info.Name.StartsWith(".filmrausch", StringComparison.OrdinalIgnoreCase)) continue;
                        if ((info.Attributes & (FileAttributes.System | FileAttributes.Hidden)) == (FileAttributes.System | FileAttributes.Hidden))
                            continue;

                        result.Add(new VolumeFolderNode
                        {
                            Name = info.Name,
                            FullPath = info.FullName
                        });
                    }
                    catch { }
                }
            }
            catch { }

            return result.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
