using Sidecue.Application.Abstractions;
using Sidecue.Application.Assistance;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Sessions;

public sealed partial class SessionAnswerIntegrationTests
{
    [Fact]
    public async Task StreamingAndCompletionStayInStepWithLifecycleAndSurvivePauseAndHide()
    {
        await using var fixture = new Fixture(StreamMode.Blocked);
        await fixture.StartAsync();
        using var permit = await fixture.BeginAsync();
        Assert.False(fixture.Controller.CompleteGeneration(permit.Fence));
        Task<AnswerStreamPumpResult> run = fixture.RunAsync(permit, TestContext.Current.CancellationToken);
        await fixture.Provider.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SessionGenerationState.Streaming, fixture.Controller.Snapshot.Generation);
        Assert.Equal(AnswerProjectionState.Streaming, fixture.Controller.AnswerSnapshot.State);
        Assert.Equal("Synthetic answer", fixture.Controller.AnswerSnapshot.Text);
        await fixture.Controller.PauseAsync(TestContext.Current.CancellationToken);
        await fixture.Controller.HideAsync(TestContext.Current.CancellationToken);
        Assert.False(permit.CancellationToken.IsCancellationRequested);
        Assert.Equal(permit.Fence, fixture.Controller.AnswerSnapshot.Fence);
        Assert.Equal(SessionGenerationState.Streaming, fixture.Controller.Snapshot.Generation);

        fixture.Provider.Release.TrySetResult();
        Assert.Equal(AnswerStreamPumpOutcome.Completed, (await run).Outcome);
        Assert.Equal(SessionGenerationState.Completed, fixture.Controller.Snapshot.Generation);
        Assert.Null(fixture.Controller.Snapshot.ActiveRequest);
        Assert.Equal(AnswerProjectionState.Completed, fixture.Controller.AnswerSnapshot.State);
        Assert.Equal("Synthetic answer", fixture.Controller.AnswerSnapshot.Text);
    }

    [Theory]
    [InlineData(StreamMode.Failure, EventErrorCategory.ProviderUnavailable)]
    [InlineData(StreamMode.Protocol, EventErrorCategory.ProtocolConflict)]
    public async Task FailureAndMalformedStreamSetBothStates(StreamMode mode, EventErrorCategory error)
    {
        await using var fixture = new Fixture(mode);
        await fixture.StartAsync();
        using var permit = await fixture.BeginAsync();

        AnswerStreamPumpResult result = await fixture.RunAsync(permit, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(error, result.Error);
        Assert.Equal(SessionGenerationState.Failed, fixture.Controller.Snapshot.Generation);
        Assert.Null(fixture.Controller.Snapshot.ActiveRequest);
        Assert.Equal(AnswerProjectionState.Failed, fixture.Controller.AnswerSnapshot.State);
        Assert.Equal(error, fixture.Controller.AnswerSnapshot.Error);
    }

    [Theory]
    [InlineData(Invalidation.Clear)]
    [InlineData(Invalidation.End)]
    [InlineData(Invalidation.Recovery)]
    [InlineData(Invalidation.Dispose)]
    public async Task LifecycleInvalidatesCompletedAnswer(Invalidation action)
    {
        await using var fixture = new Fixture(StreamMode.Complete);
        await fixture.StartAsync();
        using var permit = await fixture.BeginAsync();
        Assert.Equal(AnswerStreamPumpOutcome.Completed, (await fixture.RunAsync(permit, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(AnswerProjectionState.Completed, fixture.Controller.AnswerSnapshot.State);

        await fixture.InvalidateAsync(action);

        Assert.Equal(AnswerProjectionState.Inactive, fixture.Controller.AnswerSnapshot.State);
        Assert.Null(fixture.Controller.AnswerSnapshot.Fence);
        Assert.Equal("", fixture.Controller.AnswerSnapshot.Text);
    }

    [Theory]
    [InlineData(Invalidation.Clear)]
    [InlineData(Invalidation.End)]
    [InlineData(Invalidation.Recovery)]
    [InlineData(Invalidation.Dispose)]
    public async Task LifecycleFencesLateProviderEvents(Invalidation action)
    {
        await using var fixture = new Fixture(StreamMode.Blocked);
        await fixture.StartAsync();
        using var permit = await fixture.BeginAsync();
        Task<AnswerStreamPumpResult> run = fixture.RunAsync(permit, TestContext.Current.CancellationToken);
        await fixture.Provider.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

        await fixture.InvalidateAsync(action);
        Assert.True(permit.CancellationToken.IsCancellationRequested);
        Assert.NotEqual(AnswerStreamPumpOutcome.Completed, (await run).Outcome);
        fixture.Provider.Release.TrySetResult();
        await fixture.Provider.Disposed.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AnswerProjectionState.Inactive, fixture.Controller.AnswerSnapshot.State);
        Assert.Null(fixture.Controller.AnswerSnapshot.Fence);
        Assert.Equal("", fixture.Controller.AnswerSnapshot.Text);
    }

    [Fact]
    public async Task ReplacementFencesOldAnswerAndKeepsSingleAdmissionDuringDeferredCleanup()
    {
        await using var fixture = new Fixture(StreamMode.Blocked);
        await fixture.StartAsync();
        using var first = await fixture.BeginAsync();
        Task<AnswerStreamPumpResult> oldRun = fixture.RunAsync(first, TestContext.Current.CancellationToken);
        await fixture.Provider.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

        using var replacement = await fixture.BeginAsync();
        Assert.True(first.CancellationToken.IsCancellationRequested);
        Assert.NotEqual(AnswerStreamPumpOutcome.Completed, (await oldRun).Outcome);
        Assert.Equal(AnswerStreamPumpOutcome.Busy, (await fixture.RunAsync(replacement, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(1, fixture.Provider.Calls);
        fixture.Provider.Release.TrySetResult();
        await fixture.Provider.Disposed.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(replacement.Fence, fixture.Controller.AnswerSnapshot.Fence);
        Assert.Equal(AnswerProjectionState.AwaitingStart, fixture.Controller.AnswerSnapshot.State);
        Assert.Equal("", fixture.Controller.AnswerSnapshot.Text);
        Assert.Equal(SessionGenerationState.BuildingContext, fixture.Controller.Snapshot.Generation);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        AnswerStreamPumpResult retry;
        do
        {
            timeout.Token.ThrowIfCancellationRequested();
            retry = await fixture.RunAsync(replacement, timeout.Token);
            if (retry.Outcome == AnswerStreamPumpOutcome.Busy) await Task.Yield();
        }
        while (retry.Outcome == AnswerStreamPumpOutcome.Busy);
        Assert.Equal(AnswerStreamPumpOutcome.Completed, retry.Outcome);
        Assert.Equal(SessionGenerationState.Completed, fixture.Controller.Snapshot.Generation);
        Assert.Equal(AnswerProjectionState.Completed, fixture.Controller.AnswerSnapshot.State);
        Assert.Equal(2, fixture.Provider.Calls);
    }

    [Fact]
    public async Task CallerCancellationIsProjectedAndDoesNotInvokeProviderWhenAlreadyCancelled()
    {
        await using var fixture = new Fixture(StreamMode.Complete);
        await fixture.StartAsync();
        using var permit = await fixture.BeginAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        AnswerStreamPumpResult result = await fixture.RunAsync(permit, cancellation.Token);

        Assert.Equal(AnswerStreamPumpOutcome.Cancelled, result.Outcome);
        Assert.Equal(0, fixture.Provider.Calls);
        Assert.Equal(AnswerProjectionState.Cancelled, fixture.Controller.AnswerSnapshot.State);
        Assert.Equal(SessionGenerationState.Cancelled, fixture.Controller.Snapshot.Generation);
    }

    [Fact]
    public async Task ContextBuildingFailureInvalidatesBoundAnswerBeforeProviderAdmission()
    {
        await using var fixture = new Fixture(StreamMode.Complete);
        await fixture.StartAsync();
        using var permit = await fixture.BeginAsync();

        Assert.False(fixture.Controller.MarkGenerationStreaming(permit.Fence));
        Assert.True(fixture.Controller.FailGeneration(permit.Fence));
        Assert.True(permit.CancellationToken.IsCancellationRequested);
        Assert.Equal(SessionGenerationState.Failed, fixture.Controller.Snapshot.Generation);
        Assert.Equal(AnswerProjectionState.Inactive, fixture.Controller.AnswerSnapshot.State);
        Assert.Equal(AnswerStreamPumpOutcome.Stale, (await fixture.RunAsync(permit, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(0, fixture.Provider.Calls);
    }

    public enum StreamMode { Complete, Blocked, Failure, Protocol }
    public enum Invalidation { Clear, End, Recovery, Dispose }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly FakeClock clock;
        public Fixture(StreamMode mode)
        {
            var id = new SessionId(Guid.NewGuid());
            clock = new FakeClock(id);
            Controller = new SessionLifecycleCoordinator(id, clock, new FakeEffects(), TimeSpan.FromSeconds(2));
            Provider = new SyntheticProvider(mode);
            Controller.ConfigureAnswerProvider(Provider, TimeSpan.FromMilliseconds(20));
        }

        public SessionLifecycleCoordinator Controller { get; }
        public SyntheticProvider Provider { get; }
        public Task StartAsync() => Controller.StartAsync();
        public Task<GenerationPermit> BeginAsync() => Controller.BeginGenerationAsync(new RequestId(Guid.NewGuid()));
        public Task<AnswerStreamPumpResult> RunAsync(GenerationPermit permit, CancellationToken cancellationToken = default)
        {
            var request = new AssistRequest(ContractVersion.Current, permit.Fence, AssistAction.Summarize,
                new ProfileVersionId(Guid.NewGuid()), new TranscriptCommitVersion(0), clock.Anchor.Origin,
                AssistOutputProfile.Concise, new TokenBudget(100, 10), "en");
            var generation = new GenerationConfiguration(new ProviderConfigurationReference("synthetic", "fixture"),
                "fixture-model", "fixture-capability");
            return Controller.RunAnswerAsync(permit, new ContextSnapshot(request, generation, []), cancellationToken);
        }

        public async Task InvalidateAsync(Invalidation action)
        {
            switch (action)
            {
                case Invalidation.Clear: await Controller.ClearContextAsync(); break;
                case Invalidation.End: await Controller.EndAsync(); break;
                case Invalidation.Recovery: await Controller.ReportPersistenceFailureAsync(); break;
                case Invalidation.Dispose: await Controller.DisposeAsync(); break;
                default: throw new ArgumentOutOfRangeException(nameof(action));
            }
        }

        public ValueTask DisposeAsync() => Controller.DisposeAsync();
    }

    private sealed class SyntheticProvider(StreamMode mode) : IAssistanceProvider
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAsyncEnumerable<AnswerEvent> GenerateAsync(ContextSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return new Stream(this, snapshot, mode);
        }

        private sealed class Stream(SyntheticProvider owner, ContextSnapshot snapshot, StreamMode mode)
            : IAsyncEnumerable<AnswerEvent>, IAsyncEnumerator<AnswerEvent>
        {
            private int index;
            public AnswerEvent Current { get; private set; } = null!;
            public IAsyncEnumerator<AnswerEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
            public async ValueTask<bool> MoveNextAsync()
            {
                var header = new AnswerEventHeader(ContractVersion.Current, snapshot.Fence, new AnswerSequence(index));
                switch (index++)
                {
                    case 0: Current = new AnswerStarted(header); return true;
                    case 1:
                        if (mode == StreamMode.Failure) throw new InvalidOperationException("Synthetic provider failure.");
                        if (mode == StreamMode.Protocol)
                            header = new AnswerEventHeader(ContractVersion.Current, snapshot.Fence, new AnswerSequence(2));
                        Current = new AnswerTextDelta(header, "Synthetic answer");
                        return true;
                    case 2:
                        if (mode == StreamMode.Blocked)
                        {
                            owner.Waiting.TrySetResult();
                            await owner.Release.Task.ConfigureAwait(false); // Deliberately ignores cancellation.
                        }
                        Current = new AnswerCompleted(header, "Synthetic answer", [], "synthetic", "fixture-model");
                        return true;
                    default: return false;
                }
            }
            public ValueTask DisposeAsync() { owner.Disposed.TrySetResult(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class FakeClock(SessionId session) : ISessionClock
    {
        public SessionClockAnchor Anchor { get; } = new(session,
            new TimelinePosition(new TimelineEpochId(Guid.NewGuid()), new SessionOffset(0)),
            new UtcTimestamp(DateTimeOffset.UnixEpoch));
        public TimelinePosition GetPosition() => Anchor.Origin;
        public UtcTimestamp GetUtcNow() => Anchor.UtcAtOrigin;
    }

    private sealed class FakeEffects : ISessionLifecycleEffects
    {
        public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken) => Task.FromResult<ICaptureLease>(new Lease());
        public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff) { }
        public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline, CancellationToken cancellationToken) => Task.FromResult(new DrainOutcome(true));
        public Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken) => Task.CompletedTask;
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
