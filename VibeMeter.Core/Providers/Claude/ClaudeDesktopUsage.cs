using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ZstdSharp;

namespace VibeMeter.Providers.Claude;

/// <summary>Reads only the two known Claude Settings usage responses, without cookies or network calls.</summary>
internal static class ClaudeDesktopUsage
{
    private const int MaxBytes = 256 * 1024;
    private const int Header = 24, Footer = 24, KeyDigest = 32;

    internal static async Task<ClaudeUsageSnapshot?> ReadAsync(string root, ClaudeOAuthAccount? account)
    {
        if (!Guid.TryParse(account?.AccountUuid, out var user) ||
            !Guid.TryParse(account.OrganizationUuid, out var org)) return null;

        try
        {
            await using var config = File.OpenRead(Path.Combine(root, "config.json"));
            using var json = await JsonDocument.ParseAsync(config);
            var c = json.RootElement;
            if (!Matches(c, "lastKnownAccountUuid", user) || !Matches(c, "lastActiveOrgUuid", org))
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }

        ClaudeUsageSnapshot? best = null;
        foreach (var query in new[] { "via=plan&pace=1", "cedar_ember=1&skip_spend=1" })
        {
            var key = Encoding.UTF8.GetBytes($"1/0/https://claude.ai/api/organizations/{org:D}/usage?{query}");
            // Chromium Simple Cache names entries with the first eight SHA-1 bytes in little-endian order.
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(SHA1.HashData(key));
            var path = Path.Combine(root, "Cache", "Cache_Data", $"{hash:x16}_0");
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length is <= 0 or > MaxBytes) continue;
                var bytes = new byte[(int)file.Length];
                await file.ReadExactlyAsync(bytes);
                var candidate = Parse(bytes, key);
                if (candidate is { HasAnyUsage: true } && (best is null || candidate.ObservedAt > best.ObservedAt))
                    best = candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ZstdException)
            {
                // Eviction, a partial write or a new encoding must leave the other sources usable.
            }
        }
        return best;
    }

    private static bool Matches(JsonElement c, string field, Guid expected) =>
        c.ValueKind == JsonValueKind.Object && c.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var actual) && actual == expected;

    private static ClaudeUsageSnapshot? Parse(ReadOnlySpan<byte> bytes, byte[] key)
    {
        // Chromium v5: header, key, body, EOF, response metadata, SHA-256(key), EOF.
        int start = Header + key.Length;
        int end = bytes.Length - Footer - KeyDigest;
        if (end <= start + Footer || BinaryPrimitives.ReadUInt64LittleEndian(bytes) != 0xfcfb6d1ba7725c30 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]) != 5 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]) != key.Length ||
            !bytes.Slice(Header, key.Length).SequenceEqual(key) ||
            !bytes.Slice(end, KeyDigest).SequenceEqual(SHA256.HashData(key))) return null;

        int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[^8..]);
        if (size <= 0 || size >= end - start - Footer) return null;
        int metadata = end - size;
        const ulong eof = 0xf4fa6f45970d41d8;
        if (BinaryPrimitives.ReadUInt64LittleEndian(bytes[^Footer..]) != eof ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[(metadata - Footer)..]) != eof) return null;

        // The HTTP Date survives cache touches. File write time can make old data look fresh.
        var headers = bytes[metadata..end];
        int date = headers.IndexOf("\0date:"u8);
        if (date < 0) return null;
        var value = headers[(date + 6)..];
        int length = value.IndexOf((byte)0);
        if (length < 0 || !DateTimeOffset.TryParseExact(Encoding.ASCII.GetString(value[..length]).Trim(),
            "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var observed)
            || observed > DateTimeOffset.UtcNow.AddMinutes(2)) return null;

        using var decoder = new Decompressor();
        var buffer = new byte[MaxBytes];
        int count = decoder.Unwrap(bytes[start..(metadata - Footer)], buffer);
        var data = JsonSerializer.Deserialize<ClaudeUsageData>(buffer.AsSpan(0, count));
        return ClaudeUsageSources.FromLiveApi(data, observed.LocalDateTime) is { } snapshot
            ? snapshot with { Source = ClaudeUsageSource.CliCache, SourceLabel = "Claude Desktop usage", SourcePath = "Claude Desktop" }
            : null;
    }
}
