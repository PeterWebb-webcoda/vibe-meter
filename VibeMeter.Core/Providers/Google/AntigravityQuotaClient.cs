using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace VibeMeter.Providers.Google;

internal static class AntigravityQuotaClient
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
    });

    internal static async Task<GoogleQuotaSummary?> TryReadAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        string daemonDirectory = Path.Combine(GoogleAuth.GeminiDir, "antigravity", "daemon");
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

    private static bool IsRunningHub(int pid)
    {
        using var process = Process.GetProcessById(pid);
        string name = process.ProcessName;
        return name.Equals("agy", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("agy.exe.old.", StringComparison.OrdinalIgnoreCase);
    }
}
