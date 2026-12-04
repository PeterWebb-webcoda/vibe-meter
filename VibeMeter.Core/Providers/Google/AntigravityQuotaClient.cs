using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace VibeMeter.Providers.Google;

internal static class AntigravityQuotaClient
{
    private static readonly HttpClient Client = new(
        VibeMeter.Core.SharedHttp.CreateHandler(allowAutoRedirect: false, useProxy: false), disposeHandler: true);

    private static readonly SemaphoreSlim CliGate = new(1, 1);

    internal static async Task<GoogleQuotaSummary?> TryReadAsync(
        string activeEmail = "",
        bool isAutoDetected = true)
    {
        if (isAutoDetected)
        {
            var hubSummary = await TryReadFromHubAsync();
            if (hubSummary is not null) return hubSummary;
        }

        if (CanReadCliForAccount(activeEmail, isAutoDetected, GoogleAuth.TryReadCliAccountEmail()))
        {
            return await TryReadFromCliAsync();
        }

        return null;
    }

    internal static bool CanReadCliForAccount(string activeEmail, bool isAutoDetected, string? cliEmail)
    {
        if (!string.IsNullOrWhiteSpace(cliEmail))
        {
            return !string.IsNullOrWhiteSpace(activeEmail) &&
                string.Equals(activeEmail, cliEmail, StringComparison.OrdinalIgnoreCase);
        }

        return isAutoDetected;
    }

    internal static IEnumerable<string> GetCliCandidates(string geminiDir)
    {
        string exeName = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        string localCli = Path.Combine(geminiDir, "bin", exeName);
        if (File.Exists(localCli))
        {
            yield return localCli;
        }

        yield return "agy";
    }

    private static async Task<GoogleQuotaSummary?> TryReadFromHubAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        string daemonDirectory = Path.Combine(GoogleAuth.GeminiDir, "antigravity", "daemon");
        if (!Directory.Exists(daemonDirectory)) return null;

        try
        {
            var descriptors = new DirectoryInfo(daemonDirectory).GetFiles("hub_*.json")
                .OrderByDescending(file => file.LastWriteTimeUtc);
            foreach (var descriptor in descriptors)
            {
                try
                {
                    using var info = JsonDocument.Parse(
                        await File.ReadAllTextAsync(descriptor.FullName, timeout.Token));
                    var hub = info.RootElement;
                    int port = hub.GetProperty("httpPort").GetInt32();
                    string? csrf = hub.GetProperty("csrfToken").GetString();
                    if (port is < 1 or > 65535 || descriptor.Name != $"hub_{port}.json" ||
                        string.IsNullOrWhiteSpace(csrf) || !IsRunningHub(hub.GetProperty("pid").GetInt32()))
                    {
                        continue;
                    }

                    using var request = new HttpRequestMessage(HttpMethod.Post,
                        $"http://127.0.0.1:{port}/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary")
                    {
                        Content = new StringContent("{}", null, "application/json"),
                    };
                    request.Headers.Add("x-codeium-csrf-token", csrf);
                    request.Headers.Add("Connect-Protocol-Version", "1");
                    using var response = await Client.SendAsync(request, timeout.Token);
                    if (!response.IsSuccessStatusCode) continue;

                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                    if (!body.RootElement.TryGetProperty("response", out var quota)) continue;
                    var summary = GoogleResponseParser.ParseQuotaSummary(quota);
                    if (GoogleProvider.HasGeminiWindows(summary)) return summary;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException
                    or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    // A stopped or updating IDE can leave an unreadable descriptor behind.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // The cloud summary remains available when the IDE is closed or slow.
        }

        return null;
    }

    private static async Task<GoogleQuotaSummary?> TryReadFromCliAsync()
    {
        await CliGate.WaitAsync();
        try
        {
            foreach (string candidate in GetCliCandidates(GoogleAuth.GeminiDir))
            {
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = candidate,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                    };
                    startInfo.ArgumentList.Add("usage");
                    startInfo.ArgumentList.Add("--json");

                    using var process = new Process { StartInfo = startInfo };
                    if (!process.Start()) continue;
                    process.StandardInput.Close();

                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
                    var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);

                    try
                    {
                        await process.WaitForExitAsync(timeout.Token);
                        await Task.WhenAll(stdoutTask, stderrTask);
                    }
                    catch (OperationCanceledException)
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        continue;
                    }

                    if (process.ExitCode != 0) continue;

                    string stdout = await stdoutTask;
                    if (string.IsNullOrWhiteSpace(stdout)) continue;

                    using var body = JsonDocument.Parse(stdout);
                    var summary = GoogleResponseParser.ParseCliUsage(body);
                    if (GoogleProvider.HasGeminiWindows(summary)) return summary;
                }
                catch (Exception ex) when (ex is Win32Exception or IOException or JsonException
                    or OperationCanceledException or InvalidOperationException)
                {
                    // Older CLI binary on PATH, missing executable, or transient parse error.
                }
            }
        }
        finally
        {
            CliGate.Release();
        }

        return null;
    }

    private static bool IsRunningHub(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            string name = process.ProcessName;
            return name.Equals("agy", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("agy.", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
