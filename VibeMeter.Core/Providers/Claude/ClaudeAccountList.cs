using System;
using System.Collections.Generic;
using System.Linq;
using VibeMeter.Core;

namespace VibeMeter.Providers.Claude;

/// <summary>
/// One Claude Code sign-in this machine should read: its config folder and the account label
/// its figures are shown and published under.
/// </summary>
/// <param name="ConfigDir">
/// The folder — absolute and normalised when it came from <see cref="ClaudeAccountList.Parse"/>
/// (see <see cref="ClaudeConfigFolder.NormalisePath"/>).
/// </param>
/// <param name="Label">The account label; valid per <see cref="AccountLabel.IsValid"/>.</param>
public sealed record ClaudeAccountSpec(string ConfigDir, string Label);

/// <summary>
/// Reads and writes the text form of the Claude folder list, shared by the tray's settings
/// editor and the agent's <c>VIBEMETER_CLAUDE_ACCOUNTS</c> variable:
/// <c>~/.claude=webcoda,~/.claude_personal=personal</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Format.</b> Entries are separated by newlines, <c>;</c> or <c>,</c>, so one parser
/// serves a multi-line text box and a one-line environment variable. Each entry is
/// <c>folder=label</c>, split on the LAST <c>=</c> — a label can never contain one, a path
/// occasionally does. Both halves are trimmed; the folder has a leading <c>~</c> and
/// environment variables expanded and is made absolute.
/// </para>
/// <para>
/// <b>Nothing here is fatal.</b> A malformed entry, an invalid label, a folder listed twice
/// or a label used twice is skipped with a warning and the rest of the list stands — the
/// first of two duplicates is kept. This matches how account labels are treated everywhere
/// else: a typo costs that one entry, never the agent's start-up or the tray's settings.
/// </para>
/// <para>
/// <b>Duplicates are refused for a reason.</b> One folder under two labels would publish one
/// account's figures twice, under two names, with the same account key; one label on two
/// folders would make two accounts overwrite each other's row on the server.
/// </para>
/// <para>
/// SECURITY: warnings quote the entry, which is a path and a label — neither is a secret.
/// Nothing in this class reads any file.
/// </para>
/// </remarks>
public static class ClaudeAccountList
{
    private static readonly char[] Separators = ['\n', '\r', ';', ','];

    /// <summary>
    /// Parses the text form. Null or blank text gives an empty list, which means "read the
    /// default folder only", exactly as before folder lists existed.
    /// </summary>
    /// <returns>
    /// The accepted entries in the order written, and one warning per entry that was
    /// skipped, for the host to log or show.
    /// </returns>
    public static (IReadOnlyList<ClaudeAccountSpec> Accounts, IReadOnlyList<string> Warnings) Parse(string? text)
    {
        var accounts = new List<ClaudeAccountSpec>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return (accounts, warnings);

        var seenFolders = new HashSet<string>(ClaudeConfigFolder.PathComparer);
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in text.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = entry.LastIndexOf('=');
            if (equals <= 0 || equals == entry.Length - 1)
            {
                warnings.Add($"Ignoring Claude folder entry '{entry}': expected folder=label, e.g. ~/.claude_personal=personal.");
                continue;
            }

            var rawFolder = entry[..equals].Trim();
            var label = entry[(equals + 1)..].Trim();

            if (rawFolder.Length == 0)
            {
                warnings.Add($"Ignoring Claude folder entry '{entry}': it names no folder.");
                continue;
            }

            if (!AccountLabel.IsValid(label))
            {
                warnings.Add(
                    $"Ignoring Claude folder entry '{entry}': the label '{label}' must be 1-32 characters of " +
                    "lowercase letters, digits and hyphens, starting with a letter.");
                continue;
            }

            string folder;
            try
            {
                folder = ClaudeConfigFolder.NormalisePath(rawFolder);
            }
            catch (ArgumentException)
            {
                warnings.Add($"Ignoring Claude folder entry '{entry}': '{rawFolder}' is not a usable folder path.");
                continue;
            }

            if (!seenFolders.Add(folder))
            {
                warnings.Add(
                    $"Ignoring Claude folder entry '{entry}': {ClaudeConfigFolder.CollapseHome(folder)} is already listed; " +
                    "keeping the first entry for it.");
                continue;
            }

            if (!seenLabels.Add(label))
            {
                // The folder was recorded as seen above; un-see it so the warning about this
                // entry is the only consequence of the clash.
                seenFolders.Remove(folder);
                warnings.Add(
                    $"Ignoring Claude folder entry '{entry}': the label '{label}' is already used by another folder; " +
                    "keeping the first entry for it.");
                continue;
            }

            accounts.Add(new ClaudeAccountSpec(folder, label));
        }

        return (accounts, warnings);
    }

    /// <summary>
    /// Writes the text form, one <c>folder=label</c> per line, with the home directory
    /// shortened to <c>~</c> so the settings editor shows what a person would type.
    /// <see cref="Parse"/> reads it back to the same entries.
    /// </summary>
    public static string Format(IEnumerable<ClaudeAccountSpec>? accounts) =>
        string.Join(
            Environment.NewLine,
            (accounts ?? []).Select(a => $"{ClaudeConfigFolder.CollapseHome(a.ConfigDir)}={a.Label}"));
}
