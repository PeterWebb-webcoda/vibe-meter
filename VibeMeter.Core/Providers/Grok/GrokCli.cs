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
