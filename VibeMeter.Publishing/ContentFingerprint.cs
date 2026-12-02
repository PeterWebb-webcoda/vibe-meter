using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VibeMeter.Publishing;

/// <summary>
/// "Have the numbers actually changed?" — a hash of the mapped snapshot with
/// <see cref="SnapshotRequest.ObservedAt"/> DELIBERATELY excluded.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is not the idempotency key, and why the key must not become
/// this.</b> <see cref="IdempotencyKey"/> hashes the exact document bytes,
/// <c>observedAt</c> included, so it changes every cycle even when every figure
/// is identical — which is precisely what makes it a safe idempotency key: the
/// API treats a repeated key carrying a DIFFERENT body as a conflict, so a key
/// that ignored <c>observedAt</c> would let two genuinely different documents
/// (the same quota figures observed an hour apart, say) collide on one key and
/// be refused. The key therefore stays exactly as it is. This fingerprint is a
/// separate, purely LOCAL value: it never goes on the wire, never appears in a
/// header, and is only ever compared with the previous cycle's fingerprint to
/// answer "is there anything new to say?".
/// </para>
/// <para>
/// The prefix keeps the two apart at a glance in a log or a state file
/// (<c>f1-</c> here, <c>v1-</c> for the idempotency key) and leaves room to
/// change what is hashed later without a stored fingerprint from an older build
/// silently comparing equal to a new one.
/// </para>
/// <para>
/// Everything else in the document is in scope: schema version, the provider
/// list and its order, each provider's state and plan label, and every gauge's
/// id, titles, percentage and reset pair. A provider appearing or disappearing,
/// a percentage moving, or a reset time rolling over therefore all change the
/// fingerprint — the reset pair especially, because a window rolling over is
/// real news even when the percentage happens to land on its previous value.
/// </para>
/// </remarks>
public static class ContentFingerprint
{
    /// <summary>
    /// The value <c>observedAt</c> is replaced with before hashing. Any fixed
    /// instant would do; the Unix epoch is the one that is obviously a sentinel
    /// rather than a plausible reading if it ever shows up in a diff.
    /// </summary>
    private static readonly DateTimeOffset ObservedAtSentinel = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// Fingerprints a mapped snapshot. Deterministic: the same figures always
    /// produce the same value, whatever time they were mapped at, because the
    /// document is re-serialised with the SAME serialiser the wire document
    /// uses (so field naming, ordering and null handling cannot drift apart
    /// from it) and only <c>observedAt</c> is substituted.
    /// </summary>
    public static string For(MappedSnapshot snapshot) => For(snapshot.Request);

    /// <inheritdoc cref="For(MappedSnapshot)"/>
    public static string For(SnapshotRequest request)
    {
        var withoutObservedAt = request with { ObservedAt = ObservedAtSentinel };
        var json = JsonSerializer.Serialize(withoutObservedAt, SnapshotJson.Options);
        return "f1-" + Hash(json);
    }

    /// <summary>
    /// Fingerprints every document one cycle publishes, as ONE value, so a host's publish
    /// policy decides once per cycle — "has anything changed in anything this machine
    /// reports?" — rather than once per document.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One document gives exactly <see cref="For(SnapshotRequest)"/>.</b> A machine with
    /// one account per provider publishes one document, and its stored fingerprint must keep
    /// comparing equal across an upgrade; otherwise every host would spend a row on its first
    /// cycle after updating for figures that had not changed.
    /// </para>
    /// <para>
    /// Several documents hash their ordered per-document fingerprints under a different
    /// prefix (<c>f2-</c>), so a combined value can never collide with a single document's,
    /// and document order counts just as provider order does within one. The accepted
    /// trade-off: a change in one account re-publishes every document — at most one row per
    /// account per minimum interval — which also keeps every account's observedAt current.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">When <paramref name="requests"/> is empty.</exception>
    public static string For(IReadOnlyList<SnapshotRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            throw new ArgumentException("At least one document is needed to fingerprint a cycle.", nameof(requests));
        }

        if (requests.Count == 1)
        {
            return For(requests[0]);
        }

        return "f2-" + Hash(string.Join("\n", requests.Select(For)));
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
