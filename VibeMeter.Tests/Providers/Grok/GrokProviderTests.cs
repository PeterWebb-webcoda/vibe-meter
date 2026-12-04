using System.Net;
using VibeMeter.Core;
using VibeMeter.Providers.Grok;
using Xunit;

namespace VibeMeter.Tests.Providers.Grok;

public sealed class GrokProviderTests
{
    [Theory]
    [InlineData("", 100)]
    [InlineData("\"creditUsagePercent\": 37.3,", 63)]
    [InlineData("\"creditUsagePercent\": 103,", 0)]
    public async Task ReadsRemainingQuotaAndReportedResetWindow(string percentage, int remaining)
    {
        using var client = new HttpClient(new BillingHandler($$$$"""
            {"config":{ {{{{percentage}}}} "currentPeriod":{
                "type":"USAGE_PERIOD_TYPE_WEEKLY",
                "start":"2026-11-29T00:00:00Z",
                "end":"2026-12-06T00:00:00Z"
            }}}
            """));
        var provider = Provider(client);

        var usage = await provider.FetchAsync();

        Assert.Equal(ProviderState.Ok, usage.State);
        var gauge = Assert.Single(usage.Gauges);
        Assert.Equal("Weekly", gauge.Title);
        Assert.Equal(remaining, gauge.PercentRemaining);
        Assert.Equal(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc).ToLocalTime(), gauge.ResetAt);
        Assert.Equal(604800, gauge.ResetWindowSeconds);
    }

    [Fact]
    public async Task MissingSubscriptionDoesNotShowFullAllowance()
    {
        using var client = new HttpClient(new BillingHandler("""{"config":{}}"""));
        var provider = Provider(client);

        var usage = await provider.FetchAsync();

        Assert.Equal(ProviderState.Ok, usage.State);
        Assert.Empty(usage.Gauges);
        Assert.NotNull(usage.Notice);
    }

    [Fact]
    public async Task FreePlanWithoutRecentLimitHitShowsNoGauge()
    {
        using var client = new HttpClient(new BillingHandler(PeriodOnly, "Free"));

        var usage = await Provider(client, DateTimeOffset.Now.AddHours(-25)).FetchAsync();

        Assert.Equal(ProviderState.Ok, usage.State);
        Assert.Equal("Free", usage.PlanLabel);
        Assert.Empty(usage.Gauges);
        Assert.NotNull(usage.Notice);
    }

    [Fact]
    public async Task FreePlanWithRecentLimitHitShowsNothingRemaining()
    {
        using var client = new HttpClient(new BillingHandler(PeriodOnly, "Free"));

        var usage = await Provider(client, DateTimeOffset.Now.AddHours(-23)).FetchAsync();

        var gauge = Assert.Single(usage.Gauges);
        Assert.Equal(0, gauge.PercentRemaining);
        Assert.NotNull(gauge.ResetAt);
        Assert.Equal(86400, gauge.ResetWindowSeconds);
        Assert.StartsWith("limit hit ", gauge.Subtitle);
        Assert.Null(usage.Notice);
    }

    [Fact]
    public async Task UnconfirmedPlanDoesNotShowFullAllowance()
    {
        using var client = new HttpClient(new BillingHandler(PeriodOnly, plan: null));

        var usage = await Provider(client).FetchAsync();

        Assert.Equal(ProviderState.Error, usage.State);
        Assert.Empty(usage.Gauges);
    }

    [Fact]
    public void ReadsLatestLimitHitAndIgnoresQuotedText()
    {
        string[] lines =
        [
            """{"ts":"2026-12-01T01:00:00Z","msg":"turn.terminal_failure","ctx":{"message":"subscription:free-usage-exhausted: used up"}}""",
            """{"ts":"2026-12-02T01:00:00Z","msg":"shell.turn.inference_failed","ctx":{"message":"subscription:free-usage-exhausted: used up"}}""",
            """{"ts":"2026-12-03T01:00:00Z","msg":"tool.output","ctx":{"message":"subscription:free-usage-exhausted"}}""",
            """{"ts":"2026-12-04T01:00:00Z","msg":"turn.terminal_failure","ctx":{"message":"server error"}}""",
            "free-usage-exhausted {truncated"
        ];

        Assert.Equal(new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero), GrokUsageLog.FindFreeLimitHit(lines));
    }

    [Fact]
    public void CountsFromTheFirstRefusalWithTheSameTokenCount()
    {
        static string Hit(string at, int used) =>
            $$$"""{"ts":"{{{at}}}","msg":"turn.terminal_failure","ctx":{"message":"subscription:free-usage-exhausted: tokens (actual/limit): {{{used}}}/600000. Upgrade"}}""";

        string[] lines =
        [
            Hit("2026-12-02T09:00:00Z", 638704),
            Hit("2026-12-03T10:00:00Z", 608434),
            Hit("2026-12-03T21:00:00Z", 608434)
        ];

        Assert.Equal(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero), GrokUsageLog.FindFreeLimitHit(lines));
    }

    [Theory]
    [InlineData("https://auth.x.ai::b1a00492-073a-47ea-816f-4c329264a828", "oidc", "test-token")]
    [InlineData("https://accounts.x.ai/sign-in", "oauth2", "test-token")]
    [InlineData("https://accounts.x.ai/sign-in", "api_key", null)]
    [InlineData("https://other.example/sign-in", "oidc", null)]
    public void ReadsOnlyDefaultSubscriptionCredentials(string account, string mode, string? expected)
    {
        var contents = $$$"""{"{{{account}}}":{"key":"test-token","auth_mode":"{{{mode}}}"}}""";

        Assert.Equal(expected, GrokAuth.ParseAccessToken(contents));
    }

    private const string PeriodOnly =
        """{"config":{"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-01T00:00:00Z","end":"2026-12-08T00:00:00Z"}}}""";

    private static GrokProvider Provider(HttpClient client, DateTimeOffset? limitHit = null) =>
        new(() => Task.FromResult<string?>("test-token"), client, () => Task.FromResult(limitHit));

    /// <summary>Answers billing with <paramref name="body"/>; a null plan makes settings fail.</summary>
    private sealed class BillingHandler(string body, string? plan = "SuperGrok") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var settings = request.RequestUri?.AbsoluteUri == "https://cli-chat-proxy.grok.com/v1/settings";
            if (!settings)
                Assert.Equal("https://cli-chat-proxy.grok.com/v1/billing?format=credits", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            var status = settings && plan is null ? HttpStatusCode.InternalServerError : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(settings ? $$"""{"subscription_tier_display":"{{plan}}"}""" : body)
            });
        }
    }
}
