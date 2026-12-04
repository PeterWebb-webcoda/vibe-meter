using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VibeMeter.Providers.Grok;

internal static partial class GrokAuth
{
    private const string DefaultOidcAccount = "https://auth.x.ai::b1a00492-073a-47ea-816f-4c329264a828";
    private const string LegacyAccount = "https://accounts.x.ai/sign-in";

    // These may change the CLI's account or direct it to a different service.
    private static readonly string[] Overrides =
    [
        "XAI_API_KEY", "GROK_OIDC_ISSUER", "GROK_OIDC_CLIENT_ID", "GROK_OAUTH2_ISSUER",
        "GROK_OAUTH2_CLIENT_ID", "GROK_OAUTH2_PRINCIPAL_TYPE", "GROK_OAUTH2_PRINCIPAL_ID",
        "GROK_AUTH_PROVIDER_COMMAND", "GROK_LOCAL_AUTH", "GROK_CLI_CHAT_PROXY_BASE_URL",
        "GROK_MODELS_BASE_URL", "GROK_CONFIG", "GROK_CONFIG_PATH"
    ];

    internal static async Task<string?> ReadAccessTokenAsync()
    {
        if (Overrides.Any(name => GetSetting(name) is not null))
            return null;

        var grokHome = HomeDirectory();

        var configPaths = new List<string>
        {
            Path.Combine(grokHome, "config.toml"),
            Path.Combine(grokHome, "managed_config.toml"),
            Path.Combine(grokHome, "requirements.toml")
        };
        if (!OperatingSystem.IsWindows())
        {
            configPaths.Add("/etc/grok/managed_config.toml");
            configPaths.Add("/etc/grok/requirements.toml");
        }

        foreach (var path in configPaths)
        {
            if (await ReadIfPresentAsync(path) is { } config && CustomAuthOrEndpoint().IsMatch(config))
                return null;
        }

        var contents = GetSetting("GROK_AUTH") ?? await ReadIfPresentAsync(Path.Combine(grokHome, "auth.json"));
        return contents is null ? null : ParseAccessToken(contents);
    }

    /// <summary>The Grok CLI's data folder: <c>GROK_HOME</c> when set, else <c>~/.grok</c>.</summary>
    internal static string HomeDirectory()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var grokHome = GetSetting("GROK_HOME") ?? Path.Combine(userProfile, ".grok");
        return grokHome.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(userProfile, grokHome[2..])
            : grokHome;
    }

    internal static string? ParseAccessToken(string contents)
    {
        var accounts = JsonSerializer.Deserialize<Dictionary<string, Credential?>>(contents);
        var account = accounts?.GetValueOrDefault(DefaultOidcAccount) ?? accounts?.GetValueOrDefault(LegacyAccount);
        return account?.AuthMode == "api_key" ? null : account?.Key?.Trim();
    }

    private static async Task<string?> ReadIfPresentAsync(string path)
    {
        try
        {
            return await File.ReadAllTextAsync(path);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string? GetSetting(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } value ? value : null;

    [GeneratedRegex("""^\s*(?:\[\[?\s*)?["']?(?:auth|grok_com_config|endpoints)["']?\s*[.\]=]""", RegexOptions.Multiline)]
    private static partial Regex CustomAuthOrEndpoint();

    private sealed record Credential(
        [property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("auth_mode")] string? AuthMode);
}
