using System.Text.Json;
using VibeMeter.Core;

namespace VibeMeter.Providers.Grok;

/// <summary>The last reading Grok gave, kept so the card has something to show when the next one fails.</summary>
internal sealed record GrokReading(DateTimeOffset ObservedAt, string? PlanLabel, IReadOnlyList<UsageGauge> Gauges);

/// <summary>
/// Remembers the last good Grok reading, in memory and in one small file, so a lapsed
/// sign-in or a failed fetch shows the last known usage instead of an empty card, and so it
/// survives the app restarting while Grok is signed out. Holds only figures: no token, no
/// account name.
/// </summary>
internal sealed class GrokLastReading
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string? _path;
    private GrokReading? _reading;
    private bool _loaded;

    internal GrokLastReading(string? path) => _path = path;

    internal static GrokLastReading Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VibeMeter", "grok-last-reading.json"));

    internal GrokReading? Read()
    {
        if (_loaded) return _reading;
        _loaded = true;

        try
        {
            if (_path is not null && File.Exists(_path))
                _reading = JsonSerializer.Deserialize<GrokReading>(File.ReadAllText(_path), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // An unreadable copy is no worse than none.
        }

        return _reading;
    }

    internal void Save(GrokReading reading)
    {
        _reading = reading;
        _loaded = true;
        if (_path is null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(reading, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; the file is a convenience across restarts.
        }
    }
}
