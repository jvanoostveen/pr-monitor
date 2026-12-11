using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using PrMonitor.Models;
using PrMonitor.Services;
using PrMonitor.Settings;
using NotificationMode = PrMonitor.Models.NotificationMode;

namespace PrMonitor.ViewModels;

/// <summary>
/// ViewModel for the Settings window.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private const string AutoStartRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "PrBot";

    private readonly AppSettings _settings;
    private readonly Func<string, Task<AnalyzerCheckResult>>? _checkFlakinessAiProvider;
    private readonly Func<Task<AnalyzerCheckResult>>? _checkEventSubscriptions;

    /// <param name="checkFlakinessAiProvider">Checks whether the given flakiness AI provider is usable.
    /// When null (tests), no provider checks run.</param>
    /// <param name="checkEventSubscriptions">Checks whether GitHub event subscriptions work for this
    /// account. When null (tests), no check runs.</param>
    public SettingsViewModel(AppSettings settings,
        Func<string, Task<AnalyzerCheckResult>>? checkFlakinessAiProvider = null,
        Func<Task<AnalyzerCheckResult>>? checkEventSubscriptions = null)
    {
        _settings = settings;
        _checkFlakinessAiProvider = checkFlakinessAiProvider;
        _checkEventSubscriptions = checkEventSubscriptions;
        _organizationsText = string.Join(Environment.NewLine, settings.Organizations);
        _pollingIntervalSeconds = settings.PollingIntervalSeconds;
        _useEventSubscriptions = settings.UseEventSubscriptions;
        _autoStartWithWindows = settings.AutoStartWithWindows;
        _compactMode = settings.CompactMode;
        _showChangelogAfterUpdate = settings.ShowChangelogAfterUpdate;
        _verboseLogging = settings.VerboseLogging;
        _alwaysOnTop = settings.AlwaysOnTop;
        _notifyCiFailed = settings.NotifyCiFailed;
        _notifyCiPassed = settings.NotifyCiPassed;
        _notifyCiError = settings.NotifyCiError;
        _notifyReviewRequested = settings.NotifyReviewRequested;
        _notifyPrMergedOrClosed = settings.NotifyPrMergedOrClosed;
        _notifyFlakinessRerun = settings.NotifyFlakinessRerun;
        _notifyFlakinessRealFailure = settings.NotifyFlakinessRealFailure;
        _notifyStartupSummary = settings.NotifyStartupSummary;
        _notifyMentioned = settings.NotifyMentioned;
        _notificationMode = settings.NotificationMode;
        _showTeamReviewSection = settings.ShowTeamReviewSection;
        _teamReviewCountsForTrayIcon = settings.TeamReviewCountsForTrayIcon;
        _teamReviewCountsForStatistics = settings.TeamReviewCountsForStatistics;
        _teamReviewCountsAsReviewer = settings.TeamReviewCountsAsReviewer;
        _showStackRelations = settings.ShowStackRelations;
        _stackBlockedCountsForTrayIcon = settings.StackBlockedCountsForTrayIcon;
        _flakinessAnalysisEnabled = settings.FlakinessAnalysisEnabled;
        _flakinessAutoMergeOnly = settings.FlakinessAutoMergeOnly;
        _flakinessMaxReruns = Math.Clamp(settings.FlakinessMaxReruns, 1, 10);
        _flakinessCustomHints = settings.FlakinessCustomHints;
        _flakinessAiProvider = settings.FlakinessAiProvider == AppSettings.FlakinessAiProviderClaude
            ? AppSettings.FlakinessAiProviderClaude
            : AppSettings.FlakinessAiProviderGitHubModels;
        _autoMergeMergeMethod = settings.AutoMergeMergeMethod switch
        {
            "squash" => "squash",
            "rebase" => "rebase",
            _        => "merge",
        };
        foreach (var rule in settings.FlakinessRules)
            FlakinessRules.Add(new FlakinessRuleViewModel(rule));

        foreach (var rule in settings.LabelRules)
            LabelRules.Add(new LabelRuleViewModel(rule));

        foreach (var key in settings.ManuallyHiddenPrKeys
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            HiddenPrs.Add(new HiddenPrEntryViewModel(key));
        }

        foreach (var login in settings.HiddenStatReviewRequesters
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase))
        {
            var name = settings.OrgMembersCache
                .FirstOrDefault(m => m.Login.Equals(login, StringComparison.OrdinalIgnoreCase))?.Name;
            HiddenReviewers.Add(new HiddenReviewerEntryViewModel(login,
                string.IsNullOrWhiteSpace(name) ? null : name));
        }
    }

    // ── Bindable properties ─────────────────────────────────────────

    private string _organizationsText;
    /// <summary>
    /// One org per line.
    /// </summary>
    public string OrganizationsText
    {
        get => _organizationsText;
        set => SetField(ref _organizationsText, value);
    }

    private int _pollingIntervalSeconds;
    public int PollingIntervalSeconds
    {
        get => _pollingIntervalSeconds;
        set => SetField(ref _pollingIntervalSeconds, Math.Max(30, value)); // minimum 30s
    }

    private bool _useEventSubscriptions;
    /// <summary>Instant updates via GitHub event subscriptions; turning it on runs the availability check.</summary>
    public bool UseEventSubscriptions
    {
        get => _useEventSubscriptions;
        set
        {
            if (value == _useEventSubscriptions) return;
            SetField(ref _useEventSubscriptions, value);
            if (value)
            {
                _ = CheckEventSubscriptionsAsync();
            }
            else
            {
                EventSubscriptionsState = ProviderCheckState.None;
                EventSubscriptionsMessage = "";
            }
        }
    }

    private ProviderCheckState _eventSubscriptionsState;
    public ProviderCheckState EventSubscriptionsState
    {
        get => _eventSubscriptionsState;
        private set => SetField(ref _eventSubscriptionsState, value);
    }

    private string _eventSubscriptionsMessage = "";
    public string EventSubscriptionsMessage
    {
        get => _eventSubscriptionsMessage;
        private set => SetField(ref _eventSubscriptionsMessage, value);
    }

    private int _eventSubscriptionsCheckVersion;

    /// <summary>
    /// Checks whether event subscriptions work for this account and shows the outcome. A check that
    /// finishes after a newer one was started, or after the setting was turned off, is discarded.
    /// </summary>
    public async Task CheckEventSubscriptionsAsync()
    {
        if (_checkEventSubscriptions is null) return;

        var version = ++_eventSubscriptionsCheckVersion;
        EventSubscriptionsState = ProviderCheckState.Checking;
        EventSubscriptionsMessage = "Checking…";

        var result = await _checkEventSubscriptions();
        if (version != _eventSubscriptionsCheckVersion || !_useEventSubscriptions) return;

        EventSubscriptionsState = result.IsReady ? ProviderCheckState.Ready : ProviderCheckState.Failed;
        EventSubscriptionsMessage = result.Message;
    }

    private bool _autoStartWithWindows;
    public bool AutoStartWithWindows
    {
        get => _autoStartWithWindows;
        set => SetField(ref _autoStartWithWindows, value);
    }

    // Like every other setting here, these are buffered and only written to AppSettings by
    // Save(), so Cancel discards them. (They used to write through, which left a cancelled
    // value live in memory, e.g. AlwaysOnTop for the tray click, and on disk at the next save.)

    private bool _compactMode;
    public bool CompactMode
    {
        get => _compactMode;
        set => SetField(ref _compactMode, value);
    }

    private bool _showChangelogAfterUpdate;
    public bool ShowChangelogAfterUpdate
    {
        get => _showChangelogAfterUpdate;
        set => SetField(ref _showChangelogAfterUpdate, value);
    }

    private bool _verboseLogging;
    public bool VerboseLogging
    {
        get => _verboseLogging;
        set => SetField(ref _verboseLogging, value);
    }

    private bool _alwaysOnTop;
    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set => SetField(ref _alwaysOnTop, value);
    }

    /// <summary>
    /// Takes over <see cref="AlwaysOnTop"/> from the settings, so an open Settings window
    /// reflects a change made elsewhere (the pin icon in the main window header saves directly).
    /// </summary>
    public void NotifyAlwaysOnTopChanged()
    {
        _alwaysOnTop = _settings.AlwaysOnTop;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AlwaysOnTop)));
    }

    // ── Notification toggles ─────────────────────────────────────────

    private bool _notifyCiFailed;
    public bool NotifyCiFailed
    {
        get => _notifyCiFailed;
        set => SetField(ref _notifyCiFailed, value);
    }

    private bool _notifyCiPassed;
    public bool NotifyCiPassed
    {
        get => _notifyCiPassed;
        set => SetField(ref _notifyCiPassed, value);
    }

    private bool _notifyCiError;
    public bool NotifyCiError
    {
        get => _notifyCiError;
        set => SetField(ref _notifyCiError, value);
    }

    private bool _notifyReviewRequested;
    public bool NotifyReviewRequested
    {
        get => _notifyReviewRequested;
        set => SetField(ref _notifyReviewRequested, value);
    }

    private bool _notifyPrMergedOrClosed;
    public bool NotifyPrMergedOrClosed
    {
        get => _notifyPrMergedOrClosed;
        set => SetField(ref _notifyPrMergedOrClosed, value);
    }

    private bool _notifyFlakinessRerun;
    public bool NotifyFlakinessRerun
    {
        get => _notifyFlakinessRerun;
        set => SetField(ref _notifyFlakinessRerun, value);
    }

    private bool _notifyFlakinessRealFailure;
    public bool NotifyFlakinessRealFailure
    {
        get => _notifyFlakinessRealFailure;
        set => SetField(ref _notifyFlakinessRealFailure, value);
    }

    private bool _notifyStartupSummary;
    public bool NotifyStartupSummary
    {
        get => _notifyStartupSummary;
        set => SetField(ref _notifyStartupSummary, value);
    }

    private bool _notifyMentioned;
    public bool NotifyMentioned
    {
        get => _notifyMentioned;
        set => SetField(ref _notifyMentioned, value);
    }

    // ── Notification mode ────────────────────────────────────────────────

    private NotificationMode _notificationMode;

    public bool NotificationModeAlways
    {
        get => _notificationMode == NotificationMode.Always;
        set { if (value) { _notificationMode = NotificationMode.Always; OnModeChanged(); } }
    }

    public bool NotificationModeWhenWindowClosed
    {
        get => _notificationMode == NotificationMode.WhenWindowClosed;
        set { if (value) { _notificationMode = NotificationMode.WhenWindowClosed; OnModeChanged(); } }
    }

    public bool NotificationModeNever
    {
        get => _notificationMode == NotificationMode.Never;
        set { if (value) { _notificationMode = NotificationMode.Never; OnModeChanged(); } }
    }

    /// <summary>False when Never is selected — disables the per-type checkboxes.</summary>
    public bool IndividualTogglesEnabled => _notificationMode != NotificationMode.Never;

    private void OnModeChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NotificationModeAlways)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NotificationModeWhenWindowClosed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NotificationModeNever)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IndividualTogglesEnabled)));
    }

    private bool _showTeamReviewSection;
    public bool ShowTeamReviewSection
    {
        get => _showTeamReviewSection;
        set
        {
            if (_showTeamReviewSection == value) return;
            SetField(ref _showTeamReviewSection, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HideTeamReviewRequests)));
        }
    }

    /// <summary>
    /// Inverse of <see cref="ShowTeamReviewSection"/> for the settings checkbox. The option is
    /// phrased as "hide" (unchecked by default) because turning the section off drops team-only
    /// PRs entirely instead of folding them into another section.
    /// </summary>
    public bool HideTeamReviewRequests
    {
        get => !_showTeamReviewSection;
        set => ShowTeamReviewSection = !value;
    }

    private bool _teamReviewCountsForTrayIcon;
    public bool TeamReviewCountsForTrayIcon
    {
        get => _teamReviewCountsForTrayIcon;
        set => SetField(ref _teamReviewCountsForTrayIcon, value);
    }

    private bool _teamReviewCountsForStatistics;
    public bool TeamReviewCountsForStatistics
    {
        get => _teamReviewCountsForStatistics;
        set => SetField(ref _teamReviewCountsForStatistics, value);
    }

    private bool _teamReviewCountsAsReviewer;
    public bool TeamReviewCountsAsReviewer
    {
        get => _teamReviewCountsAsReviewer;
        set => SetField(ref _teamReviewCountsAsReviewer, value);
    }

    private bool _showStackRelations;
    public bool ShowStackRelations
    {
        get => _showStackRelations;
        set => SetField(ref _showStackRelations, value);
    }

    private bool _stackBlockedCountsForTrayIcon;
    public bool StackBlockedCountsForTrayIcon
    {
        get => _stackBlockedCountsForTrayIcon;
        set => SetField(ref _stackBlockedCountsForTrayIcon, value);
    }

    // ── Flakiness analysis ───────────────────────────────────────────────

    private bool _flakinessAnalysisEnabled;
    public bool FlakinessAnalysisEnabled
    {
        get => _flakinessAnalysisEnabled;
        set
        {
            if (value == _flakinessAnalysisEnabled) return;
            SetField(ref _flakinessAnalysisEnabled, value);
            if (value) _ = CheckFlakinessAiProviderAsync();
        }
    }

    private bool _flakinessAutoMergeOnly;
    public bool FlakinessAutoMergeOnly
    {
        get => _flakinessAutoMergeOnly;
        set => SetField(ref _flakinessAutoMergeOnly, value);
    }

    private int _flakinessMaxReruns;
    public int FlakinessMaxReruns
    {
        get => _flakinessMaxReruns;
        set => SetField(ref _flakinessMaxReruns, Math.Clamp(value, 1, 10));
    }

    private string _flakinessCustomHints = "";
    public string FlakinessCustomHints
    {
        get => _flakinessCustomHints;
        set => SetField(ref _flakinessCustomHints, value is null ? "" : value.Length <= 500 ? value : value[..500]);
    }

    private string _flakinessAiProvider;
    /// <summary>The selected AI provider; changing it re-runs the provider check.</summary>
    public string FlakinessAiProvider
    {
        get => _flakinessAiProvider;
        set
        {
            if (value == _flakinessAiProvider) return;
            SetField(ref _flakinessAiProvider, value);
            _ = CheckFlakinessAiProviderAsync();
        }
    }

    public enum ProviderCheckState { None, Checking, Ready, Failed }

    private ProviderCheckState _flakinessAiProviderState;
    public ProviderCheckState FlakinessAiProviderState
    {
        get => _flakinessAiProviderState;
        private set => SetField(ref _flakinessAiProviderState, value);
    }

    private string _flakinessAiProviderMessage = "";
    public string FlakinessAiProviderMessage
    {
        get => _flakinessAiProviderMessage;
        private set => SetField(ref _flakinessAiProviderMessage, value);
    }

    private int _flakinessAiProviderCheckVersion;

    /// <summary>
    /// Checks the selected provider and shows the outcome. A check that finishes after a newer one
    /// was started (the provider changed in between) is discarded.
    /// </summary>
    public async Task CheckFlakinessAiProviderAsync()
    {
        if (_checkFlakinessAiProvider is null) return;

        var version = ++_flakinessAiProviderCheckVersion;
        FlakinessAiProviderState = ProviderCheckState.Checking;
        FlakinessAiProviderMessage = "Checking…";

        var result = await _checkFlakinessAiProvider(_flakinessAiProvider);
        if (version != _flakinessAiProviderCheckVersion) return;

        FlakinessAiProviderState = result.IsReady ? ProviderCheckState.Ready : ProviderCheckState.Failed;
        FlakinessAiProviderMessage = result.Message;
    }

    public ObservableCollection<FlakinessRuleViewModel> FlakinessRules { get; } = [];
    public ObservableCollection<HiddenPrEntryViewModel> HiddenPrs { get; } = [];
    public ObservableCollection<HiddenReviewerEntryViewModel> HiddenReviewers { get; } = [];

    /// <summary>GitHub label → chip rules, edited on the Labels tab.</summary>
    public ObservableCollection<LabelRuleViewModel> LabelRules { get; } = [];

    public void AddLabelRule() => LabelRules.Add(new LabelRuleViewModel(new LabelRule()));

    public void RemoveLabelRule(LabelRuleViewModel rule) => LabelRules.Remove(rule);

    public void RemoveHiddenReviewer(string login)
    {
        var vm = HiddenReviewers.FirstOrDefault(
            h => h.Login.Equals(login, StringComparison.OrdinalIgnoreCase));
        if (vm is not null)
            HiddenReviewers.Remove(vm);
    }

    public void RemoveHiddenPr(string key)
    {
        var vm = HiddenPrs.FirstOrDefault(h => h.Key.Equals(key, StringComparison.Ordinal));
        if (vm is null)
            return;

        HiddenPrs.Remove(vm);
    }

    // ── Auto-merge merge method ────────────────────────────────────────────

    private string _autoMergeMergeMethod;

    public bool AutoMergeMethodMerge
    {
        get => _autoMergeMergeMethod == "merge";
        set { if (value) { _autoMergeMergeMethod = "merge"; OnAutoMergeMethodChanged(); } }
    }

    public bool AutoMergeMethodSquash
    {
        get => _autoMergeMergeMethod == "squash";
        set { if (value) { _autoMergeMergeMethod = "squash"; OnAutoMergeMethodChanged(); } }
    }

    public bool AutoMergeMethodRebase
    {
        get => _autoMergeMergeMethod == "rebase";
        set { if (value) { _autoMergeMergeMethod = "rebase"; OnAutoMergeMethodChanged(); } }
    }

    private void OnAutoMergeMethodChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoMergeMethodMerge)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoMergeMethodSquash)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoMergeMethodRebase)));
    }

    public void DeleteRule(string id)
    {
        var vm = FlakinessRules.FirstOrDefault(r => r.Id == id);
        if (vm is null) return;
        FlakinessRules.Remove(vm);
    }

    // ── Save ────────────────────────────────────────────────────────

    public void Save()
    {
        _settings.Organizations = _organizationsText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(o => o.Trim())
            .Where(o => o.Length > 0)
            .Distinct()
            .ToList();

        _settings.PollingIntervalSeconds = _pollingIntervalSeconds;
        _settings.UseEventSubscriptions = _useEventSubscriptions;
        _settings.AutoStartWithWindows = _autoStartWithWindows;
        _settings.CompactMode = _compactMode;
        _settings.ShowChangelogAfterUpdate = _showChangelogAfterUpdate;
        _settings.VerboseLogging = _verboseLogging;
        _settings.AlwaysOnTop = _alwaysOnTop;
        _settings.NotifyCiFailed = _notifyCiFailed;
        _settings.NotifyCiPassed = _notifyCiPassed;
        _settings.NotifyCiError = _notifyCiError;
        _settings.NotifyReviewRequested = _notifyReviewRequested;
        _settings.NotifyPrMergedOrClosed = _notifyPrMergedOrClosed;
        _settings.NotifyFlakinessRerun = _notifyFlakinessRerun;
        _settings.NotifyFlakinessRealFailure = _notifyFlakinessRealFailure;
        _settings.NotifyStartupSummary = _notifyStartupSummary;
        _settings.NotifyMentioned = _notifyMentioned;
        _settings.NotificationMode = _notificationMode;
        _settings.ShowTeamReviewSection = _showTeamReviewSection;
        _settings.TeamReviewCountsForTrayIcon = _teamReviewCountsForTrayIcon;
        _settings.TeamReviewCountsForStatistics = _teamReviewCountsForStatistics;
        _settings.TeamReviewCountsAsReviewer = _teamReviewCountsAsReviewer;
        _settings.ShowStackRelations = _showStackRelations;
        _settings.StackBlockedCountsForTrayIcon = _stackBlockedCountsForTrayIcon;
        _settings.FlakinessAnalysisEnabled = _flakinessAnalysisEnabled;
        _settings.FlakinessAutoMergeOnly = _flakinessAutoMergeOnly;
        _settings.FlakinessMaxReruns = _flakinessMaxReruns;
        _settings.FlakinessCustomHints = _flakinessCustomHints;
        _settings.FlakinessAiProvider = _flakinessAiProvider;
        _settings.AutoMergeMergeMethod = _autoMergeMergeMethod;

        var snoozedKeys = _settings.SnoozedPrs.Keys.ToHashSet(StringComparer.Ordinal);
        var manuallyHiddenKeys = HiddenPrs.Select(h => h.Key).ToHashSet(StringComparer.Ordinal);

        _settings.ManuallyHiddenPrKeys = manuallyHiddenKeys;

        _settings.HiddenPrKeys = snoozedKeys
            .Concat(manuallyHiddenKeys)
            .ToHashSet(StringComparer.Ordinal);
        _settings.FlakinessRules = FlakinessRules.Select(vm => new FlakinessRule
        {
            Id = vm.Id,
            Pattern = vm.Pattern,
            Description = vm.Description,
            IsEnabled = vm.IsEnabled,
            CreatedAt = vm.CreatedAt,
            MatchCount = vm.MatchCount,
        }).ToList();
        _settings.HiddenStatReviewRequesters = HiddenReviewers.Select(h => h.Login).ToList();
        _settings.LabelRules = LabelRules
            .Select(vm => vm.ToRule())
            .Where(r => r.Label.Length > 0)
            .ToList();
        _settings.Save();

        ApplyAutoStart(_autoStartWithWindows);
        if (System.Windows.Application.Current is not null)
            App.ApplyCompactMode(_settings.CompactMode);
    }

    // ── Auto-start registry ─────────────────────────────────────────

    public static void ApplyAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegistryKey, writable: true);
            if (key is null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (exePath is not null)
                    key.SetValue(AutoStartValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Silently fail if we can't write the registry
        }
    }

    // ── INotifyPropertyChanged ──────────────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    // ── Flakiness rule view model ──────────────────────────────────────────────

    public sealed class FlakinessRuleViewModel : INotifyPropertyChanged
    {
        public string Id { get; }
        public string Pattern { get; }
        public string Description { get; }
        public DateTimeOffset CreatedAt { get; }

        private bool _isEnabled;
        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled == value) return;
                _isEnabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
            }
        }

        public int MatchCount { get; }

        public FlakinessRuleViewModel(FlakinessRule rule)
        {
            Id = rule.Id;
            Pattern = rule.Pattern;
            Description = rule.Description;
            CreatedAt = rule.CreatedAt;
            _isEnabled = rule.IsEnabled;
            MatchCount = rule.MatchCount;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    // ── Label rule view model ──────────────────────────────────────────────

    public sealed class LabelRuleViewModel : INotifyPropertyChanged
    {
        public LabelRuleViewModel(LabelRule rule)
        {
            _label = rule.Label ?? "";
            _text = rule.Text ?? "";
            _color = rule.Color ?? "";
            _priority = rule.Priority;
        }

        private string _label;
        public string Label { get => _label; set => Set(ref _label, value ?? ""); }

        private string _text;
        public string Text { get => _text; set => Set(ref _text, value ?? ""); }

        private string _color;
        public string Color
        {
            get => _color;
            set
            {
                if (!Set(ref _color, value ?? "")) return;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewBrush)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDefaultColor)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColorDisplayText)));
            }
        }

        /// <summary>True when no valid colour is set, so the chip follows the CI status colour.</summary>
        public bool IsDefaultColor => !LabelRule.IsValidColor(Color.Trim());

        /// <summary>Text on the colour button: "CI status" for the default, otherwise the hex value.</summary>
        public string ColorDisplayText => IsDefaultColor ? "CI status" : Color.Trim().ToUpperInvariant();

        private bool _isColorPickerOpen;
        /// <summary>Whether the colour popup is open; bound to both its toggle button and the popup.</summary>
        public bool IsColorPickerOpen { get => _isColorPickerOpen; set => Set(ref _isColorPickerOpen, value); }

        /// <summary>Palette offered in the colour popup; chosen to stay readable on the dark rows.</summary>
        public IReadOnlyList<string> PresetColors => Presets;

        private static readonly IReadOnlyList<string> Presets =
        [
            "#58A6FF", "#39C5CF", "#3FB950", "#D29922", "#F0883E",
            "#F85149", "#DB61A2", "#A371F7", "#8B949E", "#E6EDF3",
        ];

        private LabelPriority _priority;
        public LabelPriority Priority { get => _priority; set => Set(ref _priority, value); }

        /// <summary>Choices for the Priority dropdown.</summary>
        public IReadOnlyList<LabelPriority> PriorityOptions => AllPriorities;

        private static readonly IReadOnlyList<LabelPriority> AllPriorities =
            [LabelPriority.None, LabelPriority.High, LabelPriority.Low];

        /// <summary>Swatch next to the colour box: the entered colour, or transparent when the chip follows CI.</summary>
        public System.Windows.Media.Brush PreviewBrush => LabelRule.IsValidColor(Color.Trim())
            ? new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Color.Trim()))
            : System.Windows.Media.Brushes.Transparent;

        /// <summary>Trimmed copy; an invalid colour is cleared so the chip follows the CI colour.</summary>
        public LabelRule ToRule()
        {
            var color = Color.Trim();
            return new LabelRule
            {
                Label = Label.Trim(),
                Text = Text.Trim(),
                Color = LabelRule.IsValidColor(color) ? color.ToUpperInvariant() : "",
                Priority = Priority,
            };
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            return true;
        }
    }

    public sealed class HiddenPrEntryViewModel
    {
        public HiddenPrEntryViewModel(string key)
        {
            Key = key;

            var normalizedKey = key.Trim();
            var hashIndex = normalizedKey.LastIndexOf('#');

            if (hashIndex > 0
                && hashIndex < normalizedKey.Length - 1
                && int.TryParse(normalizedKey[(hashIndex + 1)..], out var number))
            {
                var repo = normalizedKey[..hashIndex];
                DisplayName = $"{repo} PR #{number}";
                PullRequestUrl = $"https://github.com/{repo}/pull/{number}";
            }
            else
            {
                DisplayName = normalizedKey;
                PullRequestUrl = null;
            }
        }

        public string Key { get; }
        public string DisplayName { get; }
        public string? PullRequestUrl { get; }
        public bool CanOpen => !string.IsNullOrWhiteSpace(PullRequestUrl);
    }

    public sealed class HiddenReviewerEntryViewModel
    {
        public HiddenReviewerEntryViewModel(string login, string? displayName)
        {
            Login = login;
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? login : displayName;
        }

        public string Login { get; }
        public string DisplayName { get; }
    }
}
