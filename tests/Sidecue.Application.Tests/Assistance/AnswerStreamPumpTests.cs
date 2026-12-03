using Sidecue.Application.Abstractions;
using Sidecue.Application.Assistance;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Assistance;

public sealed class AnswerStreamPumpTests
{
    private const string PrivateCanary = "synthetic-private-provider-message";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteStreamProjectsTextAndDisposesBeforeSuccess(bool useDeltas)
    {
        var snapshot = Snapshot(1);
        var events = useDeltas
            ? new AnswerEvent[] { Started(snapshot, 0), Delta(snapshot, 1, "Synthetic "), Delta(snapshot, 2, "answer"), Completed(snapshot, 3, "Synthetic answer") }
            : [Started(snapshot, 0), Completed(snapshot, 1, "Synthetic answer")];
        var stream = ScriptedStream.FromEvents(events);
        var provider = new SyntheticProvider(_ => stream);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(provider, projection);

        var result = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Completed, result.Outcome);
        Assert.Equal(AnswerProjectionState.Completed, projection.Snapshot.State);
        Assert.Equal("Synthetic answer", projection.Snapshot.Text);
        Assert.Equal(1, stream.DisposeCalls);
        Assert.False(stream.ConcurrentDisposal);
        Assert.DoesNotContain("Synthetic answer", result.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingTerminalFailsExplicitlyEvenBeforeStart(bool started)
    {
        var snapshot = Snapshot(1);
        var stream = ScriptedStream.FromEvents(started ? [Started(snapshot, 0), Delta(snapshot, 1, "Synthetic")] : []);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);

        var result = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
        Assert.Equal(EventErrorCategory.ProtocolConflict, projection.Snapshot.Error);
        Assert.Equal(1, stream.DisposeCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderFailureBeforeOrAfterStartIsSanitized(bool started)
    {
        var snapshot = Snapshot(1);
        var stream = new ScriptedStream(index => index == 0 && started
            ? Task.FromResult<AnswerEvent?>(Started(snapshot, 0))
            : Task.FromException<AnswerEvent?>(new InvalidOperationException(PrivateCanary)));
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);

        var result = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProviderUnavailable, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
        Assert.DoesNotContain(PrivateCanary, result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateCanary, projection.Snapshot.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, stream.DisposeCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MalformedOrForeignEventFailsCurrentRequest(bool foreign)
    {
        var snapshot = Snapshot(1);
        var other = Snapshot(2);
        AnswerEvent bad = foreign ? Delta(other, 1, "Foreign") : Delta(snapshot, 2, "Gap");
        var stream = ScriptedStream.FromEvents([Started(snapshot, 0), bad, Completed(snapshot, 2, "")]);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);

        var result = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
        Assert.Equal(EventErrorCategory.ProtocolConflict, projection.Snapshot.Error);
        Assert.Equal(1, stream.DisposeCalls);
    }

    [Fact]
    public async Task ProviderTerminalAtSequenceZeroWithoutStartedIsNormalized()
    {
        var snapshot = Snapshot(1);
        var stream = ScriptedStream.FromEvents([Completed(snapshot, 0, "Synthetic answer")]);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);

        var result = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Completed, result.Outcome);
        Assert.Equal(AnswerProjectionState.Completed, projection.Snapshot.State);
        Assert.Equal("Synthetic answer", projection.Snapshot.Text);
        Assert.Equal(1, stream.DisposeCalls);
    }

    [Fact]
    public async Task ProviderTerminalWithSkippedSequenceWithoutStartedFailsAsProtocolConflict()
    {
        var snapshot = Snapshot(1);
        var stream = ScriptedStream.FromEvents([Completed(snapshot, 1, "Synthetic answer")]);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);

        var result = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
        Assert.Equal(EventErrorCategory.ProtocolConflict, projection.Snapshot.Error);
        Assert.Equal(1, stream.DisposeCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviouslyCompletedProjectionNeverMakesAnotherRunSuccessful(bool preCancelled)
    {
        var snapshot = Snapshot(1);
        var projection = Active(snapshot);
        projection.Apply(Started(snapshot, 0));
        projection.Apply(Completed(snapshot, 1, "Prior synthetic answer"));
        var provider = new SyntheticProvider(_ => ScriptedStream.FromEvents([]));
        var pump = new AnswerStreamPump(provider, projection);
        using var cancellation = new CancellationTokenSource();
        if (preCancelled) cancellation.Cancel();

        var result = await pump.RunAsync(snapshot, cancellation.Token);

        Assert.Equal(AnswerStreamPumpOutcome.Stale, result.Outcome);
        Assert.Equal(AnswerProjectionState.Completed, projection.Snapshot.State);
        Assert.Equal("Prior synthetic answer", projection.Snapshot.Text);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task CancelBeforeRunDoesNotInvokeProviderAndProjectsCancellation()
    {
        var snapshot = Snapshot(1);
        var provider = new SyntheticProvider(_ => ScriptedStream.FromEvents([]));
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(provider, projection);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await pump.RunAsync(snapshot, cancellation.Token);

        Assert.Equal(AnswerStreamPumpOutcome.Cancelled, result.Outcome);
        Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task FailedDisposalPreventsFalseCompletion()
    {
        var snapshot = Snapshot(1);
        var stream = ScriptedStream.FromEvents([Started(snapshot, 0), Completed(snapshot, 1, "Synthetic answer")],
            () => Task.FromException(new InvalidOperationException(PrivateCanary)));
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);

        var result = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProviderUnavailable, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
        Assert.DoesNotContain(PrivateCanary, result.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, stream.DisposeCalls);
    }

    [Fact]
    public async Task SuccessIsNotProjectedUntilDisposalActuallyCompletes()
    {
        var snapshot = Snapshot(1);
        var disposalStarted = Signal();
        var releaseDisposal = Signal();
        var stream = ScriptedStream.FromEvents([Started(snapshot, 0), Completed(snapshot, 1, "Synthetic answer")],
            () => WaitForDisposal(disposalStarted, releaseDisposal.Task));
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);
        Task<AnswerStreamPumpResult> run = pump.RunAsync(snapshot, TestContext.Current.CancellationToken);
        try
        {
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
            Assert.Equal(AnswerProjectionState.Streaming, projection.Snapshot.State);
        }
        finally { releaseDisposal.TrySetResult(); }

        Assert.Equal(AnswerStreamPumpOutcome.Completed,
            (await run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(AnswerProjectionState.Completed, projection.Snapshot.State);
    }

    [Fact]
    public async Task DisposalDeadlineFailsAndAdmissionStaysBoundUntilCleanupCompletes()
    {
        var snapshot = Snapshot(1);
        var disposalStarted = Signal();
        var releaseDisposal = Signal();
        var stream = ScriptedStream.FromEvents([Started(snapshot, 0), Completed(snapshot, 1, "Synthetic answer")],
            () => WaitForDisposal(disposalStarted, releaseDisposal.Task));
        var provider = new SyntheticProvider(_ => stream);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(provider, projection, TimeSpan.FromMilliseconds(100));
        try
        {
            Task<AnswerStreamPumpResult> run = pump.RunAsync(snapshot, TestContext.Current.CancellationToken);
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var result = await run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
            Assert.Equal(EventErrorCategory.ProviderTimeout, result.Error);
            Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
            Assert.Equal(AnswerStreamPumpOutcome.Busy,
                (await pump.RunAsync(snapshot, TestContext.Current.CancellationToken)).Outcome);
            Assert.Equal(1, provider.Calls);
        }
        finally { releaseDisposal.TrySetResult(); }
        await stream.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(stream.ConcurrentDisposal);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedCompletionWithBlockedDisposalNeverReportsSuccess(bool stricterProjection)
    {
        var snapshot = Snapshot(1);
        var disposalStarted = Signal();
        var releaseDisposal = Signal();
        var oversized = new string('x', stricterProjection ? 5 : 1_048_577);
        var stream = ScriptedStream.FromEvents([Started(snapshot, 0), Completed(snapshot, 1, oversized)],
            () => WaitForDisposal(disposalStarted, releaseDisposal.Task));
        var provider = new SyntheticProvider(_ => stream);
        var projection = new AnswerEventProjection(maxTextCharacters: stricterProjection ? 4 : 1_048_576);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(1, snapshot.Fence).Outcome);
        var pump = new AnswerStreamPump(provider, projection, TimeSpan.FromMilliseconds(100));
        try
        {
            Task<AnswerStreamPumpResult> run = pump.RunAsync(snapshot, TestContext.Current.CancellationToken);
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var result = await run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
            Assert.Contains(result.Error, new EventErrorCategory?[]
                { EventErrorCategory.ProtocolConflict, EventErrorCategory.ProviderTimeout });
            Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
            Assert.Equal("", projection.Snapshot.Text);
            Assert.Equal(AnswerStreamPumpOutcome.Busy,
                (await pump.RunAsync(snapshot, TestContext.Current.CancellationToken)).Outcome);
        }
        finally { releaseDisposal.TrySetResult(); }
        await stream.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(1, stream.DisposeCalls);
        Assert.False(stream.ConcurrentDisposal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SynchronousProviderEntryAndMoveNextCannotBlockCaller(bool blockEntry)
    {
        var snapshot = Snapshot(1);
        var blocked = Signal();
        using var release = new ManualResetEventSlim();
        var returned = new TaskCompletionSource<Task<AnswerStreamPumpResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new ScriptedStream(index =>
        {
            if (!blockEntry && index == 0) { blocked.TrySetResult(); release.Wait(); }
            return Task.FromResult<AnswerEvent?>(index switch
            {
                0 => Started(snapshot, 0),
                1 => Completed(snapshot, 1, "Synthetic answer"),
                _ => null
            });
        });
        var provider = new SyntheticProvider(_ =>
        {
            if (blockEntry) { blocked.TrySetResult(); release.Wait(CancellationToken.None); }
            return stream;
        });
        var pump = new AnswerStreamPump(provider, Active(snapshot));
        Task caller = Task.Run(() => returned.TrySetResult(pump.RunAsync(snapshot, TestContext.Current.CancellationToken)),
            TestContext.Current.CancellationToken);
        Task<AnswerStreamPumpResult>? run = null;
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            run = await returned.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
        }
        finally { release.Set(); }

        await caller.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.NotNull(run);
        Assert.Equal(AnswerStreamPumpOutcome.Completed,
            (await run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).Outcome);
    }

    [Fact]
    public async Task BlockingProviderCancellationCallbackDoesNotBlockCancellationOrRunReturn()
    {
        var snapshot = Snapshot(1);
        var readStarted = Signal();
        var callbackStarted = Signal();
        var callbackFinished = Signal();
        using var releaseCallback = new ManualResetEventSlim();
        var resumeRead = new TaskCompletionSource<AnswerEvent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new ScriptedStream(index => index == 0
            ? Task.FromResult<AnswerEvent?>(Started(snapshot, 0))
            : WaitForLateEvent(readStarted, resumeRead.Task));
        var provider = new SyntheticProvider(token =>
        {
            token.Register(() =>
            {
                callbackStarted.TrySetResult();
                try { releaseCallback.Wait(); }
                finally { callbackFinished.TrySetResult(); }
            });
            return stream;
        });
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(provider, projection);
        using var cancellation = new CancellationTokenSource();
        Task<AnswerStreamPumpResult> run = pump.RunAsync(snapshot, cancellation.Token);
        try
        {
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Task cancelCall = Task.Run(cancellation.Cancel, TestContext.Current.CancellationToken);
            await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await cancelCall.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerStreamPumpOutcome.Cancelled,
                (await run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).Outcome);
            Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
        }
        finally
        {
            releaseCallback.Set();
            resumeRead.TrySetResult(null);
        }
        await callbackFinished.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await stream.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(stream.ConcurrentDisposal);
    }

    [Fact]
    public async Task IgnoredCancellationRetainsAdmissionUntilReadFinishesAndNeverDisposesConcurrently()
    {
        var snapshot = Snapshot(1);
        var waiting = Signal();
        var resume = new TaskCompletionSource<AnswerEvent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new ScriptedStream(index => index == 0
            ? Task.FromResult<AnswerEvent?>(Started(snapshot, 0))
            : WaitForLateEvent(waiting, resume.Task));
        var replacement = Snapshot(2);
        var replacementStream = ScriptedStream.FromEvents([Started(replacement, 0), Completed(replacement, 1, "Replacement")]);
        int opened = 0;
        var provider = new SyntheticProvider(_ => Interlocked.Increment(ref opened) == 1 ? stream : replacementStream);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(provider, projection);
        using var cancellation = new CancellationTokenSource();
        Task<AnswerStreamPumpResult> first = pump.RunAsync(snapshot, cancellation.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        cancellation.Cancel();
        var result = await first.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(AnswerStreamPumpOutcome.Cancelled, result.Outcome);
        Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
        Assert.Equal(0, stream.DisposeCalls);
        var busy = await pump.RunAsync(snapshot, TestContext.Current.CancellationToken);
        Assert.Equal(AnswerStreamPumpOutcome.Busy, busy.Outcome);
        Assert.Equal(1, provider.Calls);

        resume.SetResult(Delta(snapshot, 1, "Late synthetic text"));
        await stream.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(stream.ConcurrentDisposal);
        Assert.Equal(1, stream.DisposeCalls);
        Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
        Assert.Equal("", projection.Snapshot.Text);

        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(2, replacement.Fence).Outcome);
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        AnswerStreamPumpResult? resumed = null;
        while (deadline.Elapsed < TimeSpan.FromSeconds(2))
        {
            resumed = await pump.RunAsync(replacement, TestContext.Current.CancellationToken);
            if (resumed.Outcome != AnswerStreamPumpOutcome.Busy) break;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.NotNull(resumed);
        Assert.Equal(AnswerStreamPumpOutcome.Completed, resumed.Outcome);
        Assert.Equal("Replacement", projection.Snapshot.Text);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task CancellationWhileDisposalIsBlockedReturnsPromptlyAndHoldsAdmission()
    {
        var snapshot = Snapshot(1);
        var disposeStarted = Signal();
        var releaseDispose = Signal();
        var stream = ScriptedStream.FromEvents([Started(snapshot, 0), Completed(snapshot, 1, "Synthetic answer")],
            () => WaitForDisposal(disposeStarted, releaseDispose.Task));
        var provider = new SyntheticProvider(_ => stream);
        var projection = Active(snapshot);
        var pump = new AnswerStreamPump(provider, projection);
        using var cancellation = new CancellationTokenSource();
        Task<AnswerStreamPumpResult> first = pump.RunAsync(snapshot, cancellation.Token);
        await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.NotEqual(AnswerProjectionState.Completed, projection.Snapshot.State);

        cancellation.Cancel();
        var result = await first.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(AnswerStreamPumpOutcome.Cancelled, result.Outcome);
        Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
        Assert.Equal(AnswerStreamPumpOutcome.Busy,
            (await pump.RunAsync(snapshot, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(1, provider.Calls);
        releaseDispose.SetResult();
        await stream.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(stream.ConcurrentDisposal);
        Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
    }

    [Fact]
    public async Task SupersededRequestCannotApplyItsLateEventToReplacement()
    {
        var old = Snapshot(1);
        var replacement = Snapshot(2);
        var waiting = Signal();
        var resume = new TaskCompletionSource<AnswerEvent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new ScriptedStream(index => index == 0
            ? Task.FromResult<AnswerEvent?>(Started(old, 0))
            : WaitForLateEvent(waiting, resume.Task));
        var projection = Active(old);
        var pump = new AnswerStreamPump(new SyntheticProvider(_ => stream), projection);
        Task<AnswerStreamPumpResult> first = pump.RunAsync(old, TestContext.Current.CancellationToken);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(2, replacement.Fence).Outcome);
        resume.SetResult(Delta(old, 1, "Late synthetic text"));
        var result = await first.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Stale, result.Outcome);
        Assert.Equal(replacement.Fence, projection.Snapshot.Fence);
        Assert.Equal(AnswerProjectionState.AwaitingStart, projection.Snapshot.State);
        Assert.Equal("", projection.Snapshot.Text);
        Assert.Equal(1, stream.DisposeCalls);
    }

    private static AnswerEventProjection Active(ContextSnapshot snapshot)
    {
        var projection = new AnswerEventProjection();
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(1, snapshot.Fence).Outcome);
        return projection;
    }

    private static ContextSnapshot Snapshot(int value)
    {
        var fence = new AnswerFence(new SessionId(Id(value)), new ContextEpoch(value), new RequestId(Id(100 + value)));
        var request = new AssistRequest(ContractVersion.Current, fence, AssistAction.Summarize,
            new ProfileVersionId(Id(300)), new TranscriptCommitVersion(0),
            new TimelinePosition(new TimelineEpochId(Id(400)), new SessionOffset(0)),
            AssistOutputProfile.Concise, new TokenBudget(100, 10), "en");
        var generation = new GenerationConfiguration(new ProviderConfigurationReference("synthetic", "fixture"),
            "fixture-model", "fixture-capability");
        return new ContextSnapshot(request, generation, []);
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static AnswerEventHeader Header(ContextSnapshot snapshot, long sequence) =>
        new(ContractVersion.Current, snapshot.Fence, new AnswerSequence(sequence));
    private static AnswerStarted Started(ContextSnapshot snapshot, long sequence) => new(Header(snapshot, sequence));
    private static AnswerTextDelta Delta(ContextSnapshot snapshot, long sequence, string text) => new(Header(snapshot, sequence), text);
    private static AnswerCompleted Completed(ContextSnapshot snapshot, long sequence, string text) =>
        new(Header(snapshot, sequence), text, [], "synthetic", "fixture-model");
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<AnswerEvent?> WaitForLateEvent(TaskCompletionSource waiting, Task<AnswerEvent?> resume)
    {
        waiting.TrySetResult();
        return await resume.ConfigureAwait(false);
    }

    private static async Task WaitForDisposal(TaskCompletionSource waiting, Task resume)
    {
        waiting.TrySetResult();
        await resume.ConfigureAwait(false);
    }

    private sealed class SyntheticProvider(Func<CancellationToken, IAsyncEnumerable<AnswerEvent>> factory) : IAssistanceProvider
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public IAsyncEnumerable<AnswerEvent> GenerateAsync(ContextSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return factory(cancellationToken);
        }
    }

    private sealed class ScriptedStream(Func<int, Task<AnswerEvent?>> next, Func<Task>? dispose = null)
        : IAsyncEnumerable<AnswerEvent>, IAsyncEnumerator<AnswerEvent>
    {
        private int position;
        private int moving;
        private int disposeCalls;
        private int concurrentDisposal;
        public TaskCompletionSource Disposed { get; } = Signal();
        public int DisposeCalls => Volatile.Read(ref disposeCalls);
        public bool ConcurrentDisposal => Volatile.Read(ref concurrentDisposal) != 0;
        public AnswerEvent Current { get; private set; } = null!;

        public static ScriptedStream FromEvents(AnswerEvent[] events, Func<Task>? dispose = null) =>
            new(index => Task.FromResult(index < events.Length ? events[index] : null), dispose);

        public IAsyncEnumerator<AnswerEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public async ValueTask<bool> MoveNextAsync()
        {
            Interlocked.Exchange(ref moving, 1);
            try
            {
                var item = await next(position++).ConfigureAwait(false);
                if (item is null) return false;
                Current = item;
                return true;
            }
            finally { Interlocked.Exchange(ref moving, 0); }
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposeCalls);
            if (Volatile.Read(ref moving) != 0) Interlocked.Exchange(ref concurrentDisposal, 1);
            try { if (dispose is not null) await dispose().ConfigureAwait(false); }
            finally { Disposed.TrySetResult(); }
        }
    }
}
