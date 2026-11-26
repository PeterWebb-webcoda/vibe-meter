using System;
using System.Linq;
using System.Text.Json;
using VibeMeter.Providers.Google;
using Xunit;

namespace VibeMeter.Tests.Providers.Google;

/// <summary>
/// The quota summary as Google sends it, and what the provider makes of it: a real
/// reading drawn as gauges, Google's placeholder refused, an absent fraction read as
/// exhausted, and model-scoped pools ("Gemini 4 Argon") kept apart from the
/// group-level gauges.
/// </summary>
/// <remarks>
/// The two recorded shapes come from the same Google AI Pro account and token, seconds
/// apart on 26/11/2026: <see cref="DailyPayload"/> from
/// <c>daily-cloudcode-pa.googleapis.com</c> (the host Antigravity uses, matching its usage
/// panel) and <see cref="PlaceholderPayload"/> from the production host, which reported
/// every window full and resetting a whole window from the moment of the call.
/// </remarks>
public sealed class GoogleQuotaSummaryTests
{
    // The instant the placeholder below was recorded; its resets are this + window.
    private static readonly DateTime RecordedAtUtc = new(2026, 11, 26, 8, 22, 50, DateTimeKind.Utc);

    private const string DailyPayload = """
        {
          "groups": [
            {
              "displayName": "Gemini Models",
              "description": "Models within this group: Gemini 3.8 Flash",
              "buckets": [
                { "bucketId": "gemini-weekly", "displayName": "Weekly Limit Remaining",
                  "window": "weekly", "resetTime": "2026-12-03T07:30:01Z",
                  "description": "You have used some of your weekly limit, it will fully refresh in 6 days, 23 hours.",
                  "remainingFraction": 0.89034206 },
                { "bucketId": "gemini-5h", "displayName": "Five Hour Limit Remaining",
                  "window": "5h", "resetTime": "2026-11-26T12:30:01Z",
                  "description": "You have used some of your 5-hour limit, it will fully refresh in 4 hours, 7 minutes.",
                  "remainingFraction": 0.5613683 }
              ]
            },
            {
              "displayName": "Claude and GPT models",
              "buckets": [
                { "bucketId": "3p-weekly", "displayName": "Weekly Limit Remaining",
                  "window": "weekly", "remainingFraction": 1 },
                { "bucketId": "3p-5h", "displayName": "Five Hour Limit Remaining",
                  "window": "5h", "remainingFraction": 1 }
              ]
            }
          ]
        }
        """;

    private const string PlaceholderPayload = """
        {
          "groups": [
            {
              "displayName": "Gemini Models",
              "description": "Models within this group: Gemini Flash, Gemini Pro",
              "buckets": [
                { "bucketId": "gemini-weekly", "displayName": "Weekly Limit Remaining",
                  "window": "weekly", "resetTime": "2026-12-03T08:22:50Z", "remainingFraction": 1 },
                { "bucketId": "gemini-5h", "displayName": "Five Hour Limit Remaining",
                  "window": "5h", "resetTime": "2026-11-26T13:22:50Z", "remainingFraction": 1 }
              ]
            },
            {
              "displayName": "Claude and GPT models",
              "description": "Models within this group: Claude Opus, Claude Sonnet, GPT-OSS",
              "buckets": [
                { "bucketId": "3p-weekly", "displayName": "Weekly Limit Remaining",
                  "window": "weekly", "resetTime": "2026-12-03T08:22:50Z", "remainingFraction": 1 },
                { "bucketId": "3p-5h", "displayName": "Five Hour Limit Remaining",
                  "window": "5h", "resetTime": "2026-11-26T13:22:50Z", "remainingFraction": 1 }
              ]
            }
          ]
        }
        """;

    // A model-scoped pool, observed 06/11/2026 as a third group: a single weekly bucket
    // (no 5h pairing) and a group description that must survive into the tooltip.
    private const string ArgonPayload = """
        {
          "groups": [
            {
              "displayName": "Gemini Models",
              "buckets": [
                { "bucketId": "gemini-weekly", "displayName": "Weekly Limit Remaining",
                  "window": "weekly", "remainingFraction": 0.99783385,
                  "resetTime": "2026-11-10T12:14:53Z" },
                { "bucketId": "gemini-5h", "displayName": "Five Hour Limit Remaining",
                  "window": "5h", "remainingFraction": 1 }
              ]
            },
            {
              "displayName": "Claude and GPT models",
              "buckets": [
                { "bucketId": "3p-weekly", "displayName": "Weekly Limit Remaining",
                  "window": "weekly", "remainingFraction": 0.3502272,
                  "resetTime": "2026-11-10T12:17:21Z" },
                { "bucketId": "3p-5h", "displayName": "Five Hour Limit Remaining",
                  "window": "5h", "remainingFraction": 1 }
              ]
            },
            {
              "displayName": "Gemini 4 Argon",
              "description": "For paid Pro plans, Argon quota is separate. Higher Argon quota (included as part of the larger Gemini quota bucket) is available on Ultra plans.",
              "buckets": [
                { "bucketId": "gemini-argon-wtu-weekly",
                  "displayName": "Gemini 4 Argon Weekly Limit",
                  "description": "You have used some of your weekly limit, it will fully refresh in 4 days, 12 hours.",
                  "window": "weekly", "remainingFraction": 0.101092,
                  "resetTime": "2026-11-10T12:17:54Z" }
              ]
            }
          ]
        }
        """;

    private static GoogleQuotaSummary Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return GoogleResponseParser.ParseQuotaSummary(doc);
    }

    // ── A real reading ─────────────────────────────────────────────────────

    [Fact]
    public void DailyReading_IsNotAPlaceholder()
    {
        Assert.False(GoogleProvider.IsPlaceholderSummary(Parse(DailyPayload), RecordedAtUtc));
    }

    [Fact]
    public void DailyReading_GaugesMatchAntigravitysUsagePanel()
    {
        var summary = Parse(DailyPayload);

        var gemini = GoogleProvider.BuildWindowedGauges(summary.Groups[0], RecordedAtUtc).ToList();
        var claudeGpt = GoogleProvider.BuildWindowedGauges(summary.Groups[1], RecordedAtUtc).ToList();

        Assert.Equal(("Gemini 5h", 56), (gemini[0].Title, gemini[0].PercentRemaining));
        Assert.Equal(("Gemini Weekly", 89), (gemini[1].Title, gemini[1].PercentRemaining));
        Assert.Equal(new DateTime(2026, 11, 26, 12, 30, 1, DateTimeKind.Utc), gemini[0].ResetAt?.ToUniversalTime());
        Assert.Equal(new DateTime(2026, 12, 3, 7, 30, 1, DateTimeKind.Utc), gemini[1].ResetAt?.ToUniversalTime());

        // Untouched windows: full, and no reset to show.
        Assert.All(claudeGpt, g => Assert.Equal(100, g.PercentRemaining));
        Assert.All(claudeGpt, g => Assert.Null(g.ResetAt));
    }

    // ── Google's placeholder ───────────────────────────────────────────────

    [Fact]
    public void ProductionPlaceholder_IsRecognised()
    {
        Assert.True(GoogleProvider.IsPlaceholderSummary(Parse(PlaceholderPayload), RecordedAtUtc));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]    // response latency and modest clock skew
    [InlineData(-5)]
    public void Placeholder_IsRecognisedWithinTheTolerance(int skewMinutes)
    {
        var now = RecordedAtUtc.AddMinutes(skewMinutes);
        Assert.True(GoogleProvider.IsPlaceholderSummary(Parse(PlaceholderPayload), now));
    }

    [Fact]
    public void FullWindowsWithFixedResetsFarFromAWholeWindow_AreAReading()
    {
        // Same payload read 30 minutes later: the resets no longer sit a whole window
        // away, so they are fixed boundaries, not recomputed ones.
        Assert.False(GoogleProvider.IsPlaceholderSummary(
            Parse(PlaceholderPayload), RecordedAtUtc.AddMinutes(30)));
    }

    [Fact]
    public void EveryWindowUntouched_IsAReadingNotAPlaceholder()
    {
        // An account that has used nothing: all full, no reset anywhere.
        const string json = """
            { "groups": [ { "displayName": "Gemini Models", "buckets": [
                { "bucketId": "gemini-weekly", "window": "weekly", "remainingFraction": 1 },
                { "bucketId": "gemini-5h", "window": "5h", "remainingFraction": 1 } ] } ] }
            """;
        Assert.False(GoogleProvider.IsPlaceholderSummary(Parse(json), RecordedAtUtc));
    }

    [Fact]
    public void OneHonestBucket_MakesTheSummaryAReading()
    {
        const string json = """
            { "groups": [ { "displayName": "Gemini Models", "buckets": [
                { "bucketId": "gemini-weekly", "window": "weekly",
                  "resetTime": "2026-12-03T08:22:50Z", "remainingFraction": 1 },
                { "bucketId": "gemini-5h", "window": "5h",
                  "resetTime": "2026-11-26T12:30:01Z", "remainingFraction": 0.4 } ] } ] }
            """;
        Assert.False(GoogleProvider.IsPlaceholderSummary(Parse(json), RecordedAtUtc));
    }

    [Fact]
    public void DisabledBuckets_DoNotDecideIt()
    {
        // A disabled limit reports full whatever happens; it neither proves nor
        // disproves a placeholder.
        const string json = """
            { "groups": [ { "displayName": "Gemini Models", "buckets": [
                { "bucketId": "gemini-weekly", "window": "weekly",
                  "resetTime": "2026-12-03T08:22:50Z", "remainingFraction": 1 },
                { "bucketId": "gemini-5h", "window": "5h", "disabled": true,
                  "remainingFraction": 1 } ] } ] }
            """;
        Assert.True(GoogleProvider.IsPlaceholderSummary(Parse(json), RecordedAtUtc));
    }

    [Theory]
    [InlineData("""{ "groups": [] }""")]
    [InlineData("""{}""")]
    [InlineData("{ \"groups\": [ { \"displayName\": \"All Models\", \"buckets\": [ { \"bucketId\": \"gemini-3-flash\", \"displayName\": \"Gemini 3 Flash\", \"remainingFraction\": 1, \"resetTime\": \"2026-12-03T08:22:50Z\" } ] } ] }")]
    public void NoWindowedBuckets_IsNotCalledAPlaceholder(string json)
    {
        // Nothing windowed to judge. A summary without windows is routed to the
        // per-model path (fetchAvailableModels), which this check does not cover.
        Assert.False(GoogleProvider.IsPlaceholderSummary(Parse(json), RecordedAtUtc));
    }

    [Fact]
    public void BuildWindowedGauges_DropsARollingResetButKeepsTheFigure()
    {
        var summary = Parse(PlaceholderPayload);

        var gauges = GoogleProvider.BuildWindowedGauges(summary.Groups[0], RecordedAtUtc).ToList();

        Assert.All(gauges, g => Assert.Null(g.ResetAt));
        Assert.All(gauges, g => Assert.Equal(100, g.PercentRemaining));
    }

    // ── An absent fraction ─────────────────────────────────────────────────

    [Fact]
    public void AbsentRemainingFraction_ReadsAsExhausted()
    {
        // proto3 JSON omits default-valued scalars, so an exhausted window arrives with
        // its reset and no fraction at all.
        const string json = """
            { "groups": [ { "displayName": "Gemini Models", "buckets": [
                { "bucketId": "gemini-5h", "window": "5h",
                  "resetTime": "2026-11-26T12:30:01Z",
                  "description": "You have hit your 5-hour limit." } ] } ] }
            """;

        var bucket = Assert.Single(Parse(json).Groups[0].Buckets);
        Assert.Equal(0.0, bucket.RemainingFraction);

        var gauge = Assert.Single(GoogleProvider.BuildWindowedGauges(Parse(json).Groups[0], RecordedAtUtc));
        Assert.Equal(0, gauge.PercentRemaining);
    }

    // ── Model-scoped pools ─────────────────────────────────────────────────

    [Fact]
    public void Parse_ParsesArgonScopedWeeklyBucket()
    {
        var summary = Parse(ArgonPayload);

        var argon = summary.Groups[2];
        Assert.True(argon.IsWindowed);
        var bucket = Assert.Single(argon.Buckets);
        Assert.Equal("gemini-argon-wtu-weekly", bucket.BucketId);
        Assert.Equal("weekly", bucket.Window);
        Assert.Equal(10, Math.Round(bucket.RemainingFraction * 100));
        Assert.NotNull(bucket.ResetAtUtc);
        Assert.Contains("fully refresh", bucket.Description);
        // The pool's semantics live on the group, not the bucket.
        Assert.Contains("Ultra plans", argon.Description);
    }

    [Fact]
    public void BuildWindowedGauges_ArgonGroupKeepsOwnIdentity()
    {
        var argon = Parse(ArgonPayload).Groups[2];

        var gauge = Assert.Single(GoogleProvider.BuildWindowedGauges(argon));

        // Must not collide with the group-level "Gemini Weekly" gauge id/title.
        Assert.Equal("google-gemini-4-argon-weekly", gauge.Id);
        Assert.Equal("Gemini 4 Argon Weekly", gauge.Title);
        Assert.Equal(10, gauge.PercentRemaining);
        Assert.Contains("Ultra plans", gauge.TooltipText);
    }

    [Fact]
    public void BuildWindowedGauges_MainGroupsKeepStableShortNames()
    {
        var summary = Parse(ArgonPayload);

        var gemini = GoogleProvider.BuildWindowedGauges(summary.Groups[0]).ToList();
        var claudeGpt = GoogleProvider.BuildWindowedGauges(summary.Groups[1]).ToList();

        // Windows sort 5h-first.
        Assert.Equal("Gemini 5h", gemini[0].Title);
        Assert.Equal("Gemini Weekly", gemini[1].Title);
        Assert.Equal("Claude/GPT 5h", claudeGpt[0].Title);
        Assert.Equal("Claude/GPT Weekly", claudeGpt[1].Title);
    }
}
