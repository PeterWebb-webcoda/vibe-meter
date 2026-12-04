using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeMeter.Core;

namespace VibeMeter.Providers.Grok;

/// <summary>Reads the subscription quota for the default Grok Build CLI sign-in.</summary>
public sealed class GrokProvider : IUsageProvider
{
    // Same billing endpoint as T3 Code's Grok usage probe.
    private const string UsageUrl = "https://cli-chat-proxy.grok.com/v1/billing?format=credits";
    private const string SettingsUrl = "https://cli-chat-proxy.grok.com/v1/settings";
    // xAI describes the free limit as a rolling 24-hour window.
    private static readonly TimeSpan FreeWindow = TimeSpan.FromHours(24);
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private readonly Func<Task<string?>> _readAccessToken;
    private readonly HttpClient _client;

    private readonly Func<Task<DateTimeOffset?>> _readLimitHit;

    public GrokProvider() : this(GrokAuth.ReadAccessTokenAsync, Client, GrokUsageLog.ReadFreeLimitHitAsync) { }

    internal GrokProvider(Func<Task<string?>> readAccessToken, HttpClient client,
        Func<Task<DateTimeOffset?>> readLimitHit)
    {
        _readAccessToken = readAccessToken;
        _client = client;
        _readLimitHit = readLimitHit;
    }

    public string Id => "grok";
    public string DisplayName => "Grok";

    public async Task<ProviderUsage> FetchAsync()
    {
        try
        {
            var token = await _readAccessToken();
            if (string.IsNullOrWhiteSpace(token))
                return Unavailable(ProviderState.NotConfigured, "Grok quota requires the default subscription sign-in from grok login.");

            using var response = await GetAsync(UsageUrl, token);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return Unavailable(ProviderState.NotConfigured, "Grok sign-in expired or was revoked. Open Grok Build to renew it.");
            if (response.StatusCode == HttpStatusCode.Forbidden &&
                (await response.Content.ReadAsStringAsync()).Contains("WKE=privacy-mode:", StringComparison.Ordinal))
                return Unavailable(ProviderState.NotConfigured, "Grok requires Privacy Mode to report this account's quota.");
            if (!response.IsSuccessStatusCode)
                return Unavailable(ProviderState.Error, $"Grok could not read usage limits (HTTP {(int)response.StatusCode}).");

            var billing = await response.Content.ReadFromJsonAsync<BillingResponse>();
            // A missing percentage means zero used on a subscription, but the Free plan never
            // sends one, so the plan has to be known before it can be read either way.
            if (billing?.Config is { CreditUsagePercent: null, CurrentPeriod: not null })
            {
                using var settingsResponse = await GetAsync(SettingsUrl, token);
                if (!settingsResponse.IsSuccessStatusCode)
                    return Unavailable(ProviderState.Error,
                        $"Grok could not confirm the account's plan (HTTP {(int)settingsResponse.StatusCode}).");

                var settings = await settingsResponse.Content.ReadFromJsonAsync<SettingsResponse>();
                if (string.Equals(settings?.PlanName, "Free", StringComparison.OrdinalIgnoreCase))
                    return await FreeUsageAsync();
            }

            var gauge = BuildGauge(billing?.Config);
            return new ProviderUsage
            {
                ProviderId = Id,
                DisplayName = DisplayName,
                State = ProviderState.Ok,
                Gauges = gauge is null ? [] : [gauge],
                Notice = gauge is null ? "Grok has no subscription quota to display for this account." : null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or HttpRequestException or OperationCanceledException or FormatException)
        {
            return Unavailable(ProviderState.Error, "Grok could not read usage limits.");
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string url, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    /// <summary>
    /// xAI reports no figure for the Free plan. The one thing known is that the limit was hit,
    /// when the Grok CLI on this machine logged it within the last window.
    /// </summary>
    private async Task<ProviderUsage> FreeUsageAsync()
    {
        var hit = await _readLimitHit();
        var recent = hit is { } at && DateTimeOffset.Now - at < FreeWindow;

        return new ProviderUsage
        {
            ProviderId = Id,
            DisplayName = DisplayName,
            State = ProviderState.Ok,
            PlanLabel = "Free",
            Gauges = recent
                ? [new UsageGauge("free-usage", "Free (24h)", FormatHit(hit!.Value.LocalDateTime), 0, (hit.Value + FreeWindow).LocalDateTime,
                    "Grok's free limit was hit on this machine. The reset time is an estimate: 24 hours after the hit, by which time the usage counted has rolled off. It may free up sooner.",
                    (int)FreeWindow.TotalSeconds)]
                : [],
            Notice = recent ? null : "xAI doesn't report free-plan usage. This shows 0% after Grok on this machine hits the limit."
        };
    }

    private static string FormatHit(DateTime hit) =>
        hit.Date == DateTime.Today ? $"limit hit {hit:h:mm tt}" : $"limit hit {hit:MMM d, h:mm tt}";

    private static UsageGauge? BuildGauge(BillingConfig? config)
    {
        var period = config?.CurrentPeriod;
        var title = period?.Type switch
        {
            "USAGE_PERIOD_TYPE_WEEKLY" => "Weekly",
            "USAGE_PERIOD_TYPE_MONTHLY" => "Monthly",
            _ => "Subscription"
        };
        var duration = period?.End - period?.Start;
        int? windowSeconds = duration?.TotalSeconds is >= 1 and <= int.MaxValue
            ? (int)Math.Round(duration.Value.TotalSeconds)
            : null;
        var usedPercent = config?.CreditUsagePercent;

        // The billing endpoint omits the percentage at zero when a subscription period is present.
        if (usedPercent is null && windowSeconds.HasValue && title is ("Weekly" or "Monthly"))
            usedPercent = 0;

        return usedPercent is double percent && double.IsFinite(percent)
            ? new UsageGauge("subscription", title, null,
                (int)Math.Round(100 - Math.Clamp(percent, 0, 100), MidpointRounding.AwayFromZero),
                period?.End?.LocalDateTime, ResetWindowSeconds: windowSeconds)
            : null;
    }

    private ProviderUsage Unavailable(ProviderState state, string message) => new()
    {
        ProviderId = Id,
        DisplayName = DisplayName,
        State = state,
        ErrorMessage = message
    };

    private sealed record SettingsResponse(
        [property: JsonPropertyName("subscription_tier_display")] string? PlanName);
    private sealed record BillingResponse(BillingConfig? Config);
    private sealed record BillingConfig(double? CreditUsagePercent, BillingPeriod? CurrentPeriod);
    private sealed record BillingPeriod(string? Type, DateTimeOffset? Start, DateTimeOffset? End);
}
