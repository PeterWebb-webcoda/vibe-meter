using VibeMeter.Core;
using VibeMeter.Publishing;
using Xunit;
using static VibeMeter.Tests.Publishing.MultiAccountMappingTests;

namespace VibeMeter.Tests.Publishing;

/// <summary>
/// A cycle that publishes several documents — one per further account of a provider that
/// reported several. One policy decision covers them all; each document is posted, keyed and
/// queued on its own; a failure that would only repeat is not waited out once per document;
/// and the cycle reports the worst of what became of them.
/// </summary>
public sealed class MultiAccountPublishCycleTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "vibemeter-tests",
        Guid.NewGuid().ToString("N"));

    private readonly OfflineQueue _queue;
    private readonly RecordingLog _log = new();

    public MultiAccountPublishCycleTests()
    {
        _queue = new OfflineQueue(_directory);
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

    private static ProviderUsage[] TwoClaudeAccounts(int personalPercent = 50) =>
    [
        Usage("claude", label: "webcoda"),
        Usage("codex"),
        Usage("claude", label: "personal", percent: personalPercent),
    ];

    [Fact]
    public async Task TwoAccountsOfOneProvider_ArePostedAsTwoDocuments_WithTheirOwnIdempotencyKeys()
    {
        var publisher = new ScriptedPublisher();
        var cycle = CreateCycle(publisher, policy: null);

        Assert.Equal(CycleOutcome.Published, await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None));

        Assert.Equal(2, publisher.Documents.Count);
        Assert.Contains("\"accountLabel\":\"webcoda\"", publisher.Documents[0]);
        Assert.Contains("\"providerId\":\"codex\"", publisher.Documents[0]);
        Assert.Contains("\"accountLabel\":\"personal\"", publisher.Documents[1]);
        Assert.DoesNotContain("codex", publisher.Documents[1]);
        Assert.NotEqual(IdempotencyKey.For(publisher.Documents[0]), IdempotencyKey.For(publisher.Documents[1]));
    }

    [Fact]
    public async Task OneAccountPerProvider_StillPostsExactlyOneDocument()
    {
        var publisher = new ScriptedPublisher();
        var cycle = CreateCycle(publisher, policy: null);

        Assert.Equal(CycleOutcome.Published, await cycle.PublishAsync([Usage("claude"), Usage("codex")], CancellationToken.None));

        Assert.Single(publisher.Documents);
        var published = Assert.Single(_log.Lines, line => line.StartsWith("INFO Published snapshot", StringComparison.Ordinal));
        Assert.StartsWith("INFO Published snapshot for 2 provider(s) in ", published);
    }

    [Fact]
    public async Task ThePolicyDecidesOncePerCycle_SoUnchangedFiguresSkipEveryDocument()
    {
        var publisher = new ScriptedPublisher();
        var store = new CountingStore();
        var cycle = CreateCycle(publisher, new PublishPolicy(store));

        Assert.Equal(CycleOutcome.Published, await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None));
        Assert.Equal(1, store.Writes);
        Assert.StartsWith("f2-", store.Read().Fingerprint);

        Assert.Equal(CycleOutcome.SkippedByPolicy, await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None));
        Assert.Equal(2, publisher.Documents.Count);
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task AChangeInOneAccount_RepublishesEveryDocument()
    {
        // All or none: an account whose figures did not change still gets its observedAt
        // refreshed, rather than falling behind the one that did.
        var publisher = new ScriptedPublisher();
        var store = new CountingStore();
        var cycle = CreateCycle(publisher, new PublishPolicy(store));

        await cycle.PublishAsync(TwoClaudeAccounts(personalPercent: 50), CancellationToken.None);

        // Past the minimum interval, so only the figures decide.
        store.Write(store.Read() with { LastPublishedAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
        Assert.Equal(CycleOutcome.Published, await cycle.PublishAsync(TwoClaudeAccounts(personalPercent: 49), CancellationToken.None));

        Assert.Equal(4, publisher.Documents.Count);
    }

    [Fact]
    public async Task AfterATransientFailure_TheRemainingDocumentsAreQueuedWithoutANetworkCall()
    {
        var publisher = new ScriptedPublisher(PublishOutcome.TransientFailure);
        var cycle = CreateCycle(publisher, policy: null);

        Assert.Equal(CycleOutcome.QueuedForLater, await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None));

        Assert.Single(publisher.Documents);
        Assert.Equal(2, _queue.Count);
        Assert.Contains(_log.Lines, line => line.Contains("queued without an attempt", StringComparison.Ordinal)
                                            && line.Contains("'personal'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AfterAnAuthFailure_TheRemainingDocumentsAreQueuedWithoutANetworkCall()
    {
        var publisher = new ScriptedPublisher(PublishOutcome.AuthFailure);
        var cycle = CreateCycle(publisher, policy: null);

        Assert.Equal(CycleOutcome.QueuedForLater, await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None));

        Assert.Single(publisher.Documents);
        Assert.Equal(2, _queue.Count);
    }

    [Fact]
    public async Task ARejectedDocument_DoesNotStopTheNext_AndTheCycleReportsTheRejection()
    {
        // A refusal is about one document's content, not the connection, so the next
        // document is still worth posting.
        var publisher = new ScriptedPublisher(PublishOutcome.PermanentFailure, PublishOutcome.Success);
        var cycle = CreateCycle(publisher, policy: null);

        Assert.Equal(CycleOutcome.RejectedPermanently, await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None));

        Assert.Equal(2, publisher.Documents.Count);
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task OnePublishedAndOneQueued_IsQueuedForLater()
    {
        var publisher = new ScriptedPublisher(PublishOutcome.Success, PublishOutcome.TransientFailure);
        var cycle = CreateCycle(publisher, policy: null);

        Assert.Equal(CycleOutcome.QueuedForLater, await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None));

        Assert.Equal(2, publisher.Documents.Count);
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task TheFurtherDocumentsLogLines_NameItsAccount()
    {
        var publisher = new ScriptedPublisher();
        var cycle = CreateCycle(publisher, policy: null);

        await cycle.PublishAsync(TwoClaudeAccounts(), CancellationToken.None);

        var published = _log.Lines.Where(line => line.StartsWith("INFO Published snapshot", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, published.Count);
        Assert.DoesNotContain("account", published[0]);
        Assert.Contains("under account 'personal'", published[1]);
    }

    [Fact]
    public async Task TheFlush_SendsEveryQueuedDocumentOfACycle()
    {
        var failing = new ScriptedPublisher(PublishOutcome.TransientFailure);
        await CreateCycle(failing, policy: null).PublishAsync(TwoClaudeAccounts(), CancellationToken.None);
        Assert.Equal(2, _queue.Count);

        var healthy = new ScriptedPublisher();
        await CreateCycle(healthy, policy: null).FlushQueueAsync(CancellationToken.None);

        Assert.Equal(0, _queue.Count);
        Assert.Equal(2, healthy.Documents.Count);
        Assert.Contains(healthy.Documents, document => document.Contains("\"accountLabel\":\"personal\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStaleSecondAccount_IsOmittedOnItsOwn_AndTheRestStillPublish()
    {
        var publisher = new ScriptedPublisher();
        var cycle = CreateCycle(publisher, policy: null);
        var stale = new ProviderUsage
        {
            ProviderId = "claude",
            DisplayName = "Claude Code",
            State = ProviderState.Ok,
            AccountLabel = "personal",
            SourceObservedAt = DateTimeOffset.UtcNow.AddHours(-3),
            Gauges = [new UsageGauge("g", "Gauge", null, 50, null)],
        };

        Assert.Equal(CycleOutcome.Published, await cycle.PublishAsync([Usage("claude", label: "webcoda"), stale], CancellationToken.None));

        Assert.Single(publisher.Documents);
        Assert.Contains(_log.Lines, line => line.StartsWith("WARN Provider 'claude' (personal) omitted: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Worse_RanksRejectionAboveQueuedAbovePublished()
    {
        Assert.Equal(CycleOutcome.RejectedPermanently, SnapshotPublishCycle.Worse(CycleOutcome.QueuedForLater, CycleOutcome.RejectedPermanently));
        Assert.Equal(CycleOutcome.RejectedPermanently, SnapshotPublishCycle.Worse(CycleOutcome.RejectedPermanently, CycleOutcome.QueuedForLater));
        Assert.Equal(CycleOutcome.QueuedForLater, SnapshotPublishCycle.Worse(CycleOutcome.Published, CycleOutcome.QueuedForLater));
        Assert.Equal(CycleOutcome.QueuedForLater, SnapshotPublishCycle.Worse(CycleOutcome.QueuedForLater, CycleOutcome.Published));
        Assert.Equal(CycleOutcome.Published, SnapshotPublishCycle.Worse(CycleOutcome.Published, CycleOutcome.Published));
    }

    [Fact]
    public void TheOfflineQueue_KeepsTwoDocumentsThatShareAnObservedAt()
    {
        var observedAt = DateTimeOffset.UtcNow;
        var documents = new SnapshotMapper().MapDocuments(
            [Usage("claude", label: "a"), Usage("claude", label: "b")],
            observedAt);

        Assert.True(_queue.Enqueue(documents[0].Json, observedAt));
        Assert.True(_queue.Enqueue(documents[1].Json, observedAt));
        Assert.False(_queue.Enqueue(documents[1].Json, observedAt));

        Assert.Equal(2, _queue.Count);
    }

    private SnapshotPublishCycle CreateCycle(ISnapshotPublisher publisher, PublishPolicy? policy) => new(
        new SnapshotComposer(new SnapshotMapper(), TimeSpan.FromMinutes(20), _log),
        publisher,
        _queue,
        _log,
        policy);

    /// <summary>Answers each post with the next scripted outcome; Success once the script runs out.</summary>
    private sealed class ScriptedPublisher(params PublishOutcome[] script) : ISnapshotPublisher
    {
        public List<string> Documents { get; } = new();

        public Task<PublishResult> PublishAsync(string document, CancellationToken cancellationToken)
        {
            var outcome = Documents.Count < script.Length ? script[Documents.Count] : PublishOutcome.Success;
            Documents.Add(document);
            return Task.FromResult(new PublishResult(
                outcome,
                outcome switch
                {
                    PublishOutcome.Success => 200,
                    PublishOutcome.AuthFailure => 401,
                    PublishOutcome.PermanentFailure => 400,
                    _ => 503,
                },
                "stub"));
        }
    }

    private sealed class CountingStore : IPublishPolicyStore
    {
        private PublishPolicyState _state = PublishPolicyState.None;

        public int Writes { get; private set; }

        public PublishPolicyState Read() => _state;

        public void Write(PublishPolicyState state)
        {
            Writes++;
            _state = state;
        }
    }

    private sealed class RecordingLog : IPublishLog
    {
        public List<string> Lines { get; } = new();

        public void Info(string message) => Lines.Add("INFO " + message);

        public void Warn(string message) => Lines.Add("WARN " + message);

        public void Error(string message) => Lines.Add("ERROR " + message);
    }
}

/// <summary>
/// Per-account state in the freshness gate, the source-diagnostic tracker and the roster:
/// two Claude folders share the provider id <c>claude</c>, and state keyed by id alone would
/// make them overwrite, mask or drop each other.
/// </summary>
public sealed class MultiAccountStateTests
{
    [Fact]
    public void TheFreshnessGate_OmitsEachAccountOnItsOwn_AndNamesItsLabel()
    {
        var gate = new FreshnessGate(TimeSpan.FromMinutes(20));
        var now = DateTimeOffset.UtcNow;

        var result = gate.Apply(
            [FileDerived("webcoda", now.AddMinutes(-1)), FileDerived("personal", now.AddHours(-2))],
            now);

        Assert.Equal(["webcoda"], result.Publishable.Select(usage => usage.AccountLabel));
        var omission = Assert.Single(result.Omissions);
        Assert.StartsWith("Provider 'claude' (personal) omitted: ", omission);
    }

    [Fact]
    public void TheFreshnessGate_WithoutALabel_KeepsItsOmissionText()
    {
        var now = DateTimeOffset.UtcNow;

        var result = new FreshnessGate(TimeSpan.FromMinutes(20)).Apply([FileDerived(null, now.AddHours(-2))], now);

        Assert.StartsWith("Provider 'claude' omitted: its underlying data", Assert.Single(result.Omissions));
    }

    [Fact]
    public void TheFreshnessGate_NotesAnUnmeasurableAccountOncePerAccount()
    {
        var gate = new FreshnessGate(TimeSpan.FromMinutes(20));

        var first = gate.Apply([Unmeasured("webcoda"), Unmeasured("personal")]);
        var second = gate.Apply([Unmeasured("webcoda"), Unmeasured("personal")]);

        Assert.Equal(2, first.Notes.Count);
        Assert.Contains(first.Notes, note => note.StartsWith("Provider 'claude' (personal) reports", StringComparison.Ordinal));
        Assert.Empty(second.Notes);
    }

    [Fact]
    public void TheDiagnosticTracker_DoesNotFlapBetweenTwoAccountsOfOneProvider()
    {
        // One account on a fallback and one on its preferred source: keyed by id alone, the
        // two would overwrite each other and log a line for each on every cycle.
        var tracker = new SourceDiagnosticTracker();
        var fallback = Diagnosed("webcoda", "usage endpoint returned HTTP 429");
        var preferred = Diagnosed("personal", null);

        var firstFallback = tracker.NoteChange(fallback);
        Assert.Null(tracker.NoteChange(preferred));

        for (var cycle = 0; cycle < 3; cycle++)
        {
            Assert.Null(tracker.NoteChange(fallback));
            Assert.Null(tracker.NoteChange(preferred));
        }

        Assert.NotNull(firstFallback);
        Assert.StartsWith("Provider 'claude' (webcoda) is reading from a fallback source", firstFallback);
    }

    [Fact]
    public void TheDiagnosticTracker_NamesTheAccountThatRecovered()
    {
        var tracker = new SourceDiagnosticTracker();
        tracker.NoteChange(Diagnosed("personal", "timed out"));

        var line = tracker.NoteChange(Diagnosed("personal", null));

        Assert.StartsWith("Provider 'claude' (personal) is back on its preferred source", line);
    }

    [Fact]
    public void TheRoster_KeepsBothReportsOfTwoKnownInstancesOfOneProvider()
    {
        var work = new LabelledProvider("claude", null, "claude");
        var home = new LabelledProvider("claude", "personal", "claude@personal");

        var roster = ProviderRoster.IncludingDisabled(
            [Reported(work), Reported(home)],
            [work, home, new LabelledProvider("codex", null, "codex")]);

        Assert.Equal(
            [("claude", ProviderState.Ok), ("claude", ProviderState.Ok), ("codex", ProviderState.Disabled)],
            roster.Select(usage => (usage.ProviderId, usage.State)));
        Assert.Equal(["claude", "claude@personal", "codex"], roster.Select(usage => usage.InstanceKey));
    }

    [Fact]
    public void TheRoster_StatesASwitchedOffSecondAccountUnderItsOwnLabel()
    {
        var work = new LabelledProvider("claude", "webcoda", "claude");
        var home = new LabelledProvider("claude", "personal", "claude@personal");

        var roster = ProviderRoster.IncludingDisabled([Reported(work)], [work, home]);

        Assert.Equal(2, roster.Count);
        var disabled = roster[1];
        Assert.Equal(ProviderState.Disabled, disabled.State);
        Assert.Equal("personal", disabled.AccountLabel);
        Assert.Equal("claude@personal", disabled.InstanceKey);
        Assert.Empty(disabled.Gauges);
    }

    [Fact]
    public void ASwitchedOffSecondAccount_IsPublishedAsDisabledUnderItsOwnLabel()
    {
        var work = new LabelledProvider("claude", "webcoda", "claude");
        var home = new LabelledProvider("claude", "personal", "claude@personal");

        var documents = new SnapshotMapper().MapDocuments(
            ProviderRoster.IncludingDisabled([Reported(work)], [work, home]),
            DateTimeOffset.UtcNow);

        Assert.Equal(2, documents.Count);
        var retracted = documents[1].Request.Providers!.Single();
        Assert.Equal(("personal", "disabled"), (retracted.AccountLabel, retracted.State));
    }

    [Fact]
    public void ASwitchedOffAccount_IsRetractedOnTheStoredAccountItsReadingsUsed_NotAsASeparateLabelOnlyOne()
    {
        // The API keys an account by accountKey when sent, else by label. A retraction sent
        // with the label alone would create a second, label-keyed account beside the real one.
        var work = new LabelledProvider("claude", "webcoda", "claude");
        var home = new LabelledProvider("claude", "personal", "claude@personal", accountKey: "0123456789abcdef");

        var documents = new SnapshotMapper().MapDocuments(
            ProviderRoster.IncludingDisabled([Reported(work)], [work, home]),
            DateTimeOffset.UtcNow);

        var retracted = documents[1].Request.Providers!.Single();
        Assert.Equal(("personal", "0123456789abcdef", "disabled"), (retracted.AccountLabel, retracted.AccountKey, retracted.State));
    }

    private static ProviderUsage FileDerived(string? label, DateTimeOffset observedAt) => new()
    {
        ProviderId = "claude",
        DisplayName = "Claude Code",
        State = ProviderState.Ok,
        AccountLabel = label,
        SourceObservedAt = observedAt,
        Gauges = [new UsageGauge("g", "Gauge", null, 50, null)],
    };

    private static ProviderUsage Unmeasured(string label) => new()
    {
        ProviderId = "claude",
        DisplayName = "Claude Code",
        State = ProviderState.Ok,
        AccountLabel = label,
    };

    private static ProviderUsage Diagnosed(string label, string? diagnostic) => new()
    {
        ProviderId = "claude",
        DisplayName = "Claude Code",
        State = ProviderState.Ok,
        AccountLabel = label,
        SourceLabel = "CLI cache",
        SourceDiagnostic = diagnostic,
    };

    private static ProviderUsage Reported(LabelledProvider provider) => new()
    {
        ProviderId = provider.Id,
        DisplayName = provider.DisplayName,
        State = ProviderState.Ok,
        AccountLabel = provider.AccountLabel,
        InstanceKey = provider.InstanceKey,
        Gauges = [new UsageGauge("g", "Gauge", null, 50, null)],
    };

    private sealed class LabelledProvider(string id, string? accountLabel, string instanceKey, string? accountKey = null) : IUsageProvider
    {
        public string Id => id;

        public string DisplayName => id;

        public string InstanceKey => instanceKey;

        public string? AccountLabel => accountLabel;

        public string? AccountKey => accountKey;

        public Task<ProviderUsage> FetchAsync() => throw new NotSupportedException();
    }
}
