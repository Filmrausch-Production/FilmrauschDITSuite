using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.Offload;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- PHASE 3: BOARD 25 COMPACT RENAME RULES EDITOR & CUSTOM AUTOFILL ---

        [ObservableProperty] private string _renamePreviewTryName = string.Empty;
        [ObservableProperty] private int _renamePreviewMatchedCount;
        [ObservableProperty] private int _renamePreviewCollisionCount;
        [ObservableProperty] private int _renamePreviewUnchangedCount;
        [ObservableProperty] private string _renamePreviewErrorText = string.Empty;
        [ObservableProperty] private string _renamePartialMatchHint = string.Empty;
        [ObservableProperty] private bool _renamePreviewHideUnchanged;
        [ObservableProperty] private bool _renamePreviewCollisionsOnly;
        [ObservableProperty] private bool _renamePreviewShowAll;
        [ObservableProperty] private int _renamePreviewTotalCount;
        [ObservableProperty] private string _newAutofillFieldKey = string.Empty;

        public bool HasRenamePreviewError => !string.IsNullOrWhiteSpace(RenamePreviewErrorText);
        public bool HasRenamePartialMatchHint => !string.IsNullOrWhiteSpace(RenamePartialMatchHint);
        public bool HasRenamePreviewCollisions => RenamePreviewCollisionCount > 0;
        public bool ShowRenamePreviewExpandAllButton => !RenamePreviewShowAll && RenamePreviewTotalCount > 50;
        public string RenamePreviewExpandAllLabel => $"Show all {RenamePreviewTotalCount}";

        public ObservableCollection<CustomAutofillField> ActiveAskEveryTimeAutofillFields { get; } = new();
        public bool HasActiveAskEveryTimeAutofillFields => ActiveAskEveryTimeAutofillFields.Count > 0;

        public ObservableCollection<RenamePreviewItem> CompactRenamePreviewRows { get; } = new();
        public ObservableCollection<CustomAutofillField> EditCustomAutofillFields { get; } = new();

        public string[] RenamePlaceholderChips { get; } =
        {
            "{project}", "{project:2}", "{camera}", "{roll}", "{nnn1}",
            "{day}", "{date:YYMMDD}", "{clip}", "{ext}", "{operator}", "{scene}"
        };

        partial void OnRenamePreviewTryNameChanged(string value) => RefreshCompactRenameLivePreview();
        partial void OnRenamePreviewHideUnchangedChanged(bool value) => RefreshCompactRenameLivePreview();
        partial void OnRenamePreviewCollisionsOnlyChanged(bool value) => RefreshCompactRenameLivePreview();
        partial void OnRenamePreviewShowAllChanged(bool value)
        {
            OnPropertyChanged(nameof(ShowRenamePreviewExpandAllButton));
            RefreshCompactRenameLivePreview();
        }
        partial void OnRenamePreviewTotalCountChanged(int value)
        {
            OnPropertyChanged(nameof(ShowRenamePreviewExpandAllButton));
            OnPropertyChanged(nameof(RenamePreviewExpandAllLabel));
        }

        partial void OnRenamePreviewErrorTextChanged(string value) => OnPropertyChanged(nameof(HasRenamePreviewError));
        partial void OnRenamePartialMatchHintChanged(string value) => OnPropertyChanged(nameof(HasRenamePartialMatchHint));
        partial void OnRenamePreviewCollisionCountChanged(int value) => OnPropertyChanged(nameof(HasRenamePreviewCollisions));

        [RelayCommand]
        private void ExpandAllRenamePreviewRows() => RenamePreviewShowAll = true;

        [RelayCommand]
        private void CycleRenameRuleAppliesTo(RegexRenameRule? rule)
        {
            if (rule == null) return;
            rule.CycleAppliesTo();
            RefreshCompactRenameLivePreview();
        }

        [RelayCommand]
        private void MoveRenameRuleUp(RegexRenameRule? rule)
        {
            if (rule == null) return;
            int idx = OffloadRenameRules.IndexOf(rule);
            if (idx > 0)
            {
                OffloadRenameRules.Move(idx, idx - 1);
                RefreshCompactRenameLivePreview();
            }
        }

        [RelayCommand]
        private void MoveRenameRuleDown(RegexRenameRule? rule)
        {
            if (rule == null) return;
            int idx = OffloadRenameRules.IndexOf(rule);
            if (idx >= 0 && idx < OffloadRenameRules.Count - 1)
            {
                OffloadRenameRules.Move(idx, idx + 1);
                RefreshCompactRenameLivePreview();
            }
        }

        [RelayCommand]
        private void InsertRenamePlaceholder(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return;
            if (OffloadRenameRules.Count == 0)
            {
                OffloadRenameRules.Add(new RegexRenameRule { Pattern = "^.*$", Replacement = token });
            }
            else
            {
                var target = OffloadRenameRules[^1];
                target.Replacement = (target.Replacement ?? string.Empty) + token;
            }
            RefreshCompactRenameLivePreview();
        }

        [RelayCommand]
        private void AddCustomAutofillField()
        {
            string rawKey = (NewAutofillFieldKey ?? string.Empty).Trim().Trim('{', '}').Replace(" ", "_").ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                rawKey = $"field{EditCustomAutofillFields.Count + 1}";
            }
            if (EditCustomAutofillFields.Any(f => f.Key.Equals(rawKey, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            EditCustomAutofillFields.Add(new CustomAutofillField
            {
                Key = rawKey,
                Label = char.ToUpperInvariant(rawKey[0]) + rawKey.Substring(1),
                Mode = CustomAutofillMode.AskEveryTime,
                Value = string.Empty
            });
            NewAutofillFieldKey = string.Empty;
            RefreshCompactRenameLivePreview();
        }

        [RelayCommand]
        private async System.Threading.Tasks.Task RemoveCustomAutofillFieldAsync(CustomAutofillField? field)
        {
            if (field == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Remove custom field {field.TokenDisplay}?",
                $"Remove custom autofill field {field.TokenDisplay} from this project?",
                "Remove");
            if (!ok) return;
            EditCustomAutofillFields.Remove(field);
            RefreshCompactRenameLivePreview();
        }

        [RelayCommand]
        private void CycleCustomAutofillMode(CustomAutofillField? field)
        {
            field?.CycleMode();
            RefreshCompactRenameLivePreview();
        }

        [RelayCommand]
        public void RefreshCompactRenameLivePreview()
        {
            var sampleNames = new List<string>();
            if (!string.IsNullOrWhiteSpace(RenamePreviewTryName))
            {
                sampleNames.Add(RenamePreviewTryName.Trim());
            }

            if (OffloadSelectableFiles.Count > 0)
            {
                foreach (var f in OffloadSelectableFiles.Where(x => x.IsSelected).Take(6))
                {
                    if (!sampleNames.Contains(f.RelativePath, StringComparer.OrdinalIgnoreCase))
                        sampleNames.Add(f.RelativePath);
                }
            }
            else
            {
                sampleNames.Add("A_BM4KFR027_07240455_C001.braw");
                sampleNames.Add("A_BM4KFR027_07240455_C002.braw");
                sampleNames.Add("A_BM4KFR027_07240455_C003.braw");
            }

            var customVals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in EditCustomAutofillFields)
            {
                if (!string.IsNullOrWhiteSpace(f.Key))
                {
                    customVals[f.Key] = string.IsNullOrWhiteSpace(f.Value) ? $"<{f.Key}>" : f.Value;
                }
            }

            var tokenCtx = new OffloadRequest
            {
                ProjectName = string.IsNullOrWhiteSpace(EditProjectName) ? (ActiveProject?.Name ?? "FeldbergFilm") : EditProjectName,
                ShootDayNumber = ActiveProject?.ShootDayNumber ?? 1,
                ShootDayName = ActiveProject?.ActiveShootDayName ?? "Day01",
                ShootDateIso = ActiveProject?.ActiveShootDayDateIso ?? DateTime.Now.ToString("yyyy-MM-dd"),
                CameraLabel = string.IsNullOrWhiteSpace(OffloadCameraLabel) ? "A_BM4KFR" : OffloadCameraLabel,
                RollLabel = string.IsNullOrWhiteSpace(OffloadRollLabel) ? "027" : OffloadRollLabel,
                OperatorName = string.IsNullOrWhiteSpace(OperatorName) ? "DIT" : OperatorName,
                SourceHardwareSerial = "SN-DEMO01",
                CustomAutofillValues = customVals
            };

            int previewLimit = RenamePreviewShowAll ? 5000 : 50;
            var result = RegexRenameEngine.ValidateAndPreview(sampleNames, OffloadRenameRules.ToList(), previewLimit, null, tokenCtx);

            var filtered = result.Previews.AsEnumerable();
            if (RenamePreviewHideUnchanged) filtered = filtered.Where(p => p.IsChanged);

            CompactRenamePreviewRows.Clear();
            foreach (var item in filtered) CompactRenamePreviewRows.Add(item);

            RenamePreviewTotalCount = sampleNames.Count;
            RenamePreviewMatchedCount = result.Previews.Count(p => p.IsChanged);
            RenamePreviewUnchangedCount = result.Previews.Count(p => !p.IsChanged);
            RenamePreviewCollisionCount = !result.IsValid && result.ErrorMessage.Contains("collision", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            RenamePreviewErrorText = result.IsValid ? string.Empty : result.ErrorMessage;

            // Section 3: Non-blocking hint when a regex pattern only matches part of the name (leaving the tail intact)
            bool hasPartialPattern = OffloadRenameRules.Any(r =>
                r.IsEnabled && r.UseRegex && !string.IsNullOrWhiteSpace(r.Pattern) &&
                r.Pattern.StartsWith("^") && !r.Pattern.EndsWith("$") && !r.Pattern.Contains(".*") && !r.Pattern.Contains(".+"));
            RenamePartialMatchHint = hasPartialPattern && RenamePreviewMatchedCount > 0
                ? "Pattern matches only part of the name; the rest is kept. Add .* or $ to replace the whole name."
                : string.Empty;

            // Update "Used in: ..." references for Custom Autofill fields (Section 4)
            UpdateCustomAutofillUsageLabels();
        }

        private void OnAskEveryTimeAutofillPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(CustomAutofillField.Value))
            {
                NotifyOffloadAskEveryTimeAutofillChanged();
            }
        }

        private void UpdateCustomAutofillUsageLabels()
        {
            foreach (var old in ActiveAskEveryTimeAutofillFields)
                old.PropertyChanged -= OnAskEveryTimeAutofillPropertyChanged;
            ActiveAskEveryTimeAutofillFields.Clear();

            foreach (var f in EditCustomAutofillFields)
            {
                var places = new List<string>();
                string tok = f.TokenDisplay;
                if (!string.IsNullOrWhiteSpace(OffloadFolderTemplate) &&
                    OffloadFolderTemplate.Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    places.Add("folder template");
                }
                for (int i = 0; i < OffloadRenameRules.Count; i++)
                {
                    var r = OffloadRenameRules[i];
                    if ((r.Pattern?.Contains(tok, StringComparison.OrdinalIgnoreCase) == true) ||
                        (r.Replacement?.Contains(tok, StringComparison.OrdinalIgnoreCase) == true))
                    {
                        places.Add($"Rule {i + 1}");
                    }
                }
                f.UsedInDisplay = places.Count > 0 ? $"Used in: {string.Join(", ", places)}" : "Not used yet";
                if (f.Mode == CustomAutofillMode.AskEveryTime)
                {
                    f.PropertyChanged += OnAskEveryTimeAutofillPropertyChanged;
                    ActiveAskEveryTimeAutofillFields.Add(f);
                }
            }
            OnPropertyChanged(nameof(HasActiveAskEveryTimeAutofillFields));
        }

        public void SyncCustomAutofillFieldsFromProject(DitProject? project)
        {
            EditCustomAutofillFields.Clear();
            if (project?.CustomAutofillFields != null && project.CustomAutofillFields.Count > 0)
            {
                foreach (var f in project.CustomAutofillFields)
                {
                    EditCustomAutofillFields.Add(new CustomAutofillField
                    {
                        Key = f.Key,
                        Label = f.Label,
                        Mode = f.Mode,
                        Value = f.Value
                    });
                }
            }
            else
            {
                // Starter Board 25 fields so users immediately see how Custom Autofill works
                EditCustomAutofillFields.Add(new CustomAutofillField { Key = "scene", Label = "Scene", Mode = CustomAutofillMode.AskEveryTime, Value = "12B" });
                EditCustomAutofillFields.Add(new CustomAutofillField { Key = "location", Label = "Location", Mode = CustomAutofillMode.RememberLast, Value = "Lake" });
            }
            RefreshCompactRenameLivePreview();
        }
    }
}
