using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed class TranscriptUploadGateSettlementTests
{
    private static readonly SessionId Session = new(new Guid("11111111-1111-1111-1111-111111111111"));
    private static readonly SourceIdentity Source = new(Session,
        new SourceId(new Guid("22222222-2222-2222-2222-222222222222")), new StreamEpoch(0));
    private static readonly TimelineEpochId Timeline = new(new Guid("33333333-3333-3333-3333-333333333333"));
    private static readonly AudioFormat Format = new(16_000, 1, AudioSampleRepresentation.Pcm16, AudioByteOrder.LittleEndian);
    private static readonly SourceIdentity Remote = new(Session,
        new SourceId(new Guid("44444444-4444-4444-4444-444444444444")), new StreamEpoch(0));

    [Fact]
    public void AbandoningAnUncertainSendReleasesCapacityAndCannotLaterConfirm()
    {
        TranscriptUploadGate gate = ActiveGate(Source);
        var admissions = new List<TranscriptUploadAdmission>();
        for (int i = 0; i < 4096; i++)
        {
            Assert.True(gate.TryBeginUpload(Frame(Source, i), out var admission));
            admissions.Add(admission!);
        }
        Assert.False(gate.TryBeginUpload(Frame(Source, 4096), out _));
        Assert.True(admissions[0].TryAbandon());
        Assert.False(admissions[0].TryAbandon());
        admissions[0].Confirm();
        Assert.False(gate.Accept(Final(Source, 0, 100_000)));
        Assert.True(gate.TryBeginUpload(Frame(Source, 4096), out _));
    }

    [Fact]
    public void RepeatedSettledFailuresDoNotAccumulatePendingAdmissions()
    {
        TranscriptUploadGate gate = ActiveGate(Source);
        for (int i = 0; i < 4100; i++)
        {
            Assert.True(gate.TryBeginUpload(Frame(Source, i), out var admission));
            Assert.True(admission!.TryAbandon());
        }
        Assert.True(gate.TryBeginUpload(Frame(Source, 4100), out _));
    }

    [Fact]
    public void SettlementPreservesSourceAndCutoffAcrossRecovery()
    {
        TranscriptUploadGate gate = ActiveGate(Source, Remote);
        AudioFrameMetadata micFrame = Frame(Source, 0);
        AudioFrameMetadata remoteFrame = Frame(Remote, 0);
        Assert.True(gate.TryBeginUpload(micFrame, out var mic));
        Assert.True(gate.TryBeginUpload(remoteFrame, out var remote));
        Assert.Equal(micFrame.Source, mic!.Source);
        Assert.Equal(micFrame.Interval, mic.Interval);
        Assert.True(mic.TryAbandon());
        remote!.Confirm();
        Assert.False(remote.TryAbandon());
        Assert.True(gate.TryBeginUpload(Frame(Source, 0), out var pending));

        gate.Fence(Position(100_000));
        Assert.False(gate.TryBeginUpload(Frame(Remote, 1), out _));
        Assert.False(gate.Accept(Final(Source, 0, 100_000)));
        Assert.True(gate.Accept(Final(Remote, 0, 100_000)));
        Assert.False(gate.Accept(Final(Remote, 0, 200_000)));
        gate.Seal(recovery: true);
        Assert.True(pending!.TryAbandon());
        Assert.False(pending.TryAbandon());
        pending.Confirm();
        mic.Confirm();
        Assert.False(gate.AcceptForRecovery(Final(Source, 0, 100_000)));
        Assert.True(gate.AcceptForRecovery(Final(Remote, 0, 100_000)));
        Assert.False(gate.AcceptForRecovery(Final(Remote, 0, 200_000)));
    }

    [Fact]
    public async Task ConcurrentConfirmAndAbandonHaveOneOutcome()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 16; i++)
        {
            TranscriptUploadGate gate = ActiveGate(Source);
            Assert.True(gate.TryBeginUpload(Frame(Source, 0), out var admission));
            using var start = new ManualResetEventSlim();
            Task confirm = Task.Run(() => { start.Wait(ct); admission!.Confirm(); }, ct);
            Task<bool> abandon = Task.Run(() => { start.Wait(ct); return admission!.TryAbandon(); }, ct);
            start.Set();
            await Task.WhenAll(confirm, abandon);
            bool abandoned = await abandon;
            Assert.Equal(!abandoned, gate.Accept(Final(Source, 0, 100_000)));
            Assert.False(admission!.TryAbandon());
        }
    }

    private static TranscriptUploadGate ActiveGate(params SourceIdentity[] sources)
    {
        var gate = new TranscriptUploadGate();
        gate.BindSources(sources);
        gate.Activate();
        return gate;
    }

    private static FinalSegment Final(SourceIdentity source, long start, long end) =>
        new(new TranscriptEventHeader(ContractVersion.Current, source, new EventId(Guid.NewGuid()), new EventSequence(0)),
            new SegmentId(Guid.NewGuid()), new SegmentRevision(1), [new TimelineInterval(Position(start), Position(end))],
            TimingCertainty.Exact, "Synthetic transcript");

    private static AudioFrameMetadata Frame(SourceIdentity source, int sequence)
    {
        long start = sequence * 100_000L;
        var interval = new TimelineInterval(Position(start), Position(start + 100_000));
        return new AudioFrameMetadata(ContractVersion.Current, source, new FrameSequence(sequence), interval, Format, 1600);
    }

    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
}
