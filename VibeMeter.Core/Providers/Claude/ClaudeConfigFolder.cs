using System;
using System.Linq;
using System.IO;

namespace VibeMeter.Providers.Claude;

/// <summary>
/// Every path one Claude Code sign-in keeps on this machine — the config directory, its
/// <c>.claude.json</c>, its OAuth credential, its usage cache and its transcript tree — and
/// whether the machine-wide desktop-app history may stand in for it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a value rather than static paths.</b> Claude Code keeps one sign-in per config
/// directory, and a user with a work and a personal account runs the second one with
/// <c>CLAUDE_CONFIG_DIR=~/.claude_personal</c>. Vibe Meter used to resolve every path from
/// that one variable, so a machine could show and publish only one Claude account. Each
/// <see cref="ClaudeProvider"/> now reads through one of these instead, so two providers can
/// read two folders side by side without either seeing the other's files.
/// </para>
/// <para>
/// <b>Two kinds.</b> <see cref="Default"/> is exactly the rule this app has always used:
/// <c>CLAUDE_CONFIG_DIR</c> when set, else <c>~/.claude</c> with its <c>.claude.json</c> in
/// the home directory, re-read on every access so that the variable keeps working the way
/// it always has (and so tests that set it around a call still steer it).
/// <see cref="ForDirectory"/> is one named folder from the user's folder list, fixed at
/// construction and independent of the environment.
/// </para>
/// <para>
/// <b>The desktop history is machine-wide.</b> The Claude desktop app's
/// <c>plan-usage-history.json</c> records whichever account the DESKTOP app is signed in to,
/// which may be either folder's. The default folder uses it unconditionally, as it always
/// has; a named folder uses it only when the history's latest sample was taken under the
/// organisation that folder's <c>.claude.json</c> names (see
/// <see cref="DesktopHistoryRequiresOrgMatch"/>). Otherwise an empty personal folder would
/// show — and publish, under the personal label — the work account's figures.
/// </para>
/// </remarks>
public sealed class ClaudeConfigFolder
{
    private const string ConfigDirVariable = "CLAUDE_CONFIG_DIR";
    private const string SettingsFileName = ".claude.json";

    /// <summary>The explicit folder, already expanded and normalised; null for the default.</summary>
    private readonly string? _explicitDir;

    /// <summary>A stand-in for the machine-wide desktop history, for tests only.</summary>
    private readonly string? _desktopHistoryOverride;

    private ClaudeConfigFolder(string? explicitDir, string? desktopHistoryOverride = null)
    {
        _explicitDir = explicitDir;
        _desktopHistoryOverride = desktopHistoryOverride;
    }

    /// <summary>
    /// The same folder, reading the desktop history from <paramref name="path"/> instead of
    /// the machine's. Internal: the real file lives under the user's application-data folder,
    /// which a test must neither read nor write, and whose location differs per platform.
    /// </summary>
    internal ClaudeConfigFolder WithDesktopHistoryPath(string path) => new(_explicitDir, path);

    /// <summary>
    /// The folder this app has always read: <c>CLAUDE_CONFIG_DIR</c> when it is set, else
    /// <c>~/.claude</c> — with <c>.claude.json</c> at <c>~/.claude.json</c> in the latter case,
    /// which is where Claude Code keeps it when the variable is unset. Resolved afresh on
    /// every access, exactly as the static paths it replaces were. The desktop history is
    /// used unconditionally, also as before.
    /// </summary>
    public static ClaudeConfigFolder Default() => new(null);

    /// <summary>
    /// One explicitly named folder, as a Claude folder list entry names it. A leading
    /// <c>~</c> and environment variables are expanded, and the path is made absolute.
    /// <c>.claude.json</c> is <c>&lt;dir&gt;/.claude.json</c>, EXCEPT when the folder is
    /// <c>~/.claude</c> itself: Claude Code run without <c>CLAUDE_CONFIG_DIR</c> keeps that
    /// folder's settings in the home directory, as <c>~/.claude.json</c>, and that is the
    /// sign-in a user means when they list <c>~/.claude</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The path is blank or cannot be a path.</exception>
    public static ClaudeConfigFolder ForDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            throw new ArgumentException("A Claude config folder needs a path.", nameof(dir));

        return new ClaudeConfigFolder(NormalisePath(dir));
    }

    /// <summary>True for <see cref="Default"/>: paths follow <c>CLAUDE_CONFIG_DIR</c>.</summary>
    public bool IsDefault => _explicitDir is null;

    /// <summary>The config directory itself, absolute for a named folder.</summary>
    public string ConfigDir => _explicitDir ?? DefaultConfigDir();

    /// <summary>
    /// The non-secret plan and identity metadata Claude Code writes at sign-in
    /// (<c>.claude.json</c>'s <c>oauthAccount</c> block).
    /// </summary>
    public string SettingsFilePath
    {
        get
        {
            if (_explicitDir is null)
            {
                // Today's rule, verbatim: in HOME unless the variable relocates the tree.
                var configDir = Environment.GetEnvironmentVariable(ConfigDirVariable);
                return string.IsNullOrWhiteSpace(configDir)
                    ? Path.Combine(HomePath, SettingsFileName)
                    : Path.Combine(configDir.Trim(), SettingsFileName);
            }

            return IsHomeClaudeDir(_explicitDir)
                ? Path.Combine(HomePath, SettingsFileName)
                : Path.Combine(_explicitDir, SettingsFileName);
        }
    }

    /// <summary>The CLI's OAuth credential. A secret: read, never logged or copied.</summary>
    public string CredentialsFilePath => Path.Combine(ConfigDir, ".credentials.json");

    /// <summary>The CLI's usage cache.</summary>
    public string CliCachePath => Path.Combine(ConfigDir, "usage_cache.json");

    /// <summary>The per-project conversation transcripts the cost breakdown is read from.</summary>
    public string ProjectsDir => Path.Combine(ConfigDir, "projects");

    /// <summary>
    /// The desktop app's sampled history. The same file for every folder — it is
    /// machine-wide — so whether a folder may use it is decided by
    /// <see cref="DesktopHistoryRequiresOrgMatch"/>, not by this path.
    /// </summary>
    public string DesktopHistoryPath => _desktopHistoryOverride ?? ClaudeUsageSources.DesktopHistoryPath;

    /// <summary>
    /// False for the default folder, which uses the desktop history unconditionally (as it
    /// always has). True for a named folder, which may use it only when the history's latest
    /// sample names the same organisation as this folder's <c>.claude.json</c> — and not at
    /// all when either side names none.
    /// </summary>
    public bool DesktopHistoryRequiresOrgMatch => _explicitDir is not null;

    /// <summary>
    /// The folder as a person would write it — the home directory shortened to <c>~</c> —
    /// for user-facing messages and log lines. A path, never a secret.
    /// </summary>
    public string DisplayPath => CollapseHome(ConfigDir);

    /// <summary>
    /// What to run to sign this folder in, phrased to sit inside a sentence. The default
    /// folder, and a named <c>~/.claude</c>, need only <c>/login</c>; any other folder has to
    /// be signed in with <c>CLAUDE_CONFIG_DIR</c> pointing at it, or the login lands in
    /// <c>~/.claude</c> instead.
    /// </summary>
    internal string SignInCommand
    {
        get
        {
            if (_explicitDir is null || IsHomeClaudeDir(_explicitDir))
                return "run `/login` in Claude Code";

            // Windows gets the absolute path: PowerShell does not expand `~` inside quotes,
            // so `~\.claude_personal` would sign in a literal folder named `~` under the
            // current directory. bash does expand `~` after `=` in a prefix assignment, so the
            // short form is kept there unless the path needs quoting, when the absolute path
            // is quoted instead (a quoted `~` would not expand either).
            if (OperatingSystem.IsWindows())
                return $"run `$env:CLAUDE_CONFIG_DIR='{ConfigDir.Replace("'", "''")}'; claude` then `/login`";

            var plain = DisplayPath.All(c => !char.IsWhiteSpace(c) && c is not ('\'' or '"' or '$' or '`' or '\\'));
            return plain
                ? $"run `CLAUDE_CONFIG_DIR={DisplayPath} claude` then `/login`"
                : $"run `CLAUDE_CONFIG_DIR='{ConfigDir.Replace("'", "'\\''")}' claude` then `/login`";
        }
    }

    /// <inheritdoc />
    public override string ToString() => DisplayPath;

    // --- path rules shared with ClaudeAccountList -----------------------------------------

    /// <summary>
    /// Compares two normalised folder paths: ignoring case on Windows, whose file system
    /// does, and exactly elsewhere.
    /// </summary>
    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Expands a leading <c>~</c> and environment variables (<c>%VAR%</c>, and <c>$VAR</c> /
    /// <c>${VAR}</c> when set), makes the path absolute and trims trailing separators, so
    /// that two spellings of one folder compare equal under <see cref="PathComparer"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The path cannot be a path.</exception>
    public static string NormalisePath(string path)
    {
        var expanded = ExpandPath(path.Trim());

        string full;
        try
        {
            full = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            throw new ArgumentException($"'{path}' is not a usable folder path.", nameof(path), ex);
        }

        // Path.TrimEndingDirectorySeparator leaves a root ("/", "C:\") alone, which is what
        // we want: a root without its separator is a different path.
        return Path.TrimEndingDirectorySeparator(full);
    }

    /// <summary>
    /// Expands a leading <c>~</c> to the home directory, then environment variables. Leaves
    /// the result relative if it was.
    /// </summary>
    public static string ExpandPath(string path)
    {
        var value = path;

        if (value == "~")
        {
            value = HomePath;
        }
        else if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
        {
            value = Path.Combine(HomePath, value[2..]);
        }

        // %VAR% on every platform (the .NET API does only that form)...
        value = Environment.ExpandEnvironmentVariables(value);

        // ...and the shell forms people paste from a Unix profile. An unset variable is left
        // as written rather than expanded to nothing, so a typo produces an odd folder name
        // in a message rather than silently reading the parent directory.
        value = System.Text.RegularExpressions.Regex.Replace(
            value,
            @"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}|\$(?<name>[A-Za-z_][A-Za-z0-9_]*)",
            match => Environment.GetEnvironmentVariable(match.Groups["name"].Value) is { Length: > 0 } set
                ? set
                : match.Value);

        return value;
    }

    /// <summary>Shortens a path inside the home directory to <c>~/…</c>.</summary>
    internal static string CollapseHome(string path)
    {
        var home = Path.TrimEndingDirectorySeparator(HomePath);
        if (string.IsNullOrEmpty(home)) return path;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(path, home, comparison)) return "~";

        if (path.Length > home.Length
            && path.StartsWith(home, comparison)
            && (path[home.Length] == Path.DirectorySeparatorChar || path[home.Length] == Path.AltDirectorySeparatorChar))
        {
            return "~" + Path.DirectorySeparatorChar + path[(home.Length + 1)..];
        }

        return path;
    }

    private static string HomePath => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string DefaultConfigDir()
    {
        var configDir = Environment.GetEnvironmentVariable(ConfigDirVariable);
        return string.IsNullOrWhiteSpace(configDir)
            ? Path.Combine(HomePath, ".claude")
            : configDir.Trim();
    }

    /// <summary>True when a normalised path is <c>~/.claude</c> itself.</summary>
    private static bool IsHomeClaudeDir(string normalisedDir) =>
        PathComparer.Equals(normalisedDir, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(HomePath, ".claude"))));
}
