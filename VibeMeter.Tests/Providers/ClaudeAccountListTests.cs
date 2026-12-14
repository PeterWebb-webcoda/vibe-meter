using VibeMeter.Providers.Claude;
using Xunit;

namespace VibeMeter.Tests.Providers;

/// <summary>
/// The Claude folder list's text form — <c>~/.claude=work,~/.claude_personal=personal</c> —
/// as both the tray's settings editor and the agent's <c>VIBEMETER_CLAUDE_ACCOUNTS</c> write it,
/// and the path rules that decide where each folder's <c>.claude.json</c> lives.
/// </summary>
/// <remarks>
/// Nothing here reads a Claude file: parsing and path resolution are pure. Folders are named
/// under the home directory or a temp root purely as strings.
/// </remarks>
public sealed class ClaudeAccountListTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string Normalised(string path) => ClaudeConfigFolder.NormalisePath(path);

    // ------------------------------------------------------------------ parsing

    [Fact]
    public void NothingConfigured_MeansAnEmptyListAndNoWarnings()
    {
        foreach (var text in new[] { null, "", "   ", "\n\n", " ; , " })
        {
            var (accounts, warnings) = ClaudeAccountList.Parse(text);
            Assert.Empty(accounts);
            Assert.Empty(warnings);
        }
    }

    [Fact]
    public void TheDocumentedExample_GivesTwoFoldersInOrder_WithTheHomeDirectoryExpanded()
    {
        var (accounts, warnings) = ClaudeAccountList.Parse("~/.claude=work,~/.claude_personal=personal");

        Assert.Empty(warnings);
        Assert.Equal(
            [
                new ClaudeAccountSpec(Normalised(Path.Combine(Home, ".claude")), "work"),
                new ClaudeAccountSpec(Normalised(Path.Combine(Home, ".claude_personal")), "personal"),
            ],
            accounts);
    }

    [Fact]
    public void NewlinesSemicolonsAndCommas_AllSeparateEntries_AndBlankEntriesAreIgnored()
    {
        var root = Path.Combine(Path.GetTempPath(), "vibemeter-list");
        var text = $"{root}/a=alpha\r\n\r\n  {root}/b = bravo ;{root}/c=charlie,\n{root}/d=delta\n";

        var (accounts, warnings) = ClaudeAccountList.Parse(text);

        Assert.Empty(warnings);
        Assert.Equal(["alpha", "bravo", "charlie", "delta"], accounts.Select(a => a.Label));
        Assert.Equal(Normalised(Path.Combine(root, "b")), accounts[1].ConfigDir);
    }

    [Fact]
    public void AnEntryIsSplitOnItsLastEquals_SoAFolderMayContainOne()
    {
        var folder = Path.Combine(Path.GetTempPath(), "odd=name", "claude");

        var (accounts, warnings) = ClaudeAccountList.Parse($"{folder}=personal");

        Assert.Empty(warnings);
        var only = Assert.Single(accounts);
        Assert.Equal(Normalised(folder), only.ConfigDir);
        Assert.Equal("personal", only.Label);
    }

    [Fact]
    public void AnInvalidLabel_SkipsThatEntryWithAWarning_AndKeepsTheRest()
    {
        var (accounts, warnings) = ClaudeAccountList.Parse(
            "~/.claude=work\n~/.claude_personal=Personal\n~/.claude_x=has space\n~/.claude_y=1st");

        Assert.Equal("work", Assert.Single(accounts).Label);
        Assert.Equal(3, warnings.Count);
        Assert.Contains("'Personal'", warnings[0], StringComparison.Ordinal);
        Assert.Contains("lowercase", warnings[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("~/.claude")]
    [InlineData("=personal")]
    [InlineData("~/.claude=")]
    [InlineData("  =  ")]
    public void AnEntryThatIsNotFolderEqualsLabel_IsSkippedWithAWarning(string entry)
    {
        var (accounts, warnings) = ClaudeAccountList.Parse($"{entry}\n~/.claude_personal=personal");

        Assert.Equal("personal", Assert.Single(accounts).Label);
        Assert.Single(warnings);
    }

    [Fact]
    public void TheSameFolderTwice_KeepsTheFirst_EvenSpelledDifferently()
    {
        var sep = Path.DirectorySeparatorChar;
        var (accounts, warnings) = ClaudeAccountList.Parse(
            $"~/.claude=work\n{Home}{sep}.claude{sep}=other\n~/.claude/../.claude=third");

        var only = Assert.Single(accounts);
        Assert.Equal("work", only.Label);
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Contains("already listed", w, StringComparison.Ordinal));
    }

    [Fact]
    public void TheSameLabelTwice_KeepsTheFirst()
    {
        var (accounts, warnings) = ClaudeAccountList.Parse(
            "~/.claude=work\n~/.claude_personal=work\n~/.claude_personal=personal");

        Assert.Equal(["work", "personal"], accounts.Select(a => a.Label));
        Assert.Equal(Normalised(Path.Combine(Home, ".claude_personal")), accounts[1].ConfigDir);
        var warning = Assert.Single(warnings);
        Assert.Contains("already used", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatWritesOneEntryPerLine_WithHomeShortened_AndParsesBackToTheSameList()
    {
        var (accounts, _) = ClaudeAccountList.Parse("~/.claude=work;~/.claude_personal=personal");

        var text = ClaudeAccountList.Format(accounts);

        var sep = Path.DirectorySeparatorChar;
        Assert.Equal($"~{sep}.claude=work{Environment.NewLine}~{sep}.claude_personal=personal", text);
        var (again, warnings) = ClaudeAccountList.Parse(text);
        Assert.Empty(warnings);
        Assert.Equal(accounts, again);
        Assert.Equal("", ClaudeAccountList.Format(null));
    }

    // ------------------------------------------------------------- folder paths

    [Fact]
    public void ANamedFolder_KeepsItsSettingsFileInside()
    {
        var dir = Path.Combine(Home, ".claude_personal");

        var folder = ClaudeConfigFolder.ForDirectory("~/.claude_personal/");

        Assert.False(folder.IsDefault);
        Assert.Equal(Normalised(dir), folder.ConfigDir);
        Assert.Equal(Path.Combine(Normalised(dir), ".claude.json"), folder.SettingsFilePath);
        Assert.Equal(Path.Combine(Normalised(dir), ".credentials.json"), folder.CredentialsFilePath);
        Assert.Equal(Path.Combine(Normalised(dir), "usage_cache.json"), folder.CliCachePath);
        Assert.Equal(Path.Combine(Normalised(dir), "projects"), folder.ProjectsDir);
        Assert.True(folder.DesktopHistoryRequiresOrgMatch);
        Assert.Equal($"~{Path.DirectorySeparatorChar}.claude_personal", folder.DisplayPath);
    }

    [Fact]
    public void TheHomeClaudeFolderNamedExplicitly_StillReadsItsSettingsFromTheHomeDirectory()
    {
        // Claude Code run without CLAUDE_CONFIG_DIR writes ~/.claude.json, not
        // ~/.claude/.claude.json — and that is the sign-in someone means by listing ~/.claude.
        foreach (var spelling in new[] { "~/.claude", Path.Combine(Home, ".claude") + Path.DirectorySeparatorChar })
        {
            var folder = ClaudeConfigFolder.ForDirectory(spelling);

            Assert.Equal(Path.Combine(Home, ".claude.json"), folder.SettingsFilePath);
            Assert.Equal(Path.Combine(Normalised(Path.Combine(Home, ".claude")), ".credentials.json"), folder.CredentialsFilePath);
            Assert.Contains("run `/login` in Claude Code", folder.SignInCommand, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnyOtherFolder_IsToldToSignInWithTheVariablePointingAtIt()
    {
        var folder = ClaudeConfigFolder.ForDirectory("~/.claude_personal");

        Assert.Contains("CLAUDE_CONFIG_DIR", folder.SignInCommand, StringComparison.Ordinal);
        // PowerShell needs an absolute path because a quoted tilde is literal.
        Assert.Contains(OperatingSystem.IsWindows() ? folder.ConfigDir : folder.DisplayPath,
            folder.SignInCommand, StringComparison.Ordinal);
        Assert.Contains("/login", folder.SignInCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void ABlankFolder_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => ClaudeConfigFolder.ForDirectory("  "));
    }
}

/// <summary>
/// The parts of the folder rules that read environment variables, kept apart so they can run
/// in the environment collection without serialising the pure tests above.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class ClaudeConfigFolderEnvironmentTests
{
    private const string ConfigDirVariable = "CLAUDE_CONFIG_DIR";
    private const string ScratchVariable = "VIBEMETER_TEST_CLAUDE_ROOT";

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void TheDefaultFolder_FollowsClaudeConfigDir_ReadAtEachAccess_ExactlyAsBefore()
    {
        var folder = ClaudeConfigFolder.Default();
        var relocated = Path.Combine(Path.GetTempPath(), "vibemeter-default-claude");

        WithVariable(ConfigDirVariable, null, () =>
        {
            Assert.True(folder.IsDefault);
            Assert.False(folder.DesktopHistoryRequiresOrgMatch);
            Assert.Equal(Path.Combine(Home, ".claude"), folder.ConfigDir);
            Assert.Equal(Path.Combine(Home, ".claude.json"), folder.SettingsFilePath);
            Assert.Equal(Path.Combine(Home, ".claude", ".credentials.json"), folder.CredentialsFilePath);
        });

        WithVariable(ConfigDirVariable, relocated, () =>
        {
            Assert.Equal(relocated, folder.ConfigDir);
            Assert.Equal(Path.Combine(relocated, ".claude.json"), folder.SettingsFilePath);
            Assert.Equal(Path.Combine(relocated, "usage_cache.json"), folder.CliCachePath);
            Assert.Equal(Path.Combine(relocated, ".credentials.json"), ClaudeAuth.CredentialsFilePath);
        });
    }

    [Fact]
    public void ANamedFolder_IgnoresClaudeConfigDir()
    {
        var named = ClaudeConfigFolder.ForDirectory("~/.claude_personal");

        WithVariable(ConfigDirVariable, Path.Combine(Path.GetTempPath(), "elsewhere"), () =>
            Assert.Equal(ClaudeConfigFolder.NormalisePath(Path.Combine(Home, ".claude_personal")), named.ConfigDir));
    }

    [Fact]
    public void EnvironmentVariablesInAFolder_AreExpandedInEitherSpelling()
    {
        var root = Path.Combine(Path.GetTempPath(), "vibemeter-env-root");

        WithVariable(ScratchVariable, root, () =>
        {
            var (accounts, warnings) = ClaudeAccountList.Parse(
                $"%{ScratchVariable}%/one=one\n${ScratchVariable}/two=two\n${{{ScratchVariable}}}/three=three");

            Assert.Empty(warnings);
            Assert.Equal(
                new[] { "one", "two", "three" }.Select(n => ClaudeConfigFolder.NormalisePath(Path.Combine(root, n))),
                accounts.Select(a => a.ConfigDir));
        });
    }

    private static void WithVariable(string name, string? value, Action body)
    {
        var saved = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, value);
            body();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, saved);
        }
    }
}
