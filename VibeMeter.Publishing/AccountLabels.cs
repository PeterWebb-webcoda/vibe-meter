namespace VibeMeter.Publishing;

/// <summary>
/// Which account label this machine publishes for each provider: a per-machine default plus
/// optional per-provider overrides — e.g. default <c>webcoda</c>, with <c>codex</c> overridden
/// to <c>shared</c>. The collection API keys each provider's latest state by
/// (user, provider, account), so two machines signed in to different accounts of one
/// provider stop overwriting each other once each says which account it is.
/// </summary>
/// <remarks>
/// <para>
/// <b>Unconfigured is the default and means "send nothing new".</b> With no label for a
/// provider, neither <c>accountLabel</c> nor <c>accountKey</c> is emitted, so the document
/// is byte-for-byte what it was before this existed — which matters because the API in
/// service before the account split rejects unknown members with a 400.
/// </para>
/// <para>
/// <b>An invalid label is ignored, never fatal.</b> A label must match
/// <c>^[a-z][a-z0-9-]{0,31}$</c>; anything else is dropped with a warning in
/// <see cref="Warnings"/> for the host to log, and that provider publishes unlabelled
/// rather than not at all.
/// </para>
/// </remarks>
public sealed partial class AccountLabels
{
    // Declared BEFORE None: static fields initialise in textual order, and None's
    // constructor falls back to this one.
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NoProviderLabels =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    /// <summary>No labels at all: every provider publishes exactly as before.</summary>
    public static readonly AccountLabels None = new(null, new Dictionary<string, string>(), []);

    private readonly IReadOnlyDictionary<string, string> _overrides;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _providerLabels;

    private AccountLabels(
        string? defaultLabel,
        IReadOnlyDictionary<string, string> overrides,
        IReadOnlyList<string> warnings,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? providerLabels = null)
    {
        Default = defaultLabel;
        _overrides = overrides;
        Warnings = warnings;
        _providerLabels = providerLabels ?? NoProviderLabels;
    }

    /// <summary>The label for any provider without an override, or null.</summary>
    public string? Default { get; }

    /// <summary>Per-provider overrides, keyed by provider id (lowercase).</summary>
    public IReadOnlyDictionary<string, string> Overrides => _overrides;

    /// <summary>What was ignored while reading the configuration, for the host to log once.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>
    /// True when <paramref name="label"/> is a label the API accepts. Delegates to
    /// <see cref="VibeMeter.Core.AccountLabel.IsValid"/>, the single copy of the rule, so the
    /// Claude folder list parsed in Core and the labels configured here cannot disagree.
    /// </summary>
    public static bool IsValid(string? label) => VibeMeter.Core.AccountLabel.IsValid(label);

    /// <summary>The label for <paramref name="providerId"/>, or null when none is configured.</summary>
    public string? For(string providerId) =>
        _overrides.TryGetValue(NormaliseProviderId(providerId), out var label) ? label : Default;

    /// <summary>
    /// Returns a copy that also knows <paramref name="labels"/> as labels this machine publishes
    /// for <paramref name="providerId"/> — the per-folder labels of a configured Claude folder
    /// list, where one machine publishes several accounts of one provider, each under its own
    /// label. Calling it again for the same provider adds to the labels already folded in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="For"/> is deliberately unchanged: it stays the fallback the mapper uses for a
    /// report that carries no label of its own. The folded-in labels only change
    /// <see cref="LocalLabelsFor"/>, which is what the remote-account read-back uses to leave out
    /// the accounts this machine already shows as local cards.
    /// </para>
    /// <para>
    /// An invalid label is ignored with a warning appended to <see cref="Warnings"/>, never
    /// fatal — the same policy as the default and the overrides. Duplicates collapse to one.
    /// </para>
    /// </remarks>
    public AccountLabels WithProviderLabels(string providerId, IEnumerable<string> labels)
    {
        ArgumentNullException.ThrowIfNull(providerId);
        ArgumentNullException.ThrowIfNull(labels);

        var provider = NormaliseProviderId(providerId);
        var warnings = new List<string>(Warnings);
        if (provider.Length == 0)
        {
            warnings.Add("Ignoring extra account labels with no provider id.");
            return new AccountLabels(Default, _overrides, warnings, _providerLabels);
        }

        var merged = new List<string>(_providerLabels.TryGetValue(provider, out var existing) ? existing : []);
        foreach (var raw in labels)
        {
            if (Validate(raw, $"the account label for '{provider}'", warnings) is { } label
                && !merged.Contains(label, StringComparer.Ordinal))
            {
                merged.Add(label);
            }
        }

        var map = new Dictionary<string, IReadOnlyList<string>>(_providerLabels, StringComparer.Ordinal);
        if (merged.Count > 0)
        {
            map[provider] = merged;
        }

        return new AccountLabels(Default, _overrides, warnings, map);
    }

    /// <summary>
    /// Every label this machine publishes for <paramref name="providerId"/>, so a remote account
    /// under any of them is recognised as one of this machine's own. Empty when this machine
    /// publishes the provider unlabelled.
    /// </summary>
    /// <remarks>
    /// When labels were folded in for the provider (<see cref="WithProviderLabels"/>), they ARE
    /// the local set: a configured Claude folder list gives every Claude report its own label,
    /// so the machine-wide label from <see cref="For"/> is never published for that provider and
    /// must not hide another machine's account that happens to use it. Otherwise the set is the
    /// single label <see cref="For"/> returns, or empty — exactly the rule before several
    /// accounts per provider existed.
    /// </remarks>
    public IReadOnlySet<string> LocalLabelsFor(string providerId)
    {
        ArgumentNullException.ThrowIfNull(providerId);

        if (_providerLabels.TryGetValue(NormaliseProviderId(providerId), out var labels) && labels.Count > 0)
        {
            return new HashSet<string>(labels, StringComparer.Ordinal);
        }

        return For(providerId) is { } label
            ? new HashSet<string>([label], StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Builds the labels from a default and a map of overrides, as the tray app's settings
    /// file holds them. Blank values mean "not configured"; invalid ones are ignored with a
    /// warning.
    /// </summary>
    public static AccountLabels Create(string? defaultLabel, IEnumerable<KeyValuePair<string, string>>? overrides)
    {
        var warnings = new List<string>();
        var validDefault = Validate(defaultLabel, "the default account label", warnings);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawProvider, rawLabel) in overrides ?? [])
        {
            var provider = rawProvider?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(provider))
            {
                warnings.Add("Ignoring an account-label override with no provider id.");
                continue;
            }

            if (Validate(rawLabel, $"the account label for '{provider}'", warnings) is { } label)
            {
                map[provider] = label;
            }
        }

        return new AccountLabels(validDefault, map, warnings);
    }

    /// <summary>
    /// Builds the labels from the agent's environment-variable form: a default, and overrides
    /// written <c>provider=label</c>, separated by commas or semicolons
    /// (<c>codex=shared,google=personal</c>).
    /// </summary>
    public static AccountLabels Parse(string? defaultLabel, string? overridesSpec)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        var warnings = new List<string>();

        foreach (var entry in (overridesSpec ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0)
            {
                warnings.Add($"Ignoring account-label override '{entry}': expected provider=label.");
                continue;
            }

            pairs.Add(new(entry[..equals], entry[(equals + 1)..]));
        }

        var labels = Create(defaultLabel, pairs);
        return warnings.Count == 0
            ? labels
            : new AccountLabels(labels.Default, labels._overrides, [.. warnings, .. labels.Warnings]);
    }

    private static string NormaliseProviderId(string providerId) => providerId.Trim().ToLowerInvariant();

    private static string? Validate(string? raw, string what, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var label = raw.Trim();
        if (IsValid(label))
        {
            return label;
        }

        warnings.Add(
            $"Ignoring {what} '{label}': it must be 1-32 characters of lowercase letters, digits and hyphens, "
            + "starting with a letter. Publishing continues without it.");
        return null;
    }
}
