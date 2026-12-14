using System.Text.Json;
using System.Text.Json.Serialization;

namespace VibeMeter.Providers.Claude;

/// <summary>
/// The last live Claude reading as saved to disk: the endpoint's own payload, when it was
/// fetched, and which sign-in it belongs to.
/// </summary>
/// <param name="TokenFingerprint">
/// SHA-256 of the token the reading was fetched with, as <see cref="ClaudeTokenAccountKey"/>
/// computes it: a one-way hash, never the token.
/// </param>
/// <param name="FileAccountKey">The already-hashed account key <c>.claude.json</c> named, if any.</param>
internal sealed record ClaudeSavedLiveReading(
    [property: JsonPropertyName("fetchedAt")] DateTimeOffset FetchedAt,
    [property: JsonPropertyName("tokenFingerprint")] string TokenFingerprint,
    [property: JsonPropertyName("fileAccountKey")] string? FileAccountKey,
    [property: JsonPropertyName("data")] ClaudeUsageData Data);

/// <summary>
/// Keeps the last live reading of one Claude folder in a small file, so that a restart does
/// not throw it away.
/// </summary>
/// <remarks>
/// Without this file, a restart during a <c>429</c> pause dropped the card to the only file
/// left, a CLI cache that Claude Code rarely rewrites. On 14/12/2026 that cache was six days
/// old: every window in it had reset, so the card showed 100% left on all three gauges.
/// The file holds figures only. The sign-in is identified by hashes, and the reading is
/// shown only for the same sign-in (see <c>ClaudeProvider.HeldLiveReading.BelongsTo</c>).
/// </remarks>
internal sealed class ClaudeLastLiveStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string? _path;

    /// <param name="path">The file to use, or null to keep nothing on disk (tests).</param>
    internal ClaudeLastLiveStore(string? path) => _path = path;

    /// <summary>The file for one provider instance: one per Claude folder.</summary>
    internal static string DefaultPathFor(string instanceKey)
    {
        var safe = string.Concat(instanceKey.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_'));
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VibeMeter",
            $"{safe}-last-live-reading.json");
    }

    internal ClaudeSavedLiveReading? Load()
    {
        if (_path is null) return null;

        try
        {
            if (!File.Exists(_path)) return null;
            var saved = JsonSerializer.Deserialize<ClaudeSavedLiveReading>(File.ReadAllText(_path), Json);
            return saved is { Data: not null } && !string.IsNullOrEmpty(saved.TokenFingerprint) ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // An unreadable copy is no worse than none.
            return null;
        }
    }

    internal void Save(ClaudeSavedLiveReading reading)
    {
        if (_path is null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(reading, Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still held in memory; the file only matters across restarts.
        }
    }
}
