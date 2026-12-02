using System.Text.Json;
using VibeMeter.Core;
using VibeMeter.Providers.Google;
using Xunit;

namespace VibeMeter.Tests.Providers.Google;

/// <summary>
/// Tests for the Antigravity language-server hub responses — the Connect-protocol
/// envelope unwrap, and gauges built from the model-scoped groups the hub serves but
/// Google's Cloud Code endpoints do not (the "Gemini 4 Argon" weekly pool, observed
/// 06/11/2026).
/// </summary>
public sealed class AntigravityHubTests
{
    // Recorded shape from a live hub call: "response" envelope, three groups, and the
    // Argon group carrying a single weekly bucket (no 5h pairing) plus a description
    // that must survive into the gauge tooltip.
    private const string HubPayload = """
        {
          "response": {
            "groups": [
              {
                "displayName": "Gemini Models",
                "description": "Models within this group: Gemini Flash, Gemini Pro",
                "buckets": [
                  { "bucketId": "gemini-weekly", "displayName": "Weekly Limit Remaining",
                    "window": "weekly", "remainingFraction": 0.99783385,
                    "resetTime": "2026-11-10T12:14:53Z",
                    "description": "You have used some of your weekly limit." },
                  { "bucketId": "gemini-5h", "displayName": "Five Hour Limit Remaining",
                    "window": "5h", "remainingFraction": 1,
                    "resetTime": "2026-11-06T04:48:38Z" }
                ]
              },
              {
                "displayName": "Claude and GPT models",
                "buckets": [
                  { "bucketId": "3p-weekly", "displayName": "Weekly Limit Remaining",
                    "window": "weekly", "remainingFraction": 0.3502272,
                    "resetTime": "2026-11-10T12:17:21Z" },
                  { "bucketId": "3p-5h", "displayName": "Five Hour Limit Remaining",
                    "window": "5h", "remainingFraction": 1,
                    "resetTime": "2026-11-06T04:48:38Z" }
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
        }
        """;

    [Fact]
    public void Parse_UnwrapsConnectResponseEnvelope()
    {
        using var doc = JsonDocument.Parse(HubPayload);
        var root = doc.RootElement.TryGetProperty("response", out var inner) ? inner : doc.RootElement;
        var summary = GoogleResponseParser.ParseQuotaSummary(root);

        Assert.Equal(3, summary.Groups.Count);
        Assert.Equal("Gemini Models", summary.Groups[0].DisplayName);
        Assert.Equal("Gemini 4 Argon", summary.Groups[2].DisplayName);
    }

    [Fact]
    public void Parse_ParsesArgonScopedWeeklyBucket()
    {
        using var doc = JsonDocument.Parse(HubPayload);
        var root = doc.RootElement.GetProperty("response");
        var summary = GoogleResponseParser.ParseQuotaSummary(root);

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
        using var doc = JsonDocument.Parse(HubPayload);
        var root = doc.RootElement.GetProperty("response");
        var summary = GoogleResponseParser.ParseQuotaSummary(root);
        var argon = summary.Groups[2];

        var gauges = GoogleProvider.BuildWindowedGauges(argon).ToList();

        var gauge = Assert.Single(gauges);
        // Must not collide with the group-level "Gemini Weekly" gauge id/title.
        Assert.Equal("google-gemini-4-argon-weekly", gauge.Id);
        Assert.Equal("Gemini 4 Argon Weekly", gauge.Title);
        Assert.Equal(10, gauge.PercentRemaining);
        Assert.Contains("Ultra plans", gauge.TooltipText);
    }

    [Fact]
    public void BuildWindowedGauges_MainGroupsKeepStableShortNames()
    {
        using var doc = JsonDocument.Parse(HubPayload);
        var root = doc.RootElement.GetProperty("response");
        var summary = GoogleResponseParser.ParseQuotaSummary(root);

        var gemini = GoogleProvider.BuildWindowedGauges(summary.Groups[0]).ToList();
        var claudeGpt = GoogleProvider.BuildWindowedGauges(summary.Groups[1]).ToList();

        // Windows sort 5h-first.
        Assert.Equal("Gemini 5h", gemini[0].Title);
        Assert.Equal("Gemini Weekly", gemini[1].Title);
        Assert.Equal("Claude/GPT 5h", claudeGpt[0].Title);
        Assert.Equal("Claude/GPT Weekly", claudeGpt[1].Title);
    }
}
