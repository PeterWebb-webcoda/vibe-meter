using System;

namespace VibeMeter.Providers.Claude;

/// <summary>
/// Decides whether the live usage source should be tried on this poll, given how its recent
/// attempts went, and remembers why not. One instance lives for the life of a
/// <see cref="ClaudeProvider"/>, in either host; the 429 part of its memory lives in a
/// <see cref="ClaudeRateLimitGate"/> that production providers share.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> Anthropic's usage endpoint sits behind a per-address rate rule
/// at the edge (see <see cref="ClaudeApiClient"/>). Once tripped it answers <c>429</c>
/// with a <c>Retry-After</c> of roughly an hour to every request from the address — the
/// tray's, the agent's, and the statusline script that keeps <c>usage_cache.json</c>
/// fresh. A caller that treats that 429 as just another failure and comes straight back
/// on its next poll is part of what keeps the rule tripped, and it is doing so with no
/// chance of a reading. Staying away for exactly as long as the server asked costs
/// nothing: the local files are the fallback in any case.
/// </para>
/// <para>
/// <b>Two regimes.</b> A 429 pauses for the server's own <c>Retry-After</c>, clamped to a
/// sane range because a missing or absurd header must not turn into a permanent silence
/// or a permanent hammering. Any other failure — a timeout, a 5xx, no network, a rejected
/// credential — pauses on a doubling schedule from one minute, capped at a quarter of an
/// hour: short enough that a renewed sign-in or a returned network is noticed promptly,
/// long enough that this app is never the caller that turns a wobble into a storm. One
/// success clears everything.
/// </para>
/// <para>
/// <b>One reason per pause.</b> The explanation is composed once, when the pause starts,
/// and handed back unchanged on every paused poll. Hosts log a diagnostic when it
/// changes, so a stable string means one line for the whole pause rather than one a
/// minute.
/// </para>
/// <para>
/// <b>Whose pause.</b> A 429 is recorded in the <see cref="ClaudeRateLimitGate"/> this
/// instance was given — in production <see cref="ClaudeRateLimitGate.Shared"/>, so every
/// Claude folder on the machine honours a 429 any of them earned, because the server's rule
/// is per address. Every other failure belongs to one sign-in and is kept here alone. With
/// no gate given, an instance gets a private one, which is exactly the per-instance
/// behaviour this class had before several folders existed.
/// </para>
/// <para>
/// <b>Not a clock owner.</b> Every method takes <c>now</c> so the schedule can be
/// asserted in tests without waiting for it.
/// </para>
/// </remarks>
internal sealed class ClaudeLiveSourceBackoff
{
    /// <summary>The floor for any pause, so a tiny or missing Retry-After cannot mean "hammer".</summary>
    internal static readonly TimeSpan MinimumPause = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The ceiling for a 429 pause. The observed Retry-After was 3505 s; anything longer is
    /// honoured up to an hour and then re-checked, because being early costs one 429 and a
    /// fresh pause, whereas trusting a day-long header would silence the source for a day
    /// on the server's say-so.
    /// </summary>
    internal static readonly TimeSpan MaximumRateLimitPause = TimeSpan.FromHours(1);

    /// <summary>What a 429 with no readable Retry-After earns.</summary>
    internal static readonly TimeSpan DefaultRateLimitPause = TimeSpan.FromMinutes(5);

    /// <summary>The ceiling for the doubling schedule after ordinary failures.</summary>
    internal static readonly TimeSpan MaximumFailurePause = TimeSpan.FromMinutes(15);

    private readonly ClaudeRateLimitGate _rateLimitGate;

    // The pause earned by this instance's own non-429 failures.
    private DateTimeOffset? _failureUntil;
    private string? _failureReason;
    private string? _failureNote;

    /// <summary>Creates a schedule whose 429 pauses go to <paramref name="rateLimitGate"/>.</summary>
    /// <param name="rateLimitGate">
    /// The gate to share 429 pauses through; null for a private one (per-instance memory).
    /// </param>
    public ClaudeLiveSourceBackoff(ClaudeRateLimitGate? rateLimitGate = null)
    {
        _rateLimitGate = rateLimitGate ?? new ClaudeRateLimitGate();
    }

    /// <summary>The gate 429 pauses are recorded in and read from.</summary>
    internal ClaudeRateLimitGate RateLimitGate => _rateLimitGate;

    /// <summary>
    /// Consecutive attempts by THIS instance that did not produce a reading. Zero after a
    /// success. A pause honoured because another provider earned a 429 adds nothing here.
    /// </summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>
    /// When live fetches resume — the later of this instance's own failure pause and the
    /// gate's 429 pause — or null when nothing is holding them back.
    /// </summary>
    public DateTimeOffset? PausedUntil
    {
        get
        {
            var gate = _rateLimitGate.PausedUntil;
            return (gate, _failureUntil) switch
            {
                (null, var own) => own,
                (var shared, null) => shared,
                ({ } shared, { } own) => shared >= own ? shared : own,
            };
        }
    }

    /// <summary>
    /// Why live fetches are paused, for the log: the failure's fixed description plus when
    /// the next attempt is due — the description of whichever pause ends later. Never a
    /// token, a header or a response body. Null when not paused.
    /// </summary>
    public string? PausedReason => GateGoverns ? _rateLimitGate.Reason : _failureReason;

    /// <summary>
    /// The user-facing note that accompanied this instance's last failure — a rejected
    /// sign-in — so the card can keep saying it while no new attempt is made. Null for a
    /// transient failure or a 429, neither of which is the user's to act on.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT hidden while the shared 429 pause governs the timing: that pause may
    /// have been earned by another folder's provider, and this folder's sign-in is still known
    /// to be rejected. Only this instance's own 429 or success clears the note.
    /// </remarks>
    public string? PausedNote => _failureNote;

    /// <summary>True while a previous failure — this instance's, or a shared 429 — says not to try yet.</summary>
    public bool IsPaused(DateTimeOffset now) =>
        _rateLimitGate.IsPaused(now) || (_failureUntil is { } until && now < until);

    /// <summary>
    /// Records a 429. Pauses for the server's Retry-After, clamped to
    /// [<see cref="MinimumPause"/>, <see cref="MaximumRateLimitPause"/>], or for
    /// <see cref="DefaultRateLimitPause"/> when the server did not say — in the shared gate,
    /// so every provider using it stays away too.
    /// </summary>
    /// <param name="detail">The client's token-free description of the response.</param>
    /// <returns>When live fetches resume.</returns>
    public DateTimeOffset RecordRateLimited(DateTimeOffset now, TimeSpan? retryAfter, string detail)
    {
        ConsecutiveFailures++;
        var until = now + Clamp(retryAfter ?? DefaultRateLimitPause, MinimumPause, MaximumRateLimitPause);

        // The 429 supersedes this instance's own pause, as it always has: it is the newer,
        // and the server named its wait.
        _failureUntil = null;
        _failureReason = null;
        _failureNote = null;

        _rateLimitGate.Pause(
            until,
            $"{detail}; live fetches paused until {until.ToLocalTime():HH:mm} so the limit can clear");
        return until;
    }

    /// <summary>
    /// Records any failure other than a 429. Pauses this instance alone for one minute,
    /// doubling per consecutive failure, capped at <see cref="MaximumFailurePause"/>.
    /// </summary>
    /// <param name="detail">The client's token-free description of the failure.</param>
    /// <param name="note">The user-facing note to keep showing during the pause, if any.</param>
    /// <returns>When live fetches resume.</returns>
    public DateTimeOffset RecordFailure(DateTimeOffset now, string detail, string? note = null)
    {
        ConsecutiveFailures++;

        // 1, 2, 4, 8, 15, 15, ... minutes. The shift is bounded so a long outage cannot
        // overflow it into nonsense.
        var exponent = Math.Min(ConsecutiveFailures - 1, 10);
        var until = now + Clamp(MinimumPause * (1 << exponent), MinimumPause, MaximumFailurePause);

        _failureUntil = until;
        _failureNote = note;
        _failureReason = $"{detail}; next live attempt after {until.ToLocalTime():HH:mm} " +
                         $"(failure {ConsecutiveFailures} in a row)";
        return until;
    }

    /// <summary>
    /// Marks the start of an attempt: the shared gate's version as the request is sent, to be
    /// handed back to <see cref="RecordSuccess(long?)"/>.
    /// </summary>
    public long BeginAttempt() => _rateLimitGate.Version;

    /// <summary>
    /// Records a reading. Clears the schedule — including the shared 429 pause, since a
    /// reading just came back from the address that pause was protecting — unless that pause
    /// was recorded after this request was sent.
    /// </summary>
    /// <param name="attempt">
    /// The value <see cref="BeginAttempt"/> returned before the request went out, or null to
    /// clear the gate unconditionally. The hosts poll every provider at once, so another
    /// folder's request can earn a 429 while this one is in flight and answer 200; this
    /// success says nothing about the address after that 429, and must not wipe its pause.
    /// </param>
    /// <returns>How many failed attempts preceded this success — non-zero means "recovered".</returns>
    public int RecordSuccess(long? attempt = null)
    {
        var recoveredFrom = ConsecutiveFailures;
        ConsecutiveFailures = 0;
        _failureUntil = null;
        _failureNote = null;
        _failureReason = null;
        if (attempt is { } version)
            _rateLimitGate.ClearIfUnchangedSince(version);
        else
            _rateLimitGate.Clear();
        return recoveredFrom;
    }

    /// <summary>
    /// True when the gate's 429 pause is the one that ends later, and so the one whose
    /// reason and (absent) note describe the pause.
    /// </summary>
    private bool GateGoverns =>
        _rateLimitGate.PausedUntil is { } shared && (_failureUntil is not { } own || shared >= own);

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;
}
