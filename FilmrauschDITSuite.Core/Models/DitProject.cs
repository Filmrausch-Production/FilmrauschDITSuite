using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public enum ProjectWatchdogSwitchPolicy
    {
        InheritGlobal,
        KeepActive,
        StopOnSwitch
    }

    public class DitProject : INotifyPropertyChanged
    {
        private string _projectId = Guid.NewGuid().ToString();
        private string _name = "Untitled Production";
        private int _shootDayNumber = 1;
        private string _lastShootDateIso = DateTime.Now.ToString("yyyy-MM-dd");
        private Dictionary<int, string> _shootDayDates = new();
        private Dictionary<int, string> _shootDayNames = new();
        private string _productionCompany = string.Empty;
        private string _client = string.Empty;
        private string _director = string.Empty;
        private string _cinematographer = string.Empty;
        private string _ditOperator = string.Empty;
        private string _customLogoPath = string.Empty;
        private string _notes = string.Empty;
        private ExcludeRuleMode _excludeMode = ExcludeRuleMode.InheritAndAdd;
        private string _customIgnores = string.Empty;
        private ProjectWatchdogSwitchPolicy _watchdogPolicy = ProjectWatchdogSwitchPolicy.InheritGlobal;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string ProjectId
        {
            get => _projectId;
            set => SetField(ref _projectId, value);
        }

        public string Name
        {
            get => _name;
            set => SetField(ref _name, value);
        }

        /// <summary>
        /// Numeric shooting day counter (1, 2, 3...). Auto-increments when a new calendar date starts.
        /// </summary>
        public int ShootDayNumber
        {
            get => _shootDayNumber;
            set
            {
                int clamped = Math.Max(1, value);
                if (SetField(ref _shootDayNumber, clamped))
                {
                    EnsureCurrentDayDateRecorded();
                    OnPropertyChanged(nameof(ShootDayDisplay));
                    OnPropertyChanged(nameof(ActiveShootDayName));
                    OnPropertyChanged(nameof(ActiveShootDayDateIso));
                    OnPropertyChanged(nameof(ActiveShootDayDateDisplay));
                    OnPropertyChanged(nameof(ShootDayWithDateDisplay));
                }
            }
        }

        /// <summary>
        /// Local calendar date (yyyy-MM-dd) when ShootDayNumber was last active/confirmed.
        /// </summary>
        public string LastShootDateIso
        {
            get => _lastShootDateIso;
            set
            {
                if (SetField(ref _lastShootDateIso, value))
                {
                    OnPropertyChanged(nameof(ActiveShootDayDateIso));
                    OnPropertyChanged(nameof(ActiveShootDayDateDisplay));
                    OnPropertyChanged(nameof(ShootDayWithDateDisplay));
                }
            }
        }

        /// <summary>
        /// Maps each shooting day number (1, 2, 3...) to its recorded calendar date (yyyy-MM-dd).
        /// </summary>
        public Dictionary<int, string> ShootDayDates
        {
            get => _shootDayDates;
            set
            {
                if (SetField(ref _shootDayDates, value ?? new Dictionary<int, string>()))
                {
                    OnPropertyChanged(nameof(ActiveShootDayDateIso));
                    OnPropertyChanged(nameof(ActiveShootDayDateDisplay));
                    OnPropertyChanged(nameof(ShootDayWithDateDisplay));
                }
            }
        }

        /// <summary>
        /// Optional custom labels per shooting day (e.g. 1 -> "Studio A", 2 -> "Night Car Rig"),
        /// pre-configurable in Project Settings before set.
        /// </summary>
        public Dictionary<int, string> ShootDayNames
        {
            get => _shootDayNames;
            set
            {
                if (SetField(ref _shootDayNames, value ?? new Dictionary<int, string>()))
                {
                    OnPropertyChanged(nameof(ActiveShootDayName));
                    OnPropertyChanged(nameof(ShootDayWithDateDisplay));
                }
            }
        }

        private Dictionary<string, string> _offloadDestinationVolumeSerials = new(StringComparer.OrdinalIgnoreCase);

        // --- PROJECT-STORED OFFLOAD BACKUP LOCATIONS, NAMING, AUTO-PROXY & CARD SAFETY ---
        public List<string> OffloadDestinationRoots { get; set; } = new();
        public Dictionary<string, string> OffloadDestinationVolumeSerials
        {
            get => _offloadDestinationVolumeSerials;
            set => _offloadDestinationVolumeSerials = value != null
                ? new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        public string OffloadFolderTemplate { get; set; } = string.Empty;
        public List<RegexRenameRule> OffloadRenameRules { get; set; } = new();
        public List<CustomAutofillField> CustomAutofillFields { get; set; } = new();
        public string OffloadVerificationMode { get; set; } = "xxHash3-64 (Next-Gen Ultra-Fast)";
        public OffloadVerificationTiming OffloadVerifyTiming { get; set; } = OffloadVerificationTiming.AtEndOfTransfer;
        public bool OffloadSkipExistingVerified { get; set; } = true;
        public bool OffloadIgnoreHiddenFiles { get; set; } = true;
        public List<string> OffloadHiddenIgnorePatterns { get; set; } = OffloadHiddenFileDefaults.CreateDefaultList();
        public bool OffloadDoubleVerifySource { get; set; } = false;
        public bool OffloadAutoEjectSource { get; set; } = false;
        public bool OffloadFakeFormatBeforeEject { get; set; } = false;
        public bool OffloadRequireTwoTargetsForFakeFormat { get; set; } = true;
        public bool OffloadAllowSubfolderFakeFormat { get; set; } = true;

        // v1.2 Hardware-ID Locked Backup Slots, Difference-Only Presets & E2E Share State
        public List<ProjectBackupSlot> BackupSlots { get; set; } = new();
        public List<ProjectOffloadPreset> DiffPresets { get; set; } = new();
        public ProjectShareState? ShareState { get; set; }

        // v2.0 Opt-In Web Production Platform Link (dit.filmrausch-production.com)
        public ProjectPlatformLinkState? PlatformLink { get; set; }

        /// <summary>
        /// Backward-compatible v1.1 -> v1.2 migration: populates BackupSlots from legacy OffloadDestinationRoots
        /// without losing any existing user project data.
        /// </summary>
        public void EnsureV12Migrated()
        {
            if (OffloadHiddenIgnorePatterns == null || OffloadHiddenIgnorePatterns.Count == 0)
            {
                OffloadHiddenIgnorePatterns = OffloadHiddenFileDefaults.CreateDefaultList();
            }

            if (BackupSlots.Count == 0 && OffloadDestinationRoots.Count > 0)
            {
                int idx = 1;
                foreach (var root in OffloadDestinationRoots.Where(r => !string.IsNullOrWhiteSpace(r)))
                {
                    string hwId = OffloadDestinationVolumeSerials.TryGetValue(root, out var s) ? s : string.Empty;
                    string relPath = ExtractRelativePathFromRoot(root);
                    string label = string.IsNullOrWhiteSpace(relPath)
                        ? $"Backup Drive {idx}"
                        : (Path.GetFileName(relPath.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : $"Backup Drive {idx}");

                    BackupSlots.Add(new ProjectBackupSlot
                    {
                        SlotIndex = idx++,
                        Label = label,
                        HardwareId = hwId,
                        RelativeFolderPath = relPath
                    });
                }
            }
        }

        public static string ExtractRelativePathFromRoot(string fullPath)
        {
            try
            {
                string? driveRoot = Path.GetPathRoot(fullPath);
                if (!string.IsNullOrWhiteSpace(driveRoot) && fullPath.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase))
                {
                    string rem = fullPath.Substring(driveRoot.Length).TrimStart('\\', '/');
                    return string.IsNullOrEmpty(rem) ? string.Empty : "\\" + rem.Replace('/', '\\');
                }
            }
            catch { }
            return fullPath;
        }

        // Project-persisted Offload Auto-Proxy & Cloud Delivery defaults
        public bool OffloadAutoGenerateProxies { get; set; } = false;
        public OffloadProxyTargetMode OffloadAutoProxyTargetMode { get; set; } = OffloadProxyTargetMode.AllBackups;
        public List<string> OffloadAutoProxySelectedRoots { get; set; } = new();
        public string OffloadAutoProxyCustomLocationRoot { get; set; } = string.Empty;
        public List<string> OffloadAutoProxyAdditionalLocations { get; set; } = new();
        public bool OffloadAutoProxyIncludeProxySubfolder { get; set; } = true;
        public ProxyCodecPreset OffloadAutoProxyCodecPreset { get; set; } = ProxyCodecPreset.H264Editorial;
        public ProxyResolutionMode OffloadAutoProxyResolution { get; set; } = ProxyResolutionMode.HD1080p;
        public int OffloadAutoProxyBitrateMbps { get; set; } = 8;
        public string OffloadAutoProxyLutPath { get; set; } = string.Empty;
        public bool OffloadAutoProxyUseGpu { get; set; } = true;
        public bool OffloadAutoProxyBurnInTimecode { get; set; } = false;
        public bool OffloadAutoProxyBurnInClipName { get; set; } = false;
        public bool OffloadAutoProxyQueueToCloud { get; set; } = false;
        public List<string> OffloadAutoProxyCloudTargetIds { get; set; } = new();

        public List<ProjectCameraMemory> CameraMemories { get; set; } = new();

        // Pending auto-increment rollover (NOT persisted to disk until confirmed by first offload/sync!)
        [JsonIgnore] public bool HasPendingShootDayRollover { get; private set; }
        [JsonIgnore] public int? PendingRolloverPreviousDay { get; private set; }
        [JsonIgnore] public string? PendingRolloverPreviousDateIso { get; private set; }

        // Production Metadata (printed on Daily PDF Reports & MHL metadata)
        public string ProductionCompany
        {
            get => _productionCompany;
            set => SetField(ref _productionCompany, value ?? string.Empty);
        }

        public string Client
        {
            get => _client;
            set => SetField(ref _client, value ?? string.Empty);
        }

        public string Director
        {
            get => _director;
            set => SetField(ref _director, value ?? string.Empty);
        }

        public string Cinematographer
        {
            get => _cinematographer;
            set => SetField(ref _cinematographer, value ?? string.Empty);
        }

        public string DitOperator
        {
            get => _ditOperator;
            set => SetField(ref _ditOperator, value ?? string.Empty);
        }

        public string CustomLogoPath
        {
            get => _customLogoPath;
            set => SetField(ref _customLogoPath, value ?? string.Empty);
        }

        public string Notes
        {
            get => _notes;
            set => SetField(ref _notes, value ?? string.Empty);
        }

        public ExcludeRuleMode ExcludeMode
        {
            get => _excludeMode;
            set => SetField(ref _excludeMode, value);
        }

        public string CustomIgnores
        {
            get => _customIgnores;
            set => SetField(ref _customIgnores, value ?? string.Empty);
        }

        public ProjectWatchdogSwitchPolicy WatchdogPolicy
        {
            get => _watchdogPolicy;
            set => SetField(ref _watchdogPolicy, value);
        }

        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastOpenedUtc { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public string ShootDayDisplay => $"Day {ShootDayNumber:D2}";

        [JsonIgnore]
        public string ActiveShootDayDateIso
        {
            get
            {
                if (_shootDayDates.TryGetValue(_shootDayNumber, out string? saved) && !string.IsNullOrWhiteSpace(saved))
                    return saved;
                return !string.IsNullOrWhiteSpace(_lastShootDateIso) ? _lastShootDateIso : DateTime.Now.ToString("yyyy-MM-dd");
            }
        }

        [JsonIgnore]
        public string ActiveShootDayDateDisplay
        {
            get
            {
                if (DateOnly.TryParseExact(ActiveShootDayDateIso, "yyyy-MM-dd", out DateOnly d))
                    return d.ToString("dd.MM.yyyy");
                return ActiveShootDayDateIso;
            }
        }

        [JsonIgnore]
        public string ActiveShootDayName =>
            _shootDayNames.TryGetValue(_shootDayNumber, out string? label) && !string.IsNullOrWhiteSpace(label)
                ? label.Trim()
                : string.Empty;

        [JsonIgnore]
        public string ShootDayWithDateDisplay => string.IsNullOrWhiteSpace(ActiveShootDayName)
            ? $"{ShootDayDisplay} ({ActiveShootDayDateDisplay})"
            : $"{ShootDayDisplay} • {ActiveShootDayName} ({ActiveShootDayDateDisplay})";

        public string FormatShootDayNamesText()
        {
            if (_shootDayNames.Count == 0) return string.Empty;
            var lines = new List<string>();
            foreach (var kv in new SortedDictionary<int, string>(_shootDayNames))
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                    lines.Add($"{kv.Key} = {kv.Value.Trim()}");
            }
            return string.Join(Environment.NewLine, lines);
        }

        public void ApplyShootDayNamesText(string? rawText)
        {
            var updated = new Dictionary<int, string>();
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                foreach (var rawLine in rawText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = rawLine.Trim();
                    int sep = line.IndexOf('=');
                    if (sep < 0) sep = line.IndexOf(':');
                    if (sep <= 0) continue;

                    string left = line[..sep].Trim();
                    string right = line[(sep + 1)..].Trim();
                    string digits = new string(left.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out int day) && day >= 1 && !string.IsNullOrWhiteSpace(right))
                    {
                        updated[day] = right;
                    }
                }
            }
            ShootDayNames = updated;
        }

        /// <summary>
        /// Builds a sorted 3-column Shooting Days schedule list combining <see cref="ShootDayNames"/>
        /// and <see cref="ShootDayDates"/> for the Project Settings table editor.
        /// </summary>
        public List<ShootDayScheduleRow> BuildShootDayScheduleRows()
        {
            var dayNumbers = new SortedSet<int>();
            foreach (var k in _shootDayNames.Keys) if (k >= 1) dayNumbers.Add(k);
            foreach (var k in _shootDayDates.Keys) if (k >= 1) dayNumbers.Add(k);

            var rows = new List<ShootDayScheduleRow>();
            foreach (int day in dayNumbers)
            {
                _shootDayNames.TryGetValue(day, out string? title);
                _shootDayDates.TryGetValue(day, out string? dateIso);
                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(dateIso)) continue;

                rows.Add(new ShootDayScheduleRow
                {
                    DayNumber = day,
                    Title = title?.Trim() ?? string.Empty,
                    DateIso = dateIso?.Trim() ?? string.Empty
                });
            }
            return rows;
        }

        /// <summary>
        /// Persists rows from the 3-column Shooting Days table back into <see cref="ShootDayNames"/>
        /// and <see cref="ShootDayDates"/> with full backward compatibility.
        /// </summary>
        public void ApplyShootDayScheduleRows(IEnumerable<ShootDayScheduleRow> rows)
        {
            var updatedNames = new Dictionary<int, string>();
            var updatedDates = new Dictionary<int, string>();

            foreach (var row in rows)
            {
                if (row == null) continue;
                int day = Math.Max(1, row.DayNumber);
                string title = row.Title?.Trim() ?? string.Empty;
                string dateRaw = row.DateIso?.Trim() ?? string.Empty;

                if (!string.IsNullOrWhiteSpace(title))
                {
                    updatedNames[day] = title;
                }

                if (!string.IsNullOrWhiteSpace(dateRaw) &&
                    DateOnly.TryParseExact(dateRaw, "yyyy-MM-dd", out DateOnly parsedDate))
                {
                    updatedDates[day] = parsedDate.ToString("yyyy-MM-dd");
                }
            }

            // Preserve current day's date if not explicitly listed in table
            if (!updatedDates.ContainsKey(_shootDayNumber) &&
                _shootDayDates.TryGetValue(_shootDayNumber, out string? existingActiveDate) &&
                !string.IsNullOrWhiteSpace(existingActiveDate))
            {
                updatedDates[_shootDayNumber] = existingActiveDate;
            }

            ShootDayNames = updatedNames;
            ShootDayDates = updatedDates;
        }

        /// <summary>
        /// Given a local file path (e.g. a proxy, report, or clip on a backup drive), returns its
        /// normalized forward-slash path relative to whichever Project Backup Drive or Custom Proxy Root
        /// contains it — ensuring a 1:1 local-to-online folder structure in Cloud Delivery.
        /// </summary>
        public string? TryGetProjectRelativePath(string? fullLocalPath, IEnumerable<string>? additionalResolvedRoots = null)
        {
            if (string.IsNullOrWhiteSpace(fullLocalPath)) return null;

            string normalizedFile;
            try { normalizedFile = System.IO.Path.GetFullPath(fullLocalPath); }
            catch { return null; }

            var candidateRoots = new List<string>();
            if (additionalResolvedRoots != null) candidateRoots.AddRange(additionalResolvedRoots);
            candidateRoots.AddRange(OffloadDestinationRoots);
            if (!string.IsNullOrWhiteSpace(OffloadAutoProxyCustomLocationRoot))
                candidateRoots.Add(OffloadAutoProxyCustomLocationRoot);
            if (OffloadAutoProxyAdditionalLocations != null)
                candidateRoots.AddRange(OffloadAutoProxyAdditionalLocations);

            // Match longest root first so nested project folders beat drive roots
            foreach (var rawRoot in candidateRoots
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => { try { return System.IO.Path.GetFullPath(r).TrimEnd('\\', '/'); } catch { return string.Empty; } })
                .Where(r => !string.IsNullOrEmpty(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(r => r.Length))
            {
                string prefix = rawRoot + System.IO.Path.DirectorySeparatorChar;
                if (normalizedFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string rel = System.IO.Path.GetRelativePath(rawRoot, normalizedFile)
                        .Replace('\\', '/')
                        .TrimStart('/');
                    if (!string.IsNullOrWhiteSpace(rel) && !rel.StartsWith("..", StringComparison.Ordinal))
                        return rel;
                }
            }

            return null;
        }

        public void ConfirmPendingShootDayRollover()
        {
            HasPendingShootDayRollover = false;
            PendingRolloverPreviousDay = null;
            PendingRolloverPreviousDateIso = null;
        }

        public bool RevertPendingShootDayRollover()
        {
            if (!HasPendingShootDayRollover || !PendingRolloverPreviousDay.HasValue)
                return false;

            int rolledDay = _shootDayNumber;
            _shootDayNumber = PendingRolloverPreviousDay.Value;
            if (!string.IsNullOrWhiteSpace(PendingRolloverPreviousDateIso))
                _lastShootDateIso = PendingRolloverPreviousDateIso!;
            _shootDayDates.Remove(rolledDay);

            HasPendingShootDayRollover = false;
            PendingRolloverPreviousDay = null;
            PendingRolloverPreviousDateIso = null;

            OnPropertyChanged(nameof(ShootDayNumber));
            OnPropertyChanged(nameof(ShootDayDisplay));
            OnPropertyChanged(nameof(ActiveShootDayName));
            OnPropertyChanged(nameof(LastShootDateIso));
            OnPropertyChanged(nameof(ActiveShootDayDateIso));
            OnPropertyChanged(nameof(ActiveShootDayDateDisplay));
            OnPropertyChanged(nameof(ShootDayWithDateDisplay));
            return true;
        }

        public void EnsureCurrentDayDateRecorded()
        {
            if (!_shootDayDates.ContainsKey(_shootDayNumber))
            {
                _shootDayDates[_shootDayNumber] = !string.IsNullOrWhiteSpace(_lastShootDateIso)
                    ? _lastShootDateIso
                    : DateTime.Now.ToString("yyyy-MM-dd");
            }
        }

        public void SetDateForShootDay(int dayNumber, string isoDate)
        {
            if (DateOnly.TryParseExact(isoDate?.Trim(), "yyyy-MM-dd", out DateOnly parsed))
            {
                string norm = parsed.ToString("yyyy-MM-dd");
                _shootDayDates[Math.Max(1, dayNumber)] = norm;
                if (dayNumber == _shootDayNumber)
                {
                    _lastShootDateIso = norm;
                }
                OnPropertyChanged(nameof(ShootDayDates));
                OnPropertyChanged(nameof(ActiveShootDayDateIso));
                OnPropertyChanged(nameof(ActiveShootDayDateDisplay));
                OnPropertyChanged(nameof(ShootDayWithDateDisplay));
            }
        }

        /// <summary>
        /// Checks whether the current local calendar date has advanced past <see cref="LastShootDateIso"/>.
        /// If so, increments <see cref="ShootDayNumber"/> by 1, records the new date in <see cref="ShootDayDates"/>,
        /// and returns true with the previous day &amp; date.
        /// </summary>
        public bool CheckAndAutoIncrementShootDay(DateOnly todayLocal, out int previousDay, out string previousDateIso)
        {
            EnsureCurrentDayDateRecorded();
            previousDay = ShootDayNumber;
            previousDateIso = LastShootDateIso;

            if (DateOnly.TryParseExact(LastShootDateIso, "yyyy-MM-dd", out DateOnly lastDate))
            {
                if (todayLocal > lastDate)
                {
                    string todayIso = todayLocal.ToString("yyyy-MM-dd");
                    _shootDayDates[previousDay] = previousDateIso;
                    _shootDayNumber = previousDay + 1;
                    _lastShootDateIso = todayIso;
                    _shootDayDates[_shootDayNumber] = todayIso;

                    HasPendingShootDayRollover = true;
                    PendingRolloverPreviousDay = previousDay;
                    PendingRolloverPreviousDateIso = previousDateIso;

                    OnPropertyChanged(nameof(ShootDayNumber));
                    OnPropertyChanged(nameof(ShootDayDisplay));
                    OnPropertyChanged(nameof(ActiveShootDayName));
                    OnPropertyChanged(nameof(LastShootDateIso));
                    OnPropertyChanged(nameof(ActiveShootDayDateIso));
                    OnPropertyChanged(nameof(ActiveShootDayDateDisplay));
                    OnPropertyChanged(nameof(ShootDayWithDateDisplay));
                    return true;
                }
            }
            else
            {
                string todayIso = todayLocal.ToString("yyyy-MM-dd");
                _lastShootDateIso = todayIso;
                _shootDayDates[_shootDayNumber] = todayIso;
            }

            return false;
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public sealed class ShootDayScheduleRow : INotifyPropertyChanged
    {
        private int _dayNumber = 1;
        private string _title = string.Empty;
        private string _dateIso = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public int DayNumber
        {
            get => _dayNumber;
            set
            {
                int clamped = Math.Max(1, value);
                if (_dayNumber == clamped) return;
                _dayNumber = clamped;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DayNumber)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DayNumberValue)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DayNumberDisplay)));
            }
        }

        [JsonIgnore]
        public decimal? DayNumberValue
        {
            get => _dayNumber;
            set
            {
                if (value.HasValue)
                    DayNumber = (int)Math.Round(value.Value);
            }
        }

        [JsonIgnore]
        public string DayNumberDisplay => _dayNumber.ToString("D2");

        public string Title
        {
            get => _title;
            set
            {
                string v = value ?? string.Empty;
                if (_title == v) return;
                _title = v;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            }
        }

        public string DateIso
        {
            get => _dateIso;
            set
            {
                string v = value ?? string.Empty;
                if (_dateIso == v) return;
                _dateIso = v;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DateIso)));
            }
        }
    }
}
