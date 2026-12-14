using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VibeMeter.Core;
using VibeMeter.Providers.Claude;
using Xunit;

namespace VibeMeter.Tests.Providers;

/// <summary>
/// The 2026-12-10 regression: the usage endpoint was polled every minute, kept answering
/// 429 with a one-hour Retry-After, and each pause put the card back on a CLI cache two days
/// old — 46% of Fable shown left against a real 5%. The last live reading must be reused
/// between polls, and preferred over an older file while the endpoint is paused.
/// </summary>
/// <remarks>No test reaches the network; every token is synthetic.</remarks>
[Collection(EnvironmentCollection.Name)]
public sealed class ClaudeHeldLiveReadingTests : IDisposable
{
    private const string ConfigDirVariable = "CLAUDE_CONFIG_DIR";
    private const string SyntheticToken = "sk-ant-oat01-SYNTHETIC-HELD-READING-TESTS-ONLY-7777777777-DO-NOT-LOG";

    private static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "Providers", "Claude", "Fixtures");

    private readonly string _scratch = Path.Combine(
        Path.GetTempPath(), "vibemeter-tests", Guid.NewGuid().ToString("N"));

    private DateTimeOffset _now = DateTimeOffset.Now;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task PollsWithinTheRefreshInterval_ReuseTheLiveReading_WithoutAskingAgain()
    {
        var dir = WriteCredentialsAndOldCache();
        using var handler = new ScriptedHandler(_ => Usage(fiveHour: 14));
        var provider = NewProvider(handler);

        var first = await WithConfigDirAsync(dir, provider.FetchAsync);
        _now += TimeSpan.FromMinutes(1);
        var second = await WithConfigDirAsync(dir, provider.FetchAsync);
        _now += TimeSpan.FromMinutes(1);
        var third = await WithConfigDirAsync(dir, provider.FetchAsync);

        Assert.Equal(1, handler.UsageCalls);
        foreach (var usage in new[] { first, second, third })
        {
            Assert.Equal(ProviderState.Ok, usage.State);
            Assert.Equal("Anthropic usage API", usage.SourceLabel);
            Assert.Equal(86, usage.Gauges.Single(g => g.Id == "claude-5h").PercentRemaining);
        }

        // Once the interval has passed it asks again.
        _now += ClaudeProvider.DefaultLiveRefreshInterval;
        await WithConfigDirAsync(dir, provider.FetchAsync);
        Assert.Equal(2, handler.UsageCalls);
    }

    [Fact]
    public async Task WhileRateLimited_TheLastLiveReadingBeatsAnOlderFile_AndSaysSo()
    {
        var dir = WriteCredentialsAndOldCache();
        var rateLimited = false;
        using var handler = new ScriptedHandler(_ => rateLimited ? RateLimited(3600) : Usage(fiveHour: 14));
        var provider = NewProvider(handler);

        await WithConfigDirAsync(dir, provider.FetchAsync);

        rateLimited = true;
        _now += TimeSpan.FromMinutes(40);
        var limited = await WithConfigDirAsync(dir, provider.FetchAsync);

        Assert.Equal(ProviderState.Ok, limited.State);
        Assert.StartsWith("Anthropic usage API", limited.SourceLabel);
        Assert.NotEqual("Claude Code CLI cache", limited.SourceLabel);
        Assert.Equal(86, limited.Gauges.Single(g => g.Id == "claude-5h").PercentRemaining);
        Assert.NotNull(limited.ErrorMessage);
        Assert.Contains("rate-limiting", limited.ErrorMessage!, StringComparison.Ordinal);
        Assert.NotNull(limited.SourceDiagnostic);
    }

    [Fact]
    public async Task AFileWrittenAfterTheLastLiveReading_WinsOverIt()
    {
        var dir = WriteCredentialsAndOldCache();
        var rateLimited = false;
        using var handler = new ScriptedHandler(_ => rateLimited ? RateLimited(3600) : Usage(fiveHour: 14));
        var provider = NewProvider(handler);

        await WithConfigDirAsync(dir, provider.FetchAsync);

        // A /usage in Claude Code rewrites the cache after the live reading was taken.
        await Task.Delay(20);
        File.WriteAllText(Path.Combine(dir, "usage_cache.json"), $$"""
            { "timestamp": "{{DateTimeOffset.UtcNow.AddSeconds(5):O}}", "data": {
                "five_hour": { "utilization": 50, "resets_at": "{{DateTimeOffset.UtcNow.AddHours(2):O}}" },
                "seven_day": { "utilization": 60, "resets_at": "{{DateTimeOffset.UtcNow.AddDays(2):O}}" } } }
            """);

        rateLimited = true;
        _now += TimeSpan.FromMinutes(10);
        var limited = await WithConfigDirAsync(dir, provider.FetchAsync);

        Assert.Equal("Claude Code CLI cache", limited.SourceLabel);
        Assert.Equal(50, limited.Gauges.Single(g => g.Id == "claude-5h").PercentRemaining);
    }

    [Fact]
    public async Task AfterARestartDuringA429_TheSavedLiveReadingIsShown_NotTheOldFile()
    {
        // 14/12/2026: the tray was restarted during a pause, lost its in-memory reading, and
        // painted a six-day-old CLI cache whose windows had all reset: 100% left everywhere.
        var dir = WriteCredentialsAndOldCache();
        var store = new ClaudeLastLiveStore(Path.Combine(_scratch, "claude-last-live-reading.json"));

        using var ok = new ScriptedHandler(_ => Usage(fiveHour: 14));
        await WithConfigDirAsync(dir, NewProvider(ok, store).FetchAsync);
        Assert.True(File.Exists(Path.Combine(_scratch, "claude-last-live-reading.json")));
        Assert.DoesNotContain(SyntheticToken, File.ReadAllText(Path.Combine(_scratch, "claude-last-live-reading.json")), StringComparison.Ordinal);

        // A new process: new provider, same file, and the endpoint is rate-limiting.
        _now += TimeSpan.FromMinutes(30);
        using var limited = new ScriptedHandler(_ => RateLimited(3600));
        var restarted = await WithConfigDirAsync(dir, NewProvider(limited, store).FetchAsync);

        Assert.StartsWith("Anthropic usage API", restarted.SourceLabel);
        Assert.Equal(86, restarted.Gauges.Single(g => g.Id == "claude-5h").PercentRemaining);
        Assert.Equal(23, restarted.Gauges.Single(g => g.Id == "claude-weekly").PercentRemaining);
    }

    [Fact]
    public async Task ASavedReadingFromAnotherSignIn_IsNotShown()
    {
        var dir = WriteCredentialsAndOldCache();
        var store = new ClaudeLastLiveStore(Path.Combine(_scratch, "claude-last-live-reading.json"));
        using var ok = new ScriptedHandler(_ => Usage(fiveHour: 14));
        await WithConfigDirAsync(dir, NewProvider(ok, store).FetchAsync);

        // Signed in as someone else: different token, no .claude.json account to match.
        WriteCredentials(SyntheticToken.Replace("7777777777", "8888888888"));
        _now += TimeSpan.FromMinutes(30);
        using var limited = new ScriptedHandler(_ => RateLimited(3600));
        var other = await WithConfigDirAsync(dir, NewProvider(limited, store).FetchAsync);

        Assert.Equal("Claude Code CLI cache", other.SourceLabel);
    }

    // ------------------------------------------------------------------------- helpers

    private ClaudeProvider NewProvider(HttpMessageHandler handler, ClaudeLastLiveStore? store = null) => new(
        new ClaudeAuth(),
        () => new ClaudeApiClient(new HttpClient(handler, disposeHandler: false)),
        clock: () => _now,
        lastLiveStore: store);

    private string WriteCredentialsAndOldCache()
    {
        WriteCredentials(SyntheticToken);
        File.Copy(Path.Combine(FixtureDirectory, "linux-usage_cache.json"), Path.Combine(_scratch, "usage_cache.json"));
        return _scratch;
    }

    private void WriteCredentials(string token)
    {
        Directory.CreateDirectory(_scratch);
        var expiry = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeMilliseconds();
        File.WriteAllText(Path.Combine(_scratch, ".credentials.json"), $$"""
            {
              "claudeAiOauth": {
                "accessToken": "{{token}}",
                "expiresAt": {{expiry}},
                "subscriptionType": "team",
                "rateLimitTier": "default_claude_max_5x"
              }
            }
            """);
    }

    private static HttpResponseMessage Usage(int fiveHour) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""
            {
              "five_hour": { "utilization": {{fiveHour}}, "resets_at": "{{DateTimeOffset.UtcNow.AddHours(3):O}}" },
              "seven_day": { "utilization": 77, "resets_at": "{{DateTimeOffset.UtcNow.AddDays(1):O}}" }
            }
            """, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage RateLimited(int retryAfterSeconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{\"error\":{\"type\":\"rate_limit_error\"}}", Encoding.UTF8, "application/json"),
        };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
        return response;
    }

    private static async Task<T> WithConfigDirAsync<T>(string dir, Func<Task<T>> body)
    {
        var saved = Environment.GetEnvironmentVariable(ConfigDirVariable);
        try
        {
            Environment.SetEnvironmentVariable(ConfigDirVariable, dir);
            return await body();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConfigDirVariable, saved);
        }
    }

    /// <summary>Answers usage requests from a script, profile requests with 404. Never reaches a socket.</summary>
    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int UsageCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.ToString() == ClaudeApiClient.UsageUrl)
            {
                UsageCalls++;
                return Task.FromResult(respond(request));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
