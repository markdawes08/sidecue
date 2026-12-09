using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Transcripts;

public sealed class SessionRegistrationLifecycleTests
{
    private const string AppVersion = "0.1.0";
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(10);

    [SqlCipherFact]
    public async Task FailedSessionRegistrationLeavesCaptureUnopened()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await using var store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct);
        var registration = CreateRegistration();
        var effects = new RegistrationEffects(store, registration);
        await using var lifecycle = new SessionLifecycleCoordinator(registration.Anchor.SessionId,
            new AnchoredClock(registration.Anchor), effects, TestDeadline);

        await lifecycle.StartAsync(ct);
        await lifecycle.WaitForStartSettlementAsync(ct).WaitAsync(TestDeadline, ct);

        AssertStorageRecoveryWithoutCapture(lifecycle, effects);
        Assert.Null(await store.ReadSessionRegistrationAsync(registration.Anchor.SessionId, ct));
        Assert.Null(await store.ReadExistingSessionAsync(registration.Anchor.SessionId, ct));
    }

    [SqlCipherFact]
    public async Task TimedOutStartCanBeReconciledAfterItsAcknowledgementSettles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await using var store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct);
        var registration = CreateRegistration();
        var provider = new ProviderConfigurationReference("synthetic-generator", "fixture-1");
        var settings = new AssistanceModelSettings(new GenerationConfiguration(provider, "synthetic-model", "capability-1"),
            new TokenBudget(100, 20), contextLimit: 120, outputLimit: 20);
        await store.SaveVersionAsync(new AssistanceProfileId(Guid.NewGuid()), registration.ProfileVersionId,
            new AssistanceProfileSettings("Synthetic profile", "", "", null, settings, settings), ct);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new RegistrationEffects(store, registration, acknowledged.Task);
        await using var lifecycle = new SessionLifecycleCoordinator(registration.Anchor.SessionId,
            new AnchoredClock(registration.Anchor), effects, TestDeadline, startTimeout: TimeSpan.FromMilliseconds(300));

        // Let the transaction commit while the lifecycle is still waiting for acknowledgement.
        Task starting = lifecycle.StartAsync(ct);
        try
        {
            await effects.Committed.Task.WaitAsync(TestDeadline, ct);
            await starting.WaitAsync(TestDeadline, ct);
            AssertStorageRecoveryWithoutCapture(lifecycle, effects);
            Assert.False(lifecycle.WaitForStartSettlementAsync(ct).IsCompleted);
        }
        finally
        {
            acknowledged.TrySetResult();
            await starting.WaitAsync(TestDeadline, ct);
            await lifecycle.WaitForStartSettlementAsync(ct).WaitAsync(TestDeadline, ct);
        }

        Assert.Equal(registration, await store.ReadSessionRegistrationAsync(registration.Anchor.SessionId, ct));
        AssertStorageRecoveryWithoutCapture(lifecycle, effects);
    }

    private static SessionRegistration CreateRegistration()
    {
        var anchor = new SessionClockAnchor(new SessionId(Guid.NewGuid()),
            new TimelinePosition(new TimelineEpochId(Guid.NewGuid()), new SessionOffset(0)),
            new UtcTimestamp(DateTimeOffset.UnixEpoch));
        return new SessionRegistration(anchor, "stopwatch", 10_000_000, new ProfileVersionId(Guid.NewGuid()),
            "en", new ProviderConfigurationReference("synthetic-speech", "fixture-1"));
    }

    private static void AssertStorageRecoveryWithoutCapture(SessionLifecycleCoordinator lifecycle, RegistrationEffects effects)
    {
        Assert.Equal(SessionLifecycleState.RecoveryRequired, lifecycle.Snapshot.State);
        Assert.Equal(EventErrorCategory.StorageUnavailable, lifecycle.Snapshot.Error);
        Assert.Equal(0, effects.OpenCalls);
    }

    private sealed class AnchoredClock(SessionClockAnchor anchor) : ISessionClock
    {
        public SessionClockAnchor Anchor { get; } = anchor;
        public TimelinePosition GetPosition() => Anchor.Origin;
        public UtcTimestamp GetUtcNow() => Anchor.UtcAtOrigin;
    }

    private sealed class RegistrationEffects(ISessionRegistrationStore store, SessionRegistration registration,
        Task? acknowledgement = null) : ISessionLifecycleEffects
    {
        private int openCalls;
        public int OpenCalls => Volatile.Read(ref openCalls);
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task PersistStartAsync(SessionId session, CancellationToken cancellationToken)
        {
            Assert.Equal(registration.Anchor.SessionId, session);
            await store.RegisterSessionAsync(registration, cancellationToken);
            Committed.TrySetResult();
            if (acknowledgement is not null) await acknowledgement.WaitAsync(cancellationToken);
        }

        public Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref openCalls);
            throw new InvalidOperationException("Capture opened without a confirmed start.");
        }

        public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff) { }
        public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No capture run was started.");
        public Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No session was started.");
        public Task ClearDerivedContextAsync(SessionId session, ContextEpoch epoch, TimelinePosition boundary, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task HideAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopForRecoveryAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkInterruptedAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
