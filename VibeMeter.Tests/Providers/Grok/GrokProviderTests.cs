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
    public async Task FreePlanEstimatesWhatIsLeftFromTheLastDaysCalls()
    {
        var latest = DateTimeOffset.Now.AddHours(-1);
        var usage = await FreeUsage(new GrokUsage(
            DateTimeOffset.Now.AddHours(-25),
            [new(DateTimeOffset.Now.AddHours(-25), 500_000), new(DateTimeOffset.Now.AddHours(-2), 100_000), new(latest, 50_000)],
            600_000));

        Assert.Equal("Free", usage.PlanLabel);
        var gauge = Assert.Single(usage.Gauges);
        Assert.Equal("Free (est.)", gauge.Title);
        Assert.Equal(75, gauge.PercentRemaining);
        Assert.Equal(latest.AddHours(24).LocalDateTime, gauge.ResetAt);
    }

    [Fact]
    public async Task FreePlanWithRecentLimitHitShowsNothingRemaining()
    {
        var usage = await FreeUsage(new GrokUsage(DateTimeOffset.Now.AddHours(-23), [], 600_000));

        var gauge = Assert.Single(usage.Gauges);
        Assert.Equal(0, gauge.PercentRemaining);
        Assert.NotNull(gauge.ResetAt);
        Assert.Equal(86400, gauge.ResetWindowSeconds);
        Assert.StartsWith("limit hit ", gauge.Subtitle);
    }

    [Fact]
    public async Task FreePlanWithoutALogEstimatesNothing()
    {
        var usage = await FreeUsage(null);

        Assert.Empty(usage.Gauges);
        Assert.NotNull(usage.Notice);
    }

    [Fact]
    public void CountsCachedTokensAtPartWeight()
    {
        string[] lines =
        [
            """{"ts":"2026-12-03T10:00:00Z","msg":"shell.turn.inference_done","ctx":{"prompt_tokens":1000,"cached_prompt_tokens":800,"completion_tokens":50}}""",
            """{"ts":"2026-12-03T11:00:00Z","msg":"tool.output","ctx":{"note":"shell.turn.inference_done"}}"""
        ];

        Assert.Equal(570, Assert.Single(GrokUsageLog.FindCalls(lines)).Tokens);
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

    [Fact]
    public async Task ExpiredSignInShowsTheLastReadingWithTheReason()
    {
        var last = new GrokLastReading(path: null);
        using (var good = new HttpClient(new BillingHandler(
                   """{"config":{"creditUsagePercent": 40,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-01T00:00:00Z","end":"2026-12-08T00:00:00Z"}}}""")))
        {
            await new GrokProvider(() => Task.FromResult<string?>("test-token"), good, () => Task.FromResult<GrokUsage?>(null), last).FetchAsync();
        }

        using var expired = new HttpClient(new StatusHandler(HttpStatusCode.Unauthorized));
        var usage = await new GrokProvider(() => Task.FromResult<string?>("test-token"), expired,
            () => Task.FromResult<GrokUsage?>(null), last).FetchAsync();

        Assert.Equal(ProviderState.Ok, usage.State);
        Assert.Equal(60, Assert.Single(usage.Gauges).PercentRemaining);
        Assert.Contains("sign-in expired", usage.ErrorMessage);
        Assert.Contains("Showing the last reading", usage.Notice);
        Assert.NotNull(usage.SourceObservedAt);
    }

    [Fact]
    public async Task TheCliReport_IsUsedBeforeTheBillingEndpoint_AndWorksOnTheFreePlan()
    {
        // The x.ai token is expired, as it is once Grok Build signs in through cursor.com.
        using var expired = new HttpClient(new StatusHandler(HttpStatusCode.Unauthorized));
        var resets = new DateTimeOffset(2026, 12, 29, 3, 18, 58, TimeSpan.Zero);

        var usage = await new GrokProvider(() => Task.FromResult<string?>("test-token"), expired,
            () => Task.FromResult<GrokUsage?>(null), new GrokLastReading(path: null),
            () => Task.FromResult<GrokCliUsage?>(new GrokCliUsage("Free", null, 11.5, resets))).FetchAsync();

        Assert.Equal(ProviderState.Ok, usage.State);
        Assert.Null(usage.ErrorMessage);
        Assert.Equal("Free", usage.PlanLabel);
        var gauge = Assert.Single(usage.Gauges);
        Assert.Equal("Free", gauge.Title);
        Assert.Equal(89, gauge.PercentRemaining); // 88.5 rounds away from zero
        Assert.Equal(resets.LocalDateTime, gauge.ResetAt);
    }

    [Fact]
    public async Task NoCliReport_FallsBackToTheBillingEndpoint()
    {
        using var client = new HttpClient(new BillingHandler(
            """{"config":{"creditUsagePercent": 40,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-01T00:00:00Z","end":"2026-12-08T00:00:00Z"}}}"""));

        var usage = await new GrokProvider(() => Task.FromResult<string?>("test-token"), client,
            () => Task.FromResult<GrokUsage?>(null), new GrokLastReading(path: null),
            () => Task.FromResult<GrokCliUsage?>(null)).FetchAsync();

        Assert.Equal(60, Assert.Single(usage.Gauges).PercentRemaining);
    }

    [Theory]
    [InlineData("""{"status":"ok","plan":"Free","period":null,"usedPercent":11.5,"resetsAt":"2026-12-29T03:18:58Z","payAsYouGo":{"mode":"disabled"},"partialFailure":null}""", true)]
    [InlineData("""{"status":"ok","plan":"SuperGrok","period":"monthly","usedPercent":0,"resetsAt":null}""", true)]
    [InlineData("""{"status":"error","plan":"Free","usedPercent":11.5}""", false)]
    [InlineData("""{"status":"ok","plan":"Free","usedPercent":null}""", false)]
    [InlineData("""Not signed in. Run grok login.""", false)]
    [InlineData("""[]""", false)]
    public void TheCliUsageJson_IsReadOnlyWhenItIsAFigure(string json, bool isReading)
    {
        var usage = GrokCli.ParseUsage(json);

        Assert.Equal(isReading, usage is not null);
    }

    [Fact]
    public void TheCliUsageJson_KeepsPlanPeriodAndReset()
    {
        var usage = GrokCli.ParseUsage(
            """{"status":"ok","plan":"Free","period":null,"usedPercent":11.5,"resetsAt":"2026-12-29T03:18:58Z"}""");

        Assert.Equal(new GrokCliUsage("Free", null, 11.5, new DateTimeOffset(2026, 12, 29, 3, 18, 58, TimeSpan.Zero)), usage);
    }

    [Fact]
    public async Task ExpiredSignInWithNoEarlierReadingSaysSo()
    {
        using var expired = new HttpClient(new StatusHandler(HttpStatusCode.Unauthorized));
        var usage = await new GrokProvider(() => Task.FromResult<string?>("test-token"), expired,
            () => Task.FromResult<GrokUsage?>(null), new GrokLastReading(path: null)).FetchAsync();

        Assert.Equal(ProviderState.NotConfigured, usage.State);
        Assert.Empty(usage.Gauges);
    }

    [Fact]
    public void LastReadingSurvivesARestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"grok-last-{Guid.NewGuid():N}.json");
        try
        {
            var observed = DateTimeOffset.Now.AddHours(-3);
            new GrokLastReading(path).Save(new GrokReading(observed, "Free",
                [new UsageGauge("free-usage", "Free (est.)", "this PC only", 42, DateTime.Today.AddDays(1), "tip", 86400)]));

            var read = new GrokLastReading(path).Read();

            Assert.NotNull(read);
            Assert.Equal(observed, read.ObservedAt);
            Assert.Equal("Free", read.PlanLabel);
            var gauge = Assert.Single(read.Gauges);
            Assert.Equal(42, gauge.PercentRemaining);
            Assert.Equal(86400, gauge.ResetWindowSeconds);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    private const string PeriodOnly =
        """{"config":{"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-01T00:00:00Z","end":"2026-12-08T00:00:00Z"}}}""";

    private static GrokProvider Provider(HttpClient client, GrokUsage? log = null) =>
        new(() => Task.FromResult<string?>("test-token"), client, () => Task.FromResult(log));

    private static async Task<ProviderUsage> FreeUsage(GrokUsage? log)
    {
        using var client = new HttpClient(new BillingHandler(PeriodOnly, "Free"));
        return await Provider(client, log).FetchAsync();
    }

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
