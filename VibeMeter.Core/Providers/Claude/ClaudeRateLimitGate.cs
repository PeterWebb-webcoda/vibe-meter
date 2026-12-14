using System;
using System.IO;
using System.Text.Json;

namespace VibeMeter.Providers.Claude;

/// <summary>
/// The 429 pause for Anthropic's usage endpoint, shared by every <see cref="ClaudeProvider"/>
/// in the process that should honour it — in production, all of them
/// (<see cref="Shared"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why shared.</b> The endpoint's rate rule is per ADDRESS, not per account or token: once
/// tripped it answers <c>429</c> to every request from this machine, with or without a
/// credential (see <see cref="ClaudeApiClient"/>). With two Claude folders configured, a
/// pause remembered per provider would let the second folder keep calling the endpoint the
/// first was just told to leave alone — sustaining the very block the pause exists to let
/// clear, for both. So the 429 pause lives here, once per process.
/// </para>
/// <para>
/// <b>Only the 429.</b> A rejected credential or a transient failure belongs to one sign-in
/// and stays in that provider's own <see cref="ClaudeLiveSourceBackoff"/>: one folder's lapsed
/// login must not silence another folder's working one.
/// </para>
/// <para>
/// Thread-safe: the hosts may poll several providers at once.
/// </para>
/// </remarks>
internal sealed class ClaudeRateLimitGate
{
    /// <summary>The process-wide gate every production provider uses.</summary>
    public static ClaudeRateLimitGate Shared { get; } = new(DefaultPath);

    /// <summary>
    /// Where a 429 pause is saved, so a restart keeps honouring it. Without this, every relaunch
    /// asked the endpoint again at once. On 14/12/2026, four restarts inside an hour each sent a
    /// request into an active pause, and the server answered each with a fresh hour.
    /// </summary>
    /// <remarks>
    /// A computed property, not a stored one: static initialisers run in source order, and
    /// <see cref="Shared"/> is declared above this. As a stored value it was still null when
    /// <c>Shared</c> was built, so the shared gate never saved anything (0.5.12).
    /// </remarks>
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VibeMeter", "claude-rate-limit.json");

    private sealed record SavedPause(DateTimeOffset Until, string Reason);

    private readonly string? _path;

    /// <summary>The file this gate saves its pause in, or null for none.</summary>
    internal string? FilePath => _path;

    /// <param name="path">The file to save a pause in, or null to keep it in memory only.</param>
    public ClaudeRateLimitGate(string? path = null)
    {
        _path = path;
        if (path is null) return;

        try
        {
            if (File.Exists(path)
                && JsonSerializer.Deserialize<SavedPause>(File.ReadAllText(path)) is { } saved
                && saved.Until > DateTimeOffset.Now
                && saved.Until <= DateTimeOffset.Now + ClaudeLiveSourceBackoff.MaximumRateLimitPause)
            {
                _pausedUntil = saved.Until;
                _reason = saved.Reason;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // No saved pause is the old behaviour: one request to find out.
        }
    }

    private void SaveLocked()
    {
        if (_path is null) return;

        try
        {
            if (_pausedUntil is { } until && _reason is { } reason)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, JsonSerializer.Serialize(new SavedPause(until, reason)));
            }
            else if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still honoured in memory for this process.
        }
    }

    private readonly object _lock = new();
    private DateTimeOffset? _pausedUntil;
    private string? _reason;
    private long _version;

    /// <summary>
    /// Increases every time a pause is recorded, so a caller can tell whether a 429 arrived
    /// while its own request was in flight (see <see cref="ClearIfUnchangedSince"/>).
    /// </summary>
    public long Version
    {
        get { lock (_lock) return _version; }
    }

    /// <summary>When calls may resume, or null when no 429 is on record.</summary>
    public DateTimeOffset? PausedUntil
    {
        get { lock (_lock) return _pausedUntil; }
    }

    /// <summary>The log-facing reason for the pause on record, or null.</summary>
    public string? Reason
    {
        get { lock (_lock) return _reason; }
    }

    /// <summary>True while a recorded 429 says to stay away.</summary>
    public bool IsPaused(DateTimeOffset now)
    {
        lock (_lock) return _pausedUntil is { } until && now < until;
    }

    /// <summary>
    /// Records a 429's pause. If two providers' requests raced and both earned one, the later
    /// end wins, so the shorter wait never cuts the longer short.
    /// </summary>
    public void Pause(DateTimeOffset until, string reason)
    {
        lock (_lock)
        {
            _version++;
            if (_pausedUntil is { } existing && existing > until) return;
            _pausedUntil = until;
            _reason = reason;
            SaveLocked();
        }
    }

    /// <summary>
    /// Forgets the pause only when no 429 has been recorded since <paramref name="version"/>
    /// was read — that is, when the successful request was sent after every pause on record.
    /// </summary>
    public void ClearIfUnchangedSince(long version)
    {
        lock (_lock)
        {
            if (_version != version) return;
            if (_pausedUntil is null) return;
            _pausedUntil = null;
            _reason = null;
            SaveLocked();
        }
    }

    /// <summary>Forgets the pause — a reading came back, so the address is not blocked.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (_pausedUntil is null) return;
            _pausedUntil = null;
            _reason = null;
            SaveLocked();
        }
    }
}
