using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using VibeMeter.Core;

namespace VibeMeter.Providers.Grok;

/// <summary>Reads the subscription quota for the default Grok Build CLI sign-in.</summary>
public sealed class GrokProvider : IUsageProvider
{
    // Same billing endpoint as T3 Code's Grok usage probe.
    private const string UsageUrl = "https://cli-chat-proxy.grok.com/v1/billing?format=credits";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private readonly Func<Task<string?>> _readAccessToken;
    private readonly HttpClient _client;

    public GrokProvider() : this(GrokAuth.ReadAccessTokenAsync, Client) { }

    internal GrokProvider(Func<Task<string?>> readAccessToken, HttpClient client)
    {
        _readAccessToken = readAccessToken;
        _client = client;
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

            using var request = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return Unavailable(ProviderState.NotConfigured, "Grok sign-in expired or was revoked. Open Grok Build to renew it.");
            if (response.StatusCode == HttpStatusCode.Forbidden &&
                (await response.Content.ReadAsStringAsync()).Contains("WKE=privacy-mode:", StringComparison.Ordinal))
                return Unavailable(ProviderState.NotConfigured, "Grok requires Privacy Mode to report this account's quota.");
            if (!response.IsSuccessStatusCode)
                return Unavailable(ProviderState.Error, $"Grok could not read usage limits (HTTP {(int)response.StatusCode}).");

            var billing = await response.Content.ReadFromJsonAsync<BillingResponse>();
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

    private sealed record BillingResponse(BillingConfig? Config);
    private sealed record BillingConfig(double? CreditUsagePercent, BillingPeriod? CurrentPeriod);
    private sealed record BillingPeriod(string? Type, DateTimeOffset? Start, DateTimeOffset? End);
}
