using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VibeMeter.Core;

namespace VibeMeter.Providers.Claude;

/// <summary>
/// Anthropic Claude (Pro/Max subscription) provider. Normalises the 5-hour and 7-day
/// rolling windows into <see cref="ProviderUsage"/> gauges — the same figures Claude
/// Code's own <c>/usage</c> command displays.
/// </summary>
/// <remarks>
/// <para>
/// Three sources can supply those figures, and they are tried in that order of preference:
/// Anthropic's usage endpoint fetched live, the Claude Code CLI's <c>usage_cache.json</c>,
/// and the desktop app's sampled <c>plan-usage-history.json</c>.
/// </para>
/// <para>
/// The live source was added because neither file is dependable. <c>usage_cache.json</c>
/// is not maintained by Claude Code — it is written only on an explicit <c>/usage</c> or a
/// limit-approaching warning, and was measured sitting untouched for over a day across
/// 2h10m of continuous heavy use — while the desktop history samples at a 30-minute median
/// against a 20-minute staleness gate, so it is stale more often than not. Reading files
/// alone worked reliably on exactly one machine, and only because a personal statusline
/// script happened to fetch usage and write the cache itself.
/// </para>
/// <para>
/// Adding the live source takes nothing away: a machine with no credential, a lapsed one,
/// or no network falls back to precisely the selection it made before.
/// </para>
/// <para>
/// <b>Several folders.</b> One instance reads one Claude config folder
/// (<see cref="ClaudeConfigFolder"/>). A machine with a work and a personal sign-in gets one
/// instance per folder, each with its own account label, credential, cost breakdown and
/// failure backoff; only a <c>429</c> pause is shared, because the endpoint's rate rule is
/// per address (<see cref="ClaudeRateLimitGate"/>). Every instance keeps the published id
/// <c>claude</c> and the display name "Claude Code"; what tells them apart locally is
/// <see cref="InstanceKey"/>, and on the wire the account label.
/// </para>
/// </remarks>
public sealed class ClaudeProvider : IUsageProvider
{
    /// <summary>The published provider id, shared by every instance.</summary>
    public const string ProviderId = "claude";

    public string Id => ProviderId;

    /// <summary>
    /// Always "Claude Code", whatever the folder: it becomes each gauge's subtitle, remote
    /// card titles and the published Disabled entry, none of which should carry a label.
    /// Hosts that need to tell two cards apart compose a title from it and
    /// <see cref="AccountLabel"/>.
    /// </summary>
    public string DisplayName => "Claude Code";

    /// <summary>
    /// <c>claude</c> for the primary instance — the default folder, or the FIRST entry of a
    /// folder list — and <c>claude@&lt;label&gt;</c> for every other. Derived from the label,
    /// not the position, so reordering or removing an entry never moves one card's settings
    /// onto another; and the primary keeps the bare id, so a user's saved enable/disable
    /// state for "claude" survives configuring a list.
    /// </summary>
    public string InstanceKey { get; }

    /// <summary>
    /// The label this instance's folder was configured with, or null for the default folder
    /// read without a folder list (whose label, if any, comes from the host's machine-wide
    /// account-label settings, as before).
    /// </summary>
    public string? AccountLabel { get; }

    /// <summary>The folder this instance reads.</summary>
    public ClaudeConfigFolder Folder => _auth.Folder;

    private readonly ClaudeAuth _auth;
    private readonly Func<ClaudeApiClient> _clientFactory;

    /// <summary>
    /// How long to leave the live source alone after it fails — per provider instance, which
    /// in both hosts lives for the whole process — so a 429's <c>Retry-After</c> is honoured
    /// across polls rather than forgotten with the result that carried it. Its 429 pause is
    /// kept in a gate shared by every production instance (see
    /// <see cref="ClaudeRateLimitGate"/>).
    /// </summary>
    private readonly ClaudeLiveSourceBackoff _liveBackoff;

    /// <summary>
    /// How long a live reading is reused before the endpoint is asked again. The hosts poll
    /// every minute, and polling the usage endpoint that often — alongside Claude Code's own
    /// calls with the same sign-in — kept its per-address rule tripped: from 2026-12-08 to
    /// 2026-12-10 nearly every recovery was followed by another hour-long <c>429</c>
    /// within the hour, so the card spent most of its time on a two-day-old file. A reading
    /// a few minutes old is still far fresher than any file fallback.
    /// </summary>
    internal static readonly TimeSpan DefaultLiveRefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A held live reading older than this is called out on the card when it is shown in
    /// place of a fresh one, so a figure from before a 429 is never presented as current.
    /// </summary>
    public static readonly TimeSpan HeldReadingNoticeAge = TimeSpan.FromMinutes(15);

    private readonly TimeSpan _liveRefreshInterval;
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>
    /// The last reading the live source produced, kept so that (a) the next few polls reuse
    /// it rather than asking again, and (b) while the endpoint is paused or failing, the card
    /// shows the most recent live figures instead of an older file. Tied to the sign-in it
    /// was fetched with: a different account's token never sees it.
    /// </summary>
    private HeldLiveReading? _heldLive;

    /// <summary>Where the held reading is saved, so it survives a restart.</summary>
    private readonly ClaudeLastLiveStore _lastLiveStore;
    private bool _heldLiveLoaded;

    /// <summary>A live reading and the sign-in it belongs to.</summary>
    /// <param name="TokenFingerprint">SHA-256 of the token it was fetched with; never the token.</param>
    /// <param name="FileAccountKey">The account <c>.claude.json</c> named when it was fetched, if any.</param>
    private sealed record HeldLiveReading(
        ClaudeUsageSnapshot Snapshot,
        DateTimeOffset FetchedAt,
        string TokenFingerprint,
        string? FileAccountKey)
    {
        /// <summary>
        /// Same token, or — after Claude Code renews the token — the same account by
        /// <c>.claude.json</c>. A renewal during a 429 must not throw the reading away.
        /// </summary>
        public bool BelongsTo(string? tokenFingerprint, string? fileAccountKey) =>
            tokenFingerprint is not null
            && (string.Equals(tokenFingerprint, TokenFingerprint, StringComparison.Ordinal)
                || (fileAccountKey is not null
                    && string.Equals(fileAccountKey, FileAccountKey, StringComparison.Ordinal)));
    }

    /// <summary>The account behind the stored token, asked once per token.</summary>
    private readonly ClaudeTokenAccountKey _tokenAccountKey = new();

    /// <summary>The key of the last account this folder was identified as, for <see cref="AccountKey"/>.</summary>
    private volatile string? _lastAccountKey;

    /// <inheritdoc />
    /// <remarks>
    /// Stamped on this instance's NotConfigured and Error readings too, so a failing folder
    /// is reported against the account it last belonged to rather than as a keyless entry.
    /// </remarks>
    public string? AccountKey => _lastAccountKey;

    // Per instance, not static: a static pair let a second instance see the first's running
    // task, skip its own run, and then show the OTHER folder's spend on its card.
    private Task<ClaudeCostDetailsData?>? _costTask;
    private ClaudeCostDetailsData? _lastCostData;
    private ClaudeCostCalculator? _costCalculator;

    // Anthropic's data names these windows outright — the cache fields are
    // literally "five_hour" and "seven_day", and the limit kinds are "session" /
    // "weekly_all" / "weekly_scoped" — so these constants transcribe the window
    // lengths the source itself declares. Nothing is inferred from a gauge title,
    // id, or display string; a provider that only labels its windows is NOT
    // granted a window here on that basis.
    internal const int FiveHourWindowSeconds = 5 * 60 * 60;      // 18 000
    internal const int SevenDayWindowSeconds = 7 * 24 * 60 * 60; // 604 800

    /// <summary>Production constructor: the default folder, no label of its own.</summary>
    public ClaudeProvider()
        : this(new ClaudeAuth(), () => new ClaudeApiClient(), accountLabel: null, isPrimary: true, ClaudeRateLimitGate.Shared,
            lastLiveStore: new ClaudeLastLiveStore(ClaudeLastLiveStore.DefaultPathFor(ProviderId))) { }

    /// <summary>Testable constructor: the given sign-in, primary, no label of its own.</summary>
    public ClaudeProvider(ClaudeAuth auth)
        : this(auth, () => new ClaudeApiClient(), accountLabel: null, isPrimary: true, ClaudeRateLimitGate.Shared) { }

    /// <summary>
    /// Production constructor for one entry of a Claude folder list.
    /// </summary>
    /// <param name="folder">The folder to read.</param>
    /// <param name="accountLabel">
    /// The label to stamp on every reading, or null for none (only sensible for the primary).
    /// Must satisfy <see cref="VibeMeter.Core.AccountLabel.IsValid"/>.
    /// </param>
    /// <param name="isPrimary">
    /// True for the first entry (or the only, default, folder): its
    /// <see cref="InstanceKey"/> is the bare <c>claude</c>. False for every other entry,
    /// which is then keyed <c>claude@&lt;label&gt;</c> and so must have a label.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The label is invalid, or a non-primary instance has none.
    /// </exception>
    public ClaudeProvider(ClaudeConfigFolder folder, string? accountLabel = null, bool isPrimary = true)
        : this(new ClaudeAuth(folder), () => new ClaudeApiClient(), accountLabel, isPrimary, ClaudeRateLimitGate.Shared,
            lastLiveStore: new ClaudeLastLiveStore(ClaudeLastLiveStore.DefaultPathFor(KeyFor(accountLabel, isPrimary)))) { }

    /// <summary>Testable constructor, with the transport supplied.</summary>
    /// <param name="rateLimitGate">
    /// Where 429 pauses are shared. Null gives this instance a private gate, so that tests
    /// built through this constructor cannot pause one another through process-wide state;
    /// every public constructor passes <see cref="ClaudeRateLimitGate.Shared"/>.
    /// </param>
    internal ClaudeProvider(
        ClaudeAuth auth,
        Func<ClaudeApiClient> clientFactory,
        string? accountLabel = null,
        bool isPrimary = true,
        ClaudeRateLimitGate? rateLimitGate = null,
        TimeSpan? liveRefreshInterval = null,
        Func<DateTimeOffset>? clock = null,
        ClaudeLastLiveStore? lastLiveStore = null)
    {
        if (accountLabel is not null && !VibeMeter.Core.AccountLabel.IsValid(accountLabel))
        {
            throw new ArgumentException(
                $"'{accountLabel}' is not a valid account label: 1-32 lowercase letters, digits and hyphens, starting with a letter.",
                nameof(accountLabel));
        }

        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _clientFactory = clientFactory;
        _liveBackoff = new ClaudeLiveSourceBackoff(rateLimitGate);
        _liveRefreshInterval = liveRefreshInterval ?? DefaultLiveRefreshInterval;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _lastLiveStore = lastLiveStore ?? new ClaudeLastLiveStore(path: null);
        AccountLabel = accountLabel;
        InstanceKey = KeyFor(accountLabel, isPrimary);
    }

    /// <summary>
    /// The <see cref="InstanceKey"/> an instance with this label and position would have:
    /// <c>claude</c> for the primary, <c>claude@&lt;label&gt;</c> otherwise. For hosts that need
    /// the key (a settings toggle, say) without building a provider.
    /// </summary>
    /// <exception cref="ArgumentException">A non-primary instance with no label.</exception>
    public static string KeyFor(string? accountLabel, bool isPrimary)
    {
        if (isPrimary) return ProviderId;

        if (string.IsNullOrWhiteSpace(accountLabel))
        {
            throw new ArgumentException(
                "Only the primary Claude instance may be unlabelled: every other one is keyed by its label.",
                nameof(accountLabel));
        }

        return $"{ProviderId}@{accountLabel}";
    }

    /// <summary>
    /// The providers a Claude folder list asks for: with no entries, today's single provider
    /// for the default folder, unlabelled; otherwise one per entry, in list order, the first
    /// primary, each carrying its label. A configured list fully replaces the default folder,
    /// so <c>CLAUDE_CONFIG_DIR</c> plays no part then.
    /// </summary>
    public static IReadOnlyList<ClaudeProvider> ForAccounts(IReadOnlyList<ClaudeAccountSpec>? accounts)
    {
        if (accounts is null || accounts.Count == 0)
            return [new ClaudeProvider()];

        var providers = new List<ClaudeProvider>(accounts.Count);
        for (var i = 0; i < accounts.Count; i++)
        {
            providers.Add(new ClaudeProvider(
                ClaudeConfigFolder.ForDirectory(accounts[i].ConfigDir),
                accounts[i].Label,
                isPrimary: i == 0));
        }

        return providers;
    }

    /// <summary>The background cost run in flight or last finished, for tests to await.</summary>
    internal Task<ClaudeCostDetailsData?>? PendingCostCalculation => _costTask;

    /// <summary>The 429 gate this instance honours, for tests to assert sharing.</summary>
    internal ClaudeRateLimitGate RateLimitGate => _liveBackoff.RateLimitGate;

    public async Task<ProviderUsage> FetchAsync()
    {
        // 1. Not installed / no local state at all?
        if (!_auth.IsConfigured)
        {
            // Signed out (or never signed in): the account we last saw is gone, so this
            // not-configured reading must not be filed under its key.
            _lastAccountKey = null;

            // A named folder is not "Claude on this PC": the user listed it, so say which one
            // is empty and how to sign THAT folder in.
            return NotConfigured(Folder.IsDefault
                ? "Install and sign in to Claude on this PC " +
                  "(the CLI or the desktop app), then refresh."
                : $"No Claude Code sign-in found in {Folder.DisplayPath}. " +
                  $"To use this folder, {Folder.SignInCommand}, then refresh.");
        }

        // 2. Read account / plan metadata (non-secret). Absent for desktop-only users,
        //    which costs us the plan label but nothing else.
        ClaudeSettingsFile? settings;
        try
        {
            settings = await _auth.GetSettingsAsync();
        }
        catch (Exception ex)
        {
            return Error(ex.Message);
        }

        // 3. Ask Anthropic directly. This is the only source whose freshness does not depend
        //    on another program having run recently, so it outranks both files — unless a
        //    recent failure says to leave it alone for now (see ClaudeLiveSourceBackoff), or
        //    the last live reading is recent enough to reuse (see DefaultLiveRefreshInterval).
        var account = settings?.OauthAccount;
        var pollAt = _clock();
        var fileAccountKey = DeriveAccountKey(account);
        var credentialNow = await _auth.GetCredentialAsync();
        var tokenFingerprint = credentialNow is { HasToken: true }
            ? ClaudeTokenAccountKey.Fingerprint(credentialNow.AccessToken!)
            : null;

        if (!_heldLiveLoaded)
        {
            // Once per process: pick up the reading the last run saved, so a restart during
            // a 429 pause shows it rather than an old CLI cache.
            _heldLiveLoaded = true;
            if (_heldLive is null && _lastLiveStore.Load() is { } saved
                && ClaudeUsageSources.FromLiveApi(saved.Data, saved.FetchedAt.LocalDateTime) is { } savedSnapshot)
            {
                _heldLive = new HeldLiveReading(savedSnapshot, saved.FetchedAt, saved.TokenFingerprint, saved.FileAccountKey);
            }
        }

        var held = _heldLive;
        if (held is not null && !held.BelongsTo(tokenFingerprint, fileAccountKey))
        {
            // Signed out, or another account: the held figures describe someone else now.
            _heldLive = held = null;
        }

        LiveUsageAttempt live;
        bool fetchedNow;
        if (held is not null && pollAt - held.FetchedAt < _liveRefreshInterval)
        {
            live = new LiveUsageAttempt(held.Snapshot, credentialNow, null);
            fetchedNow = false;
        }
        else
        {
            live = await TryFetchLiveAsync(_auth, _clientFactory, _liveBackoff, pollAt);
            fetchedNow = live.Snapshot is not null;
            if (fetchedNow && tokenFingerprint is not null)
            {
                _heldLive = held = new HeldLiveReading(live.Snapshot!, pollAt, tokenFingerprint, fileAccountKey);
                if (live.Data is not null)
                {
                    _lastLiveStore.Save(new ClaudeSavedLiveReading(pollAt, tokenFingerprint, fileAccountKey, live.Data));
                }
            }
        }

        // The account the token belongs to, so the key published below names the same account
        // the live figures describe. .claude.json is the fallback: it is shared by every
        // Claude Code process on the machine and can name a different account for a while.
        var accountKey =
            await _tokenAccountKey.ResolveAsync(
                live.Credential, fetchedNow, _clientFactory, pollAt)
            ?? fileAccountKey;
        if (accountKey is not null)
        {
            _lastAccountKey = accountKey;
        }

        // A held response can be older than a Settings refresh even during the reuse interval.
        var snapshot = await ClaudeUsageSources.ReadBestAsync(live.Snapshot, Folder, account?.OrganizationUuid);
        if (!fetchedNow && fileAccountKey is not null && accountKey == fileAccountKey)
        {
            var desktop = await ClaudeDesktopUsage.ReadAsync(
                System.IO.Path.GetDirectoryName(Folder.DesktopHistoryPath)!, account);
            foreach (var exact in new[] { ClaudeUsageSources.FromSettings(settings), desktop })
            {
                if (exact is not null && (snapshot is null || exact.ObservedAt > snapshot.ObservedAt))
                    snapshot = exact;
            }
        }

        // The live source gave nothing this poll (paused after a 429, timed out, ...). The
        // last live reading is still the best figure there is unless a file has been written
        // since — say by a /usage in Claude Code — in which case the file is newer and wins.
        string? heldNote = null;
        if (live.Snapshot is null && held is not null
            && (snapshot is null || held.Snapshot.ObservedAt > snapshot.ObservedAt))
        {
            // Labelled as held, so the tooltip and any log line about its age say what it is.
            var heldSnapshot = held.Snapshot with
            {
                SourceLabel = $"{ClaudeUsageSources.LiveSourceLabel} (last live reading)",
            };
            snapshot = ClaudeUsageSources.Merge(snapshot is null ? [heldSnapshot] : [heldSnapshot, snapshot]);
            if (pollAt - held.FetchedAt >= HeldReadingNoticeAge)
            {
                heldNote = $"Showing the live reading from {held.FetchedAt.ToLocalTime():h:mm tt}" +
                           (_liveBackoff.PausedUntil is { } resume && resume > pollAt
                               ? $" — Anthropic's usage endpoint is rate-limiting this PC; next try {resume.ToLocalTime():h:mm tt}."
                               : " — Anthropic's usage endpoint did not answer this time.");
            }
        }
        if (snapshot is null)
        {
            // A lapsed sign-in with nothing on disk is a specific, fixable state, so say so
            // rather than falling back to the generic "nothing written yet" advice.
            return NotConfigured(live.Note ??
                "Claude is installed but hasn't written any usage figures yet. " +
                "Run Claude Code or open the Claude desktop app for a minute, then refresh. " +
                $"Looked in: {string.Join(" and ", ClaudeUsageSources.CandidatePathsFor(Folder))}");
        }

        // Trigger cost calculation in the background so we don't block normal UI load.
        // It reads many JSONL files and can take 1-2 seconds.
        if (_costTask == null || _costTask.IsCompleted)
        {
            if (_costTask?.IsCompletedSuccessfully == true && _costTask.Result is { } fresh)
            {
                // Every displayed window is time-bounded. Accept decreases so the Today
                // bucket can reset at local midnight, rolling windows can age out, and a
                // corrected rate table takes effect without requiring an app restart.
                _lastCostData = fresh;
            }

            // The transcript folder is resolved HERE, on the polling thread, not inside the
            // background run: the default folder follows CLAUDE_CONFIG_DIR, and resolving it
            // later on a pool thread could read a different folder than the figures came from.
            // If it has moved, the old folder's cache and last result no longer describe this
            // card, so both are dropped.
            var projectsDir = Folder.ProjectsDir;
            if (_costCalculator is null
                || !string.Equals(_costCalculator.ProjectsDir, projectsDir, StringComparison.Ordinal))
            {
                if (_costCalculator is not null) _lastCostData = null;
                _costCalculator = new ClaudeCostCalculator(projectsDir);
            }

            var calculator = _costCalculator;
            _costTask = Task.Run(calculator.CalculateCostsAsync);
        }

        ClaudeCostDetailsData? costData = _lastCostData;

        // Only show windows for which we have an observation since the last reset.
        var readAt = DateTime.Now;
        var hadElapsedWindow = snapshot.HasElapsedWindowAt(readAt);
        snapshot = snapshot.WithoutExpiredWindows(readAt);
        if (!snapshot.HasAnyUsage)
            return Error("Usage unavailable after reset. Open Claude Desktop Settings > Usage, then refresh.");
        var gauges = BuildGauges(snapshot, costData, DisplayName);

        // The tier from .claude.json stays first: it is the most specific thing available,
        // distinguishing "Claude Max 5x" from "Claude Max 20x". The credential's own fields
        // are additions below it, not a replacement — the credential states its tier in the
        // same shape, and its subscriptionType says only "max". Together they give a plan
        // label to desktop-only and freshly-signed-in machines that had none before.
        string? planLabel =
            ClaudeAuth.FriendlyTier(account?.UserRateLimitTier)
            ?? ClaudeAuth.FriendlyTier(live.Credential?.RateLimitTier)
            ?? ClaudeAuth.FriendlySubscription(live.Credential?.SubscriptionType);
        string? resetNote = null;
        if (snapshot.SevenDayResetAt is { } weeklyReset)
        {
            var qualifier = snapshot.ResetTimesAreApproximate ? "~" : "";
            resetNote = $"Weekly reset: {qualifier}{weeklyReset:MMM d, h:mm tt}";
        }

        // 6. Staleness heads-up — the figures are only as fresh as the last Claude refresh,
        //    judged against the cadence of whichever surface supplied them. A sampled source
        //    is not at fault for being between samples, so the desktop history is allowed to
        //    miss several of its own 30-minute samples before we say anything; the CLI cache,
        //    which is rewritten on use and so has no cadence, keeps the flat six-hour rule.
        //    A live reading is never stale: it was observed at this poll.
        var now = DateTime.Now;
        string? errorMessage = null;
        var age = now - snapshot.ObservedAt;
        if (!snapshot.IsCurrentAt(now))
        {
            errorMessage = $"Figures are {Math.Floor(age.TotalHours)}h old — open Claude to refresh.";
            if (hadElapsedWindow)
                errorMessage += " Expired windows are hidden. Open Claude Desktop Settings > Usage to update them.";

            // Only here. A lapsed sign-in that costs the user nothing — because the files
            // are current — is not worth an error on a working card; a lapsed sign-in that
            // left them looking at day-old figures is exactly what they need told, because
            // renewing it would have prevented this.
            if (live.Note is not null) errorMessage += $" {live.Note}";
        }
        else if (hadElapsedWindow)
        {
            errorMessage = "Expired windows are hidden. Open Claude Desktop Settings > Usage to update them.";
        }
        else if (heldNote is not null)
        {
            errorMessage = live.Note is null ? heldNote : $"{heldNote} {live.Note}";
        }

        return new ProviderUsage
        {
            ProviderId = Id,
            DisplayName = DisplayName,
            State = ProviderState.Ok,
            PlanLabel = planLabel,
            ResetNote = resetNote,
            Gauges = gauges,
            ErrorMessage = errorMessage,
            ExtensionData = costData,

            // These figures come from local files that only refresh while a Claude
            // surface runs on THIS machine, so the snapshot's own observation time —
            // not this poll — is the honest age for the agent's freshness gate.
            SourceObservedAt = new DateTimeOffset(snapshot.ObservedAt),

            // Two very different surfaces can land here. Say which one won, so a log line
            // about a stale or omitted Claude reading names the file it is talking about.
            SourceLabel = snapshot.SourceLabel,

            // And when the live source did NOT win, say why — otherwise a live source that
            // fails on every cycle is indistinguishable from one that was never tried, and the
            // only visible symptom is a file's age in someone else's log line.
            SourceDiagnostic = live.Diagnostic,

            // Hashed here, at the point of reading: the raw UUIDs go no further.
            AccountKey = accountKey,

            AccountLabel = AccountLabel,
            InstanceKey = InstanceKey,
        };
    }

    /// <summary>
    /// The account key for the signed-in Claude account: organisation and account UUID from
    /// <c>.claude.json</c>'s <c>oauthAccount</c> block. Null without an account UUID — a
    /// desktop-only machine has no <c>.claude.json</c>, and an organisation alone does not
    /// identify a person.
    /// </summary>
    internal static string? DeriveAccountKey(ClaudeOAuthAccount? account) =>
        DeriveAccountKey(account?.OrganizationUuid, account?.AccountUuid);

    /// <summary>The same key from the two UUIDs, wherever they were read from.</summary>
    internal static string? DeriveAccountKey(string? organizationUuid, string? accountUuid) =>
        string.IsNullOrWhiteSpace(accountUuid)
            ? null
            : VibeMeter.Core.AccountKey.Derive("claude", organizationUuid, accountUuid);

    /// <summary>
    /// What one attempt at the live source produced.
    /// </summary>
    /// <param name="Snapshot">The live reading, or null when there was not one.</param>
    /// <param name="Credential">
    /// The credential that was read, for its plan fields. Null when there is no sign-in on
    /// this machine.
    /// </param>
    /// <param name="Note">
    /// A sentence explaining why the live source is unavailable and what fixes it, or null.
    /// Deliberately null for a transient failure and for a machine that simply has no
    /// Claude Code sign-in: neither is the user's to act on, and neither is a fault.
    /// </param>
    /// <param name="Diagnostic">
    /// A sentence for the LOG saying why the live source produced no reading, or null when it
    /// did — or when there is simply no sign-in here, which is not a fault. Unlike
    /// <paramref name="Note"/> it is present for transient failures too, and it carries the
    /// client's fixed failure description (an HTTP status code, a timeout): a failure that
    /// repeats on every cycle is a fault worth finding even when nothing is asked of the user.
    /// It never contains the token, a header or a response body.
    /// </param>
    /// <param name="Data">The endpoint's payload behind <paramref name="Snapshot"/>, kept so it can be saved.</param>
    internal readonly record struct LiveUsageAttempt(
        ClaudeUsageSnapshot? Snapshot,
        ClaudeCredential? Credential,
        string? Note,
        string? Diagnostic = null,
        ClaudeUsageData? Data = null);

    /// <summary>The log-facing explanation of a live attempt that produced no reading.</summary>
    private static string LiveNotUsed(string? reason) =>
        $"{ClaudeUsageSources.LiveSourceLabel} not used: {reason ?? "the usage endpoint could not be read"}";

    /// <summary>
    /// Reads the stored credential and, if it is usable, fetches usage live — one attempt,
    /// with no memory of earlier ones.
    /// </summary>
    /// <remarks>
    /// Internal and static so the tests can drive it with a stubbed transport, without
    /// depending on which Claude files the build agent happens to have. Production goes
    /// through the overload below, which remembers how the last attempt went.
    /// </remarks>
    internal static Task<LiveUsageAttempt> TryFetchLiveAsync(
        ClaudeAuth auth,
        Func<ClaudeApiClient> clientFactory) =>
        TryFetchLiveAsync(auth, clientFactory, new ClaudeLiveSourceBackoff(), DateTimeOffset.Now);

    /// <summary>
    /// Reads the stored credential and, if it is usable and no recent failure says otherwise,
    /// fetches usage live. Records how it went in <paramref name="backoff"/> so the next poll
    /// knows whether to try.
    /// </summary>
    /// <param name="backoff">The schedule of pauses earned by earlier attempts; updated here.</param>
    /// <param name="now">The clock, passed in so the schedule can be asserted in tests.</param>
    /// <remarks>
    /// While a pause is in force nothing is sent, and the attempt reports the SAME note and
    /// the SAME diagnostic as the failure that started the pause — the same string, not a
    /// fresh one — so a host that logs a diagnostic once per change stays silent through
    /// the pause and speaks again only when something is actually different.
    /// </remarks>
    internal static async Task<LiveUsageAttempt> TryFetchLiveAsync(
        ClaudeAuth auth,
        Func<ClaudeApiClient> clientFactory,
        ClaudeLiveSourceBackoff backoff,
        DateTimeOffset now)
    {
        var credential = await auth.GetCredentialAsync();

        // No sign-in here. Perfectly ordinary — a desktop-only user never has one — so the
        // card says nothing and the local files carry the reading, exactly as before.
        if (credential is null || !credential.HasToken)
        {
            return new LiveUsageAttempt(null, credential, null);
        }

        // A lapsed token earns an opaque 401, which reads as "Claude is broken" rather than
        // "your sign-in lapsed". Do not spend a request finding that out.
        if (credential.IsExpiredAt(now))
        {
            var expiry = credential.ExpiresAt!.Value.ToLocalTime();
            return new LiveUsageAttempt(null, credential,
                $"Claude sign-in{ForFolder(auth.Folder)} expired {expiry:yyyy-MM-dd} — {auth.Folder.SignInCommand} on this PC to renew it.",
                LiveNotUsed($"the stored Claude sign-in expired {expiry:yyyy-MM-dd}"));
        }

        // A recent failure said to stay away — most importantly a 429, where the server named
        // the wait itself. Coming back sooner cannot produce a reading and is exactly what
        // keeps a per-address rate rule tripped for every other caller on this machine too.
        if (backoff.IsPaused(now))
        {
            return new LiveUsageAttempt(null, credential, backoff.PausedNote, LiveNotUsed(backoff.PausedReason));
        }

        using var client = clientFactory();
        var attempt = backoff.BeginAttempt();
        var result = await client.GetUsageAsync(credential.AccessToken!);

        switch (result.Outcome)
        {
            case ClaudeApiOutcome.Success:
                backoff.RecordSuccess(attempt);
                return new LiveUsageAttempt(
                    // Observed now, because we asked now. That is the whole point of this source.
                    ClaudeUsageSources.FromLiveApi(result.Data, DateTime.Now), credential, null, Data: result.Data);

            case ClaudeApiOutcome.RateLimited:
                // Transient as far as the user is concerned — nothing to do, the files are
                // there for this — so the card stays quiet. The log is told, once, with the
                // wait; and the endpoint is left alone for exactly that long.
                backoff.RecordRateLimited(now, result.RetryAfter, result.Detail ?? "the usage endpoint returned HTTP 429");
                return new LiveUsageAttempt(null, credential, null, LiveNotUsed(backoff.PausedReason));

            case ClaudeApiOutcome.CredentialRejected:
            {
                var note = $"Claude sign-in{ForFolder(auth.Folder)} was rejected — {auth.Folder.SignInCommand} on this PC to renew it.";
                backoff.RecordFailure(now, result.Detail ?? "the usage endpoint refused the credential", note);
                return new LiveUsageAttempt(null, credential, note, LiveNotUsed(backoff.PausedReason));
            }

            default:
                // Transient: no network, a timeout, a 5xx. Nothing for the user to do, and the
                // local files are there precisely for this — so the CARD stays quiet. The LOG
                // does not: the client's fixed description (a status code, a timeout) travels
                // as the diagnostic, because a "transient" failure that recurs every cycle is
                // the one kind of fault this design would otherwise never let anyone see.
                backoff.RecordFailure(now, result.Detail ?? "the usage endpoint could not be read");
                return new LiveUsageAttempt(null, credential, null, LiveNotUsed(backoff.PausedReason));
        }
    }

    /// <summary>
    /// " for ~/.claude_personal" for a named folder, so a lapsed or refused sign-in names the
    /// folder it belongs to; empty for the default folder, whose messages read as they did.
    /// </summary>
    private static string ForFolder(ClaudeConfigFolder folder) =>
        folder.IsDefault ? "" : $" for {folder.DisplayPath}";

    // Both stamp the label and key too: a failing account must still be told apart from the
    // other folder's card, and reported under its own label.
    private ProviderUsage NotConfigured(string message) => new()
    {
        ProviderId = Id,
        DisplayName = DisplayName,
        State = ProviderState.NotConfigured,
        ErrorMessage = message,
        AccountLabel = AccountLabel,
        InstanceKey = InstanceKey,
        AccountKey = _lastAccountKey,
    };

    private ProviderUsage Error(string message) => new()
    {
        ProviderId = Id,
        DisplayName = DisplayName,
        State = ProviderState.Error,
        ErrorMessage = message,
        AccountLabel = AccountLabel,
        InstanceKey = InstanceKey,
        AccountKey = _lastAccountKey,
    };

    /// <summary>
    /// Normalises a usage snapshot into gauges. Internal for tests: the
    /// named-window mapping below is contract-relevant (the agent publishes
    /// <c>ResetWindowSeconds</c>), and this keeps it verifiable without real
    /// Claude files on disk.
    /// </summary>
    internal static List<UsageGauge> BuildGauges(
        ClaudeUsageSnapshot snapshot,
        ClaudeCostDetailsData? costData,
        string displayName)
    {
        var gauges = new List<UsageGauge>();
        var provenance = Provenance(snapshot);

        if (snapshot.FiveHourPercentUsed is { } fiveHourUsed)
        {
            gauges.Add(new UsageGauge(
                Id: "claude-5h",
                Title: "5h",
                Subtitle: displayName,
                PercentRemaining: RemainingFrom(fiveHourUsed),
                ResetAt: snapshot.FiveHourResetAt,
                ResetWindowSeconds: FiveHourWindowSeconds,
                TooltipText: Tooltip(
                    costData != null ? $"Cost in last 5h: ${costData.FiveHourCostUsd:F2} ({costData.FiveHourTokens:N0} billed tokens)" : null,
                    provenance)));
        }

        if (snapshot.SevenDayPercentUsed is { } sevenDayUsed)
        {
            gauges.Add(new UsageGauge(
                Id: "claude-weekly",
                Title: "Weekly",
                Subtitle: displayName,
                PercentRemaining: RemainingFrom(sevenDayUsed),
                ResetAt: snapshot.SevenDayResetAt,
                ResetWindowSeconds: SevenDayWindowSeconds,
                TooltipText: Tooltip(
                    costData != null ? $"Cost in last 7 days: ${costData.WeekTotalCostUsd:F2} ({costData.WeekTotalTokens:N0} billed tokens)" : null,
                    provenance)));
        }

        // Model-scoped weekly limits (e.g. a separate Fable 5 allowance) are only recorded
        // by the CLI cache; the desktop history has no equivalent, so this list is simply
        // empty for desktop-only users.
        foreach (var limit in snapshot.ScopedLimits)
        {
            var modelName = limit.Scope?.Model?.DisplayName;
            if (string.IsNullOrWhiteSpace(modelName) || limit.Percent is not { } used) continue;

            gauges.Add(new UsageGauge(
                Id: $"claude-weekly-{modelName.ToLowerInvariant()}",
                Title: $"Weekly ({modelName})",
                Subtitle: displayName,
                PercentRemaining: RemainingFrom(used),
                ResetAt: limit.ResetAt,

                // ClaudeUsageSources only files limits with Kind
                // "weekly_scoped" here, so the limit's own kind names its
                // window as weekly — the same declared meaning as seven_day.
                ResetWindowSeconds: SevenDayWindowSeconds,
                TooltipText: provenance));
        }

        return gauges;
    }

    /// <summary>Converts a "percent used" value into a clamped "percent remaining".</summary>
    private static int RemainingFrom(int usedPercent) =>
        Math.Max(0, Math.Min(100, 100 - usedPercent));

    /// <summary>
    /// Names the file the figures came from, and warns when its reset times were inferred
    /// rather than reported — so an estimated countdown is never mistaken for an exact one.
    /// </summary>
    private static string Provenance(ClaudeUsageSnapshot snapshot)
    {
        var line = $"Source: {snapshot.SourceLabel}, read {snapshot.ObservedAt:MMM d, h:mm tt}";
        return snapshot.ResetTimesAreApproximate
            ? line + " (reset times estimated from sampled history)"
            : line;
    }

    private static string Tooltip(string? detail, string provenance) =>
        string.IsNullOrEmpty(detail) ? provenance : $"{detail}\n{provenance}";
}
