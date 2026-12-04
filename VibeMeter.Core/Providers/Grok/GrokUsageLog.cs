using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VibeMeter.Providers.Grok;

internal sealed record GrokCall(DateTimeOffset At, long Tokens);

internal sealed record GrokUsage(DateTimeOffset? LimitHit, IReadOnlyList<GrokCall> Calls, long Limit);

/// <summary>
/// Reads the Grok CLI's own log for what the free allowance has been spent on: the model calls
/// it made, and when it was last refused. The log does not name the account, and only covers
/// this machine.
/// </summary>
internal static class GrokUsageLog
{
    private const string ExhaustedCode = "subscription:free-usage-exhausted";
    // The log grows without bound; the last day's entries are at the end of it.
    private const int MaxTailBytes = 8 * 1024 * 1024;

    // Fitted to the two counts xAI has reported in a refusal: with cached prompt tokens at 40%
    // the log adds up to within about 6% of both. xAI does not publish how it counts them.
    private const double CachedTokenWeight = 0.4;
    private const long DefaultFreeLimit = 600_000;

    /// <summary>Null when there is no readable log, so that nothing is estimated from nothing.</summary>
    internal static async Task<GrokUsage?> ReadAsync()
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
            var lines = (await reader.ReadToEndAsync()).Split('\n');
            return new GrokUsage(FindFreeLimitHit(lines), FindCalls(lines), FindFreeLimit(lines));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Every completed model call, weighted as it counts against the free allowance.</summary>
    internal static IReadOnlyList<GrokCall> FindCalls(IEnumerable<string> lines)
    {
        var calls = new List<GrokCall>();
        foreach (var line in lines)
        {
            if (!line.Contains("shell.turn.inference_done", StringComparison.Ordinal))
                continue;

            try
            {
                using var document = JsonDocument.Parse(line);
                var entry = document.RootElement;
                if (entry.GetProperty("msg").GetString() != "shell.turn.inference_done" ||
                    !entry.GetProperty("ts").TryGetDateTimeOffset(out var at))
                    continue;

                var context = entry.GetProperty("ctx");
                var cached = Count(context, "cached_prompt_tokens");
                var tokens = Count(context, "prompt_tokens") - cached + Count(context, "completion_tokens")
                    + (long)Math.Round(cached * CachedTokenWeight);
                calls.Add(new GrokCall(at, Math.Max(0, tokens)));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // A partly written or differently shaped line.
            }
        }

        return calls;

        static long Count(JsonElement context, string name) =>
            context.TryGetProperty(name, out var value) && value.TryGetInt64(out var count) ? count : 0;
    }

    /// <summary>The allowance named by the last refusal, else the one seen so far.</summary>
    internal static long FindFreeLimit(IEnumerable<string> lines)
    {
        var limit = DefaultFreeLimit;
        foreach (var line in lines)
        {
            if (line.Contains(ExhaustedCode, StringComparison.Ordinal) &&
                Regex.Match(line, @"\(actual/limit\): \d+/(\d+)") is { Success: true } match &&
                long.TryParse(match.Groups[1].Value, out var reported) && reported > 0)
            {
                limit = reported;
            }
        }

        return limit;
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
