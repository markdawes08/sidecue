using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Core.Tests.Contracts;

public sealed class ContextGapEvidenceTests
{
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Source = new(Session, new SourceId(Id(3)), new StreamEpoch(0));
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("synthetic", "v1"), "model", "capability");

    [Fact]
    public void GapDetailsAreCopiedAndCountOnlySnapshotsReportMissingDetails()
    {
        var details = new List<ContextGapEvidence> { Gap(1) };
        var snapshot = Make(details, total: 3);
        details.Clear();
        Assert.Equal(1, Assert.Single(snapshot.Gaps).CommitVersion.Value);
        Assert.Equal(2, snapshot.GapDetailsOmitted);

        var countOnly = Make([], total: 3);
        Assert.Empty(countOnly.Gaps);
        Assert.Equal(3, countOnly.GapDetailsOmitted);
    }

    [Fact]
    public void RejectsInvalidGapScopeIdentityAndInconsistentTotals()
    {
        Assert.Throws<ArgumentException>(() => Make([Gap(11)], total: 1));
        Assert.Throws<ArgumentException>(() => Make([Gap(1), Gap(1)], total: 2));
        Assert.Throws<ArgumentException>(() => Make([Gap(1)], total: 0));
        var otherSource = new SourceIdentity(new SessionId(Id(70)), new SourceId(Id(3)), new StreamEpoch(0));
        Assert.Throws<ArgumentException>(() => Make([Gap(1, source: otherSource)], total: 1));
        Assert.Throws<ArgumentException>(() => Make([Gap(1, interval: Interval(9, 11))], total: 1));
        var otherTimeline = new TimelineEpochId(Id(71));
        Assert.Throws<ArgumentException>(() => Make([Gap(1, interval: Interval(10, 11, otherTimeline))], total: 1));
        Assert.Throws<ArgumentException>(() => Make([Gap(1, interval: Interval(11, 12), clipped: true)], total: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Gap(0));
    }

    [Fact]
    public void MoreThan256GapDetailsAreRejectedAndEnumerationIsBounded()
    {
        int enumerated = 0;
        IEnumerable<ContextGapEvidence> Unlimited()
        {
            while (true)
            {
                enumerated++;
                if (enumerated > 257) throw new InvalidOperationException("Unbounded gap enumeration");
                yield return Gap(1);
            }
        }
        Assert.Throws<ArgumentException>(() => Make(Unlimited(), total: 300));
        Assert.InRange(enumerated, 1, 257);
    }

    private static ContextSnapshot Make(IEnumerable<ContextGapEvidence> gaps, int total)
    {
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(Session, new ContextEpoch(0), new RequestId(Id(4))), AssistAction.AnswerQuestion,
            new ProfileVersionId(Id(5)), new TranscriptCommitVersion(10), Position(10),
            AssistOutputProfile.Concise, new TokenBudget(40, 20), "en", "Synthetic question");
        ContextOmission[] omissions = total == 0 ? [] : [new(ContextOmissionReason.TranscriptGap, total)];
        return new ContextSnapshot(request, Generation, [], null, omissions, gaps);
    }

    private static ContextGapEvidence Gap(int version, SourceIdentity? source = null,
        TimelineInterval? interval = null, bool clipped = false) =>
        new(new TranscriptCommitVersion(version), source ?? Source, interval ?? Interval(10, 11),
            GapReason.QueueOverflow, TimingCertainty.Exact, clipped);
    private static TimelineInterval Interval(long start, long end, TimelineEpochId? epoch = null) =>
        new(Position(start, epoch), Position(end, epoch));
    private static TimelinePosition Position(long offset, TimelineEpochId? epoch = null) =>
        new(epoch ?? Timeline, new SessionOffset(offset));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
