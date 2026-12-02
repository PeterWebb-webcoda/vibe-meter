using System.Text.Json;
using VibeMeter.Core;
using VibeMeter.Publishing;
using Xunit;

namespace VibeMeter.Tests.Publishing;

/// <summary>
/// Several accounts of one provider on one machine (two Claude folders): how the reports are
/// labelled, split into documents and fingerprinted. The collection API needs unique provider
/// ids per document but stores the latest state per (provider, account), so each further
/// account rides in a document of its own — and a machine with one account per provider must
/// publish exactly the bytes it published before any of this existed.
/// </summary>
public sealed class MultiAccountMappingTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 2, 1, 0, 0, TimeSpan.Zero);

    // ---- Label precedence ------------------------------------------------------------

    [Fact]
    public void AReportsOwnAccountLabel_WinsOverTheMachineLabel()
    {
        var mapper = new SnapshotMapper(AccountLabels.Create("webcoda", null));

        var provider = mapper.Map([Usage("claude", label: "personal")], ObservedAt).Request.Providers!.Single();

        Assert.Equal("personal", provider.AccountLabel);
    }

    [Fact]
    public void AReportWithoutALabel_StillUsesTheMachineLabel()
    {
        var mapper = new SnapshotMapper(AccountLabels.Create("webcoda", null));

        var provider = mapper.Map([Usage("claude")], ObservedAt).Request.Providers!.Single();

        Assert.Equal("webcoda", provider.AccountLabel);
    }

    [Fact]
    public void AReportsOwnLabel_IsPublishedEvenWhenTheMachineHasNoLabelAtAll()
    {
        var provider = new SnapshotMapper().Map([Usage("claude", label: "personal")], ObservedAt).Request.Providers!.Single();

        Assert.Equal("personal", provider.AccountLabel);
    }

    [Fact]
    public void AnInvalidReportLabel_FallsBackToTheMachineLabel_WithAWarningThatDoesNotQuoteIt()
    {
        var mapper = new SnapshotMapper(AccountLabels.Create("webcoda", null));

        var mapped = mapper.Map([Usage("claude", label: "/home/someone/.claude_personal")], ObservedAt);

        Assert.Equal("webcoda", mapped.Request.Providers!.Single().AccountLabel);
        var warning = Assert.Single(mapped.Warnings);
        Assert.Contains("invalid account label", warning);
        Assert.DoesNotContain(".claude_personal", warning);
        Assert.DoesNotContain("/home/", mapped.Json);
    }

    [Fact]
    public void LabelFor_AppliesTheSamePrecedenceTheMappingDoes()
    {
        var mapper = new SnapshotMapper(AccountLabels.Create("webcoda", null));

        Assert.Equal("personal", mapper.LabelFor(Usage("claude", label: "personal")));
        Assert.Equal("webcoda", mapper.LabelFor(Usage("claude")));
        Assert.Equal("webcoda", mapper.LabelFor(Usage("claude", label: "Not Valid")));
        Assert.Null(new SnapshotMapper().LabelFor(Usage("claude")));
    }

    // ---- MapDocuments ----------------------------------------------------------------

    [Fact]
    public void WithOneReportPerProvider_MapDocuments_IsByteIdenticalToMap()
    {
        var mapper = new SnapshotMapper(AccountLabels.Create("webcoda", null));
        IReadOnlyList<ProviderUsage> usages = [Usage("claude"), Usage("codex"), Usage("google", state: ProviderState.NotConfigured)];

        var single = mapper.Map(usages, ObservedAt);
        var document = Assert.Single(mapper.MapDocuments(usages, ObservedAt));

        Assert.Equal(single.Json, document.Json);
        Assert.Equal(single.Warnings, document.Warnings);
    }

    [Fact]
    public void ASecondAccountOfAProvider_GoesIntoASecondDocument_WithTheSameObservedAt()
    {
        var mapper = new SnapshotMapper();

        var documents = mapper.MapDocuments(
            [Usage("claude", label: "webcoda"), Usage("codex"), Usage("claude", label: "personal")],
            ObservedAt);

        Assert.Equal(2, documents.Count);
        Assert.Equal(
            [("claude", "webcoda"), ("codex", null)],
            documents[0].Request.Providers!.Select(provider => (provider.ProviderId, provider.AccountLabel)));
        Assert.Equal(
            [("claude", "personal")],
            documents[1].Request.Providers!.Select(provider => (provider.ProviderId, provider.AccountLabel)));
        Assert.All(documents, document => Assert.Equal(ObservedAt, document.Request.ObservedAt));
    }

    [Fact]
    public void TheKthReportOfEachProvider_GoesIntoDocumentK()
    {
        var documents = new SnapshotMapper().MapDocuments(
            [
                Usage("claude", label: "a"),
                Usage("claude", label: "b"),
                Usage("claude", label: "c"),
                Usage("google", label: "x"),
                Usage("google", label: "y"),
            ],
            ObservedAt);

        Assert.Equal(3, documents.Count);
        Assert.Equal(["a", "x"], documents[0].Request.Providers!.Select(provider => provider.AccountLabel));
        Assert.Equal(["b", "y"], documents[1].Request.Providers!.Select(provider => provider.AccountLabel));
        Assert.Equal(["c"], documents[2].Request.Providers!.Select(provider => provider.AccountLabel));
    }

    [Fact]
    public void EveryDocument_HasUniqueProviderIds()
    {
        var documents = new SnapshotMapper().MapDocuments(
            [Usage("claude", label: "a"), Usage("Claude", label: "b"), Usage("codex")],
            ObservedAt);

        Assert.All(documents, document =>
        {
            var ids = document.Request.Providers!.Select(provider => provider.ProviderId).ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
        });
        Assert.Equal(2, documents.Count);
    }

    [Fact]
    public void AFurtherReportWithNoLabelOfItsOwn_IsDroppedWithAWarning()
    {
        // Published unlabelled — or under the machine label — it would overwrite the
        // primary's account on the server.
        var mapper = new SnapshotMapper(AccountLabels.Create("webcoda", null));

        var documents = mapper.MapDocuments([Usage("claude"), Usage("claude")], ObservedAt);

        var document = Assert.Single(documents);
        Assert.Single(document.Request.Providers!);
        Assert.Contains(document.Warnings, warning => warning.Contains("no account label of its own", StringComparison.Ordinal));
    }

    [Fact]
    public void AFurtherReportRepeatingAnEarlierLabel_IsDroppedWithAWarning()
    {
        var documents = new SnapshotMapper().MapDocuments(
            [Usage("claude", label: "personal", percent: 10), Usage("claude", label: "personal", percent: 90)],
            ObservedAt);

        var document = Assert.Single(documents);
        Assert.Equal(10, document.Request.Providers!.Single().Gauges!.Single().PercentRemaining);
        Assert.Contains(document.Warnings, warning => warning.Contains("'personal'", StringComparison.Ordinal));
    }

    [Fact]
    public void AFurtherReportWhoseLabelIsThePrimarysMachineLabel_IsDropped()
    {
        // The primary is unlabelled itself but publishes under the machine label, so a further
        // report naming that same label would overwrite it.
        var mapper = new SnapshotMapper(AccountLabels.Create("webcoda", null));

        var documents = mapper.MapDocuments([Usage("claude"), Usage("claude", label: "webcoda")], ObservedAt);

        Assert.Single(documents);
        Assert.Single(documents[0].Request.Providers!);
    }

    [Fact]
    public void ADroppedFurtherReport_LeavesNoEmptyDocumentBehind()
    {
        var documents = new SnapshotMapper().MapDocuments(
            [Usage("claude", label: "a"), Usage("claude"), Usage("codex")],
            ObservedAt);

        var document = Assert.Single(documents);
        Assert.Equal(2, document.Request.Providers!.Count);
    }

    [Fact]
    public void NoReportsAtAll_StillGiveOneEmptyPrimaryDocument()
    {
        // The cycle's "nothing to publish" handling reads the primary, as it always has.
        var document = Assert.Single(new SnapshotMapper().MapDocuments([], ObservedAt));

        Assert.Empty(document.Request.Providers!);
    }

    [Fact]
    public void TheMapMethod_StillDropsADuplicateProviderId()
    {
        // Map is the single-document contract and keeps its long-standing rule.
        var mapped = new SnapshotMapper().Map([Usage("claude", label: "a"), Usage("claude", label: "b")], ObservedAt);

        Assert.Single(mapped.Request.Providers!);
        Assert.Contains(mapped.Warnings, warning => warning.StartsWith("Duplicate provider id", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAccountKey_TravelsWithItsOwnAccountsDocument()
    {
        var workKey = AccountKey.Derive("claude", "org-1", "account-work");
        var homeKey = AccountKey.Derive("claude", "org-2", "account-home");

        var documents = new SnapshotMapper().MapDocuments(
            [Usage("claude", label: "webcoda", accountKey: workKey), Usage("claude", label: "personal", accountKey: homeKey)],
            ObservedAt);

        Assert.Equal(workKey, documents[0].Request.Providers!.Single().AccountKey);
        Assert.Equal(homeKey, documents[1].Request.Providers!.Single().AccountKey);
    }

    // ---- Combined fingerprint --------------------------------------------------------

    [Fact]
    public void TheCombinedFingerprintOfOneDocument_IsThatDocumentsFingerprint()
    {
        var request = new SnapshotMapper().Map([Usage("claude")], ObservedAt).Request;

        Assert.Equal(ContentFingerprint.For(request), ContentFingerprint.For([request]));
    }

    [Fact]
    public void TheCombinedFingerprintOfSeveralDocuments_HasItsOwnPrefix_AndCountsOrder()
    {
        var documents = new SnapshotMapper().MapDocuments(
            [Usage("claude", label: "a"), Usage("claude", label: "b")],
            ObservedAt);
        var requests = documents.Select(document => document.Request).ToList();

        var combined = ContentFingerprint.For(requests);

        Assert.StartsWith("f2-", combined);
        Assert.NotEqual(combined, ContentFingerprint.For([requests[1], requests[0]]));
        Assert.NotEqual(combined, ContentFingerprint.For(requests[0]));
    }

    [Fact]
    public void TheCombinedFingerprint_IgnoresObservedAt_AndSeesAChangeInAnyDocument()
    {
        var mapper = new SnapshotMapper();
        string Fingerprint(DateTimeOffset at, int personalPercent) => ContentFingerprint.For(
            mapper.MapDocuments(
                    [Usage("claude", label: "a"), Usage("claude", label: "b", percent: personalPercent)],
                    at)
                .Select(document => document.Request)
                .ToList());

        Assert.Equal(Fingerprint(ObservedAt, 40), Fingerprint(ObservedAt.AddMinutes(5), 40));
        Assert.NotEqual(Fingerprint(ObservedAt, 40), Fingerprint(ObservedAt, 41));
    }

    [Fact]
    public void TheCombinedFingerprintOfNoDocuments_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => ContentFingerprint.For(Array.Empty<SnapshotRequest>()));
    }

    [Fact]
    public void PolicyEvaluateOverOneDocument_MatchesTheSingleDocumentOverload()
    {
        var mapped = new SnapshotMapper().Map([Usage("claude")], ObservedAt);
        var policy = new PublishPolicy(new InMemoryPublishPolicyStore());

        Assert.Equal(policy.Evaluate(mapped, ObservedAt), policy.Evaluate([mapped], ObservedAt));
    }

    // ---- Helpers ---------------------------------------------------------------------

    internal static ProviderUsage Usage(
        string id,
        string? label = null,
        int percent = 50,
        ProviderState state = ProviderState.Ok,
        string? accountKey = null) => new()
    {
        ProviderId = id,
        DisplayName = id,
        State = state,
        AccountLabel = label,
        AccountKey = accountKey,
        Gauges = state == ProviderState.Ok ? [new UsageGauge("g", "Gauge", null, percent, null)] : [],
    };
}

/// <summary>
/// The account-label model's half of several accounts per provider: the configured Claude
/// folder labels are this machine's own Claude labels, so the read-back never shows one of
/// them as another machine's card.
/// </summary>
public sealed class AccountLabelsProviderLabelsTests
{
    [Fact]
    public void WithProviderLabels_ReturnsANewInstance_AndLeavesTheOriginalAlone()
    {
        var original = AccountLabels.Create("webcoda", null);

        var extended = original.WithProviderLabels("claude", ["webcoda", "personal"]);

        Assert.NotSame(original, extended);
        Assert.Equal(["webcoda"], original.LocalLabelsFor("claude").Order());
        Assert.Equal(["personal", "webcoda"], extended.LocalLabelsFor("claude").Order());
    }

    [Fact]
    public void FoldedInLabels_AreTheLocalSetForThatProvider_AndReplaceTheMachineLabelThere()
    {
        // Every Claude report carries its own label once a folder list is configured, so the
        // machine label is never published for Claude and must not hide another machine's
        // account that happens to use it.
        var labels = AccountLabels.Create("home", null).WithProviderLabels("claude", ["webcoda", "personal"]);

        Assert.Equal(["personal", "webcoda"], labels.LocalLabelsFor("claude").Order());
        Assert.Equal(["home"], labels.LocalLabelsFor("codex"));
    }

    [Fact]
    public void For_IsUnchangedByFoldedInLabels()
    {
        var labels = AccountLabels.Create("home", null).WithProviderLabels("claude", ["personal"]);

        Assert.Equal("home", labels.For("claude"));
    }

    [Fact]
    public void AnInvalidFoldedInLabel_IsIgnoredWithAWarning()
    {
        var labels = AccountLabels.None.WithProviderLabels("claude", ["personal", "Not Valid"]);

        Assert.Equal(["personal"], labels.LocalLabelsFor("claude"));
        Assert.Contains(labels.Warnings, warning => warning.Contains("'Not Valid'", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyInvalidFoldedInLabels_LeaveTheMachineLabelAsTheLocalSet()
    {
        var labels = AccountLabels.Create("home", null).WithProviderLabels("claude", ["Bad Label"]);

        Assert.Equal(["home"], labels.LocalLabelsFor("claude"));
        Assert.Single(labels.Warnings);
    }

    [Fact]
    public void FoldingTwice_AddsToTheLabelsAlreadyThere_WithoutDuplicates()
    {
        var labels = AccountLabels.None
            .WithProviderLabels("Claude", ["webcoda"])
            .WithProviderLabels("claude", ["webcoda", "personal"]);

        Assert.Equal(["personal", "webcoda"], labels.LocalLabelsFor("CLAUDE").Order());
    }

    [Fact]
    public void LocalLabelsFor_WithNoLabelsAtAll_IsEmpty()
    {
        Assert.Empty(AccountLabels.None.LocalLabelsFor("claude"));
    }

    [Fact]
    public void LocalLabelsFor_HonoursAPerProviderOverride()
    {
        var labels = AccountLabels.Create("webcoda", [new("codex", "shared")]);

        Assert.Equal(["shared"], labels.LocalLabelsFor("codex"));
        Assert.Equal(["webcoda"], labels.LocalLabelsFor("claude"));
    }
}
