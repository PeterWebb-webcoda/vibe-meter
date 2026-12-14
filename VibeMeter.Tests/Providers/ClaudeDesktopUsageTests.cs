using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VibeMeter.Providers.Claude;
using Xunit;
using ZstdSharp;

namespace VibeMeter.Tests.Providers;

public sealed class ClaudeDesktopUsageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly Guid _user = Guid.NewGuid(), _org = Guid.NewGuid();
    private readonly DateTimeOffset _time = DateTimeOffset.UtcNow.AddMinutes(-4);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteResponse()
    {
        File.WriteAllText(Path.Combine(_dir, "config.json"),
            JsonSerializer.Serialize(new { lastKnownAccountUuid = _user, lastActiveOrgUuid = _org }));
        var key = Encoding.UTF8.GetBytes($"1/0/https://claude.ai/api/organizations/{_org}/usage?via=plan&pace=1");
        var name = BinaryPrimitives.ReadUInt64LittleEndian(SHA1.HashData(key)).ToString("x16") + "_0";
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "Cache", "Cache_Data")).FullName, name);
        using var compressor = new Compressor();
        var body = compressor.Wrap("""
            {"five_hour":{"utilization":39},"seven_day":{"utilization":52},
             "limits":[{"kind":"weekly_scoped","percent":48,"scope":{"model":{"display_name":"Fable"}}}]}
            """u8);
        var metadata = Encoding.ASCII.GetBytes($"\0date:{_time:R}\0");
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0xfcfb6d1ba7725c30UL);
        writer.Write(5);
        writer.Write(key.Length);
        writer.Write(0L);
        writer.Write(key);
        writer.Write(body);
        writer.Write(0xf4fa6f45970d41d8UL);
        writer.Write(new byte[16]);
        writer.Write(metadata);
        writer.Write(SHA256.HashData(key));
        writer.Write(0xf4fa6f45970d41d8UL);
        writer.Write(0L);
        writer.Write(metadata.Length);
        writer.Write(0);
        return path;
    }

    [Fact]
    public async Task DuringPause_SettingsBeatsPreResetCache_AndPreservesServerTime()
    {
        WriteResponse();
        var folder = ClaudeConfigFolder.ForDirectory(_dir).WithDesktopHistoryPath(Path.Combine(_dir, "history.json"));
        File.WriteAllText(folder.SettingsFilePath, JsonSerializer.Serialize(new
        {
            oauthAccount = new { accountUuid = _user, organizationUuid = _org },
            cachedUsageUtilization = new { accountUuid = _user, fetchedAtMs = _time.AddHours(-1).ToUnixTimeMilliseconds(),
                utilization = new { five_hour = new { utilization = 20 } } }
        }));
        File.WriteAllText(folder.CliCachePath, """
            {"timestamp":"2020-01-01T00:00:00Z","data":{"five_hour":{"utilization":14,"resets_at":"2020-01-01T01:00:00Z"}}}
            """);
        File.WriteAllText(folder.CredentialsFilePath, """
            {"claudeAiOauth":{"accessToken":"synthetic-test-only"}}
            """);
        var gate = new ClaudeRateLimitGate();
        gate.Pause(DateTimeOffset.Now.AddMinutes(30), "429");
        var provider = new ClaudeProvider(new ClaudeAuth(folder), () => throw new InvalidOperationException(), rateLimitGate: gate);
        var result = await provider.FetchAsync();
        Assert.Equal(new[] { 61, 48, 52 }, result.Gauges.Select(g => g.PercentRemaining));
        Assert.Equal(_time.ToUnixTimeSeconds(), result.SourceObservedAt?.ToUnixTimeSeconds());
        Assert.Equal("Claude Desktop usage", result.SourceLabel);
    }

    [Fact]
    public async Task RejectsOtherAccountsOtherOrganisationsAndTruncatedFiles()
    {
        var path = WriteResponse();
        Task<ClaudeUsageSnapshot?> Read(Guid user, Guid org) => ClaudeDesktopUsage.ReadAsync(_dir,
            new ClaudeOAuthAccount { AccountUuid = user.ToString(), OrganizationUuid = org.ToString() });
        Assert.Null(await Read(Guid.NewGuid(), _org));
        Assert.Null(await Read(_user, Guid.NewGuid()));
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Null(await Read(_user, _org));
    }

    [Fact]
    public void MissingUtilisationIsNotAFullAllowance()
    {
        var data = new ClaudeUsageData { FiveHour = new(), SevenDay = new() { Utilization = 0 } };
        var snapshot = ClaudeUsageSources.FromLiveApi(data, DateTime.Now)!;
        var gauge = Assert.Single(ClaudeProvider.BuildGauges(snapshot, null, "Claude Code"));
        Assert.Equal("claude-weekly", gauge.Id);
        Assert.Equal(100, gauge.PercentRemaining);
    }

    [Fact]
    public void CodeCacheRequiresTheSameAccount()
    {
        var settings = new ClaudeSettingsFile
        {
            OauthAccount = new ClaudeOAuthAccount { AccountUuid = _user.ToString() },
            CachedUsage = JsonSerializer.SerializeToElement(new { accountUuid = _user,
                fetchedAtMs = _time.ToUnixTimeMilliseconds(), utilization = new { five_hour = new { utilization = 39 } } })
        };
        Assert.Equal(39, ClaudeUsageSources.FromSettings(settings)?.FiveHourPercentUsed);
        settings.OauthAccount.AccountUuid = Guid.NewGuid().ToString();
        Assert.Null(ClaudeUsageSources.FromSettings(settings));
    }
}
