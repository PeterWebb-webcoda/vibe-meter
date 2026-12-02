using System;
using System.Collections.Generic;
using VibeMeter.Providers.Claude;
using VibeMeter.Providers.Google;

namespace VibeMeter.Ui.Models;

/// <summary>
/// Persisted user preferences, stored in %APPDATA%\VibeMeter\settings.json.
/// <see cref="ProviderEnabled"/> lets the user turn individual providers on/off.
/// </summary>
public class SettingsData
{
    public int TintIndex { get; set; } = 0;
    public bool AutoRefreshEnabled { get; set; } = true;
    public int RefreshIntervalSeconds { get; set; } = 60;
    public string MeterStyleName { get; set; } = "Circular";
    public bool LaunchAtStartup { get; set; } = false;
    public bool AlwaysOnTop { get; set; } = true;

    /// <summary>Show the widget as a slim horizontal strip instead of the full panel.</summary>
    public bool CompactMode { get; set; } = false;

    /// <summary>
    /// Per-provider enable flags, keyed by each card's instance key
    /// (<see cref="VibeMeter.Core.IUsageProvider.InstanceKey"/>). That is the plain provider
    /// id for every provider and for the first Claude folder — so an existing "claude" toggle
    /// keeps applying — and <c>claude@&lt;label&gt;</c> for each further Claude folder.
    /// Absent = enabled.
    /// </summary>
    public Dictionary<string, bool> ProviderEnabled { get; set; } = new();

    /// <summary>
    /// Opt in to sending this machine's usage to the collection API off each
    /// refresh, so the companion mobile app can show it. Off by default and
    /// deliberately so: publishing puts this machine's provider ids, states and
    /// percentages on someone's server, which is nobody's business to decide on
    /// the user's behalf.
    /// </summary>
    public bool PublishEnabled { get; set; } = false;

    /// <summary>The collection API root, e.g. <c>https://api.example.com</c>. Required when <see cref="PublishEnabled"/>.</summary>
    public string PublishApiBaseUrl { get; set; } = "";

    /// <summary>
    /// Entra application (client) id of the public-client registration this app
    /// signs in with. Required when <see cref="PublishEnabled"/>.
    /// </summary>
    /// <remarks>
    /// Not a secret — nor are <see cref="PublishTenantId"/> and
    /// <see cref="PublishScope"/> — but deliberately not defaulted in source:
    /// baking one organisation's directory into the build would tie a general
    /// tool to that tenant. The cached credential itself lives in MSAL's
    /// encrypted store, never in this file.
    /// </remarks>
    public string PublishClientId { get; set; } = "";

    /// <summary>Entra directory (tenant) id. Required when <see cref="PublishEnabled"/>.</summary>
    public string PublishTenantId { get; set; } = "";

    /// <summary>Delegated scope to request, e.g. <c>api://&lt;api-app-id&gt;/Usage.Write</c>. Required when <see cref="PublishEnabled"/>.</summary>
    public string PublishScope { get; set; } = "";

    /// <summary>
    /// This machine's account label for publishing, e.g. <c>webcoda</c> or <c>personal</c>:
    /// lowercase letters, digits and hyphens, starting with a letter, at most 32. Blank
    /// publishes no label (the default). Lets the companion app keep two accounts of one
    /// provider - a work Claude here, a personal one elsewhere - apart.
    /// </summary>
    public string PublishAccountLabel { get; set; } = "";

    /// <summary>
    /// Per-provider exceptions to <see cref="PublishAccountLabel"/>, keyed by provider id,
    /// e.g. <c>{ "codex": "shared" }</c>. Edited in settings.json only.
    /// </summary>
    public Dictionary<string, string> PublishAccountLabelOverrides { get; set; } = new();

    /// <summary>
    /// VibeMeter-owned Google accounts (email + OAuth refresh token), added via the
    /// in-app "Add account" flow. The Google card's carousel shows these <i>plus</i> the
    /// account the Antigravity IDE is signed into (auto-detected at runtime and de-duped
    /// by email), so adding an account here never hides the IDE's own one.
    /// </summary>
    public List<GoogleAccount> GoogleAccounts { get; set; } = new();

    /// <summary>
    /// The Claude Code configuration folders this machine reads, each with the account label
    /// it publishes under — e.g. <c>~/.claude</c> as <c>webcoda</c> and
    /// <c>~/.claude_personal</c> as <c>personal</c>. One card per entry, in this order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Empty — the default, and what every older settings file loads as — means exactly the
    /// behaviour before this setting existed: one Claude card reading <c>CLAUDE_CONFIG_DIR</c>
    /// or <c>~/.claude</c>, labelled through <see cref="PublishAccountLabel"/>. A non-empty
    /// list REPLACES that default folder entirely; list <c>~/.claude</c> explicitly to keep it.
    /// </para>
    /// <para>
    /// Written only by the settings window (SettingsViewModel.Save). Read once at startup to
    /// build the providers, so a change takes effect after a restart.
    /// </para>
    /// </remarks>
    public List<ClaudeAccountSetting> ClaudeAccounts { get; set; } = new();

    /// <summary>True unless explicitly disabled in <see cref="ProviderEnabled"/>.</summary>
    /// <param name="key">The card's instance key, which is the provider id for every single-instance provider.</param>
    public bool IsProviderEnabled(string key) =>
        !ProviderEnabled.TryGetValue(key, out var enabled) || enabled;

    /// <summary>
    /// <see cref="ClaudeAccounts"/> as validated account entries, in order, with one warning
    /// per entry that cannot be used.
    /// </summary>
    /// <remarks>
    /// The settings window only ever writes entries that passed
    /// <see cref="ClaudeAccountList.Parse"/>, but settings.json is also edited by hand, so the
    /// same rules are applied again here rather than trusted: a label that is not a valid
    /// account label, a blank or unusable folder, or a folder or label already listed is
    /// skipped (the first occurrence wins) — never fatal. Entries are checked one by one
    /// rather than formatted to text and re-parsed, because a folder name may itself
    /// contain a comma or semicolon, which the text form treats as a separator.
    /// </remarks>
    public IReadOnlyList<ClaudeAccountSpec> ResolveClaudeAccounts(out IReadOnlyList<string> warnings)
    {
        var accounts = new List<ClaudeAccountSpec>();
        var problems = new List<string>();
        var seenFolders = new HashSet<string>(ClaudeConfigFolder.PathComparer);
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in ClaudeAccounts ?? [])
        {
            if (entry is null) continue;

            var rawFolder = entry.ConfigDir?.Trim() ?? "";
            var label = entry.Label?.Trim() ?? "";
            var quoted = $"'{rawFolder}={label}'";

            if (!VibeMeter.Core.AccountLabel.IsValid(label))
            {
                problems.Add($"Ignoring Claude folder entry {quoted} in settings: the label must be 1-32 characters " +
                             "of lowercase letters, digits and hyphens, starting with a letter.");
                continue;
            }

            string folder;
            try
            {
                folder = ClaudeConfigFolder.NormalisePath(rawFolder);
            }
            catch (ArgumentException)
            {
                problems.Add($"Ignoring Claude folder entry {quoted} in settings: it names no usable folder.");
                continue;
            }

            if (!seenFolders.Add(folder))
            {
                problems.Add($"Ignoring Claude folder entry {quoted} in settings: that folder is already listed.");
                continue;
            }

            if (!seenLabels.Add(label))
            {
                seenFolders.Remove(folder);
                problems.Add($"Ignoring Claude folder entry {quoted} in settings: that label is already used.");
                continue;
            }

            accounts.Add(new ClaudeAccountSpec(folder, label));
        }

        warnings = problems;
        return accounts;
    }
}

/// <summary>
/// One configured Claude Code folder and the account label it publishes under. A plain
/// settings POCO; <see cref="SettingsData.ResolveClaudeAccounts"/> turns the list into
/// validated <see cref="ClaudeAccountSpec"/> entries.
/// </summary>
public class ClaudeAccountSetting
{
    /// <summary>The Claude Code configuration folder, e.g. <c>/home/me/.claude_personal</c>. A leading <c>~</c> is expanded.</summary>
    public string ConfigDir { get; set; } = "";

    /// <summary>The account label this folder's account is shown and published under, e.g. <c>personal</c>.</summary>
    public string Label { get; set; } = "";
}
