using System.Net;
using VibeMeter.Providers.Claude;
using Xunit;

namespace VibeMeter.Tests.Providers;

/// <summary>
/// The usage fetch retries once on a timeout or transport error, and never on an answer —
/// above all not on a 429, where a second request keeps the edge's rate rule tripped.
/// </summary>
public sealed class ClaudeApiClientRetryTests
{
    private const string Usage = """{"five_hour":{"utilization":10,"resets_at":null},"seven_day":{"utilization":20,"resets_at":null}}""";

    [Fact]
    public async Task ATimeoutIsRetriedOnce()
    {
        var handler = new SequenceHandler(_ => throw new TaskCanceledException(), _ => Ok(Usage));
        using var client = new ClaudeApiClient(new HttpClient(handler));

        var result = await client.GetUsageAsync("token");

        Assert.Equal(ClaudeApiOutcome.Success, result.Outcome);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task TwoTimeoutsFailAfterTheRetry()
    {
        var handler = new SequenceHandler(_ => throw new HttpRequestException(), _ => throw new TaskCanceledException());
        using var client = new ClaudeApiClient(new HttpClient(handler));

        var result = await client.GetUsageAsync("token");

        Assert.Equal(ClaudeApiOutcome.Failed, result.Outcome);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task AnAnswerIsNotRetried(HttpStatusCode status)
    {
        var handler = new SequenceHandler(_ => new HttpResponseMessage(status), _ => Ok(Usage));
        using var client = new ClaudeApiClient(new HttpClient(handler));

        var result = await client.GetUsageAsync("token");

        Assert.NotEqual(ClaudeApiOutcome.Success, result.Outcome);
        Assert.Equal(1, handler.Calls);
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class SequenceHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] steps) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var step = steps[Math.Min(Calls, steps.Length - 1)];
            Calls++;
            return Task.FromResult(step(request));
        }
    }
}
