using System.Text;
using System.Text.Json;

namespace VibeMeter.Providers.Grok;

/// <summary>
/// Reads the Grok CLI's own log for when it was last refused for using up the free
/// allowance. The log does not name the account, and only covers this machine.
/// </summary>
internal static class GrokUsageLog
{
    private const string ExhaustedCode = "subscription:free-usage-exhausted";
    // The log grows without bound; the last day's entries are at the end of it.
    private const int MaxTailBytes = 8 * 1024 * 1024;

    internal static async Task<DateTimeOffset?> ReadFreeLimitHitAsync()
    {
        var path = Path.Combine(GrokAuth.HomeDirectory(), "logs", "unified.jsonl");
        try
        {
            // Grok holds the file open for writing while it runs.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxTailBytes)
                stream.Seek(-MaxTailBytes, SeekOrigin.End);

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return FindFreeLimitHit((await reader.ReadToEndAsync()).Split('\n'));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The first refusal that reported the same token count as the latest one. An unchanged
    /// count means nothing was added or had aged off in between, so the tokens counted were
    /// all spent before that first refusal, and 24 hours after it they have rolled off.
    /// </summary>
    internal static DateTimeOffset? FindFreeLimitHit(IEnumerable<string> lines)
    {
        var hits = new List<(DateTimeOffset At, string Count)>();
        foreach (var line in lines)
        {
            if (!line.Contains(ExhaustedCode, StringComparison.Ordinal))
                continue;

            try
            {
                using var document = JsonDocument.Parse(line);
                var entry = document.RootElement;
                // Only Grok's failure events count: other entries may merely quote the error.
                if (entry.GetProperty("msg").GetString() is "shell.turn.inference_failed" or "turn.terminal_failure" &&
                    entry.GetProperty("ctx").GetProperty("message").GetString() is { } message &&
                    message.Contains(ExhaustedCode, StringComparison.Ordinal) &&
                    entry.GetProperty("ts").TryGetDateTimeOffset(out var at))
                {
                    var count = message.IndexOf("(actual/limit):", StringComparison.Ordinal);
                    // Without a count there is nothing to match on, so the hit stands alone.
                    hits.Add((at, count < 0 ? at.ToString("O") : message[count..].Split('.')[0]));
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // A partly written or differently shaped line.
            }
        }

        if (hits.Count == 0)
            return null;

        var latest = hits.MaxBy(hit => hit.At);
        return hits
            .Where(hit => hit.Count == latest.Count && latest.At - hit.At < TimeSpan.FromHours(24))
            .Min(hit => hit.At);
    }
}
