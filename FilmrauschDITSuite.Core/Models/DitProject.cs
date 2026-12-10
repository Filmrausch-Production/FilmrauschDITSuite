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
                    OnPropertyChanged(nameof(ShootDayDisplay));
                }
            }
        }

        /// <summary>
        /// Local calendar date (yyyy-MM-dd) when ShootDayNumber was last active/confirmed.
        /// </summary>
        public string LastShootDateIso
        {
            get => _lastShootDateIso;
            set => SetField(ref _lastShootDateIso, value);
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

        /// <summary>
        /// Checks whether the current local calendar date has advanced past <see cref="LastShootDateIso"/>.
        /// If so, increments <see cref="ShootDayNumber"/> by 1 and returns true with the previous day &amp; date.
        /// </summary>
        public bool CheckAndAutoIncrementShootDay(DateOnly todayLocal, out int previousDay, out string previousDateIso)
        {
            previousDay = ShootDayNumber;
            previousDateIso = LastShootDateIso;

            if (DateOnly.TryParseExact(LastShootDateIso, "yyyy-MM-dd", out DateOnly lastDate))
            {
                if (todayLocal > lastDate)
                {
                    ShootDayNumber = previousDay + 1;
                    LastShootDateIso = todayLocal.ToString("yyyy-MM-dd");
                    return true;
                }
            }
            else
            {
                LastShootDateIso = todayLocal.ToString("yyyy-MM-dd");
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
