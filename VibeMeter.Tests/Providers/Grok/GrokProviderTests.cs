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
        var provider = new GrokProvider(() => Task.FromResult<string?>("test-token"), client);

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
        var provider = new GrokProvider(() => Task.FromResult<string?>("test-token"), client);

        var usage = await provider.FetchAsync();

        Assert.Equal(ProviderState.Ok, usage.State);
        Assert.Empty(usage.Gauges);
        Assert.NotNull(usage.Notice);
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

    private sealed class BillingHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://cli-chat-proxy.grok.com/v1/billing?format=credits", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }
    }
}
