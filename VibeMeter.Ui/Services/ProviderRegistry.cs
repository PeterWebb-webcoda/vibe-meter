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
    public ProviderRegistry(IGoogleAccountSource? googleAccounts = null)
    {
        Providers = new List<IUsageProvider>
        {
            new ClaudeProvider(),
            new CodexProvider(),
            new ZaiProvider(),
            // Google AI Pro / Antigravity: 5h + weekly quota windows via Google's Cloud
            // Code backend (the daily-cloudcode-pa host Antigravity itself uses), authed
            // with Antigravity's OAuth refresh token. See docs/provider-research.md for
            // the full API investigation.
            new GoogleProvider(googleAccounts ?? EmptyGoogleAccountSource.Instance),
            new GrokProvider()
        };
    }

    public IUsageProvider? Get(string id) =>
        Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}
