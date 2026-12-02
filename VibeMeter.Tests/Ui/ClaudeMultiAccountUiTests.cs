using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VibeMeter.Core;
using VibeMeter.Core.Security;
using VibeMeter.Providers.Claude;
using VibeMeter.Publishing;
using VibeMeter.Ui.Models;
using VibeMeter.Ui.Services;
using VibeMeter.Ui.ViewModels;
using Xunit;

namespace VibeMeter.Tests.Ui;

/// <summary>
/// Two Claude Code folders in the tray apps — <c>~/.claude</c> as <c>webcoda</c> and
/// <c>~/.claude_personal</c> as <c>personal</c> — shown as two cards, each fetched through
/// its own provider, each with its own enable toggle, and with other machines' accounts
/// drawn once after the whole Claude group.
/// </summary>
/// <remarks>
/// The view-model tests use stub providers, so nothing reads the developer's real Claude
/// files or reaches the network; the registry tests build real <see cref="ClaudeProvider"/>
/// instances over temp folders but never fetch through them. Every settings file lives in a
/// temp directory.
/// </remarks>
public sealed class ClaudeMultiAccountUiTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "vibemeter-tests-" + Guid.NewGuid().ToString("N"));

    public ClaudeMultiAccountUiTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private SettingsService Service() => new(new UnavailableProtector(), _dir);

    private string Folder(string name) => Path.Combine(_dir, name);

    // ------------------------------------------------------------- registry

    [Fact]
    public void TheRegistry_BuildsOneClaudeProviderPerFolder_WhereClaudeSits_AndOnlyTheFirstKeepsTheBareKey()
    {
        var registry = new ProviderRegistry(claudeAccounts:
        [
            new ClaudeAccountSpec(Folder("work"), "webcoda"),
            new ClaudeAccountSpec(Folder("personal"), "personal"),
        ]);

        var work = Assert.IsType<ClaudeProvider>(registry.Providers[0]);
        var personal = Assert.IsType<ClaudeProvider>(registry.Providers[1]);
        Assert.Equal("claude", work.InstanceKey);
        Assert.Equal("webcoda", work.AccountLabel);
        Assert.Equal("claude@personal", personal.InstanceKey);
        Assert.Equal("personal", personal.AccountLabel);
        Assert.Equal(Folder("personal"), personal.Folder.ConfigDir);

        // Exactly two Claude providers, and every other provider still after them.
        Assert.Equal(2, registry.Providers.Count(p => p.Id == ClaudeProvider.ProviderId));
        Assert.Equal("codex", registry.Providers[2].Id);

        Assert.Same(work, registry.Get("claude"));
        Assert.Same(personal, registry.Get("claude@personal"));
        Assert.Same(personal, registry.Get("CLAUDE@Personal"));
    }

    [Fact]
    public void TheRegistry_WithNoFolderList_HasTheSingleUnlabelledDefaultClaudeProvider()
    {
        foreach (var registry in new[] { new ProviderRegistry(), new ProviderRegistry(claudeAccounts: []) })
        {
            var claude = Assert.Single(registry.Providers, p => p.Id == ClaudeProvider.ProviderId);
            Assert.Equal("claude", claude.InstanceKey);
            Assert.Null(claude.AccountLabel);
            Assert.True(((ClaudeProvider)claude).Folder.IsDefault);
            Assert.Same(claude, registry.Providers[0]);
        }
    }

    [Fact]
    public void TheRegistry_RefusesTwoProvidersOnOneInstanceKey()
    {
        Assert.Throws<ArgumentException>(() => ProviderRegistry.From(
        [
            new StubProvider("claude", "Claude Code", "claude", "webcoda"),
            new StubProvider("claude", "Claude Code", "claude", "personal"),
        ]));
    }

    [Fact]
    public void TheRegistryFromSettings_ReadsTheSavedClaudeFolders()
    {
        var service = Service();
        var settings = new SettingsData();
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("work"), Label = "webcoda" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("personal"), Label = "personal" });
        service.Save(settings);

        var registry = ProviderRegistry.FromSettings(service);

        Assert.Equal(
            new[] { "claude", "claude@personal" },
            registry.Providers.Where(p => p.Id == "claude").Select(p => p.InstanceKey).ToArray());
    }

    // ------------------------------------------------------------- cards

    [Fact]
    public void TwoClaudeFolders_GiveTwoCards_WithDistinctKeysAndTitles_AndTheSameProviderId()
    {
        var (main, _, _) = TwoClaudeFolders();

        var claudeCards = main.Providers.Where(card => card.Id == "claude").ToList();
        Assert.Equal(2, claudeCards.Count);

        Assert.Equal(new[] { "claude", "claude@personal" }, claudeCards.Select(c => c.Key).ToArray());
        Assert.Equal(new[] { "webcoda", "personal" }, claudeCards.Select(c => c.AccountLabel).ToArray());
        Assert.Equal(
            new[] { "Claude Code · Webcoda", "Claude Code · Personal" },
            claudeCards.Select(c => c.Title).ToArray());
        Assert.Equal(new[] { "Claude · Webcoda", "Claude · Personal" }, claudeCards.Select(c => c.ShortName).ToArray());

        // The bare provider name and id stay put: accents and remote titles depend on them.
        Assert.All(claudeCards, card => Assert.Equal("Claude Code", card.DisplayName));
        Assert.All(claudeCards, card => Assert.Equal(ProviderAccent.For("claude"), card.Accent));

        var codex = main.Providers.Single(card => card.Id == "codex");
        Assert.Equal("codex", codex.Key);
        Assert.Equal("Codex", codex.Title);
        Assert.Equal("Codex", codex.ShortName);
    }

    [Fact]
    public void ASingleConfiguredClaudeFolder_KeepsThePlainTitle()
    {
        var main = new MainViewModel(
            ProviderRegistry.From([new StubProvider("claude", "Claude Code", "claude", "personal")]),
            Service());

        var card = Assert.Single(main.Providers);
        Assert.Equal("personal", card.AccountLabel);
        Assert.Equal("Claude Code", card.Title);
        Assert.Equal("Claude", card.ShortName);
    }

    [Fact]
    public async Task ARefresh_FetchesEachClaudeCardThroughItsOwnProvider()
    {
        var (main, work, personal) = TwoClaudeFolders();

        await main.RefreshAsync();

        Assert.Equal(1, work.Calls);
        Assert.Equal(1, personal.Calls);

        var claudeCards = main.Providers.Where(card => card.Id == "claude").ToList();
        Assert.Equal("Plan of webcoda", claudeCards[0].PlanLabel);
        Assert.Equal("Plan of personal", claudeCards[1].PlanLabel);
        Assert.Equal(new[] { 11, 22 }, claudeCards.Select(c => c.PrimaryPercent).ToArray());
    }

    [Fact]
    public async Task EachClaudeCard_IsSwitchedOffByItsOwnKey_AndThePrimaryKeepsTheKeyClaude()
    {
        // An existing user's "claude": false switches off the FIRST folder only.
        var service = Service();
        var settings = new SettingsData();
        settings.ProviderEnabled["claude"] = false;
        service.Save(settings);

        var (main, work, personal) = TwoClaudeFolders(service);
        await main.RefreshAsync();

        Assert.Equal(0, work.Calls);
        Assert.Equal(1, personal.Calls);

        // And the other way round.
        var service2 = new SettingsService(new UnavailableProtector(), Folder("second-settings"));
        var settings2 = new SettingsData();
        settings2.ProviderEnabled["claude@personal"] = false;
        service2.Save(settings2);

        var (main2, work2, personal2) = TwoClaudeFolders(service2);
        await main2.RefreshAsync();

        Assert.Equal(1, work2.Calls);
        Assert.Equal(0, personal2.Calls);
    }

    [Fact]
    public void TheSettingsWindow_HasOneTogglePerClaudeCard_AndSavesEachUnderItsOwnKey()
    {
        var service = Service();
        var (main, _, _) = TwoClaudeFolders(service);
        var window = new SettingsViewModel(main, service);

        var claudeToggles = window.ProviderToggles.Where(t => t.Id.StartsWith("claude", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "claude", "claude@personal" }, claudeToggles.Select(t => t.Id).ToArray());
        Assert.Equal(
            new[] { "Claude Code · Webcoda", "Claude Code · Personal" },
            claudeToggles.Select(t => t.DisplayName).ToArray());

        claudeToggles[1].IsEnabled = false;
        window.Save();

        var saved = service.Load();
        Assert.True(saved.ProviderEnabled["claude"]);
        Assert.False(saved.ProviderEnabled["claude@personal"]);
        Assert.True(saved.IsProviderEnabled("claude"));
        Assert.False(saved.IsProviderEnabled("claude@personal"));
    }

    [Fact]
    public async Task UntickingAClaudeCardInSettings_StopsItsRefreshAtOnce_NotAfterARestart()
    {
        var service = Service();
        var (main, work, personal) = TwoClaudeFolders(service);
        await main.RefreshAsync();
        Assert.Equal(1, personal.Calls);

        var window = new SettingsViewModel(main, service);
        window.ProviderToggles.Single(t => t.Id == "claude@personal").IsEnabled = false;
        window.Save();
        await main.RefreshAsync();

        Assert.Equal(2, work.Calls);
        Assert.Equal(1, personal.Calls);
    }

    [Fact]
    public void Saving_WithTheFolderEditorUntouched_LeavesHandEditedEntriesExactlyAsStored()
    {
        // A folder whose path holds ',' cannot be written in the editor's text form, but can
        // be hand-edited into settings.json. An unrelated save must not re-parse it.
        var service = Service();
        var settings = new SettingsData();
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("a,b"), Label = "personal" });
        service.Save(settings);

        var window = new SettingsViewModel(StubMain(service), service);
        window.PublishAccountLabel = "webcoda";
        window.Save();

        var saved = Assert.Single(service.Load().ClaudeAccounts);
        Assert.Equal(Folder("a,b"), saved.ConfigDir);
        Assert.Equal("personal", saved.Label);
    }

    [Fact]
    public void PublishingLabels_ComeFromTheRunningClaudeCards_NotAFolderListSavedSinceStartup()
    {
        // Folder edits apply after a restart, but publishing restarts on every save.
        var settings = new SettingsData { PublishAccountLabel = "machine" };
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("new"), Label = "newlabel" });

        var labels = TrayPublishing.AccountLabelsFrom(settings,
        [
            new ClaudeAccountSpec(Folder("work"), "webcoda"),
            new ClaudeAccountSpec(Folder("personal"), "personal"),
        ]);

        Assert.True(labels.LocalLabelsFor("claude").SetEquals(["webcoda", "personal"]));
    }

    // ------------------------------------------------------------- remote cards

    [Fact]
    public void OtherMachinesAccounts_AreDrawnOnce_AfterTheWholeLocalClaudeGroup()
    {
        var (main, _, _) = TwoClaudeFolders();

        main.ApplyRemoteAccounts(
        [
            Remote("claude", "home"),
            Remote("codex", "home"),
        ]);

        var claudeCards = main.Providers.Where(card => card.Id == "claude").ToList();
        Assert.Empty(claudeCards[0].RemoteAccounts);
        Assert.False(claudeCards[0].HasRemoteAccounts);

        var only = Assert.Single(claudeCards[1].RemoteAccounts);
        Assert.Equal("Claude Code · Home", only.Title);

        // A provider with one card keeps showing its own under that card.
        Assert.Single(main.Providers.Single(card => card.Id == "codex").RemoteAccounts);

        // Total across every card: one per remote account, never duplicated.
        Assert.Equal(2, main.Providers.Sum(card => card.RemoteAccounts.Count));
    }

    [Fact]
    public void ARemoteAccountUnderOneOfThisMachinesOwnClaudeLabels_IsNotDrawnAsAnotherMachine()
    {
        var (main, _, _) = TwoClaudeFolders();

        main.ApplyRemoteAccounts(
        [
            Remote("claude", "personal"), // this machine's own second folder, read back
            Remote("claude", "webcoda"),  // this machine's own first folder, read back
            Remote("claude", "home"),
        ]);

        var last = main.Providers.Last(card => card.Id == "claude");
        Assert.Equal(new[] { "Claude Code · Home" }, last.RemoteAccounts.Select(r => r.Title).ToArray());
    }

    // ------------------------------------------------------------- settings editor

    [Fact]
    public void TheEditor_ShowsTheSavedFolders_InTheTextForm()
    {
        var service = Service();
        var settings = new SettingsData();
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("work"), Label = "webcoda" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("personal"), Label = "personal" });
        service.Save(settings);

        var window = new SettingsViewModel(StubMain(service), service);

        Assert.Equal(
            ClaudeAccountList.Format(
            [
                new ClaudeAccountSpec(Folder("work"), "webcoda"),
                new ClaudeAccountSpec(Folder("personal"), "personal"),
            ]),
            window.ClaudeAccountsText);
        Assert.Equal(
            new[] { new ClaudeAccountSpec(Folder("work"), "webcoda"), new ClaudeAccountSpec(Folder("personal"), "personal") },
            ClaudeAccountList.Parse(window.ClaudeAccountsText).Accounts.ToArray());
    }

    [Fact]
    public void Saving_TheEditor_WritesTheParsedFolders_AndTheyRoundTripIntoTheNextWindow()
    {
        var service = Service();
        var main = StubMain(service);
        var window = new SettingsViewModel(main, service);

        window.ClaudeAccountsText = $"{Folder("work")}=webcoda\n{Folder("personal")}=personal";
        window.Save();

        var saved = service.Load().ClaudeAccounts;
        Assert.Equal(new[] { Folder("work"), Folder("personal") }, saved.Select(a => a.ConfigDir).ToArray());
        Assert.Equal(new[] { "webcoda", "personal" }, saved.Select(a => a.Label).ToArray());

        var reopened = new SettingsViewModel(main, service);
        Assert.Equal(
            ClaudeAccountList.Parse(window.ClaudeAccountsText).Accounts.ToArray(),
            ClaudeAccountList.Parse(reopened.ClaudeAccountsText).Accounts.ToArray());
    }

    [Fact]
    public void Saving_SkipsEntriesThatDoNotParse_SaysWhy_AndKeepsTheRest()
    {
        var service = Service();
        var window = new SettingsViewModel(StubMain(service), service);

        // Split on the LAST '=', so a folder containing '=' still works; a bad label, a
        // duplicate folder and a duplicate label are each skipped with a warning.
        window.ClaudeAccountsText = string.Join("\n",
            $"{Folder("a=b")}=webcoda",
            $"{Folder("bad")}=Not Valid",
            $"{Folder("a=b")}=other",
            $"{Folder("third")}=webcoda",
            $"{Folder("personal")}=personal");

        Assert.Contains("Not Valid", window.ClaudeAccountsStatusText);
        Assert.Contains("already listed", window.ClaudeAccountsStatusText);
        Assert.Contains("already used", window.ClaudeAccountsStatusText);
        Assert.Contains("Restart Vibe Meter", window.ClaudeAccountsStatusText);

        window.Save();

        var saved = service.Load().ClaudeAccounts;
        Assert.Equal(new[] { Folder("a=b"), Folder("personal") }, saved.Select(a => a.ConfigDir).ToArray());
        Assert.Equal(new[] { "webcoda", "personal" }, saved.Select(a => a.Label).ToArray());
    }

    [Fact]
    public void Saving_AnEmptyEditor_ClearsTheFolderList_AndLeavesEverythingElseAlone()
    {
        var service = Service();
        var settings = new SettingsData
        {
            PublishEnabled = true,
            PublishApiBaseUrl = "https://example.invalid",
            PublishAccountLabel = "webcoda",
        };
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("work"), Label = "webcoda" });
        settings.PublishAccountLabelOverrides["codex"] = "shared";
        service.Save(settings);

        var window = new SettingsViewModel(StubMain(service), service);
        window.ClaudeAccountsText = "   ";
        window.Save();

        var after = service.Load();
        Assert.Empty(after.ClaudeAccounts);
        Assert.True(after.PublishEnabled);
        Assert.Equal("https://example.invalid", after.PublishApiBaseUrl);
        Assert.Equal("webcoda", after.PublishAccountLabel);
        Assert.Equal("shared", after.PublishAccountLabelOverrides["codex"]);
    }

    [Fact]
    public void TheEditor_AsksForARestart_OnlyWhenTheListDiffersFromWhatIsRunning()
    {
        var service = Service();
        var (main, _, _) = TwoClaudeFolders(service);

        // StubProvider is not a ClaudeProvider, so this app is "running" no folder list.
        var window = new SettingsViewModel(main, service);
        Assert.Equal("", window.ClaudeAccountsStatusText);

        window.ClaudeAccountsText = $"{Folder("work")}=webcoda";
        Assert.Contains("Restart Vibe Meter", window.ClaudeAccountsStatusText);

        window.ClaudeAccountsText = "";
        Assert.Equal("", window.ClaudeAccountsStatusText);
    }

    [Fact]
    public void TheEditor_SeesTheRunningClaudeFolders_AsUnchanged()
    {
        var service = Service();
        var settings = new SettingsData();
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("work"), Label = "webcoda" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("personal"), Label = "personal" });
        service.Save(settings);

        var main = new MainViewModel(ProviderRegistry.FromSettings(service), service);
        var window = new SettingsViewModel(main, service);

        Assert.Equal("", window.ClaudeAccountsStatusText);
    }

    // ------------------------------------------------------------- settings data + publishing

    [Fact]
    public void HandEditedSettings_AreValidatedAgain_AndUnusableEntriesSkippedWithAWarning()
    {
        var settings = new SettingsData();
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("work"), Label = "webcoda" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("x"), Label = "UPPER" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = "  ", Label = "blank" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("work") + Path.DirectorySeparatorChar, Label = "again" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("other"), Label = "webcoda" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("a,b"), Label = "personal" });

        var accounts = settings.ResolveClaudeAccounts(out var warnings);

        Assert.Equal(
            new[] { new ClaudeAccountSpec(Folder("work"), "webcoda"), new ClaudeAccountSpec(Folder("a,b"), "personal") },
            accounts.ToArray());
        Assert.Equal(4, warnings.Count);
    }

    [Fact]
    public void PublishingLabels_TreatEveryConfiguredClaudeLabelAsThisMachinesOwn()
    {
        var settings = new SettingsData { PublishAccountLabel = "machine" };
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("work"), Label = "webcoda" });
        settings.ClaudeAccounts.Add(new ClaudeAccountSetting { ConfigDir = Folder("personal"), Label = "personal" });

        var labels = TrayPublishing.AccountLabelsFrom(settings);

        Assert.True(labels.LocalLabelsFor("claude").SetEquals(["webcoda", "personal"]));
        Assert.Equal("machine", labels.For("codex"));
    }

    [Fact]
    public void PublishingLabels_WithNoClaudeFolders_AreTheMachineLabelAsBefore()
    {
        var settings = new SettingsData { PublishAccountLabel = "machine" };

        var labels = TrayPublishing.AccountLabelsFrom(settings);

        Assert.True(labels.LocalLabelsFor("claude").SetEquals(["machine"]));
        Assert.Equal("machine", labels.For("claude"));
    }

    // ------------------------------------------------------------- helpers

    /// <summary>
    /// A main view model over two stub Claude instances (webcoda primary, personal second)
    /// and a stub Codex — never the real providers.
    /// </summary>
    private (MainViewModel Main, StubProvider Work, StubProvider Personal) TwoClaudeFolders(SettingsService? service = null)
    {
        var work = new StubProvider("claude", "Claude Code", "claude", "webcoda", percent: 11);
        var personal = new StubProvider("claude", "Claude Code", "claude@personal", "personal", percent: 22);
        var codex = new StubProvider("codex", "Codex", "codex", null, percent: 33);

        var main = new MainViewModel(ProviderRegistry.From([work, personal, codex]), service ?? Service());
        return (main, work, personal);
    }

    private static MainViewModel StubMain(SettingsService service) =>
        new(ProviderRegistry.From([new StubProvider("codex", "Codex", "codex", null)]), service);

    private static RemoteAccount Remote(string providerId, string label) =>
        new(providerId, label, "available", "Plan B",
            [new RemoteGauge(providerId + "-5h", "5h", null, 50m, null, null)],
            Now.AddMinutes(-1));

    /// <summary>No secret store: the settings files here hold no secrets, so none is needed.</summary>
    private sealed class UnavailableProtector : ISecretProtector
    {
        public bool TryProtect(string plaintext, out string protectedValue)
        { protectedValue = ""; return false; }

        public bool TryUnprotect(string protectedValue, out string plaintext)
        { plaintext = ""; return false; }
    }

    private sealed class StubProvider(
        string id, string displayName, string instanceKey, string? accountLabel, int percent = 50) : IUsageProvider
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string Id => id;

        public string DisplayName => displayName;

        public string InstanceKey => instanceKey;

        public string? AccountLabel => accountLabel;

        public Task<ProviderUsage> FetchAsync()
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ProviderUsage
            {
                ProviderId = id,
                DisplayName = displayName,
                AccountLabel = accountLabel,
                InstanceKey = instanceKey,
                State = ProviderState.Ok,
                PlanLabel = "Plan of " + (accountLabel ?? id),
                Gauges = [new UsageGauge(id + "-5h", "5h", null, percent, null)],
            });
        }
    }
}
