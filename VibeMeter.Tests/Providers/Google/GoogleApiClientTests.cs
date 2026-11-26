using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VibeMeter.Providers.Google;
using Xunit;

namespace VibeMeter.Tests.Providers.Google;

/// <summary>
/// Which Cloud Code host the client asks, and what it does with the answer.
/// </summary>
/// <remarks>
/// The production host answers the quota summary with a placeholder (see
/// <see cref="GoogleApiClient"/>), so every call goes to the daily host the Antigravity
/// language server uses, and a failure there is reported rather than papered over by
/// another host. A stub handler stands in for the network.
/// </remarks>
public sealed class GoogleApiClientTests
{
    private const string Path = "/v1internal:retrieveUserQuotaSummary";

    [Fact]
    public void AsksTheHostAntigravityItselfUses()
    {
        Assert.Equal("https://daily-cloudcode-pa.googleapis.com", GoogleApiClient.BaseUrl);
    }

    [Fact]
    public async Task PostsToTheGivenHostWithTheIdeUserAgent()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"groups":[]}"""));

        using var doc = await Post(handler);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(GoogleApiClient.BaseUrl + Path, request.Url);
        Assert.Equal("Bearer token", request.Authorization);
        Assert.StartsWith("antigravity/", request.UserAgent);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AFailedCall_IsReportedWithGooglesMessage_AndNoOtherHostIsTried(HttpStatusCode status)
    {
        var handler = new StubHandler(_ => Json(status,
            """{"error":{"message":"You do not have a valid license of this product."}}"""));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Post(handler));

        Assert.Contains("valid license", ex.Message);
        Assert.Contains(Path, ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AFailedCallWithNoJsonError_FallsBackToTheStatusText()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>bad gateway</html>"),
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Post(handler));

        Assert.Contains("502", ex.Message);
    }

    private static Task<System.Text.Json.JsonDocument> Post(StubHandler handler) =>
        GoogleApiClient.PostAsync(
            new HttpClient(handler), GoogleApiClient.BaseUrl, Path, "token", "{}", CancellationToken.None);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record SeenRequest(string Url, string? Authorization, string UserAgent);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public List<SeenRequest> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new SeenRequest(
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Headers.UserAgent.ToString()));
            return Task.FromResult(_respond(request));
        }
    }
}
