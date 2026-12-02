using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VibeMeter.Providers.Claude;
using VibeMeter.Ui.Models;
using VibeMeter.Ui.Services;

namespace VibeMeter.Ui.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    /// <summary>The folder text as loaded into the editor, to tell whether the user changed it.</summary>
    private string? _loadedClaudeAccountsText;

    private readonly MainViewModel _mainViewModel;
    private readonly SettingsService _settingsService;
    private readonly Action? _onSaved;

    [ObservableProperty] private bool _autoRefreshEnabled;
    [ObservableProperty] private int _refreshIntervalSeconds;
    [ObservableProperty] private MeterStyle _meterStyle;
    [ObservableProperty] private bool _alwaysOnTop;
    [ObservableProperty] private bool _launchAtStartup;
    [ObservableProperty] private string _lastUpdatedText = "Not updated yet";

    // --- Publishing to the collection API (opt-in, off by default) ---

    [ObservableProperty] private bool _publishEnabled;
    [ObservableProperty] private string _publishApiBaseUrl = "";
    [ObservableProperty] private string _publishClientId = "";
    [ObservableProperty] private string _publishTenantId = "";
    [ObservableProperty] private string _publishScope = "";

    /// <summary>This machine's account label; per-provider overrides live in settings.json only.</summary>
    [ObservableProperty] private string _publishAccountLabel = "";

    /// <summary>
    /// What publishing will do with the values as saved. Shown under the
    /// section, because a half-filled configuration otherwise fails silently on
    /// a background thread where nobody would look for it.
    /// </summary>
    [ObservableProperty] private string _publishStatusText = "";

    // --- Claude Code folders (several Claude sign-ins on one machine) ---

    /// <summary>
    /// The Claude Code folders to read, as edited: one <c>folder=label</c> per line (commas
    /// and semicolons also separate entries), e.g. <c>~/.claude=webcoda</c> and
    /// <c>~/.claude_personal=personal</c>. Empty reads just the default folder.
    /// </summary>
    /// <remarks>
    /// Loaded with <see cref="ClaudeAccountList.Format"/> and parsed on
    /// <see cref="Save"/> with <see cref="ClaudeAccountList.Parse"/> — the same text form
    /// the agent's <c>VIBEMETER_CLAUDE_ACCOUNTS</c> uses, so one line works in both.
    /// </remarks>
    [ObservableProperty] private string _claudeAccountsText = "";

    /// <summary>
    /// What the folder list will do: entries that will be skipped and why, and whether a
    /// restart is needed. Updated as the text is typed, because the window closes on save.
    /// </summary>
    [ObservableProperty] private string _claudeAccountsStatusText = "";

    public ObservableCollection<ProviderToggle> ProviderToggles { get; } = new();

    public List<RefreshIntervalOption> RefreshIntervals { get; } = new()
    {
        new(30, "30 seconds"),
        new(60, "1 minute"),
        new(120, "2 minutes"),
        new(300, "5 minutes")
    };

    public List<MeterStyleOption> MeterStyles { get; } = new()
    {
        new(MeterStyle.Circular, "Circular"),
        new(MeterStyle.Horizontal, "Bars"),
        new(MeterStyle.Battery, "Battery")
    };

    /// <param name="onSaved">
    /// Run after <see cref="Save"/> has written the file. The app uses it to
    /// rebuild publishing, so switching the opt-in on or off takes effect
    /// straight away instead of at the next launch.
    /// </param>
    public SettingsViewModel(MainViewModel mainViewModel, SettingsService settingsService, Action? onSaved = null)
    {
        _mainViewModel = mainViewModel;
        _settingsService = settingsService;
        _onSaved = onSaved;
        LoadFromMainViewModel();
    }

    private void LoadFromMainViewModel()
    {
        AutoRefreshEnabled = _mainViewModel.AutoRefreshEnabled;
        RefreshIntervalSeconds = _mainViewModel.RefreshIntervalSeconds;
        MeterStyle = _mainViewModel.MeterStyle;
        AlwaysOnTop = _mainViewModel.AlwaysOnTop;

        var settings = _settingsService.Load();
        LaunchAtStartup = settings.LaunchAtStartup;

        PublishEnabled = settings.PublishEnabled;
        PublishApiBaseUrl = settings.PublishApiBaseUrl;
        PublishClientId = settings.PublishClientId;
        PublishTenantId = settings.PublishTenantId;
        PublishScope = settings.PublishScope;
        PublishAccountLabel = settings.PublishAccountLabel;
        UpdatePublishStatusText();

        // Entries settings.json holds but cannot use are not shown (the startup log has
        // named them); saving from this window therefore drops them.
        ClaudeAccountsText = ClaudeAccountList.Format(settings.ResolveClaudeAccounts(out _));
        _loadedClaudeAccountsText = ClaudeAccountsText;
        UpdateClaudeAccountsStatusText();

        // One toggle per CARD, keyed and named as the card is: two Claude folders get two
        // toggles ("Claude Code · Webcoda", "Claude Code · Personal"), and the first keeps
        // the key "claude" so an existing user's toggle carries over.
        ProviderToggles.Clear();
        foreach (var card in _mainViewModel.Providers)
        {
            ProviderToggles.Add(new ProviderToggle(card.Key, card.Title)
            {
                IsEnabled = settings.IsProviderEnabled(card.Key)
            });
        }

        UpdateLastUpdatedText();
    }

    /// <summary>
    /// The configured Google accounts, for the Settings UI list. Projected
    /// rather than bound directly, so the window never holds a
    /// <see cref="VibeMeter.Providers.Google.GoogleAccount"/> - whose in-memory
    /// refresh token has no business being reachable from a data template - and
    /// so an account whose stored credential could not be opened on this
    /// machine says so instead of silently failing at the next refresh.
    /// </summary>
    public List<GoogleAccountRow> GetGoogleAccounts()
    {
        var rows = new List<GoogleAccountRow>();
        foreach (var account in _mainViewModel.GetGoogleAccounts())
        {
            rows.Add(new GoogleAccountRow(
                account.Email,
                account.NeedsReauthentication
                    ? "credential unavailable on this profile - remove and add again"
                    : ""));
        }
        return rows;
    }

    /// <summary>Runs the interactive Google OAuth flow; returns (email, error).</summary>
    public async Task<(string Email, string? Error)> AddGoogleAccountAsync()
    {
        var (email, error) = await _mainViewModel.AddGoogleAccountAsync();
        return (email, error);
    }

    /// <summary>Removes a Google account by email.</summary>
    public void RemoveGoogleAccount(string email)
        => _mainViewModel.RemoveGoogleAccount(email);

    [RelayCommand]
    public void Save()
    {
        _mainViewModel.AutoRefreshEnabled = AutoRefreshEnabled;
        _mainViewModel.RefreshIntervalSeconds = RefreshIntervalSeconds;
        _mainViewModel.MeterStyle = MeterStyle;
        _mainViewModel.AlwaysOnTop = AlwaysOnTop;
        _mainViewModel.SaveSettings();

        // Same hazard as MainViewModel.PersistSettings: this read is written straight back,
        // so a failed read must not be treated as "no settings yet". Refusing loses this
        // one save; proceeding would overwrite the Google accounts this window does not own.
        if (!_settingsService.TryLoad(out var settings))
        {
            PublishStatusText = "Settings were not saved: the settings file could not be read. " +
                                "Nothing was changed. Try again.";
            return;
        }

        settings.LaunchAtStartup = LaunchAtStartup;

        settings.PublishEnabled = PublishEnabled;
        settings.PublishApiBaseUrl = PublishApiBaseUrl?.Trim() ?? "";
        settings.PublishClientId = PublishClientId?.Trim() ?? "";
        settings.PublishTenantId = PublishTenantId?.Trim() ?? "";
        settings.PublishScope = PublishScope?.Trim() ?? "";
        settings.PublishAccountLabel = PublishAccountLabel?.Trim() ?? "";

        // The ONLY writer of ClaudeAccounts, and only when the editor text was changed: the
        // text form cannot carry a folder whose path holds ',' or ';', so re-parsing an
        // untouched editor would rewrite (or mis-split) such an entry hand-edited into
        // settings.json on every unrelated save. Entries that do not parse are skipped, never
        // fatal; the status text has already said which and why.
        if (!string.Equals(ClaudeAccountsText ?? "", _loadedClaudeAccountsText ?? "", StringComparison.Ordinal))
        {
            var (claudeAccounts, _) = ClaudeAccountList.Parse(ClaudeAccountsText);
            settings.ClaudeAccounts = claudeAccounts
                .Select(account => new ClaudeAccountSetting { ConfigDir = account.ConfigDir, Label = account.Label })
                .ToList();
            _loadedClaudeAccountsText = ClaudeAccountsText;
        }

        foreach (var toggle in ProviderToggles)
        {
            settings.ProviderEnabled[toggle.Id] = toggle.IsEnabled;
        }

        _settingsService.Save(settings);

        // The main view model read its own snapshot before the toggles above were written;
        // hand it the saved file so a card switched off here stops refreshing and is stated
        // as disabled on the very next publish, not after a restart.
        _mainViewModel.ReloadSettings();
        UpdateStartupShortcut();
        UpdatePublishStatusText();
        UpdateClaudeAccountsStatusText();

        // Rebuilds publishing against what was just written.
        _onSaved?.Invoke();
    }

    /// <summary>
    /// Describes what publishing will do, using the same validation the host
    /// itself applies, so the window and the background thread can never
    /// disagree about whether the settings are usable.
    /// </summary>
    private void UpdatePublishStatusText()
    {
        if (!PublishEnabled)
        {
            PublishStatusText = "Off — nothing leaves this machine.";
            return;
        }

        var candidate = new VibeMeter.Publishing.DesktopPublishSettings(
            PublishEnabled, PublishApiBaseUrl, PublishClientId, PublishTenantId, PublishScope);

        PublishStatusText = candidate.TryResolve(out _, out var problems)
            ? "On — each refresh publishes this machine's usage. You will be asked to sign in on the first publish."
            : "Not publishing yet: " + string.Join("; ", problems) + ".";

        // Never a reason not to publish - an invalid label is ignored - but worth saying.
        var label = PublishAccountLabel?.Trim();
        if (!string.IsNullOrEmpty(label) && !VibeMeter.Publishing.AccountLabels.IsValid(label))
        {
            PublishStatusText += " The account label is ignored: use lowercase letters, digits and hyphens, starting with a letter (at most 32).";
        }
    }

    partial void OnClaudeAccountsTextChanged(string value) => UpdateClaudeAccountsStatusText();

    /// <summary>
    /// Says which folder entries will be skipped and whether the list differs from the one
    /// the running cards were built from — cards are built once at startup, so a different
    /// list takes effect only after a restart.
    /// </summary>
    private void UpdateClaudeAccountsStatusText()
    {
        var (accounts, warnings) = ClaudeAccountList.Parse(ClaudeAccountsText);
        var parts = new List<string>(warnings);

        if (!SameAccounts(accounts, _mainViewModel.RunningClaudeAccounts))
        {
            parts.Add(accounts.Count == 0
                ? "Restart Vibe Meter after saving to go back to reading just the default Claude folder."
                : $"Restart Vibe Meter after saving to read {Describe(accounts.Count)}.");
        }

        ClaudeAccountsStatusText = string.Join(" ", parts);

        static string Describe(int count) => count == 1 ? "this folder" : $"these {count} folders";
    }

    private static bool SameAccounts(IReadOnlyList<ClaudeAccountSpec> a, IReadOnlyList<ClaudeAccountSpec> b) =>
        a.Count == b.Count
        && a.Zip(b).All(pair =>
            ClaudeConfigFolder.PathComparer.Equals(pair.First.ConfigDir, pair.Second.ConfigDir)
            && string.Equals(pair.First.Label, pair.Second.Label, StringComparison.Ordinal));

    [RelayCommand]
    public async System.Threading.Tasks.Task RefreshAsync()
    {
        await _mainViewModel.RefreshAsync();
        UpdateLastUpdatedText();
    }

    private void UpdateLastUpdatedText()
    {
        LastUpdatedText = _mainViewModel.LastUpdated.HasValue
            ? $"Updated {_mainViewModel.LastUpdated.Value:t}"
            : "Not updated yet";
    }

    /// <summary>
    /// Registers or removes exactly one launcher in the per-user Startup folder.
    /// </summary>
    /// <remarks>
    /// <para>The WPF app has no single-instance guard — only the Avalonia host takes one —
    /// so leaving two launchers behind would put two tray icons up at logon. A hand-made
    /// <c>VibeMeter.lnk</c> is therefore treated as the launcher when one is present — it is the tidier of the two (a <c>.bat</c> flashes
    /// a console window at logon) — and no <c>.bat</c> is added alongside it.</para>
    /// <para>Disabling removes <em>both</em> forms, otherwise the toggle would appear to do
    /// nothing whenever a shortcut was the active launcher.</para>
    /// </remarks>
    private void UpdateStartupShortcut()
    {
        // Windows only, and guarded rather than left to fail. SpecialFolder.Startup returns
        // "" on Unix, so Path.Combine produced a RELATIVE "VibeMeter.bat": ticking the box
        // wrote a Windows batch file into whatever directory the app happened to be launched
        // from, and unticking called File.Delete("VibeMeter.bat") against that same directory,
        // which would remove an unrelated file of that name. The catch below hid all of it.
        // Launching at login on Linux needs an XDG autostart entry, which is not written yet.
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            string startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            string batPath = System.IO.Path.Combine(startupFolder, "VibeMeter.bat");
            string lnkPath = System.IO.Path.Combine(startupFolder, "VibeMeter.lnk");

            if (LaunchAtStartup)
            {
                // An existing shortcut already launches us — leave it as the sole launcher.
                if (System.IO.File.Exists(lnkPath))
                {
                    if (System.IO.File.Exists(batPath))
                        System.IO.File.Delete(batPath);
                    return;
                }

                string exePath = Environment.ProcessPath
                    ?? System.IO.Path.Combine(System.AppContext.BaseDirectory, "VibeMeter.exe");
                System.IO.File.WriteAllText(batPath, $"@echo off\nstart \"\" \"{exePath}\"");
            }
            else
            {
                if (System.IO.File.Exists(batPath))
                    System.IO.File.Delete(batPath);
                if (System.IO.File.Exists(lnkPath))
                    System.IO.File.Delete(lnkPath);
            }
        }
        catch
        {
            // Silently ignore startup-shortcut errors.
        }
    }
}

public partial class ProviderToggle : ObservableObject
{
    /// <summary>
    /// The card's instance key (<see cref="ProviderViewModel.Key"/>), which is what
    /// <see cref="SettingsData.ProviderEnabled"/> is keyed by — the provider id for every
    /// single-instance provider, <c>claude@&lt;label&gt;</c> for a further Claude folder.
    /// </summary>
    public string Id { get; }

    /// <summary>The card's title, e.g. "Claude Code · Personal".</summary>
    public string DisplayName { get; }

    [ObservableProperty] private bool _isEnabled;

    public ProviderToggle(string id, string displayName)
    {
        Id = id;
        DisplayName = displayName;
    }
}

/// <summary>One row of the Settings window's Google account list.</summary>
/// <param name="Note">Empty unless the account needs attention.</param>
public record GoogleAccountRow(string Email, string Note)
{
    public bool HasNote => Note.Length > 0;
}

public record RefreshIntervalOption(int Seconds, string Label);
public record MeterStyleOption(MeterStyle Style, string Label);
