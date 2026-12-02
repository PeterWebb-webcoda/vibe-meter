using VibeMeter.Core;

namespace VibeMeter.Agent;

/// <summary>
/// The collection half of an agent cycle: fetch every registered provider in
/// parallel and hand the reports on. Deliberately the agent's own — a headless
/// daemon polls the whole registry on a timer, whereas the tray app fetches
/// only the providers the user enabled and updates each card as its own fetch
/// lands, so there is no collection behaviour worth sharing between them. What
/// both hosts do share begins one step later, at
/// <see cref="VibeMeter.Publishing.SnapshotPublishCycle"/>.
/// </summary>
internal sealed class ProviderCollector
{
    // A provider that neither returns nor throws within this window is reported
    // as an error for the cycle, keeping the interval honest. (IUsageProvider.
    // FetchAsync predates the agent and takes no CancellationToken.)
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(60);

    private readonly IReadOnlyList<IUsageProvider> _providers;

    // One line when a provider starts reading from a fallback source, one when the reason
    // changes, one when it recovers — and silence on the cycles in between. See
    // ProviderUsage.SourceDiagnostic for why a working fallback still needs saying.
    private readonly VibeMeter.Publishing.SourceDiagnosticTracker _sourceDiagnostics = new();

    public ProviderCollector(IReadOnlyList<IUsageProvider> providers)
    {
        _providers = providers;
    }

    /// <summary>
    /// One collection pass, in registry order. A null result means the cycle
    /// could not collect at all; the reason is already logged. A single
    /// provider failing is not that: it reports an error result and the cycle
    /// carries on with the rest.
    /// </summary>
    internal async Task<IReadOnlyList<ProviderUsage>?> CollectAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await FetchAllAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AgentLog.Error($"Provider collection failed: {ex.Message}");
            return null;
        }
    }

    private async Task<List<ProviderUsage>> FetchAllAsync(CancellationToken cancellationToken)
    {
        var fetches = _providers.Select(async provider =>
        {
            try
            {
                // WaitAsync both bounds a hung provider and lets shutdown
                // interrupt an in-flight fetch despite FetchAsync taking no token.
                var usage = await provider.FetchAsync().WaitAsync(FetchTimeout, cancellationToken);

                if (_sourceDiagnostics.NoteChange(usage) is { } sourceNote)
                {
                    AgentLog.Warn(sourceNote);
                }

                return usage;
            }
            catch (TimeoutException)
            {
                AgentLog.Error($"{Publishing.ProviderNames.Describe(provider.Id, provider.AccountLabel)} did not respond within {FetchTimeout.TotalSeconds:0}s.");
                return ErrorUsage(provider);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Providers promise not to throw for expected conditions; this is
                // the belt-and-braces path so one rogue provider can never end the process.
                AgentLog.Error($"{Publishing.ProviderNames.Describe(provider.Id, provider.AccountLabel)} fetch failed: {ex.Message}");
                return ErrorUsage(provider);
            }
        });

        return [.. await Task.WhenAll(fetches)];
    }

    /// <summary>
    /// The report for a provider that timed out or threw. Stamped with the instance's account
    /// label and key: a second Claude folder's failure must be reported under ITS account,
    /// not land in the primary's slot (or be dropped as a duplicate of it).
    /// </summary>
    internal static ProviderUsage ErrorUsage(IUsageProvider provider) => new()
    {
        ProviderId = provider.Id,
        DisplayName = provider.DisplayName,
        State = ProviderState.Error,
        AccountLabel = provider.AccountLabel,
        InstanceKey = provider.InstanceKey,
        AccountKey = provider.AccountKey,
    };
}
