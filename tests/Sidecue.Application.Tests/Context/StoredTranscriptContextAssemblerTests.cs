using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Context;

public sealed class StoredTranscriptContextAssemblerTests
{
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Source = new(Session, new SourceId(Id(3)), new StreamEpoch(0));
    private static readonly ProfileVersionId PinnedProfile = new(Id(4));
    private static readonly ProfileVersionId OtherProfile = new(Id(5));
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("fixture-provider", "fixture-config"), "fixture-model", "fixture-capability");

    [Fact]
    public async Task BuildsExactHistoricalCurrentAndEmptyCutoffsFromPinnedProfile()
    {
        var final = new FinalSegment(Header(1), new SegmentId(Id(10)), new SegmentRevision(1),
            [Interval(12, 20)], TimingCertainty.Exact, "synthetic original");
        var gap = new TranscriptGap(Header(2), Interval(5, 15), GapReason.QueueOverflow, TimingCertainty.Estimated);
        var amendment = new FinalAmendment(Header(3), new SegmentId(Id(10)), new SegmentRevision(2),
            new SegmentRevision(1), [Interval(12, 20)], TimingCertainty.Exact, "synthetic amended");
        var history = Snapshot(Session, Entry(1, final), Entry(2, gap), Entry(3, amendment));
        var sessionStore = new SessionStore((_, cutoff, _) => Task.FromResult<SessionSnapshot?>(Prefix(history, cutoff)));
        var profiles = new ProfileStore((_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile)));
        var assembler = new StoredTranscriptContextAssembler(sessionStore, profiles, new Counter());

        var historical = await assembler.BuildAsync(Request(2, start: 10), TestContext.Current.CancellationToken);
        Assert.Same(final, Assert.Single(historical.Transcript).FinalEvent);
        Assert.Equal(2, historical.TranscriptVersion.Value);
        Assert.Equal(PinnedProfile, historical.Request.ProfileVersionId);
        var scopedGap = Assert.Single(historical.Gaps);
        Assert.Equal(10, scopedGap.Interval.Start.Offset.Value);
        Assert.True(scopedGap.IsStartClipped);
        Assert.Equal(GapReason.QueueOverflow, scopedGap.Reason);
        Assert.Equal(TimingCertainty.Estimated, scopedGap.Certainty);

        var current = await assembler.BuildAsync(Request(3, start: 10), TestContext.Current.CancellationToken);
        Assert.Same(amendment, Assert.Single(current.Transcript).FinalEvent);
        var empty = await assembler.BuildAsync(Request(0, start: 10), TestContext.Current.CancellationToken);
        Assert.Empty(empty.Transcript);
        Assert.Empty(empty.Gaps);
        Assert.Equal(0, empty.TranscriptVersion.Value);
        Assert.Equal(3, history.Entries.Length);
        Assert.Same(amendment, history.Entries[2].Write.Event);
        Assert.Equal(0, profiles.SelectedReads);
        Assert.All(profiles.RequestedVersions, id => Assert.Equal(PinnedProfile, id));
    }

    [Fact]
    public async Task RejectsUnavailableOrInconsistentStoreEvidenceAndProfile()
    {
        var final = Final(1, "synthetic first");
        var next = Final(3, "synthetic third");
        var valid = Snapshot(Session, Entry(1, final));
        var missingMiddle = Snapshot(Session, Entry(1, final), Entry(3, next));
        var wrongSession = Snapshot(new SessionId(Id(80)));
        var sessionStore = new SessionStore((_, cutoff, _) => Task.FromResult<SessionSnapshot?>(cutoff.Value <= valid.CommitVersion.Value ? Prefix(valid, cutoff) : null));
        var profiles = new ProfileStore((_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile)));
        var assembler = new StoredTranscriptContextAssembler(sessionStore, profiles, new Counter());
        CancellationToken ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(2), ct));
        sessionStore.Read = (_, _, _) => Task.FromResult<SessionSnapshot?>(wrongSession);
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(0), ct));
        sessionStore.Read = (_, _, _) => Task.FromResult<SessionSnapshot?>(valid);
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(0), ct)); // Wrong cutoff from reader.
        sessionStore.Read = (_, _, _) => Task.FromResult<SessionSnapshot?>(missingMiddle);
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(3), ct));
        sessionStore.Read = (_, _, _) => Task.FromResult<SessionSnapshot?>(valid);
        profiles.Read = (_, _) => Task.FromResult<AssistanceProfileVersion?>(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(1), ct));
        profiles.Read = (_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(OtherProfile));
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(1), ct));
        profiles.Read = (_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile));
        sessionStore.Read = (_, _, _) => Task.FromException<SessionSnapshot?>(new InvalidOperationException("synthetic store failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(1), ct));
    }

    [Fact]
    public async Task SynchronousStoreEntryRunsOffTheCallingThread()
    {
        int profileThread = 0;
        int storeThread = 0;
        var history = Snapshot(Session);
        var profiles = new ProfileStore((_, _) =>
        {
            profileThread = Environment.CurrentManagedThreadId;
            return Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile));
        });
        var store = new SessionStore((_, _, _) =>
        {
            storeThread = Environment.CurrentManagedThreadId;
            return Task.FromResult<SessionSnapshot?>(history);
        });
        var assembler = new StoredTranscriptContextAssembler(store, profiles, new Counter());
        int callerThread = await Task.Factory.StartNew(async () =>
        {
            int thread = Environment.CurrentManagedThreadId;
            await assembler.BuildAsync(Request(0), TestContext.Current.CancellationToken);
            return thread;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        Assert.NotEqual(0, profileThread);
        Assert.NotEqual(0, storeThread);
        Assert.NotEqual(callerThread, profileThread);
        Assert.NotEqual(callerThread, storeThread);
    }

    [Fact]
    public async Task CancellationKeepsAdmissionUntilUncooperativeStoreSettles()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SessionSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SessionStore((_, _, _) => { entered.TrySetResult(); return release.Task; });
        var profiles = new ProfileStore((_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile)));
        var assembler = new StoredTranscriptContextAssembler(store, profiles, new Counter());
        using var cancellation = new CancellationTokenSource();
        Task<ContextSnapshot> pending = assembler.BuildAsync(Request(0), cancellation.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(0), TestContext.Current.CancellationToken));
        release.TrySetResult(Snapshot(Session));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var recovered = await assembler.BuildAsync(Request(0), TestContext.Current.CancellationToken);
        Assert.Empty(recovered.Transcript);
    }

    [Fact]
    public async Task CancellationIsForwardedToAnActiveStoreRead()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SessionStore(async (_, _, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Snapshot(Session);
        });
        var profiles = new ProfileStore((_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile)));
        var assembler = new StoredTranscriptContextAssembler(store, profiles, new Counter());
        using var cancellation = new CancellationTokenSource();
        Task<ContextSnapshot> pending = assembler.BuildAsync(Request(0), cancellation.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        store.Read = (_, _, _) => Task.FromResult<SessionSnapshot?>(Snapshot(Session));
        Assert.Empty((await assembler.BuildAsync(Request(0), TestContext.Current.CancellationToken)).Transcript);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(4097, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 4194305)]
    public void RejectsInvalidReadLimits(int entries, long encodedBytes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranscriptCutoffReadLimits(entries, encodedBytes));
    }

    [Fact]
    public async Task ForwardsReadLimitsAndPropagatesCapacityFailure()
    {
        var limits = new TranscriptCutoffReadLimits(2, 128);
        var capacity = new TranscriptCutoffLimitExceededException(TranscriptCutoffLimitKind.EncodedBytes);
        var store = new SessionStore((_, _, _) => Task.FromException<SessionSnapshot?>(capacity));
        var profiles = new ProfileStore((_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile)));
        var assembler = new StoredTranscriptContextAssembler(store, profiles, new Counter(), limits);

        var actual = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() =>
            assembler.BuildAsync(Request(0), TestContext.Current.CancellationToken));
        Assert.Same(capacity, actual);
        Assert.Equal(TranscriptCutoffLimitKind.EncodedBytes, actual.Kind);
        Assert.Same(limits, store.LastLimits);
    }

    [Fact]
    public async Task RejectsAReaderThatReturnsMoreEntriesThanItsLimit()
    {
        var history = Snapshot(Session, Entry(1, Final(1, "synthetic first")), Entry(2, Final(2, "synthetic second")));
        var store = new SessionStore((_, _, _) => Task.FromResult<SessionSnapshot?>(history));
        var profiles = new ProfileStore((_, _) => Task.FromResult<AssistanceProfileVersion?>(Profile(PinnedProfile)));
        var assembler = new StoredTranscriptContextAssembler(store, profiles, new Counter(), new TranscriptCutoffReadLimits(1, 4096));

        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() =>
            assembler.BuildAsync(Request(2), TestContext.Current.CancellationToken));
        Assert.Equal(TranscriptCutoffLimitKind.EntryCount, error.Kind);
    }

    [Fact]
    public async Task PreCancelledCallDoesNotEnterStores()
    {
        var profiles = new ProfileStore((_, _) => throw new InvalidOperationException("unexpected profile read"));
        var store = new SessionStore((_, _, _) => throw new InvalidOperationException("unexpected session read"));
        var assembler = new StoredTranscriptContextAssembler(store, profiles, new Counter());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => assembler.BuildAsync(Request(0), cancellation.Token));
    }

    private static AssistRequest Request(long cutoff, long start = 0) => new(ContractVersion.Current,
        new AnswerFence(Session, new ContextEpoch(0), new RequestId(Id(6))), AssistAction.AnswerQuestion,
        PinnedProfile, new TranscriptCommitVersion(cutoff), Position(start), AssistOutputProfile.Concise,
        new TokenBudget(100, 20), "en", "Synthetic question");

    private static AssistanceProfileVersion Profile(ProfileVersionId version)
    {
        var mode = new AssistanceModelSettings(Generation, new TokenBudget(100, 20), 120, 20);
        return new AssistanceProfileVersion(new AssistanceProfileId(Id(7)), version, 1,
            new AssistanceProfileSettings("Synthetic behavior", "", "", null, mode, mode), DateTimeOffset.UnixEpoch);
    }

    private static SessionSnapshot Snapshot(SessionId session, params CommittedTranscriptEntry[] entries) =>
        new(ContractVersion.Current, session, new TranscriptCommitVersion(entries.Length == 0 ? 0 : entries[^1].CommitVersion.Value), entries);
    private static CommittedTranscriptEntry Entry(long version, TranscriptEvent item) =>
        new(new TranscriptCommitVersion(version), new TranscriptWrite(ContractVersion.Current, item));
    private static FinalSegment Final(int id, string text) => new(Header(id), new SegmentId(Id(10 + id)),
        new SegmentRevision(1), [Interval(id * 10, id * 10 + 5)], TimingCertainty.Exact, text);
    private static TranscriptEventHeader Header(int id) =>
        new(ContractVersion.Current, Source, new EventId(Id(100 + id)), new EventSequence(id));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private sealed class Counter : ITranscriptContextTokenCounter
    {
        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile,
            GenerationConfiguration generation, IReadOnlyList<TranscriptContextEntry> transcript,
            PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions, IReadOnlyList<ContextGapEvidence> gaps) => 1;
    }

    private static SessionSnapshot Prefix(SessionSnapshot history, TranscriptCommitVersion cutoff) =>
        new(history.Version, history.SessionId, cutoff,
            history.Entries.Where(entry => entry.CommitVersion.Value <= cutoff.Value));

    private sealed class SessionStore(Func<SessionId, TranscriptCommitVersion, CancellationToken, Task<SessionSnapshot?>> read)
        : ITranscriptCutoffReader
    {
        public Func<SessionId, TranscriptCommitVersion, CancellationToken, Task<SessionSnapshot?>> Read { get; set; } = read;
        public TranscriptCutoffReadLimits? LastLimits { get; private set; }
        public Task<SessionSnapshot?> ReadThroughAsync(SessionId session, TranscriptCommitVersion cutoff,
            TranscriptCutoffReadLimits limits, CancellationToken cancellationToken)
        {
            LastLimits = limits;
            return Read(session, cutoff, cancellationToken);
        }
    }

    private sealed class ProfileStore(Func<ProfileVersionId, CancellationToken, Task<AssistanceProfileVersion?>> read) : IAssistanceProfileStore
    {
        public Func<ProfileVersionId, CancellationToken, Task<AssistanceProfileVersion?>> Read { get; set; } = read;
        public List<ProfileVersionId> RequestedVersions { get; } = [];
        public int SelectedReads { get; private set; }
        public Task<AssistanceProfileVersion?> ReadVersionAsync(ProfileVersionId versionId, CancellationToken ct)
        {
            RequestedVersions.Add(versionId);
            return Read(versionId, ct);
        }
        public Task<AssistanceProfileVersion?> ReadSelectedAsync(CancellationToken ct)
        {
            SelectedReads++;
            return Task.FromResult<AssistanceProfileVersion?>(Profile(OtherProfile));
        }
        public Task<AssistanceProfileVersion> SaveVersionAsync(AssistanceProfileId profileId, ProfileVersionId versionId,
            AssistanceProfileSettings settings, CancellationToken ct) => throw new NotSupportedException();
        public Task SelectProfileAsync(AssistanceProfileId profileId, CancellationToken ct) => throw new NotSupportedException();
    }
}
