using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed class TranscriptUploadGatePointTests
{
    private static readonly SessionId Session = new(new Guid("11111111-1111-1111-1111-111111111111"));
    private static readonly SourceIdentity Source = new(Session,
        new SourceId(new Guid("22222222-2222-2222-2222-222222222222")), new StreamEpoch(0));
    private static readonly SourceIdentity Remote = new(Session,
        new SourceId(new Guid("33333333-3333-3333-3333-333333333333")), new StreamEpoch(0));
    private static readonly TimelineEpochId Timeline = new(new Guid("44444444-4444-4444-4444-444444444444"));
    private static readonly TimelineEpochId OtherTimeline = new(new Guid("55555555-5555-5555-5555-555555555555"));
    private static readonly AudioFormat Format = new(16_000, 1, AudioSampleRepresentation.Pcm16, AudioByteOrder.LittleEndian);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void UnconfirmedAndAbandonedPointTextCannotEnterAnyWritePath(int kind)
    {
        TranscriptUploadGate gate = ActiveGate(Source);
        TranscriptEvent point = Text(kind, Source, Interval(150_000, 150_000));
        Assert.False(gate.Accept(point));
        Assert.False(gate.AcceptForRecovery(point));
        Assert.False(gate.TryBeginStaging(point));
        Assert.False(gate.TryBeginWrite(point));

        Assert.True(gate.TryBeginUpload(Frame(Source, 100_000), out var ticket));
        Assert.False(gate.Accept(point));
        Assert.True(ticket!.TryAbandon());
        ticket.Confirm();
        Assert.False(gate.Accept(point));
        gate.Seal(recovery: true);
        Assert.False(gate.AcceptForRecovery(point));
        Assert.False(gate.TryBeginStaging(point));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ConfirmedHalfOpenCoverageSupportsOnlyPointsInsideTheSameSourceAndTimeline(int kind)
    {
        var nextEpoch = new SourceIdentity(Session, Source.SourceId, new StreamEpoch(1));
        TranscriptUploadGate gate = ActiveGate(Source, Remote, nextEpoch);
        Assert.True(gate.TryBeginUpload(Frame(Source, 100_000), out var ticket));
        ticket!.Confirm();

        Assert.False(gate.Accept(Text(kind, Source, Interval(99_999, 99_999))));
        Assert.True(gate.Accept(Text(kind, Source, Interval(100_000, 100_000))));
        Assert.True(gate.Accept(Text(kind, Source, Interval(150_000, 150_000))));
        Assert.False(gate.Accept(Text(kind, Source, Interval(200_000, 200_000))));
        Assert.False(gate.Accept(Text(kind, Remote, Interval(150_000, 150_000))));
        Assert.False(gate.Accept(Text(kind, nextEpoch, Interval(150_000, 150_000))));
        Assert.False(gate.Accept(Text(kind, Source, Interval(150_000, 150_000, OtherTimeline))));

        gate.Fence(Position(150_000));
        Assert.True(gate.Accept(Text(kind, Source, Interval(149_999, 149_999))));
        Assert.False(gate.Accept(Text(kind, Source, Interval(150_000, 150_000))));
        Assert.False(gate.Accept(Text(kind, Source, Interval(150_001, 150_001))));
        Assert.True(gate.Accept(Text(kind, Source, Interval(100_000, 150_000))));
        gate.Seal(recovery: true);
        Assert.False(gate.Accept(Text(kind, Source, Interval(125_000, 125_000))));
        Assert.True(gate.AcceptForRecovery(Text(kind, Source, Interval(125_000, 125_000))));
        Assert.False(gate.AcceptForRecovery(Text(kind, Source, Interval(150_000, 150_000))));
        Assert.False(gate.AcceptForRecovery(Text(kind, Source, Interval(150_001, 150_001))));
        Assert.True(gate.AcceptForRecovery(Text(kind, Source, Interval(100_000, 150_000))));
    }

    [Fact]
    public void MixedPositiveAndPointFinalChecksEveryInterval()
    {
        TranscriptUploadGate gate = ActiveGate(Source);
        Assert.True(gate.TryBeginUpload(Frame(Source, 100_000), out var ticket));
        ticket!.Confirm();
        Assert.True(gate.Accept(Final(Source, Interval(100_000, 120_000), Interval(150_000, 150_000))));
        Assert.False(gate.Accept(Final(Source, Interval(100_000, 120_000), Interval(200_000, 200_000))));
        Assert.True(gate.Accept(Final(Source, Interval(100_000, 200_000))));
        Assert.False(gate.Accept(Final(Source, Interval(100_000, 200_001))));
        var supported = Final(Source, Interval(150_000, 150_000));
        Assert.True(gate.TryBeginStaging(supported));
        gate.EndStaging();
        Assert.True(gate.TryBeginWrite(supported));
        gate.ConfirmWrite();
    }

    [Fact]
    public void NonTextPointEventsKeepTheirExistingSourceAndRecoveryRules()
    {
        TranscriptUploadGate gate = ActiveGate(Source);
        TranscriptEvent[] points =
        [
            new TranscriptGap(Header(Source), Interval(150_000, 150_000), GapReason.DeviceUnavailable, TimingCertainty.Unknown),
            new UtteranceBoundary(Header(Source), Position(150_000)),
            new PartialSegmentRetraction(Header(Source), new SegmentId(Guid.NewGuid()), new SegmentRevision(1)),
            new StreamStatus(Header(Source), TranscriptionStreamState.Live)
        ];
        foreach (TranscriptEvent point in points) Assert.True(gate.Accept(point));
        Assert.False(gate.Accept(new UtteranceBoundary(Header(Remote), Position(150_000))));

        gate.Seal(recovery: true);
        foreach (TranscriptEvent point in points)
        {
            Assert.False(gate.Accept(point));
            Assert.True(gate.AcceptForRecovery(point));
        }
        Assert.True(gate.TryBeginStaging(points[0]));
        gate.EndStaging();
    }

    private static TranscriptUploadGate ActiveGate(params SourceIdentity[] sources)
    {
        var gate = new TranscriptUploadGate();
        gate.BindSources(sources);
        gate.Activate();
        return gate;
    }

    private static TranscriptEvent Text(int kind, SourceIdentity source, TimelineInterval interval) => kind switch
    {
        0 => new PartialSegment(Header(source), new SegmentId(Guid.NewGuid()), new SegmentRevision(1), interval, "Synthetic"),
        1 => Final(source, interval),
        2 => new FinalAmendment(Header(source), new SegmentId(Guid.NewGuid()), new SegmentRevision(2),
            new SegmentRevision(1), [interval], TimingCertainty.Exact, "Synthetic"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static FinalSegment Final(SourceIdentity source, params TimelineInterval[] intervals) =>
        new(Header(source), new SegmentId(Guid.NewGuid()), new SegmentRevision(1), intervals, TimingCertainty.Exact, "Synthetic");

    private static AudioFrameMetadata Frame(SourceIdentity source, long start) =>
        new(ContractVersion.Current, source, new FrameSequence(0), Interval(start, start + 100_000), Format, 1600);

    private static TranscriptEventHeader Header(SourceIdentity source) =>
        new(ContractVersion.Current, source, new EventId(Guid.NewGuid()), new EventSequence(0));

    private static TimelineInterval Interval(long start, long end, TimelineEpochId? timeline = null) =>
        new(Position(start, timeline), Position(end, timeline));

    private static TimelinePosition Position(long offset, TimelineEpochId? timeline = null) =>
        new(timeline ?? Timeline, new SessionOffset(offset));
}
