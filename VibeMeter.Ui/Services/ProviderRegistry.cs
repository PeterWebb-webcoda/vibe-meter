using System;
using System.Collections.Generic;
using System.Linq;
using VibeMeter.Core;
using VibeMeter.Providers.Claude;
using VibeMeter.Providers.Codex;
using VibeMeter.Providers.Google;
using VibeMeter.Providers.Grok;
using VibeMeter.Providers.Zai;

namespace VibeMeter.Ui.Services;

/// <summary>
/// The single place where every <see cref="IUsageProvider"/> is registered.
/// Add a new provider by constructing it here; the rest of the app picks it up.
/// </summary>
/// <remarks>
/// A provider may appear more than once — one <see cref="ClaudeProvider"/> per configured
/// Claude Code folder — so instances are told apart by
/// <see cref="IUsageProvider.InstanceKey"/>, never by <see cref="IUsageProvider.Id"/>, which
/// several instances share. Every key in <see cref="Providers"/> is unique.
/// </remarks>
public class ProviderRegistry
{
    public IReadOnlyList<IUsageProvider> Providers { get; }

    /// <param name="googleAccounts">
    /// Where the Google provider finds the accounts THIS host has configured.
    /// The app passes a settings-backed source; omitting it leaves the provider
    /// with only the auto-detected Antigravity account, which is what the
    /// headless agent wants and what the tray app must never do — a tray
    /// provider with no account source reports "not configured" for an account
    /// that is sitting in settings.json, and publishes that answer.
    /// </param>
    /// <param name="claudeAccounts">
    /// The Claude Code folders to read, each with its account label. Null or empty — the
    /// default — gives exactly one Claude provider for the default folder
    /// (<c>CLAUDE_CONFIG_DIR</c> or <c>~/.claude</c>) with no label, as before this list
    /// existed. Otherwise one provider per entry, in list order, where Claude has always
    /// sat; the first keeps the instance key <c>claude</c>, so its enable toggle is the one
    /// existing users already have.
    /// </param>
    public ProviderRegistry(
        IGoogleAccountSource? googleAccounts = null,
        IReadOnlyList<ClaudeAccountSpec>? claudeAccounts = null)
        : this(BuildDefault(googleAccounts, claudeAccounts))
    {
    }

    private ProviderRegistry(IReadOnlyList<IUsageProvider> providers)
    {
        var duplicate = providers
            .GroupBy(p => p.InstanceKey, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            // Two cards on one key would share an enable toggle and a lookup, and the second
            // would never be fetched. ClaudeProvider.ForAccounts cannot produce this; a
            // hand-built list can.
            throw new ArgumentException(
                $"Two providers share the instance key '{duplicate.Key}'; every instance needs its own.",
                nameof(providers));
        }

        Providers = providers;
    }

    /// <summary>
    /// A registry over exactly <paramref name="providers"/>, in that order. For hosts and
    /// tests that supply their own instances; the app uses the settings-driven constructor.
    /// </summary>
    /// <exception cref="ArgumentException">Two providers share an instance key.</exception>
    public static ProviderRegistry From(IEnumerable<IUsageProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        return new ProviderRegistry(providers.ToList());
    }

    /// <summary>
    /// The registry a tray app builds at startup from its settings file: the Google
    /// provider reads THIS host's accounts through <paramref name="settingsService"/>, and
    /// the Claude providers follow <see cref="Models.SettingsData.ClaudeAccounts"/>.
    /// </summary>
    /// <remarks>
    /// The Claude folder list is read once, here. Cards and providers are never rebuilt
    /// while the app runs, which is why the settings window says a change takes effect
    /// after a restart. A settings entry that cannot be used is skipped and noted in the
    /// error log — never fatal, and never a reason to fall back to the default folder,
    /// which would silently show a different account under the card the user expects.
    /// </remarks>
    public static ProviderRegistry FromSettings(SettingsService settingsService)
    {
        ArgumentNullException.ThrowIfNull(settingsService);

        var claudeAccounts = settingsService.Load().ResolveClaudeAccounts(out var warnings);
        foreach (var warning in warnings)
        {
            ErrorLog.Write("settings", "Settings", warning);
        }

        return new ProviderRegistry(new SettingsGoogleAccountSource(settingsService), claudeAccounts);
    }

    /// <summary>The provider whose <see cref="IUsageProvider.InstanceKey"/> is <paramref name="key"/>, ignoring case.</summary>
    /// <remarks>
    /// Matches the instance key, not the provider id: with two Claude folders,
    /// <c>Get("claude")</c> is the first folder's provider and <c>Get("claude@personal")</c>
    /// the other. For every single-instance provider the key IS the id, so existing
    /// callers are unaffected.
    /// </remarks>
    public IUsageProvider? Get(string key) =>
        Providers.FirstOrDefault(p => string.Equals(p.InstanceKey, key, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<IUsageProvider> BuildDefault(
        IGoogleAccountSource? googleAccounts,
        IReadOnlyList<ClaudeAccountSpec>? claudeAccounts)
    {
        var providers = new List<IUsageProvider>();

        // One ClaudeProvider per configured folder (first = primary, key "claude"), or the
        // single default-folder provider when nothing is configured. A non-empty list fully
        // replaces the default folder — ForAccounts owns that rule for every host.
        providers.AddRange(ClaudeProvider.ForAccounts(claudeAccounts));

        providers.Add(new CodexProvider());
        providers.Add(new ZaiProvider());
        // Google AI Pro / Antigravity: 5h + weekly quota windows via Google's Cloud
        // Code backend (the daily-cloudcode-pa host Antigravity itself uses), authed
        // with Antigravity's OAuth refresh token. See docs/provider-research.md for
        // the full API investigation.
        providers.Add(new GoogleProvider(googleAccounts ?? EmptyGoogleAccountSource.Instance));
        providers.Add(new GrokProvider());

        return providers;
    }
}
