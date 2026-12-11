using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Transcripts;

public sealed class SessionFinalizationLifecycleTests
{
    private const string AppVersion = "0.1.0-session-finalization-test";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly TranscriptCommitVersion FinalVersion = new(1);

    [SqlCipherFact]
    public async Task TimedOutEndReconcilesTheExactReceiptAfterSettlement()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await using var store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct);
        var registration = await CreateRegistrationAsync(store, ct);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new FinalizationEffects(store, registration, acknowledged.Task);
        await using var lifecycle = CreateLifecycle(effects, registration, TimeSpan.FromSeconds(2));
        await lifecycle.StartAsync(ct);
        Assert.Equal(SessionLifecycleState.Listening, lifecycle.Snapshot.State);
        var write = await PrepareFinalAsync(store, registration, ct);
        Assert.Equal(FinalVersion, (await store.CommitTranscriptAsync(write, ct)).CommitVersion);

        Task ending = lifecycle.EndAsync(ct);
        EndReceipt committed;
        try
        {
            Task<EndReceipt> admitted = await effects.Enqueued.Task.WaitAsync(Deadline, ct);
            committed = await admitted.WaitAsync(Deadline, ct);
            await ending.WaitAsync(Deadline, ct);
            AssertRecovery(lifecycle, effects);
            Assert.False(lifecycle.WaitForFinalizationSettlementAsync(ct).IsCompleted);
        }
        finally
        {
            acknowledged.TrySetResult();
            await ending.WaitAsync(Deadline, ct);
            await lifecycle.WaitForFinalizationSettlementAsync(ct).WaitAsync(Deadline, ct);
        }

        EndReceipt receipt = Assert.IsType<EndReceipt>(await store.ReadFinalizationAsync(registration.Anchor.SessionId, ct));
        Assert.Equal(effects.ExpectedEnd, receipt.Write);
        Assert.Equal(committed, receipt);
        Assert.Equal(receipt, await store.EndAndEnqueueSummaryAsync(effects.ExpectedEnd, effects.Fence, ct));
        AssertRecovery(lifecycle, effects);
    }

    [SqlCipherFact]
    public async Task RecoveryRejectsEndQueuedBehindACommit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await using var store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct);
        var registration = await CreateRegistrationAsync(store, ct);
        var effects = new FinalizationEffects(store, registration);
        await using var lifecycle = CreateLifecycle(effects, registration, Deadline);
        await lifecycle.StartAsync(ct);
        Assert.Equal(SessionLifecycleState.Listening, lifecycle.Snapshot.State);
        var write = await PrepareFinalAsync(store, registration, ct);

        using SqliteConnection competingConnection = database.Store.OpenExisting();
        using SqliteTransaction held = competingConnection.BeginTransaction(deferred: false);
        Task<CommitReceipt> preceding = store.CommitTranscriptAsync(write, ct);
        Task ending = lifecycle.EndAsync(ct);
        Task<EndReceipt> admitted;
        try
        {
            admitted = await effects.Enqueued.Task.WaitAsync(Deadline, ct);
            Assert.False(preceding.IsCompleted);
            Assert.False(admitted.IsCompleted);

            await lifecycle.ReportPersistenceFailureAsync(ct).WaitAsync(Deadline, ct);
            AssertRecovery(lifecycle, effects);
        }
        finally
        {
            held.Rollback();
        }

        CommitReceipt committed = await preceding.WaitAsync(Deadline, ct);
        Assert.Equal(TranscriptCommitDisposition.Applied, committed.Disposition);
        Assert.Equal(FinalVersion, committed.CommitVersion);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await admitted.WaitAsync(Deadline, ct));
        await ending.WaitAsync(Deadline, ct);
        await lifecycle.WaitForFinalizationSettlementAsync(ct).WaitAsync(Deadline, ct);
        AssertRecovery(lifecycle, effects);

        SessionId session = registration.Anchor.SessionId;
        Assert.Null(await store.ReadFinalizationAsync(session, ct));
        SessionSnapshot history = Assert.IsType<SessionSnapshot>(await store.ReadExistingSessionAsync(session, ct));
        Assert.Equal(FinalVersion, history.CommitVersion);
        Assert.Equal(write.Event.Header, Assert.Single(history.Entries).Write.Event.Header);
        using SqliteCommand verify = competingConnection.CreateCommand();
        verify.CommandText = """
            SELECT count(*) FROM sessions
            WHERE id = $session AND state = 'starting' AND completeness = 'unknown'
                AND ended_utc IS NULL AND summary_job_id IS NULL;
            """;
        verify.Parameters.AddWithValue("$session", session.Value.ToByteArray(bigEndian: true));
        Assert.Equal(1L, Assert.IsType<long>(verify.ExecuteScalar()));
        verify.CommandText = "SELECT count(*) FROM background_jobs;";
        Assert.Equal(0L, Assert.IsType<long>(verify.ExecuteScalar()));
    }

    private static SessionLifecycleCoordinator CreateLifecycle(FinalizationEffects effects,
        SessionRegistration registration, TimeSpan finalizationTimeout) =>
        new(registration.Anchor.SessionId, new AnchoredClock(registration.Anchor), effects, Deadline, Deadline, finalizationTimeout);

    private static async Task<SessionRegistration> CreateRegistrationAsync(SqliteSessionStore store, CancellationToken ct)
    {
        var provider = new ProviderConfigurationReference("synthetic-generator", "fixture-1");
        var model = new AssistanceModelSettings(new GenerationConfiguration(provider, "synthetic-model", "capability-1"),
            new TokenBudget(100, 20), contextLimit: 120, outputLimit: 20);
        var profileVersion = new ProfileVersionId(Guid.NewGuid());
        await store.SaveVersionAsync(new AssistanceProfileId(Guid.NewGuid()), profileVersion,
            new AssistanceProfileSettings("Synthetic profile", "", "", null, model, model), ct);
        var anchor = new SessionClockAnchor(new SessionId(Guid.NewGuid()),
            new TimelinePosition(new TimelineEpochId(Guid.NewGuid()), new SessionOffset(0)),
            new UtcTimestamp(DateTimeOffset.UnixEpoch));
        return new SessionRegistration(anchor, "stopwatch", 10_000_000, profileVersion, "en",
            new ProviderConfigurationReference("synthetic-speech", "fixture-1"));
    }

    private static async Task<TranscriptWrite> PrepareFinalAsync(SqliteSessionStore store, SessionRegistration registration,
        CancellationToken ct)
    {
        var source = new SourceIdentity(registration.Anchor.SessionId, new SourceId(Guid.NewGuid()), new StreamEpoch(1));
        TimelinePosition start = registration.Anchor.Origin;
        await store.RegisterStreamAsync(new AudioStreamRegistration(source, CaptureSourceKind.Microphone, start), ct);
        var interval = new TimelineInterval(start, new TimelinePosition(start.TimelineEpoch, new SessionOffset(100_000)));
        var header = new TranscriptEventHeader(ContractVersion.Current, source, new EventId(Guid.NewGuid()), new EventSequence(1));
        return new TranscriptWrite(ContractVersion.Current,
            new FinalSegment(header, new SegmentId(Guid.NewGuid()), new SegmentRevision(0), [interval],
                TimingCertainty.Exact, "Synthetic final for the pinned cutoff."));
    }

    private static void AssertRecovery(SessionLifecycleCoordinator lifecycle, FinalizationEffects effects)
    {
        Assert.Equal(SessionLifecycleState.RecoveryRequired, lifecycle.Snapshot.State);
        Assert.Equal(EventErrorCategory.StorageUnavailable, lifecycle.Snapshot.Error);
        Assert.True(effects.Fence.IsFenced);
    }

    private sealed class AnchoredClock(SessionClockAnchor anchor) : ISessionClock
    {
        public SessionClockAnchor Anchor { get; } = anchor;
        public TimelinePosition GetPosition() => new(Anchor.Origin.TimelineEpoch, new SessionOffset(1_000_000));
        public UtcTimestamp GetUtcNow() => new(Anchor.UtcAtOrigin.Value.AddSeconds(1));
    }

    private sealed class FinalizationEffects(SqliteSessionStore store, SessionRegistration registration,
        Task? acknowledgement = null) : ISessionLifecycleEffects
    {
        public SessionFinalizationFence Fence { get; } = new(registration.Anchor.SessionId);
        public EndSessionWrite ExpectedEnd { get; } = new(registration.Anchor.SessionId, FinalVersion,
            registration.ProfileVersionId, 1, complete: false, new UtcTimestamp(registration.Anchor.UtcAtOrigin.Value.AddSeconds(1)));
        public TaskCompletionSource<Task<EndReceipt>> Enqueued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken) =>
            store.RegisterSessionAsync(registration, cancellationToken);

        public Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken) =>
            Task.FromResult<ICaptureLease>(new Lease());

        public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff)
        {
            if (reason == CaptureStopReason.Recovery) Fence.FenceRecovery();
        }

        public Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline,
            CancellationToken cancellationToken) => Task.FromResult(new DrainOutcome(false));

        public async Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken)
        {
            var write = new EndSessionWrite(session, ExpectedEnd.TranscriptVersion, ExpectedEnd.ProfileVersionId,
                ExpectedEnd.TemplateVersion, outcome.Complete, ExpectedEnd.EndedUtc);
            Task<EndReceipt> operation = store.EndAndEnqueueSummaryAsync(write, Fence, cancellationToken);
            Enqueued.TrySetResult(operation);
            await operation;
            if (acknowledgement is not null) await acknowledgement.WaitAsync(cancellationToken);
        }

        public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ClearDerivedContextAsync(SessionId session, ContextEpoch epoch, TimelinePosition boundary, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task HideAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopForRecoveryAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkInterruptedAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;

        private sealed class Lease : ICaptureLease
        {
            public void Activate() { }
            public Task StopAsync(CaptureStopReason reason, CancellationToken cancellationToken) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
