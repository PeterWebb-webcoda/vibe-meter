using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeMeter.Core;

namespace VibeMeter.Providers.Grok;

/// <summary>
/// Reads the plan's usage for the Grok Build CLI on this machine: first from the CLI itself
/// (<c>grok usage --json</c>), then from the billing endpoint with the CLI's x.ai sign-in,
/// and failing both, the last good reading.
/// </summary>
public sealed class GrokProvider : IUsageProvider
{
    // Same billing endpoint as T3 Code's Grok usage probe.
    private const string UsageUrl = "https://cli-chat-proxy.grok.com/v1/billing?format=credits";
    private const string SettingsUrl = "https://cli-chat-proxy.grok.com/v1/settings";
    // xAI describes the free limit as a rolling 24-hour window.
    private static readonly TimeSpan FreeWindow = TimeSpan.FromHours(24);
    private static readonly HttpClient Client = SharedHttp.CreateClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);

    private readonly Func<Task<string?>> _readAccessToken;
    private readonly HttpClient _client;

    private readonly Func<Task<GrokUsage?>> _readUsage;
    private readonly GrokLastReading _lastReading;
    private readonly Func<Task<GrokCliUsage?>> _readCliUsage;

    public GrokProvider() : this(GrokAuth.ReadAccessTokenAsync, Client, GrokUsageLog.ReadAsync, GrokLastReading.Default,
        () => GrokCli.ReadUsageAsync()) { }

    /// <param name="readCliUsage">
    /// The CLI's own usage report. Tests that leave it out get none, so they never start a
    /// real Grok CLI and still exercise the billing endpoint.
    /// </param>
    internal GrokProvider(Func<Task<string?>> readAccessToken, HttpClient client,
        Func<Task<GrokUsage?>> readUsage, GrokLastReading? lastReading = null,
        Func<Task<GrokCliUsage?>>? readCliUsage = null)
    {
        _readAccessToken = readAccessToken;
        _client = client;
        _readUsage = readUsage;
        _lastReading = lastReading ?? new GrokLastReading(path: null);
        _readCliUsage = readCliUsage ?? (() => Task.FromResult<GrokCliUsage?>(null));
    }

    public string Id => "grok";
    public string DisplayName => "Grok";

    /// <summary>
    /// The current reading, or, when it fails, the last good one with the reason it could
    /// not be refreshed shown beneath it.
    /// </summary>
    public async Task<ProviderUsage> FetchAsync()
    {
        var usage = await _readCliUsage() is { } cli ? FromCli(cli) : await FetchCurrentAsync();

        if (usage is { State: ProviderState.Ok, Gauges.Count: > 0 })
        {
            _lastReading.Save(new GrokReading(DateTimeOffset.Now, usage.PlanLabel, usage.Gauges));
            return usage;
        }

        return usage.State is ProviderState.NotConfigured or ProviderState.Error && _lastReading.Read() is { } last
            ? LastKnown(last, usage.ErrorMessage ?? "Grok could not read usage limits.")
            : usage;
    }

    /// <summary>
    /// The last good reading, marked as such. It carries when it was observed, so the publisher
    /// treats it as the old reading it is instead of a fresh one that could mask another
    /// machine's newer figures, and the card's status line reads "Stale" once it is an hour old.
    /// </summary>
    private ProviderUsage LastKnown(GrokReading last, string reason) => new()
    {
        ProviderId = Id,
        DisplayName = DisplayName,
        State = ProviderState.Ok,
        PlanLabel = last.PlanLabel,
        Gauges = last.Gauges,
        ErrorMessage = reason,
        Notice = $"{reason} Showing the last reading, from {FormatObserved(last.ObservedAt.LocalDateTime)}.",
        SourceObservedAt = last.ObservedAt,
        SourceLabel = "last reading",
        SourceDiagnostic = reason
    };

    /// <summary>
    /// The CLI's report as a card. It carries a real percentage and reset time on every plan,
    /// Free included, so no estimate is needed.
    /// </summary>
    private ProviderUsage FromCli(GrokCliUsage cli)
    {
        var (title, windowSeconds) = cli.Period?.ToLowerInvariant() switch
        {
            "weekly" or "week" => ("Weekly", (int?)(7 * 24 * 3600)),
            "monthly" or "month" => ("Monthly", null),
            "daily" or "day" => ("Daily", 24 * 3600),
            _ => (cli.Plan ?? "Usage", (int?)null)
        };

        var remaining = (int)Math.Round(100 - Math.Clamp(cli.UsedPercent, 0, 100), MidpointRounding.AwayFromZero);
        var gauge = new UsageGauge("subscription", title, null, remaining, cli.ResetsAt?.LocalDateTime,
            $"{cli.UsedPercent:0.#}% of the {cli.Plan ?? "plan"} limit used, as Grok Build reports it.",
            windowSeconds);

        return new ProviderUsage
        {
            ProviderId = Id,
            DisplayName = DisplayName,
            State = ProviderState.Ok,
            PlanLabel = cli.Plan,
            Gauges = [gauge],
            SourceLabel = "grok usage"
        };
    }

    private static string FormatObserved(DateTime at) =>
        at.Date == DateTime.Today ? $"{at:h:mm tt}" : $"{at:MMM d, h:mm tt}";

    private async Task<ProviderUsage> FetchCurrentAsync()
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
    /// xAI reports no figure for the Free plan, so what is left is worked out from what the
    /// Grok CLI on this machine logged: 0% after a refusal, otherwise an estimate from the
    /// tokens of the last window.
    /// </summary>
    private async Task<ProviderUsage> FreeUsageAsync()
    {
        var usage = await _readUsage();
        var now = DateTimeOffset.Now;
        UsageGauge? gauge = null;

        if (usage?.LimitHit is { } hit && now - hit < FreeWindow)
        {
            gauge = FreeGauge("Free (24h)", FormatHit(hit.LocalDateTime), 0, hit + FreeWindow,
                "Grok's free limit was hit on this machine. The reset time is an estimate: 24 hours after the hit, by which time the usage counted has rolled off. It may free up sooner.");
        }
        else if (usage is not null)
        {
            var calls = usage.Calls.Where(call => now - call.At < FreeWindow).ToList();
            var left = 100 - 100.0 * calls.Sum(call => call.Tokens) / usage.Limit;
            gauge = FreeGauge("Free (est.)", "this PC only", (int)Math.Round(Math.Clamp(left, 0, 100)),
                calls.Count > 0 ? calls.Max(call => call.At) + FreeWindow : null,
                "An estimate from the tokens Grok used on this machine in the last 24 hours. xAI doesn't report free-plan usage, and use elsewhere isn't counted. The reset time is when all of it has rolled off.");
        }

        return new ProviderUsage
        {
            ProviderId = Id,
            DisplayName = DisplayName,
            State = ProviderState.Ok,
            PlanLabel = "Free",
            Gauges = gauge is null ? [] : [gauge],
            Notice = gauge is null ? "xAI doesn't report free-plan usage, and there is no Grok log on this machine to estimate it from." : null
        };
    }

    private static UsageGauge FreeGauge(string title, string subtitle, int remaining, DateTimeOffset? resetAt, string tooltip) =>
        new("free-usage", title, subtitle, remaining, resetAt?.LocalDateTime, tooltip, (int)FreeWindow.TotalSeconds);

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
