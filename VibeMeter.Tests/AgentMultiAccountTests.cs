using VibeMeter.Agent;
using VibeMeter.Core;
using VibeMeter.Providers.Claude;
using VibeMeter.Publishing;
using Xunit;

namespace VibeMeter.Tests;

/// <summary>
/// The agent reading several Claude folders (<c>VIBEMETER_CLAUDE_ACCOUNTS</c>): one provider
/// per folder, each publishing as its own account in its own document, with the cycle's
/// outcome — and so <c>--once</c>'s exit code — the worst of the documents', and a dry-run
/// that shows every document and tells the accounts apart.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class AgentMultiAccountTests : IDisposable
{
    private static readonly Uri ApiBaseUrl = new("https://api.example.com");

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "vibemeter-tests",
        Guid.NewGuid().ToString("N"));

    private readonly OfflineQueue _queue;

    public AgentMultiAccountTests()
    {
        _queue = new OfflineQueue(Path.Combine(_directory, "offline-queue"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory on the test machine is harmless.
        }
    }

    // ---- Providers -------------------------------------------------------------------

    [Fact]
    public void WithNoClaudeList_TheAgentBuildsTheOneDefaultClaudeProvider()
    {
        var providers = Program.CreateProviders(Config());

        Assert.Equal(["claude", "codex", "zai", "google"], providers.Select(provider => provider.InstanceKey));
        var claude = Assert.IsType<ClaudeProvider>(providers[0]);
        Assert.True(claude.Folder.IsDefault);
        Assert.Null(claude.AccountLabel);
    }

    [Fact]
    public void WithAClaudeList_TheAgentBuildsOneClaudeProviderPerFolder_InListOrder()
    {
        var work = Path.Combine(_directory, "work");
        var home = Path.Combine(_directory, "home");
        var config = Config() with
        {
            ClaudeAccounts = [new ClaudeAccountSpec(work, "webcoda"), new ClaudeAccountSpec(home, "personal")],
        };

        var providers = Program.CreateProviders(config);

        Assert.Equal(
            ["claude", "claude@personal", "codex", "zai", "google"],
            providers.Select(provider => provider.InstanceKey));
        Assert.Equal(["claude", "claude"], providers.Take(2).Select(provider => provider.Id));
        Assert.Equal(["webcoda", "personal"], providers.Take(2).Select(provider => provider.AccountLabel));
        Assert.Equal(work, ((ClaudeProvider)providers[0]).Folder.ConfigDir);
        Assert.Equal(home, ((ClaudeProvider)providers[1]).Folder.ConfigDir);
    }

    [Fact]
    public void TheStartupLine_NamesEachClaudeAccount()
    {
        IUsageProvider[] providers =
        [
            new StubProvider(Live("claude", "webcoda"), "claude"),
            new StubProvider(Live("claude", "personal"), "claude@personal"),
            new StubProvider(Live("codex"), "codex"),
        ];

        Assert.Equal("claude (webcoda), claude (personal), codex", AgentHost.DescribeProviders(providers));
    }

    [Fact]
    public void AFailedFetch_IsReportedUnderTheFailingAccount()
    {
        var error = ProviderCollector.ErrorUsage(new ThrowingProvider("personal", "claude@personal"));

        Assert.Equal(ProviderState.Error, error.State);
        Assert.Equal("claude", error.ProviderId);
        Assert.Equal("personal", error.AccountLabel);
        Assert.Equal("claude@personal", error.InstanceKey);
    }

    // ---- Cycle outcome ---------------------------------------------------------------

    [Fact]
    public async Task TwoClaudeAccounts_PublishTwoDocuments_AndTheCycleIsPublished()
    {
        var publisher = new ScriptedPublisher();
        var host = CreateHost(publisher, TwoAccounts());

        var outcome = await host.RunOneCycleAsync(CancellationToken.None);

        Assert.Equal(CycleOutcome.Published, outcome);
        Assert.Equal(0, Program.OnceExitCode(outcome));
        Assert.Equal(2, publisher.Documents.Count);
        Assert.Contains("\"accountLabel\":\"personal\"", publisher.Documents[1]);
    }

    [Fact]
    public async Task ARejectedSecondDocument_MakesTheWholeCycleRejected()
    {
        var publisher = new ScriptedPublisher(PublishOutcome.Success, PublishOutcome.PermanentFailure);
        var host = CreateHost(publisher, TwoAccounts());

        var outcome = await host.RunOneCycleAsync(CancellationToken.None);

        Assert.Equal(CycleOutcome.RejectedPermanently, outcome);
        Assert.NotEqual(0, Program.OnceExitCode(outcome));
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task AnUnreachableApi_QueuesEveryDocument_AfterOnlyOneAttempt()
    {
        var publisher = new ScriptedPublisher(PublishOutcome.TransientFailure);
        var host = CreateHost(publisher, TwoAccounts());

        var outcome = await host.RunOneCycleAsync(CancellationToken.None);

        Assert.Equal(CycleOutcome.QueuedForLater, outcome);
        Assert.Single(publisher.Documents);
        Assert.Equal(2, _queue.Count);
    }

    [Fact]
    public async Task ASecondAccountWhoseFetchThrows_IsPublishedAsAnErrorUnderItsOwnLabel()
    {
        var publisher = new ScriptedPublisher();
        var host = CreateHost(
            publisher,
            new StubProvider(Live("claude", "webcoda"), "claude"),
            new ThrowingProvider("personal", "claude@personal"));

        Assert.Equal(CycleOutcome.Published, await host.RunOneCycleAsync(CancellationToken.None));

        Assert.Equal(2, publisher.Documents.Count);
        Assert.Contains("\"accountLabel\":\"webcoda\"", publisher.Documents[0]);
        Assert.Contains("\"state\":\"error\"", publisher.Documents[1]);
        Assert.Contains("\"accountLabel\":\"personal\"", publisher.Documents[1]);
    }

    // ---- Dry-run ---------------------------------------------------------------------

    [Fact]
    public async Task DryRun_PrintsEveryDocument_AndSummarisesEachAccountSeparately()
    {
        var (exitCode, output) = await DryRun(
            new StubProvider(Live("claude", "webcoda", gauges: 1), "claude"),
            new StubProvider(Live("claude", "personal", gauges: 3), "claude@personal"),
            new StubProvider(Live("codex"), "codex"));

        Assert.Equal(0, exitCode);
        Assert.Contains("Snapshot document 1 of 2", output);
        Assert.Contains("Snapshot document 2 of 2 (account 'personal')", output);
        Assert.Contains("\"accountLabel\": \"personal\"", output);
        Assert.Contains("Would POST 2 documents to", output);

        var lines = output.Split(Environment.NewLine);
        Assert.Contains(lines, line => line.TrimStart().StartsWith("claude (webcoda)", StringComparison.Ordinal)
                                       && line.Contains("gauges=1", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.TrimStart().StartsWith("claude (personal)", StringComparison.Ordinal)
                                       && line.Contains("gauges=3", StringComparison.Ordinal));
        Assert.Contains("DRY-RUN OK - 3 of 3 provider report(s) would be published (0 omitted as stale, 0 dropped while mapping)", output);
    }

    [Fact]
    public async Task DryRun_MatchesEachAccountToItsOwnOmission()
    {
        var (exitCode, output) = await DryRun(
            new StubProvider(FileDerived("webcoda", DateTimeOffset.UtcNow.AddMinutes(-1)), "claude"),
            new StubProvider(FileDerived("personal", DateTimeOffset.UtcNow.AddHours(-3)), "claude@personal"));

        Assert.Equal(0, exitCode);
        var lines = output.Split(Environment.NewLine);
        Assert.Contains(lines, line => line.TrimStart().StartsWith("claude (personal)", StringComparison.Ordinal)
                                       && line.Contains("OMITTED by the freshness gate - its underlying data was observed", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.TrimStart().StartsWith("claude (webcoda)", StringComparison.Ordinal)
                                       && line.Contains("would be published", StringComparison.Ordinal));
        Assert.DoesNotContain("Snapshot document", output);
        Assert.Contains("DRY-RUN OK - 1 of 2 provider report(s) would be published (1 omitted as stale, 0 dropped while mapping)", output);
    }

    [Fact]
    public async Task DryRun_CountsAnUnlabelledSecondReportAsDroppedWhileMapping()
    {
        var (_, output) = await DryRun(
            new StubProvider(Live("claude", "webcoda"), "claude"),
            new StubProvider(Live("claude", null), "claude-copy"));

        Assert.Contains("dropped while mapping (duplicate id or account, or provider limit)", output);
        Assert.Contains("DRY-RUN OK - 1 of 2 provider report(s) would be published (0 omitted as stale, 1 dropped while mapping)", output);
    }

    // ---- Helpers ---------------------------------------------------------------------

    private AgentConfig Config() =>
        new(ApiBaseUrl, TimeSpan.FromMinutes(5), _queue.DirectoryPath, AgentConfig.DefaultStalenessThreshold);

    private static IUsageProvider[] TwoAccounts() =>
    [
        new StubProvider(Live("claude", "webcoda"), "claude"),
        new StubProvider(Live("codex"), "codex"),
        new StubProvider(Live("claude", "personal"), "claude@personal"),
    ];

    private AgentHost CreateHost(ISnapshotPublisher publisher, params IUsageProvider[] providers) =>
        new(Config(), providers, new SnapshotMapper(), publisher, _queue);

    private async Task<(int ExitCode, string Output)> DryRun(params IUsageProvider[] providers)
    {
        var writer = new StringWriter();
        var runner = new DryRunRunner(Config(), providers, new SnapshotMapper(), new ScriptedPublisher(), writer);
        var exitCode = await runner.RunAsync(CancellationToken.None);
        return (exitCode, writer.ToString());
    }

    private static ProviderUsage Live(string id, string? label = null, int gauges = 1) => new()
    {
        ProviderId = id,
        DisplayName = id,
        State = ProviderState.Ok,
        AccountLabel = label,
        Gauges = Enumerable.Range(1, gauges)
            .Select(index => new UsageGauge($"g{index}", $"Gauge {index}", null, 50, null))
            .ToList(),
    };

    private static ProviderUsage FileDerived(string label, DateTimeOffset observedAt) => new()
    {
        ProviderId = "claude",
        DisplayName = "Claude Code",
        State = ProviderState.Ok,
        AccountLabel = label,
        SourceObservedAt = observedAt,
        Gauges = [new UsageGauge("g", "Gauge", null, 50, null)],
    };

    private sealed class StubProvider(ProviderUsage result, string instanceKey) : IUsageProvider
    {
        public string Id => result.ProviderId;

        public string DisplayName => result.DisplayName;

        public string InstanceKey => instanceKey;

        public string? AccountLabel => result.AccountLabel;

        public Task<ProviderUsage> FetchAsync() => Task.FromResult(result);
    }

    private sealed class ThrowingProvider(string accountLabel, string instanceKey) : IUsageProvider
    {
        public string Id => "claude";

        public string DisplayName => "Claude Code";

        public string InstanceKey => instanceKey;

        public string? AccountLabel => accountLabel;

        public Task<ProviderUsage> FetchAsync() => throw new InvalidOperationException("synthetic failure");
    }

    /// <summary>Answers each post with the next scripted outcome; Success once the script runs out.</summary>
    private sealed class ScriptedPublisher(params PublishOutcome[] script) : ISnapshotPublisher
    {
        public List<string> Documents { get; } = new();

        public Task<PublishResult> PublishAsync(string document, CancellationToken cancellationToken)
        {
            var outcome = Documents.Count < script.Length ? script[Documents.Count] : PublishOutcome.Success;
            Documents.Add(document);
            return Task.FromResult(new PublishResult(outcome, outcome == PublishOutcome.Success ? 200 : 400, "stub"));
        }
    }
}
