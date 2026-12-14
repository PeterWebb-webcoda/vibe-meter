using System;
using VibeMeter.Providers.Google;
using Xunit;

namespace VibeMeter.Tests.Providers.Google;

/// <summary>
/// The 14/12/2026 regression: each <c>agy usage --json</c> run whose last update check was
/// over 15 minutes old spawned agy's background updater. The updater's own agy child opened
/// a visible console that took the foreground: 31 of 31 traced flashes in one night. The
/// read must switch auto-update off for its own child, and only for that child.
/// </summary>
public sealed class AntigravityCliStartInfoTests
{
    [Fact]
    public void TheUsageRead_DisablesAgyAutoUpdate_WithTheValueAgyAccepts()
    {
        var startInfo = AntigravityQuotaClient.CreateCliStartInfo(@"C:\fake\agy.exe");

        // "true", not "1": agy 1.5.30 ignored "1" and spawned the updater anyway.
        Assert.Equal("AGY_CLI_DISABLE_AUTO_UPDATE", AntigravityQuotaClient.DisableAutoUpdateVariable);
        Assert.Equal("true", startInfo.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
    }

    [Fact]
    public void TheUsageRead_StaysHiddenNonInteractiveAndCaptured()
    {
        var startInfo = AntigravityQuotaClient.CreateCliStartInfo(@"C:\fake\agy.exe");

        Assert.Equal(@"C:\fake\agy.exe", startInfo.FileName);
        Assert.Equal(new[] { "usage", "--json" }, startInfo.ArgumentList);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.True(startInfo.RedirectStandardInput);
    }

    [Fact]
    public void DisablingAutoUpdate_DoesNotLeakIntoThisProcess()
    {
        // Set on the child's copy of the environment only, so agy started by the user or
        // the IDE, and anything else this process launches, keep updating as normal.
        var before = Environment.GetEnvironmentVariable(AntigravityQuotaClient.DisableAutoUpdateVariable);

        _ = AntigravityQuotaClient.CreateCliStartInfo(@"C:\fake\agy.exe");

        Assert.Equal(before, Environment.GetEnvironmentVariable(AntigravityQuotaClient.DisableAutoUpdateVariable));
    }
}
