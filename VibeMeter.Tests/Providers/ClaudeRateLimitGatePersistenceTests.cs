using VibeMeter.Providers.Claude;
using Xunit;

namespace VibeMeter.Tests.Providers;

/// <summary>
/// A 429 pause must outlive the process that earned it. On 14/12/2026, four tray restarts
/// inside an hour each forgot the pause, asked the endpoint again at once, and were each
/// answered with a fresh one-hour Retry-After.
/// </summary>
public sealed class ClaudeRateLimitGatePersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vibemeter-tests", Guid.NewGuid().ToString("N"));
    private string GateFile => Path.Combine(_dir, "claude-rate-limit.json");

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void APause_IsHonouredByTheNextProcess()
    {
        var until = DateTimeOffset.Now.AddMinutes(40);
        new ClaudeRateLimitGate(GateFile).Pause(until, "HTTP 429 (Retry-After 2400 s)");

        var restarted = new ClaudeRateLimitGate(GateFile);

        Assert.True(restarted.IsPaused(DateTimeOffset.Now));
        Assert.Equal(until, restarted.PausedUntil);
        Assert.Equal("HTTP 429 (Retry-After 2400 s)", restarted.Reason);
    }

    [Fact]
    public void ClearingAfterASuccess_RemovesTheSavedPause()
    {
        var gate = new ClaudeRateLimitGate(GateFile);
        gate.Pause(DateTimeOffset.Now.AddMinutes(40), "429");
        gate.Clear();

        Assert.False(File.Exists(GateFile));
        Assert.False(new ClaudeRateLimitGate(GateFile).IsPaused(DateTimeOffset.Now));
    }

    [Fact]
    public void AnExpiredOrAbsurdSavedPause_IsIgnored()
    {
        new ClaudeRateLimitGate(GateFile).Pause(DateTimeOffset.Now.AddSeconds(-5), "old");
        Assert.False(new ClaudeRateLimitGate(GateFile).IsPaused(DateTimeOffset.Now));

        // More than the one-hour ceiling: a corrupt or hand-edited file must not mean silence.
        new ClaudeRateLimitGate(GateFile).Pause(DateTimeOffset.Now.AddDays(3), "absurd");
        Assert.False(new ClaudeRateLimitGate(GateFile).IsPaused(DateTimeOffset.Now));
    }

    [Fact]
    public void TheSharedGate_ActuallySavesToTheDefaultFile()
    {
        // 0.5.12 shipped with the shared gate's path null: a static-initialisation order bug
        // left every production provider with an in-memory-only pause.
        Assert.NotNull(ClaudeRateLimitGate.Shared.FilePath);
        Assert.Equal(ClaudeRateLimitGate.DefaultPath, ClaudeRateLimitGate.Shared.FilePath);
        Assert.EndsWith(Path.Combine("VibeMeter", "claude-rate-limit.json"), ClaudeRateLimitGate.Shared.FilePath);
    }

    [Fact]
    public void AGateWithNoFile_KeepsNothingOnDisk()
    {
        new ClaudeRateLimitGate().Pause(DateTimeOffset.Now.AddMinutes(40), "429");
        Assert.False(Directory.Exists(_dir));
    }
}
