using System.IO;
using PrMonitor.Models;
using PrMonitor.Services;
using PrMonitor.Settings;
using PrMonitor.ViewModels;
using Xunit;

namespace PrMonitor.Tests.ViewModels;

public class SettingsViewModelTests
{
    // ── PollingIntervalSeconds minimum clamp ──────────────────────────

    [Fact]
    public void PollingIntervalSeconds_BelowMinimum_ClampedTo30()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.PollingIntervalSeconds = 5;

        Assert.Equal(30, vm.PollingIntervalSeconds);
    }

    [Fact]
    public void PollingIntervalSeconds_ExactMinimum_AllowedThrough()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.PollingIntervalSeconds = 30;

        Assert.Equal(30, vm.PollingIntervalSeconds);
    }

    [Fact]
    public void PollingIntervalSeconds_AboveMinimum_Accepted()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.PollingIntervalSeconds = 300;

        Assert.Equal(300, vm.PollingIntervalSeconds);
    }

    // ── FlakinessMaxReruns clamp ──────────────────────────────────────

    [Fact]
    public void FlakinessMaxReruns_Zero_ClampedToOne()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.FlakinessMaxReruns = 0;

        Assert.Equal(1, vm.FlakinessMaxReruns);
    }

    [Fact]
    public void FlakinessMaxReruns_ElevenClampsToTen()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.FlakinessMaxReruns = 11;

        Assert.Equal(10, vm.FlakinessMaxReruns);
    }

    [Fact]
    public void FlakinessMaxReruns_ValidValue_AcceptedAsIs()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.FlakinessMaxReruns = 5;

        Assert.Equal(5, vm.FlakinessMaxReruns);
    }

    // ── FlakinessCustomHints 500-char truncation ──────────────────────

    [Fact]
    public void FlakinessCustomHints_Under500Chars_AcceptedAsIs()
    {
        var vm = new SettingsViewModel(MakeSettings());
        var value = new string('a', 300);
        vm.FlakinessCustomHints = value;

        Assert.Equal(value, vm.FlakinessCustomHints);
    }

    [Fact]
    public void FlakinessCustomHints_Over500Chars_TruncatedTo500()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.FlakinessCustomHints = new string('x', 600);

        Assert.Equal(500, vm.FlakinessCustomHints.Length);
    }

    [Fact]
    public void FlakinessCustomHints_Null_BecomesEmptyString()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.FlakinessCustomHints = null!;

        Assert.Equal("", vm.FlakinessCustomHints);
    }

    // ── Flakiness AI provider check ───────────────────────────────────

    [Fact]
    public async Task CheckFlakinessAiProvider_ProviderChangedDuringCheck_ShowsOnlyTheNewestResult()
    {
        var pending = new Dictionary<string, TaskCompletionSource<AnalyzerCheckResult>>
        {
            [AppSettings.FlakinessAiProviderGitHubModels] = new(),
            [AppSettings.FlakinessAiProviderClaude] = new(),
        };
        var vm = new SettingsViewModel(MakeSettings(), provider => pending[provider].Task);

        var gitHubModelsCheck = vm.CheckFlakinessAiProviderAsync();
        vm.FlakinessAiProvider = AppSettings.FlakinessAiProviderClaude;
        pending[AppSettings.FlakinessAiProviderClaude].SetResult(new(true, "Claude ready"));
        pending[AppSettings.FlakinessAiProviderGitHubModels].SetResult(new(false, "GitHub Models failed"));
        await gitHubModelsCheck;

        Assert.Equal(SettingsViewModel.ProviderCheckState.Ready, vm.FlakinessAiProviderState);
        Assert.Equal("Claude ready", vm.FlakinessAiProviderMessage);
    }

    // ── Event subscriptions check ─────────────────────────────────────

    [Fact]
    public async Task CheckEventSubscriptions_CheckedAgainDuringCheck_ShowsOnlyTheNewestResult()
    {
        var pending = new Queue<TaskCompletionSource<AnalyzerCheckResult>>([new(), new()]);
        var first = pending.Peek();
        var vm = new SettingsViewModel(MakeSettings(), checkEventSubscriptions: () => pending.Dequeue().Task);

        vm.UseEventSubscriptions = true;
        var second = pending.Peek();
        var secondCheck = vm.CheckEventSubscriptionsAsync();
        second.SetResult(new(true, "enabled"));
        first.SetResult(new(false, "not enabled"));
        await secondCheck;

        Assert.Equal(SettingsViewModel.ProviderCheckState.Ready, vm.EventSubscriptionsState);
        Assert.Equal("enabled", vm.EventSubscriptionsMessage);
    }

    [Fact]
    public async Task CheckEventSubscriptions_TurnedOffDuringCheck_ClearsStatusAndDiscardsResult()
    {
        var pending = new TaskCompletionSource<AnalyzerCheckResult>();
        var vm = new SettingsViewModel(MakeSettings(), checkEventSubscriptions: () => pending.Task);
        vm.UseEventSubscriptions = true;
        var check = vm.CheckEventSubscriptionsAsync();

        vm.UseEventSubscriptions = false;
        pending.SetResult(new(false, "not enabled"));
        await check;

        Assert.Equal(SettingsViewModel.ProviderCheckState.None, vm.EventSubscriptionsState);
        Assert.Equal("", vm.EventSubscriptionsMessage);
    }

    // ── Notification mode radio logic ─────────────────────────────────

    [Fact]
    public void NotificationModeAlways_WhenSet_OtherModesAreFalse()
    {
        var settings = MakeSettings(mode: NotificationMode.Never);
        var vm = new SettingsViewModel(settings);

        vm.NotificationModeAlways = true;

        Assert.True(vm.NotificationModeAlways);
        Assert.False(vm.NotificationModeWhenWindowClosed);
        Assert.False(vm.NotificationModeNever);
    }

    [Fact]
    public void NotificationModeWhenWindowClosed_WhenSet_OtherModesAreFalse()
    {
        var vm = new SettingsViewModel(MakeSettings(mode: NotificationMode.Always));

        vm.NotificationModeWhenWindowClosed = true;

        Assert.False(vm.NotificationModeAlways);
        Assert.True(vm.NotificationModeWhenWindowClosed);
        Assert.False(vm.NotificationModeNever);
    }

    [Fact]
    public void NotificationModeNever_WhenSet_IndividualTogglesDisabled()
    {
        var vm = new SettingsViewModel(MakeSettings());
        vm.NotificationModeNever = true;

        Assert.False(vm.IndividualTogglesEnabled);
    }

    [Fact]
    public void NotificationModeAlways_IndividualTogglesEnabled()
    {
        var vm = new SettingsViewModel(MakeSettings(mode: NotificationMode.Always));
        Assert.True(vm.IndividualTogglesEnabled);
    }

    [Fact]
    public void NotificationModeWhenWindowClosed_IndividualTogglesEnabled()
    {
        var vm = new SettingsViewModel(MakeSettings(mode: NotificationMode.WhenWindowClosed));
        Assert.True(vm.IndividualTogglesEnabled);
    }

    [Fact]
    public void NotificationModeNever_InitializedFromSettings_ReflectsCorrectly()
    {
        var vm = new SettingsViewModel(MakeSettings(mode: NotificationMode.Never));

        Assert.False(vm.NotificationModeAlways);
        Assert.False(vm.NotificationModeWhenWindowClosed);
        Assert.True(vm.NotificationModeNever);
    }

    // ── AlwaysOnTop passthrough ───────────────────────────────────────

    [Fact]
    public void AlwaysOnTop_DefaultsToTrue()
    {
        var vm = new SettingsViewModel(MakeSettings());

        Assert.True(vm.AlwaysOnTop);
    }

    /// <summary>The window-level toggles: flip it in the view model, read it back from the settings.</summary>
    public static TheoryData<Action<SettingsViewModel>, Func<AppSettings, bool>> WindowToggles => new()
    {
        { vm => vm.CompactMode = !vm.CompactMode, s => s.CompactMode },
        { vm => vm.ShowChangelogAfterUpdate = !vm.ShowChangelogAfterUpdate, s => s.ShowChangelogAfterUpdate },
        { vm => vm.VerboseLogging = !vm.VerboseLogging, s => s.VerboseLogging },
        { vm => vm.AlwaysOnTop = !vm.AlwaysOnTop, s => s.AlwaysOnTop },
        { vm => vm.UseEventSubscriptions = !vm.UseEventSubscriptions, s => s.UseEventSubscriptions },
    };

    [Theory]
    [MemberData(nameof(WindowToggles))]
    public void WindowToggle_ChangedButNotSaved_LeavesSettingsUnchanged(
        Action<SettingsViewModel> toggle, Func<AppSettings, bool> read)
    {
        // Cancel just closes the window: nothing may have reached the shared settings yet.
        var settings = MakeSettings();
        var original = read(settings);
        var vm = new SettingsViewModel(settings);

        toggle(vm);

        Assert.Equal(original, read(settings));
    }

    [Theory]
    [MemberData(nameof(WindowToggles))]
    public void WindowToggle_Saved_PersistsToSettings(
        Action<SettingsViewModel> toggle, Func<AppSettings, bool> read)
    {
        var path = TempPath();
        using var _ = AppSettings.UseSettingsPathOverride(path);
        var settings = MakeSettings();
        var original = read(settings);
        var vm = new SettingsViewModel(settings);

        toggle(vm);
        vm.Save();

        Assert.NotEqual(original, read(settings));
        Assert.NotEqual(original, read(AppSettings.LoadFrom(path)));

        File.Delete(path);
        File.Delete(path + ".bak");
    }

    [Fact]
    public void NotifyAlwaysOnTopChanged_TakesOverChangeMadeElsewhere()
    {
        var settings = MakeSettings();
        var vm = new SettingsViewModel(settings);

        settings.AlwaysOnTop = false; // the pin icon in the main window header
        vm.NotifyAlwaysOnTopChanged();

        Assert.False(vm.AlwaysOnTop);
    }

    [Fact]
    public void AlwaysOnTop_Set_RaisesPropertyChanged()
    {
        var vm = new SettingsViewModel(MakeSettings());
        var raised = false;
        vm.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(SettingsViewModel.AlwaysOnTop);

        vm.AlwaysOnTop = false;

        Assert.True(raised);
    }

    [Fact]
    public void NotifyAlwaysOnTopChanged_RaisesPropertyChanged()
    {
        var vm = new SettingsViewModel(MakeSettings());
        var raised = false;
        vm.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(SettingsViewModel.AlwaysOnTop);

        vm.NotifyAlwaysOnTopChanged();

        Assert.True(raised);
    }

    // ── DeleteRule ────────────────────────────────────────────────────

    [Fact]
    public void DeleteRule_ExistingId_RemovesRule()
    {
        var settings = MakeSettings();
        settings.FlakinessRules.Add(new FlakinessRule { Id = "rule-1", Pattern = "timeout", Description = "Timeout" });
        var vm = new SettingsViewModel(settings);

        vm.DeleteRule("rule-1");

        Assert.Empty(vm.FlakinessRules);
    }

    [Fact]
    public void DeleteRule_UnknownId_IsNoOp()
    {
        var settings = MakeSettings();
        settings.FlakinessRules.Add(new FlakinessRule { Id = "rule-1", Pattern = "timeout", Description = "Timeout" });
        var vm = new SettingsViewModel(settings);

        vm.DeleteRule("nonexistent");

        Assert.Single(vm.FlakinessRules);
    }

    [Fact]
    public void DeleteRule_OnlyRemovesMatchingRule()
    {
        var settings = MakeSettings();
        settings.FlakinessRules.Add(new FlakinessRule { Id = "rule-1", Pattern = "timeout", Description = "Timeout" });
        settings.FlakinessRules.Add(new FlakinessRule { Id = "rule-2", Pattern = "flaky",   Description = "Flaky"   });
        var vm = new SettingsViewModel(settings);

        vm.DeleteRule("rule-1");

        Assert.Single(vm.FlakinessRules);
        Assert.Equal("rule-2", vm.FlakinessRules[0].Id);
    }

    // ── Initialization from settings ─────────────────────────────────

    [Fact]
    public void Constructor_MultipleOrgs_JoinsWithNewlines()
    {
        var settings = MakeSettings();
        settings.Organizations = ["org1", "org2", "org3"];
        var vm = new SettingsViewModel(settings);

        var lines = vm.OrganizationsText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["org1", "org2", "org3"], lines);
    }

    [Fact]
    public void Constructor_FlakinessRules_LoadedIntoObservableCollection()
    {
        var settings = MakeSettings();
        settings.FlakinessRules.Add(new FlakinessRule { Id = "r1", Pattern = "timeout", Description = "Timeout" });
        settings.FlakinessRules.Add(new FlakinessRule { Id = "r2", Pattern = "flaky",   Description = "Flaky"   });
        var vm = new SettingsViewModel(settings);

        Assert.Equal(2, vm.FlakinessRules.Count);
        Assert.Equal("r1", vm.FlakinessRules[0].Id);
        Assert.Equal("r2", vm.FlakinessRules[1].Id);
    }

    [Fact]
    public void Constructor_HiddenPrs_UsesExplicitManualHiddenList()
    {
        var settings = MakeSettings();
        settings.HiddenPrKeys = ["org/repo#1", "org/repo#2"];
        settings.ManuallyHiddenPrKeys = ["org/repo#1"];
        settings.SnoozedPrs["org/repo#2"] = DateTimeOffset.MaxValue;

        var vm = new SettingsViewModel(settings);

        Assert.Single(vm.HiddenPrs);
        Assert.Equal("org/repo#1", vm.HiddenPrs[0].Key);
    }

    [Fact]
    public void Constructor_HiddenPrs_ParsesDisplayNameAndUrl()
    {
        var settings = MakeSettings();
        settings.HiddenPrKeys = ["owner/repository#123"];
        settings.ManuallyHiddenPrKeys = ["owner/repository#123"];

        var vm = new SettingsViewModel(settings);

        Assert.Single(vm.HiddenPrs);
        Assert.Equal("owner/repository PR #123", vm.HiddenPrs[0].DisplayName);
        Assert.Equal("https://github.com/owner/repository/pull/123", vm.HiddenPrs[0].PullRequestUrl);
        Assert.True(vm.HiddenPrs[0].CanOpen);
    }

    [Fact]
    public void Constructor_HiddenPrs_InvalidKey_FallsBackToRawDisplayName()
    {
        var settings = MakeSettings();
        settings.HiddenPrKeys = ["invalid-key"];
        settings.ManuallyHiddenPrKeys = ["invalid-key"];

        var vm = new SettingsViewModel(settings);

        Assert.Single(vm.HiddenPrs);
        Assert.Equal("invalid-key", vm.HiddenPrs[0].DisplayName);
        Assert.Null(vm.HiddenPrs[0].PullRequestUrl);
        Assert.False(vm.HiddenPrs[0].CanOpen);
    }

    [Fact]
    public void RemoveHiddenPr_ExistingKey_RemovesFromCollection()
    {
        var settings = MakeSettings();
        settings.HiddenPrKeys = ["org/repo#1"];
        settings.ManuallyHiddenPrKeys = ["org/repo#1"];
        var vm = new SettingsViewModel(settings);

        vm.RemoveHiddenPr("org/repo#1");

        Assert.Empty(vm.HiddenPrs);
    }

    [Fact]
    public void Constructor_LoadsDefaultLabelRules()
    {
        var vm = new SettingsViewModel(MakeSettings());

        Assert.Equal(["Prioriteit/High", "Prioriteit/Low"], vm.LabelRules.Select(r => r.Label));
        Assert.Equal([LabelPriority.High, LabelPriority.Low], vm.LabelRules.Select(r => r.Priority));
    }

    [Fact]
    public void Save_LabelRules_TrimsFields_DropsEmptyLabels_ClearsInvalidColour()
    {
        var path = TempPath();
        using var _ = AppSettings.UseSettingsPathOverride(path);

        var settings = MakeSettings();
        settings.LabelRules = [LabelRule.DefaultRules()[0]];
        var vm = new SettingsViewModel(settings);
        vm.AddLabelRule();
        vm.LabelRules[1].Label = "  bug  ";
        vm.LabelRules[1].Text = " BUG ";
        vm.LabelRules[1].Color = "purple";
        vm.AddLabelRule();
        vm.LabelRules[2].Label = "   ";
        vm.AddLabelRule();
        vm.LabelRules[3].Label = "docs";
        vm.LabelRules[3].Color = " #a371f7 ";

        vm.Save();

        Assert.Equal(["Prioriteit/High", "bug", "docs"], settings.LabelRules.Select(r => r.Label));
        Assert.Equal("BUG", settings.LabelRules[1].Text);
        Assert.Equal("", settings.LabelRules[1].Color);
        Assert.Equal("#A371F7", settings.LabelRules[2].Color);

        File.Delete(path);
        File.Delete(path + ".bak");
    }

    [Theory]
    [InlineData("", true, "CI status")]
    [InlineData("nonsense", true, "CI status")]
    [InlineData("#a371f7", false, "#A371F7")]
    public void LabelRule_ColorDisplay_DefaultOrHex(string color, bool isDefault, string text)
    {
        var rule = new SettingsViewModel.LabelRuleViewModel(new LabelRule { Label = "x", Color = color });

        Assert.Equal(isDefault, rule.IsDefaultColor);
        Assert.Equal(text, rule.ColorDisplayText);
    }

    [Fact]
    public void LabelRule_ChangingColor_RaisesDisplayProperties()
    {
        var rule = new SettingsViewModel.LabelRuleViewModel(new LabelRule { Label = "x" });
        var raised = new List<string?>();
        rule.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        rule.Color = "#3FB950";

        Assert.Contains(nameof(rule.PreviewBrush), raised);
        Assert.Contains(nameof(rule.IsDefaultColor), raised);
        Assert.Contains(nameof(rule.ColorDisplayText), raised);
    }

    [Fact]
    public void LabelRule_PresetColors_AreDistinctValidHex()
    {
        var presets = new SettingsViewModel.LabelRuleViewModel(new LabelRule()).PresetColors;

        Assert.NotEmpty(presets);
        Assert.All(presets, c => Assert.True(LabelRule.IsValidColor(c), c));
        Assert.Equal(presets.Count, presets.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void RemoveLabelRule_RemovesFromCollection_AndSaveKeepsListEmpty()
    {
        var path = TempPath();
        using var _ = AppSettings.UseSettingsPathOverride(path);

        var settings = MakeSettings();
        var vm = new SettingsViewModel(settings);
        foreach (var rule in vm.LabelRules.ToList())
            vm.RemoveLabelRule(rule);

        vm.Save();

        Assert.Empty(settings.LabelRules);
        Assert.Empty(AppSettings.LoadFrom(path).LabelRules);

        File.Delete(path);
        File.Delete(path + ".bak");
    }

    [Fact]
    public void Save_RemovedManualHiddenPr_IsRemovedButSnoozedStaysHidden()
    {
        var path = TempPath();
        using var _ = AppSettings.UseSettingsPathOverride(path);

        var settings = MakeSettings();
        settings.HiddenPrKeys = ["org/repo#1", "org/repo#2"];
        settings.ManuallyHiddenPrKeys = ["org/repo#1"];
        settings.SnoozedPrs["org/repo#2"] = DateTimeOffset.MaxValue;

        var vm = new SettingsViewModel(settings);
        vm.RemoveHiddenPr("org/repo#1");

        vm.Save();

        Assert.DoesNotContain("org/repo#1", settings.HiddenPrKeys);
        Assert.Contains("org/repo#2", settings.HiddenPrKeys);
        Assert.DoesNotContain("org/repo#1", settings.ManuallyHiddenPrKeys);

        File.Delete(path);
        File.Delete(path + ".bak");
    }

    [Fact]
    public void Save_PreservesFlakinessRuleMetadata()
    {
        var path = TempPath();
        using var _ = AppSettings.UseSettingsPathOverride(path);

        var settings = MakeSettings();
        settings.FlakinessRules.Add(new FlakinessRule
        {
            Id = "rule-1",
            Pattern = "timeout",
            Description = "Timeout rule",
            IsEnabled = true,
            CreatedAt = new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero),
            MatchCount = 5,
        });

        var vm = new SettingsViewModel(settings);
        vm.Save();

        Assert.Single(settings.FlakinessRules);
        Assert.Equal(new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero), settings.FlakinessRules[0].CreatedAt);
        Assert.Equal(5, settings.FlakinessRules[0].MatchCount);

        File.Delete(path);
        File.Delete(path + ".bak");
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private static AppSettings MakeSettings(NotificationMode mode = NotificationMode.Always) =>
        new() { NotificationMode = mode };

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"prtests_settingsvm_{Guid.NewGuid()}.json");
}

