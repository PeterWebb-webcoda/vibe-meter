using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using VibeMeter.Core;
using VibeMeter.Ui.Models;
using VibeMeter.Providers.Claude;
using VibeMeter.Providers.Codex;
using VibeMeter.Providers.Google;

namespace VibeMeter.Ui.ViewModels;

/// <summary>
/// Observable, UI-facing wrapper around one provider instance's latest
/// <see cref="ProviderUsage"/>. One card per provider instance in the main window — which
/// is one per provider, except Claude, which has one per configured Claude Code folder.
/// </summary>
public sealed partial class ProviderViewModel : ObservableObject
{
    /// <summary>
    /// The provider id, e.g. <c>claude</c> — shared by every card of that provider.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT unique per card: the accent colour, the compact-gauge layout, the
    /// Google account switcher and the matching of other machines' accounts all depend on
    /// the plain provider id. <see cref="Key"/> is what tells two cards apart.
    /// </remarks>
    public string Id { get; }

    /// <summary>
    /// The provider's bare display name, e.g. "Claude Code", never carrying an account
    /// label. It is what remote-account cards are titled from ("Claude Code · Home"), so a
    /// labelled value here would read "Claude Code · Personal · Home". The card header
    /// shows <see cref="Title"/>.
    /// </summary>
    public string DisplayName { get; }

    /// <summary>
    /// This card's identity: the provider's <see cref="IUsageProvider.InstanceKey"/> —
    /// the provider id for every single-instance provider and for the first Claude folder,
    /// <c>claude@&lt;label&gt;</c> for every further Claude folder. Keys the enable toggle
    /// in settings, the error log and the per-card fallback-source tracking.
    /// </summary>
    public string Key { get; }

    /// <summary>The account label this card's provider instance publishes under, or null when it carries none.</summary>
    public string? AccountLabel { get; }

    /// <summary>
    /// The provider instance this card shows. The refresh fetches through THIS reference —
    /// never a lookup by provider id, which with two Claude folders would find the first
    /// folder's provider for both cards.
    /// </summary>
    internal IUsageProvider Provider { get; }

    /// <summary>
    /// Whether the card names its account. Set by <see cref="MainViewModel"/> when this
    /// provider has more than one card; a single configured Claude folder keeps the plain
    /// "Claude Code" title, since there is nothing to tell it apart from.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(ShortName))]
    private bool _showAccountLabel;

    /// <summary>
    /// The card header: <see cref="DisplayName"/>, or e.g. "Claude Code · Personal" when
    /// <see cref="ShowAccountLabel"/> is set — the same form as the read-only cards for
    /// other machines' accounts, so a local and a remote account read alike.
    /// </summary>
    public string Title => IsTitledByLabel
        ? $"{DisplayName} · {RemoteAccountViewModel.Capitalise(AccountLabel!)}"
        : DisplayName;

    private bool IsTitledByLabel => ShowAccountLabel && !string.IsNullOrEmpty(AccountLabel);

    [ObservableProperty] private ProviderState _state;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _planLabel;
    [ObservableProperty] private int? _availableCount;
    [ObservableProperty] private string? _resetNote;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string? _resetCreditsTooltip;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private DateTime? _lastFetched;
    [ObservableProperty] private object? _extensionData;

    // Cost Data
    [ObservableProperty] private string? _todayCostText;
    [ObservableProperty] private string? _weekCostText;
    [ObservableProperty] private string? _monthCostText;
    [ObservableProperty] private string? _weekTokensText;
    [ObservableProperty] private bool _hasCostData;
    [ObservableProperty] private bool _isCostDetailsExpanded;
    public ObservableCollection<CostModelBreakdownItem> CostModelBreakdowns { get; } = new();

    /// <summary>Remaining % of the primary (first) gauge — drives the compact micro-bar.</summary>
    [ObservableProperty] private int _primaryPercent;

    /// <summary>
    /// Short provider name for the compact bar, with the account label appended when the
    /// card is titled by it (e.g. "Claude · Personal"), so two Claude cells differ.
    /// </summary>
    public string ShortName
    {
        get
        {
            var name = Id switch
            {
                "codex"  => "Codex",
                "claude" => "Claude",
                "zai"    => "Z.ai",
                "google" => "Google",
                _        => DisplayName
            };
            return IsTitledByLabel ? $"{name} · {RemoteAccountViewModel.Capitalise(AccountLabel!)}" : name;
        }
    }

    [ObservableProperty] private int _fiveHourPercent;
    [ObservableProperty] private string _fiveHourReset = "";
    [ObservableProperty] private string? _fiveHourTooltip;
    [ObservableProperty] private int _weeklyPercent;
    [ObservableProperty] private string _weeklyReset = "";
    [ObservableProperty] private string? _weeklyTooltip;
    [ObservableProperty] private string _compactSecondaryLabel = "Wk";

    public bool ShowCompactFiveHourGauge => Id != "grok";

    public ObservableCollection<UsageGaugeData> Gauges { get; } = new();

    public bool HasGauges => Gauges.Count > 0;

    /// <summary>
    /// Other machines' accounts of this provider, drawn as read-only cards after this one.
    /// Kept apart from everything above on purpose: nothing here touches
    /// <see cref="Gauges"/>, the compact-bar figures or the cost data, and the publish path
    /// never reads view models at all.
    /// </summary>
    public ObservableCollection<RemoteAccountViewModel> RemoteAccounts { get; } = new();

    public bool HasRemoteAccounts => RemoteAccounts.Count > 0;
    public bool ShowNotConfigured => State == ProviderState.NotConfigured && !HasGauges;
    public bool ShowError => State == ProviderState.Error && !HasGauges;
    public bool ShowResetBank => AvailableCount.HasValue;

    /// <summary>
    /// Show the neutral notice box — a successful fetch that has no usage figure to display
    /// (see <see cref="ProviderUsage.Notice"/>). Not an error.
    /// </summary>
    public bool ShowNotice => !string.IsNullOrEmpty(Notice);

    // --- Grok: test message and sign-in ---

    /// <summary>A test message or sign-in started from this card is running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunGrokAction))]
    private bool _isGrokActionRunning;

    /// <summary>What the last test message or sign-in from this card came to, e.g. "Test message sent."</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGrokActionStatus))]
    private string? _grokActionStatus;

    /// <summary>The CLI said it is not signed in, so the card offers to sign in.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGrokActions))]
    private bool _grokNeedsSignIn;

    /// <summary>
    /// Show the Grok buttons: whenever the card is not showing a current reading — signed
    /// out, failing, or holding the last known one — and after the CLI asked for a sign-in.
    /// </summary>
    public bool ShowGrokActions => Id == "grok" &&
        (State != ProviderState.Ok || !string.IsNullOrEmpty(ErrorMessage) || GrokNeedsSignIn);

    public bool ShowGrokActionStatus => !string.IsNullOrEmpty(GrokActionStatus);
    public bool CanRunGrokAction => !IsGrokActionRunning;
    public bool ShowDetailsButton => HasCostData;
    /// <summary>Show the account carousel controls (Google card with ≥2 accounts).</summary>
    public bool ShowAccountSwitcher => Id == "google" && GoogleProvider.Accounts.Count >= 2;

    /// <summary>Carousel position indicator, e.g. "1/2". Empty when not applicable.</summary>
    public string AccountPositionText => ShowAccountSwitcher
        ? $"{GoogleProvider.ActiveAccountIndex + 1}/{GoogleProvider.Accounts.Count}"
        : "";
    public bool IsEnabled { get; set; } = true;

    /// <summary>Brand accent colour for this provider's card.</summary>
    public Rgb Accent => ProviderAccent.For(Id);

    public ProviderViewModel(IUsageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Provider = provider;
        Id = provider.Id;
        DisplayName = provider.DisplayName;
        Key = provider.InstanceKey;
        AccountLabel = string.IsNullOrWhiteSpace(provider.AccountLabel) ? null : provider.AccountLabel;
    }

    /// <summary>Pushes a fresh fetch result into the observable surface.</summary>
    public void Apply(ProviderUsage usage)
    {
        Gauges.Clear();
        foreach (var g in usage.Gauges)
        {
            Gauges.Add(new UsageGaugeData
            {
                Id = g.Id,
                Title = g.Title,
                Subtitle = g.Subtitle ?? "",
                Percent = g.PercentRemaining,
                ResetAt = g.ResetAt,
                TooltipText = g.TooltipText
            });
        }

        State = usage.State;
        ErrorMessage = usage.ErrorMessage;
        PlanLabel = usage.PlanLabel;
        AvailableCount = usage.AvailableCount;
        ResetNote = usage.ResetNote;
        Notice = usage.Notice;
        ResetCreditsTooltip = BuildCreditsTooltip(usage.ResetCredits);
        LastFetched = usage.FetchedAt;
        ExtensionData = usage.ExtensionData;
        StatusText = DeriveStatusText(usage);
        PrimaryPercent = Gauges.Count > 0 ? Gauges[0].Percent : 0;
        PopulateCompactGauges(usage.Gauges);
        PopulateCostData(usage.ExtensionData);

        OnPropertyChanged(nameof(HasGauges));
        OnPropertyChanged(nameof(ShowNotConfigured));
        OnPropertyChanged(nameof(ShowError));
        OnPropertyChanged(nameof(ShowResetBank));
        OnPropertyChanged(nameof(ShowNotice));
        OnPropertyChanged(nameof(ShowGrokActions));
        OnPropertyChanged(nameof(ShowAccountSwitcher));
        OnPropertyChanged(nameof(AccountPositionText));
    }

    /// <summary>
    /// Replaces the remote-account cards with those of <paramref name="accounts"/> that
    /// belong to this provider and are not too old to show at <paramref name="now"/>.
    /// </summary>
    public void ShowRemoteAccounts(IEnumerable<VibeMeter.Publishing.RemoteAccount> accounts, DateTimeOffset now)
    {
        RemoteAccounts.Clear();
        foreach (var account in accounts)
        {
            if (account.ProviderId == Id && RemoteAccountViewModel.From(account, DisplayName, now) is { } card)
            {
                RemoteAccounts.Add(card);
            }
        }

        OnPropertyChanged(nameof(HasRemoteAccounts));
    }

    private void PopulateCostData(object? extensionData)
    {
        switch (extensionData)
        {
            case ClaudeCostDetailsData c:
                PopulateFromCost(
                    c.TodayTotalCostUsd,
                    c.WeekTotalCostUsd, c.WeekTotalTokens,
                    c.MonthTotalCostUsd,
                    c.WeeklyModelCosts.Select(m => (m.ModelId, m.TotalCostUsd)));
                break;

            case CodexCostDetailsData x:
                PopulateFromCost(
                    x.TodayTotalCostUsd,
                    x.WeekTotalCostUsd, x.WeekTotalTokens,
                    x.MonthTotalCostUsd,
                    x.WeeklyModelCosts.Select(m => (m.ModelId, m.TotalCostUsd)));
                break;

            default:
                HasCostData = false;
                CostModelBreakdowns.Clear();
                break;
        }
        OnPropertyChanged(nameof(ShowDetailsButton));
    }

    /// <summary>Shared populator — both Claude and Codex cost records carry the same shape.</summary>
    private void PopulateFromCost(
        decimal todayCost,
        decimal weekCost, long weekTokens,
        decimal monthCost,
        IEnumerable<(string ModelId, decimal TotalCostUsd)> weeklyModels)
    {
        HasCostData = true;
        TodayCostText = $"${todayCost:F2} today";
        WeekCostText = $"${weekCost:F2} this week";
        MonthCostText = $"${monthCost:F2} this month";
        // Token figure shares the weekly window of the cost it sits beside on the card.
        // It uses the same "billed tokens" definition as the cost-details window: it
        // excludes near-free cache reuse (Claude cache reads, Codex cached input), so it
        // tracks spend and is comparable across providers (Bug 3).
        WeekTokensText = FormatTokens(weekTokens) + " billed tokens";

        CostModelBreakdowns.Clear();
        decimal totalWeekCost = weekCost > 0 ? weekCost : 1;

        foreach (var (modelId, modelCost) in weeklyModels.Take(4))
        {
            if (modelCost <= 0.01m) continue;
            CostModelBreakdowns.Add(new CostModelBreakdownItem
            {
                ModelName = modelId,
                CostText = $"${modelCost:F2}",
                Percentage = (double)(modelCost / totalWeekCost)
            });
        }
    }

    private static string FormatTokens(long tokens)
    {
        if (tokens >= 1_000_000) return $"{tokens / 1_000_000.0:0.#}M";
        if (tokens >= 1_000) return $"{tokens / 1_000.0:0.#}K";
        return tokens.ToString("N0");
    }

    private void PopulateCompactGauges(IReadOnlyList<UsageGauge> gauges)
    {
        UsageGauge? fiveH = null;
        UsageGauge? weekly = null;

        foreach (var g in gauges)
        {
            var lower = g.Title.ToLowerInvariant();
            if (lower.Contains("5h") || lower.Contains("5-hour") || lower.Contains("primary"))
                fiveH ??= g;
            else if (lower.Contains("week") || lower.Contains("month"))
                weekly ??= g;
        }

        if (ShowCompactFiveHourGauge)
        {
            fiveH ??= gauges.Count > 0 ? gauges[0] : null;
            weekly ??= gauges.Count > 1 ? gauges[1] : null;
        }
        else
        {
            weekly = gauges.FirstOrDefault();
            CompactSecondaryLabel = weekly?.Title switch
            {
                "Weekly" => "Wk",
                "Monthly" => "Mo",
                _ => "Plan"
            };
        }

        FiveHourPercent = fiveH?.PercentRemaining ?? 0;
        FiveHourReset = FormatShortCountdown(fiveH?.ResetAt);
        FiveHourTooltip = fiveH?.TooltipText;
        WeeklyPercent = weekly?.PercentRemaining ?? 0;
        WeeklyReset = FormatShortCountdown(weekly?.ResetAt);
        WeeklyTooltip = weekly?.TooltipText;
    }

    private static string FormatShortCountdown(DateTime? resetAt)
    {
        if (!resetAt.HasValue) return "";
        var span = resetAt.Value - DateTime.Now;
        if (span.TotalSeconds <= 0) return "now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m";
        if (span.TotalHours < 24)
        {
            var h = span.TotalHours;
            return h >= 10 ? $"{(int)h}h" : $"{h:0.#}h";
        }
        var d = span.TotalDays;
        return d >= 10 ? $"{(int)d}d" : $"{d:0.#}d";
    }

    private static string? BuildCreditsTooltip(IReadOnlyList<ResetCredit> credits)
    {
        if (credits.Count == 0) return null;

        var lines = new List<string> { "Reset Credits:" };
        for (int i = 0; i < credits.Count; i++)
        {
            var c = credits[i];
            var daysLeft = (int)Math.Ceiling((c.ExpiresAt - DateTime.Now).TotalDays);
            string expiry = daysLeft switch
            {
                <= 0 => "expired",
                1    => $"expires tomorrow ({c.ExpiresAt:MMM d})",
                _    => $"expires {c.ExpiresAt:MMM d} ({daysLeft} days)"
            };
            lines.Add($"  Credit {i + 1}: {expiry}");
        }
        return string.Join("\n", lines);
    }

    private static string DeriveStatusText(ProviderUsage usage) => usage.State switch
    {
        ProviderState.Ok when usage.ProviderId == ClaudeProvider.ProviderId
                             && usage.SourceObservedAt is { } read
                             && DateTimeOffset.Now - read >= TimeSpan.FromMinutes(1)
            => DateTimeOffset.Now - read >= ClaudeProvider.HeldReadingNoticeAge
                ? $"Stale · read {read.LocalDateTime:MMM d, h:mm tt}"
                : $"Read {read.LocalDateTime:t}",
        ProviderState.Ok when usage.ErrorMessage is not null
                             && usage.SourceObservedAt is { } observed
                             && DateTimeOffset.Now - observed > TimeSpan.FromHours(1)
                                    => $"Stale · read {observed.LocalDateTime:MMM d, h:mm tt}",
        ProviderState.Ok            => usage.ErrorMessage is not null ? "Updated (partial)" : $"Updated {usage.FetchedAt:t}",
        ProviderState.NotConfigured => "Not configured",
        ProviderState.Error         => "Error",
        ProviderState.Disabled      => "Disabled",
        _                           => ""
    };
}

/// <summary>Brand accent colours keyed by provider id.</summary>
public static class ProviderAccent
{
    public static Rgb For(string providerId) => providerId switch
    {
        "codex"   => Rgb.FromRgb(64, 194, 232),   // aurora blue
        "claude"  => Rgb.FromRgb(217, 119, 87),   // Anthropic coral
        "zai"     => Rgb.FromRgb(124, 92, 255),   // GLM purple
        "google"  => Rgb.FromRgb(66, 133, 244),   // Google blue
        _         => Rgb.FromRgb(160, 176, 192)
    };
}

public sealed class CostModelBreakdownItem
{
    public string ModelName { get; init; } = "";
    public string CostText { get; init; } = "";
    
    /// <summary>Value from 0.0 to 1.0 representing proportion of total cost</summary>
    public double Percentage { get; init; }

    /// <summary>For binding to Grid column width or ProgressBar</summary>
    public double Percentage100 => Percentage * 100;
}
