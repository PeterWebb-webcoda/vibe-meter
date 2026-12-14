namespace VibeMeter.Tests.Providers;

internal static class ClaudeTestCache
{
    // These tests require a usable fallback even after the original fixture's windows expire.
    internal static void Write(string dir) =>
        File.WriteAllText(Path.Combine(dir, "usage_cache.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.UtcNow.AddHours(-1),
            data = new { five_hour = new { utilization = 14, resets_at = DateTimeOffset.UtcNow.AddHours(3) } },
        }));
}
