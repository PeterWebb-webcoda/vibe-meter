using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VibeMeter.Providers.Claude;
using VibeMeter.Ui.Models;
using VibeMeter.Publishing;

namespace VibeMeter.Ui.Services;

/// <summary>
/// Turns the tray app's own settings and paths into a
/// <see cref="DesktopPublishHost"/> — or into nothing at all, which is the
/// default. Everything host-specific about publishing lives here; the library
/// itself never derives a directory or reads a setting.
/// </summary>
internal static class TrayPublishing
{
    /// <summary>
    /// THIS host's offline queue, deliberately not the agent's.
    /// </summary>
    /// <remarks>
    /// Queue entries are coordinated by file name with no cross-process
    /// locking, so an installed agent and this tray app sharing one directory
    /// would race each other's flushes: both would read the same entry, both
    /// would POST it, and whichever deleted it second would fail. Each host
    /// therefore names its own directory — the agent uses
    /// <c>VibeMeter\VibeMeter.Agent\offline-queue</c>, and this is its sibling.
    /// (Spelt "VibeMeter.Tray" rather than the assembly name, which is plain
    /// "VibeMeter" and would nest the app's folder inside itself.)
    /// </remarks>
    public static string QueueDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VibeMeter",
        "VibeMeter.Tray",
        "offline-queue");

    /// <summary>
    /// Where MSAL caches the signed-in credential. Shared with the agent on
    /// purpose: the cache helper takes a cross-process lock, so unlike the
    /// queue this is safe to share — and sharing it means signing in once on a
    /// machine that runs both hosts.
    /// </summary>
    public static string TokenCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VibeMeter");

    /// <summary>
    /// Builds the publish host from saved settings, or returns
    /// <see langword="null"/> when this machine is not publishing. Nothing here
    /// touches the network or prompts for a sign-in: the first token is
    /// requested by the first publish, long after startup.
    /// </summary>
    /// <param name="notifySignIn">
    /// Shows the device-code message. Called from the publishing thread, so an
    /// implementation that touches the UI must marshal it itself.
    /// </param>
    /// <param name="readRemoteAccounts">
    /// Also read other machines' accounts back for display (see
    /// <see cref="RemoteAccountsRefresher"/>). Only a host whose window draws them should
    /// ask; today that is both tray apps (Windows WPF and Linux Avalonia). The headless
    /// agent has no window and never asks.
    /// </param>
    /// <param name="runningClaudeAccounts">
    /// The Claude Code folders the running cards were built from. Folder edits take effect
    /// only after a restart, while publishing restarts on every save, so the labels this host
    /// publishes under and hides from the read-back must come from the cards actually
    /// running, not from a list saved a moment ago. Null reads them from
    /// <paramref name="settings"/>.
    /// </param>
    public static DesktopPublishHost? TryStart(
        SettingsData settings,
        Action<string> notifySignIn,
        bool readRemoteAccounts = false,
        IReadOnlyList<ClaudeAccountSpec>? runningClaudeAccounts = null) =>
        DesktopPublishHost.TryCreate(
            new DesktopPublishSettings(
                settings.PublishEnabled,
                settings.PublishApiBaseUrl,
                settings.PublishClientId,
                settings.PublishTenantId,
                settings.PublishScope,
                AccountLabelsFrom(settings, runningClaudeAccounts)),
            QueueDirectory,
            TokenCacheDirectory,
            ErrorLogPublishLog.Instance,
            notifySignIn,
            readRemoteAccounts: readRemoteAccounts);

    /// <summary>The account labels the saved settings ask for.</summary>
    /// <remarks>
    /// When Claude Code folders are configured, their labels are folded in as this
    /// machine's own labels for <c>claude</c>: each Claude reading already carries its
    /// folder's label, and the read-back of other machines' accounts must not show any of
    /// them as "from another machine". With no folders configured this is exactly the
    /// machine label plus overrides, as before.
    /// </remarks>
    public static AccountLabels AccountLabelsFrom(
        SettingsData settings,
        IReadOnlyList<ClaudeAccountSpec>? runningClaudeAccounts = null)
    {
        var labels = AccountLabels.Create(settings.PublishAccountLabel, settings.PublishAccountLabelOverrides);

        // Warnings are not repeated here: ProviderRegistry.FromSettings logs them once at startup.
        var claudeAccounts = runningClaudeAccounts ?? settings.ResolveClaudeAccounts(out _);
        return claudeAccounts.Count == 0
            ? labels
            : labels.WithProviderLabels(ClaudeProvider.ProviderId, claudeAccounts.Select(account => account.Label));
    }
}
