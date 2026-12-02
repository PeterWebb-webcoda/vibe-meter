using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VibeMeter.Core;
using VibeMeter.Providers.Claude;
using Xunit;

namespace VibeMeter.Tests.Providers;

/// <summary>
/// Two Claude Code sign-ins on one machine — <c>~/.claude</c> for work and
/// <c>~/.claude_personal</c> for personal use — each read by its own
/// <see cref="ClaudeProvider"/>, side by side in one process.
/// </summary>
/// <remarks>
/// <para>
/// What must hold: each instance reads only its own folder (figures, cost, account key),
/// stamps its own label and instance key on every reading, uses the machine-wide desktop
/// history only when that history is its own account's, and honours a 429 that the OTHER
/// instance earned — because the endpoint's rate rule is per address, not per sign-in.
/// </para>
/// <para>
/// Every folder here is a temp directory passed explicitly, so no test reads the developer's
/// real Claude files or depends on <c>CLAUDE_CONFIG_DIR</c>; and the desktop history is
/// redirected to a temp file through the internal seam. No test reaches the network. Every
/// token and UUID is synthetic.
/// </para>
/// </remarks>
public sealed class ClaudeMultiAccountProviderTests : IDisposable
{
    private const string SyntheticToken = "sk-ant-oat01-SYNTHETIC-MULTI-ACCOUNT-TESTS-ONLY-4444444444-DO-NOT-LOG";

    private const string WorkOrg = "00000000-0000-4000-8000-00000000a0a0";
    private const string WorkAccount = "00000000-0000-4000-8000-00000000a1a1";
    private const string PersonalOrg = "00000000-0000-4000-8000-00000000b0b0";
    private const string PersonalAccount = "00000000-0000-4000-8000-00000000b1b1";

    private static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "Providers", "Claude", "Fixtures");

    private readonly string _scratch = Path.Combine(
        Path.GetTempPath(), "vibemeter-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }

    // ------------------------------------------------------------- identity

    [Fact]
    public void ThePrimaryInstanceKeepsTheBareKey_AndEveryOtherIsKeyedByItsLabel()
    {
        var work = new ClaudeProvider(ClaudeConfigFolder.ForDirectory(Folder("work")), "webcoda", isPrimary: true);
        var personal = new ClaudeProvider(ClaudeConfigFolder.ForDirectory(Folder("personal")), "personal", isPrimary: false);
        var unconfigured = new ClaudeProvider();

        Assert.Equal("claude", work.InstanceKey);
        Assert.Equal("claude@personal", personal.InstanceKey);
        Assert.Equal("claude", unconfigured.InstanceKey);
        Assert.Null(unconfigured.AccountLabel);
        Assert.Equal("webcoda", work.AccountLabel);

        // The published identity does not change with the folder.
        Assert.All(new[] { work, personal, unconfigured }, p =>
        {
            Assert.Equal("claude", p.Id);
            Assert.Equal("Claude Code", p.DisplayName);
        });

        // And through the interface, which is how the hosts see them.
        IUsageProvider asInterface = personal;
        Assert.Equal("claude@personal", asInterface.InstanceKey);
        Assert.Equal("personal", asInterface.AccountLabel);
    }

    [Fact]
    public void AnyOtherProvider_IsKeyedByItsIdAndCarriesNoLabel_ThroughTheDefaultMembers()
    {
        IUsageProvider other = new VibeMeter.Providers.Codex.CodexProvider();

        Assert.Equal(other.Id, other.InstanceKey);
        Assert.Null(other.AccountLabel);
        Assert.Equal("codex", new ProviderUsage { ProviderId = "codex" }.InstanceKey);
    }

    [Fact]
    public void AnInvalidLabel_OrANonPrimaryWithoutOne_IsRefusedAtConstruction()
    {
        var folder = ClaudeConfigFolder.ForDirectory(Folder("x"));

        Assert.Throws<ArgumentException>(() => new ClaudeProvider(folder, "Personal"));
        Assert.Throws<ArgumentException>(() => new ClaudeProvider(folder, accountLabel: null, isPrimary: false));
    }

    [Fact]
    public void AFolderList_BuildsOneProviderPerEntryInOrder_AndNoListBuildsTodaysSingleProvider()
    {
        var (accounts, _) = ClaudeAccountList.Parse($"{Folder("work")}=webcoda\n{Folder("personal")}=personal");

        var providers = ClaudeProvider.ForAccounts(accounts);

        Assert.Equal(["claude", "claude@personal"], providers.Select(p => p.InstanceKey));
        Assert.Equal(["webcoda", "personal"], providers.Select(p => p.AccountLabel));
        Assert.Equal(accounts[1].ConfigDir, providers[1].Folder.ConfigDir);

        var single = Assert.Single(ClaudeProvider.ForAccounts([]));
        Assert.True(single.Folder.IsDefault);
        Assert.Null(single.AccountLabel);
        Assert.True(Assert.Single(ClaudeProvider.ForAccounts(null)).Folder.IsDefault);
    }

    // ----------------------------------------------------- separate readings

    [Fact]
    public async Task TwoFolders_GiveTwoSeparateReadings_EachWithItsOwnCostKeyAndLabel_AndNothingSummedAcross()
    {
        var workDir = Folder("work");
        var personalDir = Folder("personal");
        WriteAccount(workDir, WorkOrg, WorkAccount);
        WriteAccount(personalDir, PersonalOrg, PersonalAccount);
        CopyCliCache(workDir);
        CopyCliCache(personalDir);
        WriteTranscript(workDir, "msg_work", inputTokens: 1_000, outputTokens: 100);
        WriteTranscript(personalDir, "msg_personal", inputTokens: 5_000, outputTokens: 500);

        var work = Provider(workDir, "webcoda", isPrimary: true);
        var personal = Provider(personalDir, "personal", isPrimary: false);

        // Cost arrives one poll late by design: the first poll starts each instance's own
        // background run, the second collects it.
        await Task.WhenAll(work.FetchAsync(), personal.FetchAsync());
        await Task.WhenAll(work.PendingCostCalculation!, personal.PendingCostCalculation!);
        var usages = await Task.WhenAll(work.FetchAsync(), personal.FetchAsync());
        var (workUsage, personalUsage) = (usages[0], usages[1]);

        Assert.Equal(ProviderState.Ok, workUsage.State);
        Assert.Equal(ProviderState.Ok, personalUsage.State);

        var workCost = Assert.IsType<ClaudeCostDetailsData>(workUsage.ExtensionData);
        var personalCost = Assert.IsType<ClaudeCostDetailsData>(personalUsage.ExtensionData);
        Assert.Equal(1_100, workCost.WeekTotalTokens);
        Assert.Equal(5_500, personalCost.WeekTotalTokens);

        Assert.Equal(ClaudeProvider.DeriveAccountKey(WorkOrg, WorkAccount), workUsage.AccountKey);
        Assert.Equal(ClaudeProvider.DeriveAccountKey(PersonalOrg, PersonalAccount), personalUsage.AccountKey);
        Assert.NotEqual(workUsage.AccountKey, personalUsage.AccountKey);

        Assert.Equal(("claude", "webcoda", "claude"), (workUsage.ProviderId, workUsage.AccountLabel, workUsage.InstanceKey));
        Assert.Equal(("claude", "personal", "claude@personal"), (personalUsage.ProviderId, personalUsage.AccountLabel, personalUsage.InstanceKey));
    }

    [Fact]
    public async Task AnUnconfiguredFolder_StillReportsUnderItsOwnLabelAndKey_AndSaysWhichFolderAndHowToSignIn()
    {
        var empty = Folder("never-signed-in");
        var provider = Provider(empty, "personal", isPrimary: false);

        var usage = await provider.FetchAsync();

        Assert.Equal(ProviderState.NotConfigured, usage.State);
        Assert.Equal("personal", usage.AccountLabel);
        Assert.Equal("claude@personal", usage.InstanceKey);
        Assert.Contains(provider.Folder.DisplayPath, usage.ErrorMessage!, StringComparison.Ordinal);
        Assert.Contains("CLAUDE_CONFIG_DIR", usage.ErrorMessage!, StringComparison.Ordinal);
        Assert.Contains("/login", usage.ErrorMessage!, StringComparison.Ordinal);
    }

    // -------------------------------------------- the machine-wide desktop history

    [Fact]
    public async Task TheDesktopHistory_IsUsedOnlyByTheNamedFolderWhoseOrganisationItRecords()
    {
        var history = WriteDesktopHistory(WorkOrg);
        var workDir = Folder("work");
        var personalDir = Folder("personal");
        WriteAccount(workDir, WorkOrg, WorkAccount);
        WriteAccount(personalDir, PersonalOrg, PersonalAccount);

        var work = Provider(workDir, "webcoda", isPrimary: true, desktopHistory: history);
        var personal = Provider(personalDir, "personal", isPrimary: false, desktopHistory: history);

        var workUsage = await work.FetchAsync();
        var personalUsage = await personal.FetchAsync();

        // The desktop app is signed in to the work account: the work card may use it...
        Assert.Equal(ProviderState.Ok, workUsage.State);
        Assert.Equal("Claude desktop app history", workUsage.SourceLabel);

        // ...and the personal card must not show the work account's figures as its own.
        Assert.Equal(ProviderState.NotConfigured, personalUsage.State);
        Assert.Empty(personalUsage.Gauges);
        Assert.Equal("personal", personalUsage.AccountLabel);
        Assert.DoesNotContain(history, personalUsage.ErrorMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANamedFolderWithNoSignInAtAll_IsNotConfigured_EvenWithADesktopHistoryOnTheMachine()
    {
        var history = WriteDesktopHistory(WorkOrg);
        var provider = Provider(Folder("empty"), "personal", isPrimary: false, desktopHistory: history);

        var usage = await provider.FetchAsync();

        Assert.Equal(ProviderState.NotConfigured, usage.State);
        Assert.Empty(usage.Gauges);
    }

    [Fact]
    public async Task ANamedFolderWhoseSettingsNameNoOrganisation_DoesNotBorrowTheDesktopHistory()
    {
        var history = WriteDesktopHistory(WorkOrg);
        var dir = Folder("no-org");
        File.WriteAllText(Path.Combine(dir, ".claude.json"), """{ "oauthAccount": { "accountUuid": "x" } }""");

        var usage = await Provider(dir, "personal", isPrimary: false, desktopHistory: history).FetchAsync();

        Assert.Equal(ProviderState.NotConfigured, usage.State);
    }

    // ------------------------------------------------------ the shared 429

    [Fact]
    public async Task A429EarnedByOneFolder_PausesTheOtherFolderToo_WhileOtherFailuresStayPerFolder()
    {
        var workDir = Folder("work");
        var personalDir = Folder("personal");
        foreach (var dir in new[] { workDir, personalDir })
        {
            WriteCredentials(dir);
            CopyCliCache(dir);
        }

        var gate = new ClaudeRateLimitGate();
        using var handler = new CountingHandler(() => RateLimited(retryAfterSeconds: 3505));
        var work = Provider(workDir, "webcoda", isPrimary: true, handler: handler, gate: gate);
        var personal = Provider(personalDir, "personal", isPrimary: false, handler: handler, gate: gate);

        var workUsage = await work.FetchAsync();
        var personalUsage = await personal.FetchAsync();

        // The address was told to stay away: the second folder does not call at all.
        Assert.Equal(1, handler.Calls);
        Assert.True(gate.IsPaused(DateTimeOffset.Now));

        // Both cards keep working from their files, and both logs say why.
        Assert.Equal(ProviderState.Ok, workUsage.State);
        Assert.Equal(ProviderState.Ok, personalUsage.State);
        Assert.Equal("Claude Code CLI cache", personalUsage.SourceLabel);
        Assert.Contains("429", personalUsage.SourceDiagnostic!, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticToken, personalUsage.SourceDiagnostic!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedSignInInOneFolder_DoesNotPauseTheOther()
    {
        var brokenDir = Folder("broken");
        var workingDir = Folder("working");
        foreach (var dir in new[] { brokenDir, workingDir })
        {
            WriteCredentials(dir);
            CopyCliCache(dir);
        }

        var gate = new ClaudeRateLimitGate();
        using var refusing = new CountingHandler(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
        using var answering = new CountingHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{ "five_hour": { "utilization": 12 }, "seven_day": { "utilization": 34 } }""",
                Encoding.UTF8, "application/json"),
        });
        var broken = Provider(brokenDir, "webcoda", isPrimary: true, handler: refusing, gate: gate);
        var working = Provider(workingDir, "personal", isPrimary: false, handler: answering, gate: gate);

        var brokenUsage = await broken.FetchAsync();
        var workingUsage = await working.FetchAsync();

        Assert.Equal(1, refusing.Calls);
        Assert.True(answering.Calls >= 1);
        Assert.Equal("Claude Code CLI cache", brokenUsage.SourceLabel);
        Assert.Equal(ClaudeUsageSources.LiveSourceLabel, workingUsage.SourceLabel);
        Assert.False(gate.IsPaused(DateTimeOffset.Now));
    }

    [Fact]
    public void EveryProductionConstructor_SharesTheProcessWideGate()
    {
        var folder = ClaudeConfigFolder.ForDirectory(Folder("any"));

        Assert.Same(ClaudeRateLimitGate.Shared, new ClaudeProvider().RateLimitGate);
        Assert.Same(ClaudeRateLimitGate.Shared, new ClaudeProvider(new ClaudeAuth()).RateLimitGate);
        Assert.Same(ClaudeRateLimitGate.Shared, new ClaudeProvider(folder, "personal", isPrimary: false).RateLimitGate);
    }

    // ------------------------------------------------------------- the cost calculator

    [Fact]
    public async Task TwoCostCalculators_OverTwoTranscriptTrees_NeverSeeEachOthersFiles()
    {
        var a = Folder("a");
        var b = Folder("b");
        WriteTranscript(a, "msg_a", inputTokens: 200, outputTokens: 20);
        WriteTranscript(b, "msg_b", inputTokens: 3_000, outputTokens: 300);

        var calcA = new ClaudeCostCalculator(ClaudeConfigFolder.ForDirectory(a));
        var calcB = new ClaudeCostCalculator(ClaudeConfigFolder.ForDirectory(b));

        // Run concurrently and repeatedly: a shared cache would sum both trees, or evict one
        // tree's entries while folding the other.
        for (var i = 0; i < 3; i++)
        {
            var results = await Task.WhenAll(calcA.CalculateCostsAsync(), calcB.CalculateCostsAsync());
            Assert.Equal(220, results[0]!.WeekTotalTokens);
            Assert.Equal(3_300, results[1]!.WeekTotalTokens);
        }

        Assert.Null(await new ClaudeCostCalculator(Path.Combine(_scratch, "no-such-folder")).CalculateCostsAsync());
    }

    [Fact]
    public async Task SigningAFolderOut_DropsTheRememberedKey_SoTheNotConfiguredReadingIsNotFiledUnderTheOldAccount()
    {
        var dir = Folder("work");
        WriteAccount(dir, WorkOrg, WorkAccount);
        CopyCliCache(dir);
        var provider = Provider(dir, "webcoda", isPrimary: true);

        var signedIn = await provider.FetchAsync();
        Assert.Equal(ClaudeProvider.DeriveAccountKey(WorkOrg, WorkAccount), signedIn.AccountKey);

        File.Delete(Path.Combine(dir, ".claude.json"));
        File.Delete(Path.Combine(dir, "usage_cache.json"));
        var signedOut = await provider.FetchAsync();

        Assert.Equal(ProviderState.NotConfigured, signedOut.State);
        Assert.Null(signedOut.AccountKey);
        Assert.Null(provider.AccountKey);
    }

    // ------------------------------------------------------------------------- helpers

    private string Folder(string name)
    {
        var dir = Path.Combine(_scratch, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static ClaudeProvider Provider(
        string dir,
        string label,
        bool isPrimary,
        string? desktopHistory = null,
        HttpMessageHandler? handler = null,
        ClaudeRateLimitGate? gate = null)
    {
        var folder = ClaudeConfigFolder.ForDirectory(dir);

        // Always redirect the desktop history, so the developer's own file never leaks in.
        folder = folder.WithDesktopHistoryPath(desktopHistory ?? Path.Combine(dir, "no-desktop-history.json"));

        return new ClaudeProvider(
            new ClaudeAuth(folder),
            () => handler is null
                ? throw new InvalidOperationException("This test expected no HTTP call.")
                : new ClaudeApiClient(new HttpClient(handler, disposeHandler: false)),
            label,
            isPrimary,
            gate ?? new ClaudeRateLimitGate());
    }

    private static void WriteAccount(string dir, string org, string account) =>
        File.WriteAllText(Path.Combine(dir, ".claude.json"), $$"""
            {
              "oauthAccount": {
                "accountUuid": "{{account}}",
                "organizationUuid": "{{org}}",
                "userRateLimitTier": "default_claude_max_5x"
              }
            }
            """);

    private static void WriteCredentials(string dir)
    {
        var expiry = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeMilliseconds();
        File.WriteAllText(Path.Combine(dir, ".credentials.json"), $$"""
            {
              "claudeAiOauth": {
                "accessToken": "{{SyntheticToken}}",
                "expiresAt": {{expiry}},
                "subscriptionType": "max",
                "rateLimitTier": "default_claude_max_5x"
              }
            }
            """);
    }

    private static void CopyCliCache(string dir) =>
        File.Copy(Path.Combine(FixtureDirectory, "linux-usage_cache.json"), Path.Combine(dir, "usage_cache.json"));

    /// <summary>One assistant transcript line, an hour old, in its own project folder.</summary>
    private static void WriteTranscript(string dir, string messageId, long inputTokens, long outputTokens)
    {
        var project = Path.Combine(dir, "projects", "some-project");
        Directory.CreateDirectory(project);
        var timestamp = DateTime.UtcNow.AddHours(-1).ToString("O");
        var line =
            "{\"type\":\"assistant\",\"timestamp\":\"" + timestamp + "\"," +
            "\"message\":{\"id\":\"" + messageId + "\",\"model\":\"claude-sonnet-4-5\"," +
            "\"usage\":{\"input_tokens\":" + inputTokens + ",\"output_tokens\":" + outputTokens + "}}}";
        File.WriteAllText(Path.Combine(project, "session.jsonl"), line + "\n");
    }

    /// <summary>A desktop history whose samples were all taken under <paramref name="org"/>, recently.</summary>
    private string WriteDesktopHistory(string org)
    {
        var now = DateTimeOffset.UtcNow;
        long Ms(int minutesAgo) => now.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds();
        Directory.CreateDirectory(_scratch);
        var path = Path.Combine(_scratch, "plan-usage-history.json");
        File.WriteAllText(path, $$"""
            {
              "version": 2,
              "samples": [
                { "t": {{Ms(65)}}, "org": "{{org}}", "u": { "fh": 10, "sd": 20 } },
                { "t": {{Ms(35)}}, "org": "{{org}}", "u": { "fh": 15, "sd": 21 } },
                { "t": {{Ms(5)}},  "org": "{{org}}", "u": { "fh": 18, "sd": 22 } }
              ]
            }
            """);
        return path;
    }

    private static HttpResponseMessage RateLimited(int retryAfterSeconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{\"error\":{\"type\":\"rate_limit_error\"}}", Encoding.UTF8, "application/json"),
        };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
        return response;
    }

    /// <summary>Answers every call from the factory and counts them. Never reaches a socket.</summary>
    private sealed class CountingHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(respond());
        }
    }
}

/// <summary>
/// The default folder's unchanged treatment of the desktop history. Separate because the
/// default folder follows <c>CLAUDE_CONFIG_DIR</c>, which this test points at an empty temp
/// directory so the developer's real usage cache cannot win the merge.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class ClaudeDefaultFolderDesktopHistoryTests : IDisposable
{
    private readonly string _scratch = Path.Combine(
        Path.GetTempPath(), "vibemeter-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }

    [Fact]
    public async Task TheDefaultFolder_StillUsesTheDesktopHistoryWhateverItsOrganisation()
    {
        // Unchanged behaviour for every existing install: the default folder has always
        // treated the desktop history as its own, whoever the desktop app is signed in to.
        var configDir = Path.Combine(_scratch, "default");
        Directory.CreateDirectory(configDir);
        var history = Path.Combine(_scratch, "plan-usage-history.json");
        var now = DateTimeOffset.UtcNow;
        File.WriteAllText(history, $$"""
            { "samples": [ { "t": {{now.AddMinutes(-5).ToUnixTimeMilliseconds()}}, "org": "some-other-org", "u": { "fh": 18, "sd": 22 } } ] }
            """);

        var saved = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", configDir);
            var folder = ClaudeConfigFolder.Default().WithDesktopHistoryPath(history);

            var snapshot = await ClaudeUsageSources.ReadBestAsync(null, folder, organizationUuid: "not-that-org");

            Assert.NotNull(snapshot);
            Assert.Equal(ClaudeUsageSource.DesktopHistory, snapshot!.Source);
            Assert.True(new ClaudeAuth(folder).IsConfigured);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", saved);
        }
    }
}
