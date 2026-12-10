using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        public string ShootDayWithDateDisplay => $"{ShootDayDisplay} ({ActiveShootDayDateDisplay})";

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
                    OnPropertyChanged(nameof(ShootDayNumber));
                    OnPropertyChanged(nameof(ShootDayDisplay));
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
}
