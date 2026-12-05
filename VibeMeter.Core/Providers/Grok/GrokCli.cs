using System.Diagnostics;

namespace VibeMeter.Providers.Grok;

/// <summary>How a test message through the Grok CLI ended.</summary>
public enum GrokTestOutcome
{
    /// <summary>Grok answered: the sign-in is current and the usage endpoint should answer too.</summary>
    Sent,

    /// <summary>The CLI is not signed in. Only <c>grok login</c> fixes that.</summary>
    NotSignedIn,

    /// <summary>The CLI is not installed where it is looked for.</summary>
    NotInstalled,

    /// <summary>Anything else: a timeout, a refusal, an exit code.</summary>
    Failed
}

public sealed record GrokTestResult(GrokTestOutcome Outcome, string Message);

/// <summary>The plan's usage limit, as <c>grok usage --json</c> reports it.</summary>
/// <param name="Plan">The plan's name, e.g. "Free".</param>
/// <param name="Period">The limit's period when the plan has one, e.g. "monthly"; null on Free.</param>
public sealed record GrokCliUsage(string? Plan, string? Period, double UsedPercent, DateTimeOffset? ResetsAt);

/// <summary>
/// Drives the Grok Build CLI for the card's buttons: a one-line test message, which makes the
/// CLI renew its sign-in and gives the usage endpoint something current to report, and the
/// sign-in itself when that is what is needed.
/// </summary>
/// <remarks>
/// The test message overrides the system prompt and turns off memory, search and subagents,
/// so it costs a few dozen tokens instead of the tens of thousands a normal Grok Build turn
/// starts with. That matters on the Free plan, whose allowance is counted in tokens.
/// </remarks>
public static class GrokCli
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan UsageTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a <c>grok usage</c> reading is reused. Each call starts the CLI — a binary of
    /// close to 300 MB that takes several seconds — so it is not run on every refresh. A sent
    /// test message clears it, so the refresh that follows is current.
    /// </summary>
    internal static readonly TimeSpan UsageCacheLifetime = TimeSpan.FromMinutes(2);

    private static readonly SemaphoreSlim UsageGate = new(1, 1);
    private static (DateTimeOffset At, GrokCliUsage? Usage)? _cachedUsage;

    /// <summary>
    /// The plan's usage limit from <c>grok usage --json</c>, reused for
    /// <see cref="UsageCacheLifetime"/>; null when the CLI is missing, signed out, slow, or
    /// reports anything but a figure.
    /// </summary>
    /// <remarks>
    /// The CLI reports this from whichever sign-in it uses. Since Grok Build moved to its
    /// "unified" channel that is a cursor.com session, which the x.ai token the billing
    /// endpoint takes is no longer renewed by, so this is the reading that stays current.
    /// </remarks>
    public static async Task<GrokCliUsage?> ReadUsageAsync(CancellationToken cancellationToken = default)
    {
        await UsageGate.WaitAsync(cancellationToken);
        try
        {
            if (_cachedUsage is { } cached && DateTimeOffset.Now - cached.At < UsageCacheLifetime)
                return cached.Usage;

            var usage = await RunUsageAsync(cancellationToken);
            _cachedUsage = (DateTimeOffset.Now, usage);
            return usage;
        }
        finally
        {
            UsageGate.Release();
        }
    }

    /// <summary>Makes the next <see cref="ReadUsageAsync"/> ask the CLI again.</summary>
    public static void ForgetCachedUsage() => _cachedUsage = null;

    private static async Task<GrokCliUsage?> RunUsageAsync(CancellationToken cancellationToken)
    {
        if (FindExecutable() is not { } grok) return null;

        var start = new ProcessStartInfo(grok)
        {
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("usage");
        start.ArgumentList.Add("--json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(UsageTimeout);

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }

        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                _ = await error;
                return process.ExitCode == 0 ? ParseUsage(await output) : null;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
        }
    }

    /// <summary>
    /// Reads <c>{"status":"ok","plan":"Free","period":null,"usedPercent":11.5,"resetsAt":"…"}</c>.
    /// Anything without <c>status: ok</c> and a finite percentage is not a reading.
    /// </summary>
    internal static GrokCliUsage? ParseUsage(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            if (Text(root, "status") is not { } status || !status.Equals("ok", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!root.TryGetProperty("usedPercent", out var percent) ||
                percent.ValueKind != System.Text.Json.JsonValueKind.Number ||
                !double.IsFinite(percent.GetDouble()))
                return null;

            DateTimeOffset? resetsAt = Text(root, "resetsAt") is { } reset &&
                                       DateTimeOffset.TryParse(reset, System.Globalization.CultureInfo.InvariantCulture,
                                           System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : null;

            return new GrokCliUsage(Text(root, "plan"), Text(root, "period"), percent.GetDouble(), resetsAt);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        static string? Text(System.Text.Json.JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String &&
            value.GetString() is { Length: > 0 } text
                ? text
                : null;
    }

    private const string TestPrompt = "Reply with exactly: OK";
    private const string TestSystemPrompt = "You are a connectivity check. Reply with exactly what is asked and nothing else.";

    /// <summary>The CLI, where its installer puts it: <c>~/.grok/bin/grok.exe</c>, else on PATH.</summary>
    internal static string? FindExecutable()
    {
        var name = OperatingSystem.IsWindows() ? "grok.exe" : "grok";
        var installed = Path.Combine(GrokAuth.HomeDirectory(), "bin", name);
        if (File.Exists(installed)) return installed;

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(folder.Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry.
            }
        }

        return null;
    }

    public static async Task<GrokTestResult> SendTestMessageAsync(CancellationToken cancellationToken = default)
    {
        if (FindExecutable() is not { } grok)
            return new(GrokTestOutcome.NotInstalled, "Grok Build isn't installed on this PC.");

        // An empty folder of its own, so the CLI has no project to read into the prompt.
        var workDir = Path.Combine(Path.GetTempPath(), "VibeMeter", "grok-test");
        Directory.CreateDirectory(workDir);

        var start = new ProcessStartInfo(grok)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
                 {
                     "-p", TestPrompt,
                     "--system-prompt-override", TestSystemPrompt,
                     "--no-memory", "--disable-web-search", "--no-subagents", "--no-plan",
                     "--max-turns", "1",
                     "--cwd", workDir
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TestTimeout);

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new(GrokTestOutcome.Failed, "Grok Build could not be started.");
        }

        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);

            try
            {
                await process.WaitForExitAsync(timeout.Token);
                var text = await output + "\n" + await error;

                if (text.Contains("Not signed in", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("grok login", StringComparison.OrdinalIgnoreCase))
                    return new(GrokTestOutcome.NotSignedIn, "Grok isn't signed in on this PC. Sign in to Grok, then try again.");

                if (process.ExitCode == 0) ForgetCachedUsage();

                return process.ExitCode == 0
                    ? new(GrokTestOutcome.Sent, "Test message sent.")
                    : new(GrokTestOutcome.Failed, $"Grok Build exited with code {process.ExitCode}.");
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new(GrokTestOutcome.Failed, "Grok Build didn't answer within 90 seconds.");
            }
        }
    }

    /// <summary>
    /// Opens <c>grok login</c> in a console window of its own. Signing in is interactive (a
    /// browser, or a device code to type), so it is handed to the user rather than run hidden.
    /// </summary>
    public static bool StartSignIn()
    {
        if (FindExecutable() is not { } grok) return false;

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(grok, "login") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
