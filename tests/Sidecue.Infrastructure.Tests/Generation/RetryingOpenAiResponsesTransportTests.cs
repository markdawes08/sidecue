using System.Runtime.CompilerServices;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed partial class RetryingOpenAiResponsesTransportTests
{
    private static readonly OpenAiRequestPayload Payload = new("{}"u8.ToArray(), "{}"u8.ToArray());
    private static readonly OpenAiRetryPolicy ImmediatePolicy = new(3, TimeSpan.FromSeconds(5), TimeSpan.Zero, TimeSpan.FromSeconds(1));

    [Fact]
    public async Task RateLimitRetriesAreBoundedAndPreserveLastCategory()
    {
        var inner = new ScriptedTransport { Count = _ => throw new OpenAiTransportException(EventErrorCategory.ProviderRateLimit) };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        var error = await Assert.ThrowsAsync<OpenAiTransportException>(() => wrapper.CountInputTokensAsync(Payload, CancellationToken.None));
        Assert.Equal(EventErrorCategory.ProviderRateLimit, error.Category);
        Assert.Equal(3, inner.CountCalls);
    }

    [Theory]
    [InlineData(EventErrorCategory.ProviderAuthentication, true)]
    [InlineData(EventErrorCategory.ProviderRateLimit, false)]
    public async Task PermanentFailuresNeverRetry(EventErrorCategory category, bool retryable)
    {
        var inner = new ScriptedTransport { Count = _ => throw new OpenAiTransportException(category, retryable) };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        var error = await Assert.ThrowsAsync<OpenAiTransportException>(() => wrapper.CountInputTokensAsync(Payload, CancellationToken.None));
        Assert.Equal(category, error.Category);
        Assert.Equal(1, inner.CountCalls);
    }

    [Fact]
    public async Task RetryAfterBeyondPolicyLimitStopsInsteadOfRetryingEarly()
    {
        var inner = new ScriptedTransport { Count = _ => throw new OpenAiTransportException(EventErrorCategory.ProviderRateLimit, true, TimeSpan.FromSeconds(2)) };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        await Assert.ThrowsAsync<OpenAiTransportException>(() => wrapper.CountInputTokensAsync(Payload, CancellationToken.None));
        Assert.Equal(1, inner.CountCalls);
    }

    [Fact]
    public async Task RetryWaitsForServerDelayUsingInjectedClock()
    {
        var retryDelay = TimeSpan.FromSeconds(4);
        var retryScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ManualTimeProvider(due =>
        {
            if (due == retryDelay) retryScheduled.TrySetResult();
        });
        var inner = new ScriptedTransport
        {
            Count = call => call == 1
                ? throw new OpenAiTransportException(EventErrorCategory.ProviderRateLimit, true, retryDelay)
                : Task.FromResult(9)
        };
        var policy = new OpenAiRetryPolicy(2, TimeSpan.FromSeconds(10), TimeSpan.Zero, TimeSpan.FromSeconds(5));
        var wrapper = new RetryingOpenAiResponsesTransport(inner, policy, time);
        Task<int> request = wrapper.CountInputTokensAsync(Payload, CancellationToken.None);
        await retryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(1, inner.CountCalls);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.False(request.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(9, await request.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.Equal(2, inner.CountCalls);
    }

    [Fact]
    public async Task CancellationDuringRetryDelayDoesNotResend()
    {
        var retryDelay = TimeSpan.FromSeconds(4);
        var retryScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ManualTimeProvider(due =>
        {
            if (due == retryDelay) retryScheduled.TrySetResult();
        });
        var inner = new ScriptedTransport { Count = _ => throw new OpenAiTransportException(
            EventErrorCategory.ProviderRateLimit, true, retryDelay) };
        var policy = new OpenAiRetryPolicy(3, TimeSpan.FromSeconds(10), TimeSpan.Zero, TimeSpan.FromSeconds(5));
        var wrapper = new RetryingOpenAiResponsesTransport(inner, policy, time);
        using var cancellation = new CancellationTokenSource();
        Task<int> request = wrapper.CountInputTokensAsync(Payload, cancellation.Token);
        await retryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, inner.CountCalls);
    }

    [Fact]
    public async Task StreamRetriesOnlyBeforeAnyFrameAndDisposesAttempts()
    {
        var inner = new ScriptedTransport { Stream = BeforeFirstFrameThenSuccess };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        var frames = await CollectAsync(wrapper.StreamAsync(Payload, CancellationToken.None));
        Assert.Equal(["synthetic-frame"], frames);
        Assert.Equal(2, inner.StreamCalls);
        Assert.Equal(2, inner.Disposals);

        var partial = new ScriptedTransport { Stream = AfterFirstFrameFailure };
        var second = new RetryingOpenAiResponsesTransport(partial, ImmediatePolicy);
        var seen = new List<string>();
        var error = await Assert.ThrowsAsync<OpenAiTransportException>(async () =>
        {
            await foreach (string frame in second.StreamAsync(Payload, CancellationToken.None)) seen.Add(frame);
        });
        Assert.Equal(EventErrorCategory.ProviderUnavailable, error.Category);
        Assert.Equal(["synthetic-frame"], seen);
        Assert.Equal(1, partial.StreamCalls);
        Assert.Equal(1, partial.Disposals);
    }

    [Fact]
    public async Task CancellationBeforeAdmissionDoesNotCallInnerTransport()
    {
        var inner = new ScriptedTransport();
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wrapper.CountInputTokensAsync(Payload, cancelled.Token));
        Assert.Equal(0, inner.CountCalls);
    }

    [Fact]
    public async Task TimeoutDoesNotRetryStillRunningCountAndHoldsAdmissionUntilItSettles()
    {
        var time = new ManualTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedTransport
        {
            Count = _ =>
            {
                started.TrySetResult();
                return pending.Task;
            }
        };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy, time);
        Task<int> first = wrapper.CountInputTokensAsync(Payload, CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromSeconds(5));
            var failure = await Assert.ThrowsAsync<OpenAiTransportException>(() => first.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            Assert.Equal(EventErrorCategory.ProviderTimeout, failure.Category);
            Assert.Equal(1, inner.CountCalls);
            using var cancellation = new CancellationTokenSource();
            Task<int> second = wrapper.CountInputTokensAsync(Payload, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Assert.Equal(1, inner.CountCalls);
        }
        finally
        {
            pending.TrySetResult(7);
        }
    }

    [Fact]
    public async Task StreamDeadlineIncludesTimeBetweenFrames()
    {
        var time = new ManualTimeProvider();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedTransport { Stream = (_, _, ct) => Trickle(waiting, signal, ct) };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy, time);
        await using var enumerator = wrapper.StreamAsync(Payload, CancellationToken.None).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("synthetic-frame", enumerator.Current);
        Task<bool> next = enumerator.MoveNextAsync().AsTask();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<OpenAiTransportException>(() => next.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.Equal(EventErrorCategory.ProviderTimeout, error.Category);
        Assert.Equal(1, inner.StreamCalls);
        signal.TrySetResult();
    }

    [Fact]
    public async Task MidStreamCancellationStopsPromptlyAndDisposesAfterCooperativeRead()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedTransport { Stream = (_, _, ct) => BlockingStream(waiting, disposed, true, null, ct) };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = wrapper.StreamAsync(Payload, cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await enumerator.MoveNextAsync());
        Task<bool> next = enumerator.MoveNextAsync().AsTask();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(1, inner.StreamCalls);
    }

    [Fact]
    public async Task NonCooperativeReadIsNeverRetriedOrDisposedConcurrently()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedTransport { Stream = (_, _, ct) => BlockingStream(waiting, disposed, false, signal, ct) };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = wrapper.StreamAsync(Payload, cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await enumerator.MoveNextAsync());
        Task<bool> next = enumerator.MoveNextAsync().AsTask();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.False(disposed.Task.IsCompleted);
        Assert.Equal(1, inner.StreamCalls);
        signal.SetResult();
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfiguredAdapterRejectsCompletionWhenStreamDisposalFails()
    {
        var generation = new GenerationConfiguration(new ProviderConfigurationReference("openai", "fixture"), "fixture-model", "fixture-capability");
        var budget = new TokenBudget(100, 10);
        var model = new AssistanceModelSettings(generation, budget, 110, 10);
        var profileId = new ProfileVersionId(Guid.NewGuid());
        var profile = new AssistanceProfileVersion(new AssistanceProfileId(Guid.NewGuid()), profileId, 1,
            new AssistanceProfileSettings("Synthetic instructions", "", "", null, model, model), DateTimeOffset.UnixEpoch);
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(new SessionId(Guid.NewGuid()), new ContextEpoch(0), new RequestId(Guid.NewGuid())),
            AssistAction.Summarize, profileId, new TranscriptCommitVersion(0),
            new TimelinePosition(new TimelineEpochId(Guid.NewGuid()), new SessionOffset(0)),
            AssistOutputProfile.Concise, budget, "en");
        var snapshot = new ContextSnapshot(request, generation, []);
        var inner = new ScriptedTransport { Stream = CompleteThenDisposalFails };
        var configured = new OpenAiConfiguredProvider(profile,
            new OpenAiProviderConfiguration(true, new OpenAiModelCapability(generation, false), ImmediatePolicy), inner);

        var events = new List<AnswerEvent>();
        await foreach (var item in configured.Adapter.GenerateAsync(snapshot, TestContext.Current.CancellationToken)) events.Add(item);

        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.Equal(EventErrorCategory.ProviderUnavailable, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.All(events, item => Assert.DoesNotContain("synthetic-secret", item.ToString(), StringComparison.Ordinal));
        Assert.Equal(1, inner.StreamCalls);
    }

    [Fact]
    public async Task FailedDisposalDoesNotRetryAnOtherwiseTransientStreamError()
    {
        var inner = new ScriptedTransport { Stream = (_, _, _) => new FailingEnumerator() };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy);
        await Assert.ThrowsAsync<OpenAiTransportException>(() => CollectAsync(wrapper.StreamAsync(Payload, CancellationToken.None)));
        Assert.Equal(1, inner.StreamCalls);
    }

    [Fact]
    public async Task DisposalDeadlineIsTypedAndRetainsAdmissionUntilCleanupFinishes()
    {
        var time = new ManualTimeProvider();
        var pendingDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedTransport { Stream = (_, _, _) => new PendingDisposalEnumerator(pendingDisposal.Task) };
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy, time);
        var enumerator = wrapper.StreamAsync(Payload, CancellationToken.None).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await enumerator.MoveNextAsync());
        Task disposal = enumerator.DisposeAsync().AsTask();
        time.Advance(TimeSpan.FromSeconds(5));
        var failure = await Assert.ThrowsAsync<OpenAiTransportException>(() => disposal.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.Equal(EventErrorCategory.ProviderTimeout, failure.Category);
        Assert.Equal(1, inner.StreamCalls);
        using var cancellation = new CancellationTokenSource();
        Task<int> next = wrapper.CountInputTokensAsync(Payload, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        Assert.Equal(0, inner.CountCalls);
        pendingDisposal.SetResult();
    }

    private static async IAsyncEnumerable<string> BeforeFirstFrameThenSuccess(ScriptedTransport owner, int call,
        [EnumeratorCancellation] CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (call == 1) throw new OpenAiTransportException(EventErrorCategory.ProviderRateLimit);
            yield return "synthetic-frame";
        }
        finally { owner.Disposals++; }
    }

    private static async IAsyncEnumerable<string> AfterFirstFrameFailure(ScriptedTransport owner, int call,
        [EnumeratorCancellation] CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return "synthetic-frame";
            throw new OpenAiTransportException(EventErrorCategory.ProviderUnavailable);
        }
        finally { owner.Disposals++; }
    }

    private static async IAsyncEnumerable<string> Trickle(TaskCompletionSource waiting, TaskCompletionSource signal,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return "synthetic-frame";
        waiting.SetResult();
        await signal.Task.WaitAsync(ct);
        yield return "late-frame";
    }

    private static async IAsyncEnumerable<string> BlockingStream(TaskCompletionSource waiting, TaskCompletionSource disposed,
        bool cooperative, TaskCompletionSource? signal, [EnumeratorCancellation] CancellationToken ct)
    {
        try
        {
            yield return "synthetic-frame";
            waiting.SetResult();
            if (cooperative) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            else await signal!.Task;
            yield return "late-frame";
        }
        finally { disposed.TrySetResult(); }
    }

    private static async IAsyncEnumerable<string> CompleteThenDisposalFails(ScriptedTransport owner, int call,
        [EnumeratorCancellation] CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return """{"type":"response.completed","response":{"status":"completed"}}""";
        }
        finally
        {
#pragma warning disable CA2219
            throw new InvalidOperationException("synthetic-secret");
#pragma warning restore CA2219
        }
    }

    private sealed class FailingEnumerator : IAsyncEnumerable<string>, IAsyncEnumerator<string>
    {
        public string Current => "";
        public IAsyncEnumerator<string> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromException<bool>(new OpenAiTransportException(EventErrorCategory.ProviderUnavailable));
        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException("synthetic-secret"));
    }

    private sealed class PendingDisposalEnumerator(Task pending) : IAsyncEnumerable<string>, IAsyncEnumerator<string>
    {
        public string Current => "synthetic-frame";
        public IAsyncEnumerator<string> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(true);
        public ValueTask DisposeAsync() => new(pending);
    }

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<string> frames)
    {
        var result = new List<string>();
        await foreach (string frame in frames) result.Add(frame);
        return result;
    }

    private sealed class ScriptedTransport : IOpenAiResponsesTransport
    {
        public Func<int, Task<int>> Count { get; init; } = _ => Task.FromResult(1);
        public Func<ScriptedTransport, int, CancellationToken, IAsyncEnumerable<string>> Stream { get; init; } = BeforeFirstFrameThenSuccess;
        public int CountCalls { get; private set; }
        public int StreamCalls { get; private set; }
        public int Disposals { get; set; }
        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct) => Count(++CountCalls);
        public IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload, CancellationToken ct) => Stream(this, ++StreamCalls, ct);
    }

    private sealed class ManualTimeProvider(Action<TimeSpan>? timerCreated = null) : TimeProvider
    {
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow()
        {
            lock (timers) return now;
        }
        public override long GetTimestamp() => GetUtcNow().UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (timers) timers.Add(timer);
            timer.Change(dueTime, period);
            timerCreated?.Invoke(dueTime);
            return timer;
        }
        public void Advance(TimeSpan amount)
        {
            List<ManualTimer> due;
            lock (timers)
            {
                now += amount;
                due = timers.Where(timer => timer.Due <= now).ToList();
                foreach (var timer in due) timer.Due = DateTimeOffset.MaxValue;
            }
            foreach (var timer in due) timer.Fire();
        }
        private sealed class ManualTimer(ManualTimeProvider clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; set; } = DateTimeOffset.MaxValue;
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.timers)
                {
                    if (disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : clock.now + dueTime;
                    return true;
                }
            }
            public void Fire() { if (!disposed) callback(state); }
            public void Dispose() { lock (clock.timers) { disposed = true; Due = DateTimeOffset.MaxValue; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
