using System.Text.Json;
using VibeMeter.Core;
using VibeMeter.Publishing;

namespace VibeMeter.Agent;

/// <summary>
/// Fills the agent's publisher seat on a --dry-run without any quiet way to
/// publish: if a dry-run path ever tries to send a snapshot, this throws and
/// the run fails loudly. Production wiring puts this in the seat; tests put a
/// recording publisher there instead and assert nothing ever reached it.
/// </summary>
public sealed class NeverPublishPublisher : ISnapshotPublisher
{
    public Task<PublishResult> PublishAsync(string document, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A dry-run must never publish - reaching the publisher is a bug.");
}

/// <summary>
/// Implements <c>--dry-run</c>: one pass through the same
/// <see cref="ProviderCollector"/> and <see cref="SnapshotComposer"/> the
/// daemon uses, then a human-readable report. Nothing is published, the
/// offline queue is never touched (neither of those can reach it — this path
/// never builds one), and no access token is read — a dry-run
/// works on a machine with no authentication configured at all, which is the
/// point: verifying collection before auth exists.
/// </summary>
/// <remarks>
/// SECURITY (hard rule): the report contains the MAPPED snapshot and a
/// per-provider summary (ids, wire states, gauge counts, freshness verdicts)
/// only — never the bearer token, provider credentials, or raw provider
/// responses. There is deliberately no switch that dumps raw provider data.
/// </remarks>
public sealed class DryRunRunner
{
    // Pretty-printed for humans. Values and field order are identical to the
    // wire document; only whitespace differs, and the report says so.
    private static readonly JsonSerializerOptions PrettyOptions = new(SnapshotJson.Options)
    {
        WriteIndented = true,
    };

    private readonly AgentConfig _config;
    private readonly IReadOnlyList<IUsageProvider> _providers;
    private readonly SnapshotMapper _mapper;

    public DryRunRunner(
        AgentConfig config,
        IReadOnlyList<IUsageProvider> providers,
        SnapshotMapper mapper,
        ISnapshotPublisher publisher,
        TextWriter output)
    {
        _config = config;
        _providers = providers;
        _mapper = mapper;
        Publisher = publisher;
        Output = output;
    }

    /// <summary>
    /// The publisher seat, exposed so tests can drive this exact path with a
    /// recording publisher and assert it was never invoked. A dry-run never
    /// calls it: production fills the seat with <see cref="NeverPublishPublisher"/>.
    /// </summary>
    public ISnapshotPublisher Publisher { get; }

    /// <summary>Where the report is written; Console.Out in production.</summary>
    public TextWriter Output { get; }

    /// <summary>
    /// Collects and reports. Returns 0 when at least one provider report would
    /// be published, and non-zero when none would (including when collection
    /// failed outright) - usable as a scripted health check.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await Output.WriteLineAsync(
            $"VibeMeter agent dry-run - collecting from {_providers.Count} provider(s); " +
            "nothing will be published and no token is required.");

        // Built before collecting, as the daemon host builds its own: the gate
        // validates the staleness threshold in its constructor, and a bad one
        // should fail the run before four providers are fetched for nothing.
        var composer = new SnapshotComposer(_mapper, _config.StalenessThreshold, AgentPublishLog.Instance);

        var usages = await new ProviderCollector(_providers).CollectAsync(cancellationToken);
        var collected = usages is null ? null : composer.Compose(usages);
        if (collected is null)
        {
            await Output.WriteLineAsync("DRY-RUN FAILED - collection failed, so no snapshot could be produced at all.");
            return 1;
        }

        WriteReport(collected);
        return collected.Documents.Any(document => document.Request.Providers?.Count > 0) ? 0 : 1;
    }

    private void WriteReport(CycleCollection collected)
    {
        // Every document that would actually be sent: the primary, plus one per further
        // account of a provider that reported several (two Claude folders). A further
        // document only exists to carry a report, so the filter only ever hides an empty
        // primary - which the cycle would not send either.
        var documents = collected.Documents
            .Select((document, index) => (Document: document, Index: index))
            .Where(entry => entry.Index == 0 || entry.Document.Request.Providers?.Count > 0)
            .ToList();
        var several = documents.Count > 1;

        foreach (var (document, index) in documents)
        {
            Output.WriteLine();
            Output.WriteLine(several
                ? $"Snapshot document {index + 1} of {documents.Count}{DescribeAccounts(document, index)} that WOULD be published " +
                  "(pretty-printed for readability - the wire document is exactly this JSON without indentation, so only whitespace differs):"
                : "Snapshot that WOULD be published (pretty-printed for readability - the wire document is " +
                  "exactly this JSON without indentation, so only whitespace differs):");
            Output.WriteLine(JsonSerializer.Serialize(document.Request, PrettyOptions));
        }

        Output.WriteLine();
        Output.WriteLine(_config.ApiBaseUrl is { } apiBaseUrl
            ? $"Would POST {(several ? $"{documents.Count} documents " : "")}to {apiBaseUrl} - nothing was sent."
            : "No API base URL configured - nothing could be sent even outside a dry-run.");

        if (collected.Freshness.Notes.Count > 0)
        {
            Output.WriteLine();
            Output.WriteLine("Freshness notes:");
            foreach (var note in collected.Freshness.Notes)
            {
                Output.WriteLine($"  {note}");
            }
        }

        var warnings = collected.Documents.SelectMany(document => document.Warnings).ToList();
        if (warnings.Count > 0)
        {
            Output.WriteLine();
            Output.WriteLine("Mapping warnings:");
            foreach (var warning in warnings)
            {
                Output.WriteLine($"  {warning}");
            }
        }

        Output.WriteLine();
        Output.WriteLine("Per-provider summary:");

        // Matched by (provider id, account label): two Claude folders share the id, and
        // matching by id alone would describe both reports with the first one's entry.
        // The label is the one the mapper publishes the report under, by the mapper's own
        // rule, so the match cannot drift from what was actually mapped.
        var wouldPublish = new Dictionary<(string ProviderId, string? AccountLabel), ProviderSnapshot>();
        foreach (var (document, _) in documents)
        {
            foreach (var provider in document.Request.Providers ?? [])
            {
                if (provider.ProviderId is not null)
                {
                    wouldPublish.TryAdd((provider.ProviderId, provider.AccountLabel), provider);
                }
            }
        }

        // The gate keeps or drops whole reports; matching by instance keeps the
        // summary honest even if two reports ever shared a provider id.
        var keptByGate = new HashSet<ProviderUsage>(collected.Freshness.Publishable);

        foreach (var usage in collected.Collected)
        {
            if (usage is null)
            {
                continue;
            }

            var name = ProviderNames.Short(usage.ProviderId, usage.AccountLabel);
            if (!keptByGate.Contains(usage))
            {
                Output.WriteLine(
                    $"  {name,-16} OMITTED by the freshness gate - {DescribeOmission(usage, collected.Freshness.Omissions)}");
                continue;
            }

            if (wouldPublish.Remove((usage.ProviderId, _mapper.LabelFor(usage)), out var snapshot))
            {
                // Name the surface the figures came from, when the provider has more than
                // one. Without it a dry-run cannot tell a live reading from a file that
                // happened to be fresh: the CLI cache yields the same state, the same gauge
                // count and the same plan label as the usage endpoint, and "the agent works"
                // was once concluded from exactly that line while the live source was in
                // fact failing on every attempt.
                Output.WriteLine(
                    $"  {name,-16} state={snapshot.State,-16} gauges={snapshot.Gauges?.Count ?? 0}  would be published{DescribeSource(usage)}");
            }
            else
            {
                Output.WriteLine(
                    $"  {name,-16} kept by the freshness gate but dropped while mapping (duplicate id or account, or provider limit) - see the mapping warnings above.");
            }
        }

        var collectedCount = collected.Collected.Count(usage => usage is not null);
        var publishedCount = documents.Sum(entry => entry.Document.Request.Providers?.Count ?? 0);
        var omittedCount = collected.Freshness.Omissions.Count;
        var droppedCount = Math.Max(0, collectedCount - publishedCount - omittedCount);

        Output.WriteLine();
        Output.WriteLine(publishedCount > 0
            ? $"DRY-RUN OK - {publishedCount} of {collectedCount} provider report(s) would be published " +
              $"({omittedCount} omitted as stale, {droppedCount} dropped while mapping). Nothing was published."
            : $"DRY-RUN FAILED - 0 of {collectedCount} provider report(s) would be published " +
              $"({omittedCount} omitted as stale, {droppedCount} dropped while mapping), so the agent would publish nothing at all.");
    }

    /// <summary>
    /// " (account 'personal')" for a further document — named by the labels it publishes
    /// under — and nothing for the primary.
    /// </summary>
    private static string DescribeAccounts(MappedSnapshot document, int index)
    {
        if (index == 0)
        {
            return "";
        }

        var labels = (document.Request.Providers ?? [])
            .Select(provider => provider.AccountLabel)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(label => $"'{label}'")
            .ToList();
        return labels.Count == 0 ? "" : $" (account {string.Join(", ", labels)})";
    }

    /// <summary>
    /// " (source: &lt;label&gt;)" for a provider that says which of its sources supplied the
    /// figures; nothing for one with a single source. The label is the provider's own
    /// <see cref="ProviderUsage.SourceLabel"/> — never a path, a header or a token.
    /// </summary>
    private static string DescribeSource(ProviderUsage usage) =>
        string.IsNullOrWhiteSpace(usage.SourceLabel) ? "" : $" (source: {usage.SourceLabel})";

    /// <summary>The gate's omission lines all start "Provider '&lt;id&gt;' omitted: " —
    /// or "Provider '&lt;id&gt;' (&lt;label&gt;) omitted: " for a report with its own account
    /// label, which is what keeps two Claude folders' omissions apart here; the summary shows
    /// the reason without the prefix.</summary>
    private static string DescribeOmission(ProviderUsage usage, IReadOnlyList<string> omissions)
    {
        var prefix = FreshnessGate.OmissionPrefix(usage);
        var match = omissions.FirstOrDefault(omission => omission.StartsWith(prefix, StringComparison.Ordinal));
        return match is null
            ? "its underlying data is older than the staleness threshold."
            : match[prefix.Length..];
    }
}
