using System.Text.RegularExpressions;

namespace VibeMeter.Core;

/// <summary>
/// The one rule for what the collection API accepts as an <c>accountLabel</c>:
/// <c>^[a-z][a-z0-9-]{0,31}$</c> — a lowercase letter, then up to 31 lowercase letters,
/// digits or hyphens.
/// </summary>
/// <remarks>
/// <para>
/// It lives in Core rather than in Publishing because Core now needs it too: a Claude
/// folder list (<see cref="VibeMeter.Providers.Claude.ClaudeAccountList"/>) names a label
/// per folder and must reject a bad one at parse time, and Core cannot reference
/// Publishing. Publishing's <c>AccountLabels.IsValid</c> delegates here, so the two can
/// never disagree about what a valid label is.
/// </para>
/// <para>
/// Deliberately no normalisation: <c>Personal</c> is invalid, not quietly lowered to
/// <c>personal</c>. A label is an identity on the server, and silently rewriting one would
/// make two spellings in two config files look like the same account on one machine and
/// different accounts on another.
/// </para>
/// </remarks>
public static partial class AccountLabel
{
    /// <summary>The longest label the API accepts.</summary>
    public const int MaxLength = 32;

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex ValidPattern();

    /// <summary>True when <paramref name="label"/> is a label the API accepts.</summary>
    public static bool IsValid(string? label) => label is not null && ValidPattern().IsMatch(label);
}
