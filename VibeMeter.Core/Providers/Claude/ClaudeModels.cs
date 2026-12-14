using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace VibeMeter.Providers.Claude;

// --- Raw DTOs for the Claude Code local cache files ---
//
// usage_cache.json is written by the Claude Code CLI itself (the same data the
// /usage command shows). It holds utilisation for the 5-hour rolling window, the
// 7-day window, model-scoped variants, and a structured limits array. Reading it
// avoids any need to handle the OAuth bearer token / refresh dance — Claude Code
// keeps this cache fresh while it runs.

public class ClaudeUsageCacheFile
{
    [JsonPropertyName("timestamp")]
    public string? Timestamp { get; set; }

    [JsonPropertyName("data")]
    public ClaudeUsageData? Data { get; set; }
}

public class ClaudeUsageData
{
    /// <summary>5-hour rolling window utilisation.</summary>
    [JsonPropertyName("five_hour")]
    public ClaudeUsageWindow? FiveHour { get; set; }

    /// <summary>7-day rolling window utilisation.</summary>
    [JsonPropertyName("seven_day")]
    public ClaudeUsageWindow? SevenDay { get; set; }

    /// <summary>Structured limit windows (session / weekly_all / weekly_scoped).</summary>
    [JsonPropertyName("limits")]
    public List<ClaudeUsageLimit>? Limits { get; set; }
}

public class ClaudeUsageWindow
{
    /// <summary>Percentage of the window already used (0–100).</summary>
    [JsonPropertyName("utilization")]
    public double? Utilization { get; set; }

    [JsonPropertyName("resets_at")]
    public string? ResetsAt { get; set; }

    [JsonIgnore]
    public int? UsedPercent => Utilization.HasValue
        ? Math.Max(0, Math.Min(100, (int)Math.Round(Utilization.Value)))
        : null;

    [JsonIgnore]
    public DateTime? ResetAt => ClaudeJson.ParseIso(ResetsAt);
}

public class ClaudeUsageLimit
{
    /// <summary>"session", "weekly_all", or "weekly_scoped".</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("group")]
    public string? Group { get; set; }

    /// <summary>Percentage of the window already used (0–100).</summary>
    [JsonPropertyName("percent")]
    public int? Percent { get; set; }

    /// <summary>"normal", "warning", or "critical".</summary>
    [JsonPropertyName("severity")]
    public string? Severity { get; set; }

    [JsonPropertyName("resets_at")]
    public string? ResetsAt { get; set; }

    /// <summary>Present on "weekly_scoped" limits — identifies what the limit applies to.</summary>
    [JsonPropertyName("scope")]
    public ClaudeLimitScope? Scope { get; set; }

    [JsonPropertyName("is_active")]
    public bool? IsActive { get; set; }

    [JsonIgnore]
    public DateTime? ResetAt => ClaudeJson.ParseIso(ResetsAt);
}

public class ClaudeLimitScope
{
    [JsonPropertyName("model")]
    public ClaudeLimitScopeModel? Model { get; set; }

    [JsonPropertyName("surface")]
    public string? Surface { get; set; }
}

public class ClaudeLimitScopeModel
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>e.g. "Fable" — the model family this weekly limit is scoped to.</summary>
    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }
}

// --- Raw DTOs for the Claude desktop app's sampled usage history ---
//
// plan-usage-history.json is written by the Claude desktop app (which on Windows also
// hosts Claude Code). It appends a compact sample on a coarse cadence while the app runs:
// measured over 106 consecutive real samples the gap has a median of 30 minutes, not the
// ~5 minutes this comment used to claim. Unlike the CLI cache it carries no reset
// timestamps and no scoped limits — only the two headline percentages — so resets are
// inferred from where the series drops.

public class ClaudePlanUsageHistoryFile
{
    [JsonPropertyName("version")]
    public int? Version { get; set; }

    [JsonPropertyName("samples")]
    public List<ClaudePlanUsageSample>? Samples { get; set; }
}

public class ClaudePlanUsageSample
{
    /// <summary>Sample time, Unix epoch milliseconds.</summary>
    [JsonPropertyName("t")]
    public long TimestampMs { get; set; }

    /// <summary>Organisation the sample was taken under.</summary>
    [JsonPropertyName("org")]
    public string? Org { get; set; }

    [JsonPropertyName("u")]
    public ClaudePlanUsageValues? Usage { get; set; }

    [JsonIgnore]
    public DateTime ObservedAt => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs).LocalDateTime;
}

public class ClaudePlanUsageValues
{
    /// <summary>5-hour window, percentage already used (0–100).</summary>
    [JsonPropertyName("fh")]
    public int? FiveHour { get; set; }

    /// <summary>7-day window, percentage already used (0–100).</summary>
    [JsonPropertyName("sd")]
    public int? SevenDay { get; set; }
}

// --- Account / plan metadata read from ~/.claude.json (oauthAccount block) ---
// Contains no secrets — only identity, plan tier and organisation metadata.

public class ClaudeSettingsFile
{
    [JsonPropertyName("cachedUsageUtilization")]
    public System.Text.Json.JsonElement CachedUsage { get; set; }

    [JsonPropertyName("oauthAccount")]
    public ClaudeOAuthAccount? OauthAccount { get; set; }
}

public class ClaudeOAuthAccount
{
    /// <summary>
    /// The Anthropic account's id. An identifier, not a secret, but personal: it is hashed
    /// into <see cref="VibeMeter.Core.ProviderUsage.AccountKey"/> and never carried further.
    /// </summary>
    [JsonPropertyName("accountUuid")]
    public string? AccountUuid { get; set; }

    /// <summary>The organisation the account signed in under; hashed alongside <see cref="AccountUuid"/>.</summary>
    [JsonPropertyName("organizationUuid")]
    public string? OrganizationUuid { get; set; }

    [JsonPropertyName("emailAddress")]
    public string? EmailAddress { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("organizationName")]
    public string? OrganizationName { get; set; }

    /// <summary>e.g. "claude_team", "claude_individual".</summary>
    [JsonPropertyName("organizationType")]
    public string? OrganizationType { get; set; }

    [JsonPropertyName("seatTier")]
    public string? SeatTier { get; set; }

    /// <summary>e.g. "default_claude_max_5x".</summary>
    [JsonPropertyName("userRateLimitTier")]
    public string? UserRateLimitTier { get; set; }

    [JsonPropertyName("hasExtraUsageEnabled")]
    public bool? HasExtraUsageEnabled { get; set; }
}

// --- Raw DTOs for the OAuth credential written by the Claude Code CLI -----------------
//
// ~/.claude/.credentials.json holds the CLI's own sign-in under "claudeAiOauth". The same
// file is also where several unrelated MCP servers keep their own OAuth entries, under
// "mcpOAuth" keys. Only "claudeAiOauth" is bound below, deliberately: System.Text.Json
// ignores members a model does not declare, so nothing else in that file is read, held in
// memory, or written back. This code never writes the file at all.

/// <summary>The credential file, narrowed to the one entry that is ours.</summary>
public class ClaudeCredentialsFile
{
    [JsonPropertyName("claudeAiOauth")]
    public ClaudeOAuthCredential? ClaudeAiOauth { get; set; }
}

/// <summary>
/// The Claude Code CLI's OAuth entry.
/// </summary>
/// <remarks>
/// The refresh token and its expiry are present in the file and are deliberately NOT
/// declared here. This provider does not refresh — a lapsed sign-in is reported, not
/// renewed — so there is no reason to pull a second, longer-lived secret into memory.
/// </remarks>
public class ClaudeOAuthCredential
{
    [JsonPropertyName("accessToken")]
    public string? AccessToken { get; set; }

    /// <summary>
    /// Expiry, Unix epoch <b>milliseconds</b>. Reading it as seconds yields a date in
    /// the year 56000 and a token that never appears to lapse; reading a seconds value as
    /// milliseconds yields 1970 and a token that always does.
    /// </summary>
    [JsonPropertyName("expiresAt")]
    public long? ExpiresAtUnixMilliseconds { get; set; }

    /// <summary>The plan the subscription is on, e.g. "max" — stated, not inferred.</summary>
    [JsonPropertyName("subscriptionType")]
    public string? SubscriptionType { get; set; }

    /// <summary>e.g. "default_claude_max_5x", the same shape as <c>userRateLimitTier</c>.</summary>
    [JsonPropertyName("rateLimitTier")]
    public string? RateLimitTier { get; set; }
}

/// <summary>Shared JSON parsing helpers for the Claude provider.</summary>
internal static class ClaudeJson
{
    /// <summary>Parses an ISO-8601 timestamp (with or without offset) to local time.</summary>
    public static DateTime? ParseIso(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTime.TryParse(value, null,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out DateTime result)
            ? result.ToLocalTime()
            : null;
    }
}

// --- /api/oauth/profile: only the two identifiers are declared, so the name and email
// address the endpoint also returns are never read into memory as fields. ---

internal sealed class ClaudeProfileData
{
    [JsonPropertyName("account")]
    public ClaudeProfileRef? Account { get; set; }

    [JsonPropertyName("organization")]
    public ClaudeProfileRef? Organization { get; set; }
}

internal sealed class ClaudeProfileRef
{
    [JsonPropertyName("uuid")]
    public string? Uuid { get; set; }
}
