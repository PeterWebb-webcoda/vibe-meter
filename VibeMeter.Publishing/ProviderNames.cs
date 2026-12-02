using VibeMeter.Core;

namespace VibeMeter.Publishing;

/// <summary>
/// How a provider report is named in a log line: <c>Provider 'claude'</c>, or
/// <c>Provider 'claude' (personal)</c> when the report came from a provider instance that
/// carries its own account label.
/// </summary>
/// <remarks>
/// <para>
/// One machine can report several accounts of one provider (a Claude folder list), and a
/// line that only said <c>Provider 'claude'</c> would not say which of them is stale, failing
/// or back on its preferred source. The label is the instance's own
/// (<see cref="ProviderUsage.AccountLabel"/>), not the machine-wide one: a single-account
/// provider reads exactly as it always has.
/// </para>
/// <para>
/// Shared so that every line that names a report — the freshness gate's omissions, the
/// source-diagnostic notes, the agent's collector and its dry-run, which matches omission
/// lines back to reports by this very prefix — spells it the same way. A label is a short
/// user-chosen identifier (<c>^[a-z][a-z0-9-]{0,31}$</c>), never a path, address or token.
/// </para>
/// </remarks>
public static class ProviderNames
{
    /// <summary>"Provider 'id'" or "Provider 'id' (label)".</summary>
    public static string Describe(string? providerId, string? accountLabel) =>
        string.IsNullOrWhiteSpace(accountLabel)
            ? $"Provider '{providerId}'"
            : $"Provider '{providerId}' ({accountLabel.Trim()})";

    /// <inheritdoc cref="Describe(string?, string?)"/>
    public static string Describe(ProviderUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return Describe(usage.ProviderId, usage.AccountLabel);
    }

    /// <summary>
    /// "id" or "id (label)" — the bare form for lists such as the agent's startup line
    /// (<c>claude (webcoda), claude (personal), codex</c>).
    /// </summary>
    public static string Short(string? providerId, string? accountLabel) =>
        string.IsNullOrWhiteSpace(accountLabel) ? $"{providerId}" : $"{providerId} ({accountLabel.Trim()})";
}
