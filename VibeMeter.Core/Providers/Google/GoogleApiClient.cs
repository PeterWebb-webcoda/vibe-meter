using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VibeMeter.Providers.Google;

/// <summary>
/// Thin HTTP client for Google's Cloud Code usage backend
/// (<c>cloudcode-pa.googleapis.com</c>) — the same surface the Antigravity IDE and CLI
/// call. Two methods are exposed:
/// <list type="bullet">
/// <item><see cref="RetrieveUserQuotaSummaryAsync"/> — the model groups (Gemini, Claude/GPT)
/// with their weekly + 5-hour quota windows (the gauges).</item>
/// <item><see cref="LoadCodeAssistAsync"/> — subscription tier (the plan label).</item>
/// </list>
/// Both are <c>POST /v1internal:&lt;method&gt;</c> with a JSON body and gzip-compressed
/// responses. Exceptions propagate to <c>GoogleProvider</c>, which converts them to
/// <c>ProviderState.Error</c> rather than throwing.
/// </summary>
internal static class GoogleApiClient
{
    private const string BaseUrl = "https://cloudcode-pa.googleapis.com";
    private const string RetrieveUserQuotaSummaryPath = "/v1internal:retrieveUserQuotaSummary";
    private const string LoadCodeAssistPath = "/v1internal:loadCodeAssist";
    private const string FetchAvailableModelsPath = "/v1internal:fetchAvailableModels";

    private const string FullEligibilityMode = "FULL_ELIGIBILITY_CHECK";

    // Google gates the quota summary by client: requests identifying as the older Cockpit
    // extension ("antigravity-cockpit/2.1") receive a legacy shape with the "Gemini Models"
    // group stripped, while the IDE's own User-Agent gets both groups (gemini-weekly /
    // gemini-5h + 3p-*). This mirrors the IDE's format —
    // `${antigravity|jetski}/${ideVersion} ${os.platform()}/${os.release()}` from its
    // cloudCode service — with the OS part built from the running system.
    // Verified live on 06/11/2026: cockpit UA → only "Claude and GPT models";
    // IDE UA → "Gemini Models" + "Claude and GPT models".
    private const string IdeClientName = "antigravity";
    private const string IdeVersion = "2.6.0";

    internal static string UserAgent => $"{IdeClientName}/{IdeVersion} {OsPlatform()}/{OsRelease()}";

    private static string OsPlatform() =>
        Environment.OSVersion.Platform == PlatformID.Win32NT ? "Windows"
        : OperatingSystem.IsMacOS() ? "Darwin" : "Linux";

    private static string OsRelease()
    {
        var v = Environment.OSVersion.Version;
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private static readonly HttpClient HttpClient = new();

    /// <summary>Fetches the per-group, per-window quota summary (weekly + 5-hour).</summary>
    public static async Task<JsonDocument> RetrieveUserQuotaSummaryAsync(
        string accessToken, CancellationToken ct = default)
    {
        // Empty body matches the Antigravity CLI call.
        return await PostAsync(RetrieveUserQuotaSummaryPath, accessToken, "{}", ct);
    }

    /// <summary>Fetches the subscription tier (free / paid) for the plan label.</summary>
    public static async Task<JsonDocument> LoadCodeAssistAsync(
        string accessToken, CancellationToken ct = default)
    {
        string body = JsonSerializer.Serialize(new { mode = FullEligibilityMode });
        return await PostAsync(LoadCodeAssistPath, accessToken, body, ct);
    }

    /// <summary>
    /// Fetches the model catalogue with each model's <c>quotaInfo</c>. This is the endpoint
    /// behind Antigravity's own model picker (its reset timestamps match the picker's
    /// tooltip exactly), and unlike <see cref="RetrieveUserQuotaSummaryAsync"/> it reports
    /// real figures on every tier — so it is the authority for accounts whose quota summary
    /// comes back as a placeholder.
    /// </summary>
    /// <param name="project">
    /// The <c>cloudaicompanionProject</c> from <see cref="LoadCodeAssistAsync"/>. Optional;
    /// omitted from the body when null, matching the Cockpit extension's own call.
    /// </param>
    public static async Task<JsonDocument> FetchAvailableModelsAsync(
        string accessToken, string? project, CancellationToken ct = default)
    {
        string body = project is { Length: > 0 }
            ? JsonSerializer.Serialize(new { project })
            : "{}";
        return await PostAsync(FetchAvailableModelsPath, accessToken, body, ct);
    }

    private static async Task<JsonDocument> PostAsync(
        string path, string accessToken, string jsonBody, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path)
        {
            Content = new StringContent(jsonBody, null, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await HttpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct);

        var stream = await response.Content.ReadAsStreamAsync(ct);
        // Decompress if gzipped (Google gzips these responses by default).
        // ContentEncoding is a ICollection<string> of encodings in order.
        if (response.Content.Headers.ContentEncoding.Contains("gzip"))
        {
            stream = new GZipStream(stream, CompressionMode.Decompress);
        }

        if (!response.IsSuccessStatusCode)
        {
            // Drain the (decompressed) error body for a useful message.
            using var reader = new StreamReader(stream);
            string errorBody = await reader.ReadToEndAsync(ct);
            string detail = ParseErrorDetail(errorBody) ??
                            $"{(int)response.StatusCode} {response.ReasonPhrase}";
            throw new InvalidOperationException(
                $"Google Cloud Code API error at {path}: {detail}");
        }

        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static string? ParseErrorDetail(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("message", out var msg) &&
                msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch
        {
            // ignore — fall back to status code text
        }
        return null;
    }
}
