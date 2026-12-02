using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace VibeMeter.Core;

/// <summary>
/// The contract every AI usage provider implements. Each provider knows how to
/// authenticate and fetch its own usage/rate-limit data, returning a normalised
/// <see cref="ProviderUsage"/> envelope that the UI binds to regardless of source.
/// </summary>
public interface IUsageProvider
{
    /// <summary>Stable lowercase identifier, e.g. "codex", "claude", "zai", "google".</summary>
    string Id { get; }

    /// <summary>Human-friendly name shown in the UI, e.g. "Codex".</summary>
    string DisplayName { get; }

    /// <summary>
    /// Identifies this provider INSTANCE within one process: the card key, the settings
    /// toggle key, the registry lookup key and the diagnostics key. Equal to <see cref="Id"/>
    /// for every provider that exists once per machine, which is all of them except Claude
    /// configured with several folders.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Id"/> stays the PUBLISHED provider id — the collection API knows one
    /// <c>claude</c>, however many folders this machine reads — so it cannot also be the
    /// key that tells two cards apart. This is that key.
    /// </para>
    /// <para>
    /// A default interface member so that providers with one instance need no change. Two
    /// instances of one provider must never share a key; the primary instance keeps the bare
    /// <see cref="Id"/>, so settings saved before several instances existed (an enabled or
    /// disabled <c>claude</c> card, say) still apply to it.
    /// </para>
    /// </remarks>
    string InstanceKey => Id;

    /// <summary>
    /// The account label this instance publishes under, when the instance itself was
    /// configured with one (each folder of a Claude folder list), or null when the label, if
    /// any, comes from the host's machine-wide account-label settings instead.
    /// </summary>
    /// <remarks>
    /// Valid by construction (<see cref="VibeMeter.Core.AccountLabel.IsValid"/>): an
    /// instance is never built with a label the API would reject.
    /// </remarks>
    string? AccountLabel => null;

    /// <summary>
    /// The account key of the last reading this instance produced, or null when it has
    /// never identified its account (and for every provider that does not track one).
    /// </summary>
    /// <remarks>
    /// Lets a host state a switched-off or failing account under the SAME stored account
    /// the collection API keeps its live readings under. Without it such an entry carries
    /// only the label, which the API stores as a separate label-keyed account that lingers
    /// beside the real one.
    /// </remarks>
    string? AccountKey => null;

    /// <summary>
    /// Fetches the latest usage snapshot. Should never throw for expected conditions
    /// (missing credentials, network errors); instead return a <see cref="ProviderUsage"/>
    /// with <see cref="ProviderState.NotConfigured"/> or <see cref="ProviderState.Error"/>.
    /// </summary>
    Task<ProviderUsage> FetchAsync();
}
