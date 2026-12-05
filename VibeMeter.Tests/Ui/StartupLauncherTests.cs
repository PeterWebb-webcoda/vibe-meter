using System;
using System.Collections.Generic;
using System.IO;
using VibeMeter.Core.Security;
using VibeMeter.Ui.Services;
using VibeMeter.Ui.ViewModels;
using Xunit;

namespace VibeMeter.Tests.Ui;

/// <summary>
/// Every test points the launcher at a temporary folder and a fake shortcut writer. The
/// real Startup folder must never be reached from a test: settings tests used to delete
/// the user's real <c>VibeMeter.lnk</c> on every run on Windows, so the app did not start
/// at the next logon.
/// </summary>
public sealed class StartupLauncherTests : IDisposable
{
    private const string Exe = @"C:\Users\someone\AppData\Local\Programs\VibeMeter\VibeMeter.exe";

    private readonly string _dir;
    private readonly string _folder;
    private readonly List<(string Link, string Target)> _written = new();

    public StartupLauncherTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vibemeter-tests-" + Guid.NewGuid().ToString("N"));
        _folder = Path.Combine(_dir, "Startup");
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Records the call and writes a placeholder file, as the real writer would.</summary>
    private bool FakeWriter(string link, string target)
    {
        _written.Add((link, target));
        File.WriteAllText(link, "lnk");
        return true;
    }

    private StartupLauncher Launcher(string exe = Exe, Func<string, string, bool>? writer = null) =>
        new(_folder, exe, writer ?? FakeWriter);

    [Fact]
    public void Enable_WritesAShortcutToTheExe_AndNoBatch()
    {
        var launcher = Launcher();

        launcher.Enable();

        Assert.Equal(new[] { (launcher.ShortcutPath, Exe) }, _written);
        Assert.True(File.Exists(launcher.ShortcutPath));
        Assert.False(File.Exists(launcher.BatchPath));
    }

    [Fact]
    public void Enable_KeepsAnExistingShortcut_AndRemovesAStrayBatch()
    {
        var launcher = Launcher();
        File.WriteAllText(launcher.ShortcutPath, "hand-made");
        File.WriteAllText(launcher.BatchPath, "old");

        launcher.Enable();

        Assert.Empty(_written);
        Assert.Equal("hand-made", File.ReadAllText(launcher.ShortcutPath));
        Assert.False(File.Exists(launcher.BatchPath));
    }

    [Fact]
    public void Enable_FallsBackToABatch_WhenNoShortcutCanBeWritten()
    {
        var launcher = Launcher(writer: (_, _) => false);

        launcher.Enable();

        Assert.False(File.Exists(launcher.ShortcutPath));
        Assert.Contains($"start \"\" \"{Exe}\"", File.ReadAllText(launcher.BatchPath));
    }

    [Fact]
    public void Disable_RemovesBothForms()
    {
        var launcher = Launcher();
        File.WriteAllText(launcher.ShortcutPath, "lnk");
        File.WriteAllText(launcher.BatchPath, "bat");

        launcher.Disable();

        Assert.False(launcher.IsRegistered);
    }

    [Fact]
    public void RestoreIfMissing_PutsTheShortcutBack()
    {
        var launcher = Launcher();

        Assert.True(launcher.RestoreIfMissing());

        Assert.True(File.Exists(launcher.ShortcutPath));
    }

    [Fact]
    public void RestoreIfMissing_LeavesAnExistingLauncherAlone()
    {
        var launcher = Launcher();
        File.WriteAllText(launcher.BatchPath, "bat");

        Assert.False(launcher.RestoreIfMissing());

        Assert.Empty(_written);
        Assert.False(File.Exists(launcher.ShortcutPath));
    }

    [Theory]
    [InlineData(@"E:\Dev\vibe-meter\VibeMeter\bin\Debug\net10.0-windows\VibeMeter.exe")]
    [InlineData(@"E:\Dev\vibe-meter\VibeMeter\bin\Release\net10.0-windows\win-x64\VibeMeter.exe")]
    public void RestoreIfMissing_NeverRegistersADevelopmentBuild(string exe)
    {
        var launcher = Launcher(exe);

        Assert.False(launcher.RestoreIfMissing());

        Assert.False(launcher.IsRegistered);
    }

    [Fact]
    public void TheRealShortcutWriter_WritesALinkInATemporaryFolder()
    {
        if (!OperatingSystem.IsWindows()) return;

        var link = Path.Combine(_folder, StartupLauncher.ShortcutFileName);

        Assert.True(WindowsShortcut.TryWrite(link, Exe));

        Assert.True(File.Exists(link));
    }

    [Fact]
    public void ARelativeStartupFolderIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new StartupLauncher("Startup", Exe, FakeWriter));
    }

    [Fact]
    public void TheSettingsWindow_AddsAndRemovesTheLauncherItWasGiven()
    {
        var service = new SettingsService(new UnavailableProtector(), Path.Combine(_dir, "settings"));
        var main = new MainViewModel(new ProviderRegistry(new SettingsGoogleAccountSource(service)), service);
        var launcher = Launcher();
        var window = new SettingsViewModel(main, service, startupLauncher: launcher);

        window.LaunchAtStartup = true;
        window.Save();
        Assert.True(File.Exists(launcher.ShortcutPath));

        window.LaunchAtStartup = false;
        window.Save();
        Assert.False(launcher.IsRegistered);
    }

    /// <summary>No secret store: these settings hold no secrets.</summary>
    private sealed class UnavailableProtector : ISecretProtector
    {
        public bool TryProtect(string plaintext, out string protectedValue)
        { protectedValue = ""; return false; }

        public bool TryUnprotect(string protectedValue, out string plaintext)
        { plaintext = ""; return false; }
    }
}
